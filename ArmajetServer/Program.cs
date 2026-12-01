// ArmajetServer - Local / LAN API, Matchmaking & Party Server
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

string? cliGameDir = ExtractCliArgValue(args, "--game-dir", out var filteredArgs);
var builder = WebApplication.CreateBuilder(filteredArgs);
if (!filteredArgs.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase)) &&
    string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls("http://0.0.0.0:5050");
}
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var app = builder.Build();

// Global exception logging + path normalization (repeated leading slashes & /v{n} prefix) BEFORE UseRouting.
app.Use(async (ctx, next) =>
{
    var origPath = ctx.Request.Path.Value ?? "/";
    var normPath = origPath;
    while (normPath.Length > 1 && normPath[0] == '/' && normPath[1] == '/')
        normPath = normPath[1..];

    if (normPath.Length > 3 && normPath[0] == '/' && (normPath[1] == 'v' || normPath[1] == 'V'))
    {
        int slash = normPath.IndexOf('/', 2);
        if (slash > 2 && int.TryParse(normPath.AsSpan(2, slash - 2), out _))
        {
            normPath = normPath[slash..];
        }
    }
    ctx.Request.Path = normPath;

    try
    {
        await next();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [UNHANDLED EXCEPTION] {ctx.Request.Method} {origPath}: {ex}");
        if (!ctx.Response.HasStarted)
        {
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await ctx.Response.WriteAsJsonAsync(new
            {
                success = false,
                error = new { message = ex.Message }
            });
        }
    }

    if (!ctx.WebSockets.IsWebSocketRequest)
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {ctx.Request.Method} {origPath} -> {ctx.Response.StatusCode} ({ctx.Connection.RemoteIpAddress})");
});

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(25) });
app.UseRouting();

var playersFile = Path.Combine(AppContext.BaseDirectory, "players.json");
var staticDataPath = ResolveStaticDataPath(cliGameDir);
var streamingAssetsDir = ResolveStreamingAssetsDir(staticDataPath, cliGameDir);
var staticStore = StaticGameData.Load(staticDataPath);
var players = PlayerStore.Load(playersFile, staticStore);
var rooms = new RoomStore();
var partyHub = new PartyHub { OnHostDisconnected = uid => rooms.RemoveByHostUid(uid) };
var pendingOrders = new ConcurrentDictionary<ulong, PendingPurchaseOrder>();
long nextOrderSeq = DateTimeOffset.UtcNow.ToUnixTimeSeconds() * 1000L;

Console.WriteLine("=== Armajet Revival Server ===");
Console.WriteLine("Listening on: http://0.0.0.0:5050");
foreach (var ip in NetworkHelpers.GetLocalIPv4s())
{
    Console.WriteLine($"  -> http://{ip}:5050");
}
Console.WriteLine($"PlayersFile: {playersFile}");
Console.WriteLine($"StaticData: {staticDataPath ?? "minimal fallback"} ({staticStore.WeaponIds.Count} weapons, {staticStore.AvatarIds.Count} avatars, {staticStore.JetIds.Count} jets, {staticStore.PerkIds.Count} perks, {staticStore.MapCount} maps, {staticStore.GameModeCount} modes, {staticStore.MutatorCount} mutators, {staticStore.StoreBundles.Count} bundles)");
Console.WriteLine($"StreamingAssets: {streamingAssetsDir ?? "not found"}");
Console.WriteLine();

// --- Static Data & News ---
app.MapPost("/api/static/data", async (HttpRequest req) =>
{
    var cdnUrl = $"http://{req.Host}/cdn/";
    var body = await ReadJsonAsync(req);
    var clientHash = JsonHelpers.GetString(body?["data"]?["hash"]);
    if (!string.IsNullOrEmpty(clientHash) && clientHash == staticStore.Hash)
    {
        return Results.Json(new
        {
            success = true,
            data = new { hash = staticStore.Hash, cached = true, cdn_url = cdnUrl }
        });
    }
    var payload = staticStore.WrappedResponseTemplate
        .Replace("__ARMAJET_CDN_URL__", cdnUrl, StringComparison.Ordinal)
        .Replace("__ARMAJET_REGION_HOST__", req.Host.Host, StringComparison.Ordinal);
    return Results.Content(payload, "application/json", Encoding.UTF8);
});

app.MapMethods("/api/static/news", new[] { "GET", "POST" }, () =>
    Results.Json(new { success = true, data = new { news = Array.Empty<object>(), events = Array.Empty<object>() } }));

app.MapMethods("/api/cdn/get-url", new[] { "GET", "POST" }, (HttpRequest req) =>
    Results.Json(new { success = true, data = new { url = $"http://{req.Host}/cdn/" } }));

app.MapGet("/cdn/{**assetPath}", (string? assetPath) =>
{
    if (streamingAssetsDir == null)
        return Results.NotFound();

    var rel = (assetPath ?? "").Replace('\\', '/').TrimStart('/');
    if (rel.StartsWith("Windows/", StringComparison.OrdinalIgnoreCase))
        rel = rel["Windows/".Length..];

    var appDataDir = Path.Combine(streamingAssetsDir, "DataFiles", "AppData");
    var bundlesDir = Path.Combine(streamingAssetsDir, "AssetBundles");

    string? filePath = null;
    if (rel.Equals("Windows", StringComparison.OrdinalIgnoreCase))
        filePath = Path.Combine(appDataDir, "Windows");
    else if (rel.Equals("Contents.json", StringComparison.OrdinalIgnoreCase))
        filePath = Path.Combine(appDataDir, "Contents.json");
    else if (rel.StartsWith("Maps/", StringComparison.OrdinalIgnoreCase))
        filePath = Path.Combine(appDataDir, "Arena", rel["Maps/".Length..]);
    else
    {
        var cleanRel = rel.Replace('/', Path.DirectorySeparatorChar);
        var cand1 = Path.Combine(bundlesDir, cleanRel);
        var cand2 = Path.Combine(appDataDir, cleanRel);
        if (File.Exists(cand1)) filePath = cand1;
        else if (File.Exists(cand2)) filePath = cand2;
    }

    if (filePath == null || !File.Exists(filePath))
        return Results.NotFound();

    var fullResolved = Path.GetFullPath(filePath);
    var fullRoot = Path.GetFullPath(streamingAssetsDir);
    if (!fullResolved.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        return Results.Forbid();

    var contentType = fullResolved.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
        ? "application/json"
        : "application/octet-stream";
    return Results.File(fullResolved, contentType);
});

// --- Account & Auth ---
static string ResolveDeviceId(JsonNode? data, HttpContext ctx)
{
    foreach (var key in new[] { "device_id", "platform_id", "steam_id" })
    {
        var val = JsonHelpers.GetString(data?[key])?.Trim();
        if (!string.IsNullOrWhiteSpace(val))
            return val;
    }
    var ip = ctx.Connection.RemoteIpAddress?.MapToIPv4().ToString();
    return string.IsNullOrWhiteSpace(ip) ? "ip-local" : $"ip-{ip}";
}

app.MapPost("/api/account/check-platform", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var d = body?["data"];
    var deviceId = ResolveDeviceId(d, req.HttpContext);
    var player = players.GetOrCreate(deviceId, staticStore);

    return Results.Json(new
    {
        success = true,
        data = new
        {
            account_status = "current",
            requires_superbit_id = false,
            superbit_id = (string?)null,
            user_id = player.UserId,
            level_id = player.LevelId,
            alias = player.Alias
        }
    });
});

app.MapPost("/api/account/access", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var d = body?["data"];
    var deviceId = ResolveDeviceId(d, req.HttpContext);
    var clientReqTime = JsonHelpers.GetLong(d?["client_request_time"], DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    var player = players.GetOrCreate(deviceId, staticStore);
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    return Results.Json(new
    {
        success = true,
        data = new
        {
            auth = new
            {
                user_id = player.UserId,
                user_token = player.Token
            },
            current_time = now,
            tutorial_complete = true,
            jwt = $"revival_jwt_{player.UserId}_{player.Token}",
            client_request_time = clientReqTime
        }
    });
});

// --- User Profile & Inventory ---
async Task<IResult> HandleUserSessionAsync(HttpRequest req)
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    return Results.Json(new { success = true, data = player.ToUserData(staticStore) });
}

app.MapPost("/api/user/initialize", HandleUserSessionAsync);
app.MapPost("/api/user/resume", HandleUserSessionAsync);

app.MapPost("/api/user/{userId:int}/data", (int userId) =>
{
    var player = players.GetById(userId) ?? players.GetOrCreate($"user_{userId}", staticStore);
    return Results.Json(player.ToUserData(staticStore));
});

app.MapPost("/api/user/edit/alias", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    var newAlias = JsonHelpers.GetString(body?["data"]?["alias"])?.Trim();
    var inv = new List<object>();
    if (!string.IsNullOrEmpty(newAlias))
    {
        players.Mutate(() =>
        {
            player.Alias = newAlias;
        });
        inv.Add(new { path = "profile.alias", amount = player.Alias });
    }
    return Results.Json(new
    {
        success = true,
        data = new { alias = player.Alias, bad_word = false, inventory = inv }
    });
});

app.MapPost("/api/user/edit/loadout", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    var d = body?["data"];
    int loadoutId = JsonHelpers.GetInt(d?["loadout_id"], JsonHelpers.GetInt(d?["id"], 1));
    int primaryId = JsonHelpers.GetInt(d?["primary_id"]);
    int secondaryId = JsonHelpers.GetInt(d?["secondary_id"]);
    LoadoutSlot slot = null!;
    players.Mutate(() =>
    {
        slot = player.Loadouts.FirstOrDefault(l => l.Id == loadoutId) ?? player.Loadouts[0];
        if (primaryId > 0)
            slot.PrimaryId = primaryId;
        if (secondaryId > 0)
            slot.SecondaryId = secondaryId;
        if (slot.PrimaryId <= 0) slot.PrimaryId = 1;
        if (slot.SecondaryId <= 0) slot.SecondaryId = 21;
    });

    return Results.Json(new
    {
        success = true,
        data = new { loadout_id = slot.Id, primary_id = slot.PrimaryId, secondary_id = slot.SecondaryId },
        inventory = new object[]
        {
            new { path = $"loadouts({slot.Id}).primary_id", amount = slot.PrimaryId },
            new { path = $"loadouts({slot.Id}).secondary_id", amount = slot.SecondaryId }
        }
    });
});

app.MapPost("/api/user/edit/avatar", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    int requestedAvatar = JsonHelpers.GetInt(body?["data"]?["avatar_id"], player.AvatarId);
    players.Mutate(() =>
    {
        if (requestedAvatar > 0)
            player.AvatarId = requestedAvatar;
        else if (player.AvatarId <= 0)
            player.AvatarId = 1;
    });
    return Results.Json(new { success = true, data = new { avatar_id = player.AvatarId } });
});

app.MapPost("/api/user/edit/perk", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    var d = body?["data"];
    players.Mutate(() =>
    {
        player.Perk1Id = JsonHelpers.GetInt(d?["perk1_id"], player.Perk1Id);
        player.Perk2Id = JsonHelpers.GetInt(d?["perk2_id"], player.Perk2Id);
        player.Perk3Id = JsonHelpers.GetInt(d?["perk3_id"], player.Perk3Id);
    });
    return Results.Json(new { success = true, data = new { perk1_id = player.Perk1Id, perk2_id = player.Perk2Id, perk3_id = player.Perk3Id } });
});

app.MapPost("/api/user/edit/badge", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    players.Mutate(() =>
    {
        player.BadgeId = JsonHelpers.GetInt(body?["data"]?["badge_id"], player.BadgeId);
    });
    return Results.Json(new { success = true, data = new { badge_id = player.BadgeId } });
});

app.MapPost("/api/user/equip", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    var inv = new List<object>();

    void ApplyEquip(JsonNode? node)
    {
        if (node == null) return;
        int itemTypeId = JsonHelpers.GetInt(node["item_type_id"] ?? node["item_type"]);
        int itemId = JsonHelpers.GetInt(node["item_id"]);
        if (itemId <= 0) return;

        // StoreBundleItemType: 6=Avatar, 7=Badge, 12=Jet (also legacy 1/4/5)
        if (itemTypeId is 6 or 1)
        {
            player.AvatarId = itemId;
            inv.Add(new { path = "profile.avatar_id", amount = player.AvatarId });
        }
        else if (itemTypeId is 12 or 4)
        {
            player.JetId = itemId;
            inv.Add(new { path = "profile.jet_id", amount = player.JetId });
        }
        else if (itemTypeId is 7 or 5)
        {
            player.BadgeId = itemId;
            inv.Add(new { path = "profile.badge_id", amount = player.BadgeId });
        }
        Console.WriteLine($"[ArmajetServer] /api/user/equip uid={player.UserId} type={itemTypeId} id={itemId} -> avatar={player.AvatarId} jet={player.JetId} badge={player.BadgeId}");
    }

    var d = body?["data"];
    players.Mutate(() =>
    {
        if (d is JsonArray arr)
            foreach (var item in arr) ApplyEquip(item);
        else
            ApplyEquip(d);
    });
    return Results.Json(new { success = true, inventory = inv });
});

// --- Armory Upgrades ---
async Task<IResult> HandleUpgradeAsync(
    HttpRequest req,
    string idKey,
    string inventoryPrefix,
    Func<PlayerRecord, int, int> getLevel,
    Action<PlayerRecord, int, int> setLevel,
    Func<int, int> getCostPerLevel)
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    int targetId = JsonHelpers.GetInt(body?["data"]?[idKey]);
    if (targetId <= 0)
        return Results.Json(new { success = false, error = new { message = $"Invalid {idKey}" } });

    int nextLevel = 1;
    int goldAfter = player.Gold;
    players.Mutate(() =>
    {
        int curLevel = getLevel(player, targetId);
        nextLevel = Math.Min(curLevel + 1, player.LevelId);
        int goldCost = Math.Max(0, nextLevel * getCostPerLevel(targetId));
        player.SpendGold(goldCost);
        setLevel(player, targetId, nextLevel);
        goldAfter = player.Gold;
    });

    var inv = new object[]
    {
        new { path = $"{inventoryPrefix}({targetId}).upgrade_level_id", amount = nextLevel },
        new { path = "profile.gold", amount = goldAfter }
    };

    return Results.Json(new
    {
        success = true,
        inventory = inv,
        data = new
        {
            upgrade_level_id = nextLevel,
            inventory = inv
        }
    });
}

app.MapPost("/api/user/upgrade/weapon", (HttpRequest req) =>
    HandleUpgradeAsync(
        req,
        "weapon_type_id",
        "weapon_types",
        (p, id) => p.GetWeaponUpgradeLevel(id),
        (p, id, lvl) => p.WeaponUpgradeLevels[id] = lvl,
        id =>
        {
            bool isPrimary = !staticStore.WeaponTypes.TryGetValue(id, out var meta) || meta.IsPrimary;
            return isPrimary ? staticStore.Upgrades.PrimaryWeaponCostGoldLevel : staticStore.Upgrades.SecondaryWeaponCostGoldLevel;
        }));

app.MapPost("/api/user/upgrade/avatar", (HttpRequest req) =>
    HandleUpgradeAsync(
        req,
        "avatar_type_id",
        "avatar_types",
        (p, id) => p.GetAvatarUpgradeLevel(id),
        (p, id, lvl) => p.AvatarUpgradeLevels[id] = lvl,
        _ => staticStore.Upgrades.AvatarTypeCostGoldLevel));

// --- Store & Pack Opening ---
app.MapPost("/api/user/store/get", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    return Results.Json(new
    {
        success = true,
        inventory = Array.Empty<object>(),
        store_slots = player.BuildDynamicStoreSlots(staticStore)
    });
});

app.MapPost("/api/user/purchase/with-game-currency", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    var d = body?["data"];
    int currency = JsonHelpers.GetInt(d?["currency"], 1); // 1=Paragon, 2=Gold, 3=Shards
    int bundleId = JsonHelpers.GetInt(d?["bundle_id"]);

    staticStore.StoreBundles.TryGetValue(bundleId, out var bundle);
    int cost = currency switch
    {
        2 => bundle?.PriceGold ?? 0,
        3 => bundle?.PriceShards ?? 0,
        _ => bundle?.PriceParagon ?? 0
    };

    var updates = new List<object>();
    int currencyLeft = 0;
    object[] packItems = Array.Empty<object>();
    players.Mutate(() =>
    {
        currencyLeft = player.DeductCurrency(currency, cost, updates);
        packItems = StoreRewardGenerator.GenerateRewards(player, staticStore, bundleId, bundle, updates);

        // Mark matching Daily Deal slot as purchased if any
        var slots = player.GetSlotViews(staticStore);
        foreach (var slot in slots)
        {
            if (slot.BundleId == bundleId && !slot.IsPurchased)
            {
                player.PurchasedStoreSlotIds.Add(slot.Id);
                updates.Add(new { path = $"store_slots({slot.Id}).is_purchased", amount = true });
                break;
            }
        }
    });

    return Results.Json(new
    {
        success = true,
        inventory = updates,
        data = new
        {
            bundle_id = bundleId,
            currency,
            currency_amount_left = currencyLeft,
            pack_items = packItems,
            item_series = packItems.Length > 0 ? new[] { packItems.Length } : Array.Empty<int>()
        }
    });
});

app.MapPost("/store/purchase/initialize", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    var d = body?["data"];
    int bundleId = JsonHelpers.GetInt(d?["bundle_id"]);
    if (bundleId <= 0) bundleId = JsonHelpers.GetInt(d?["BundleID"]);

    ulong orderId = (ulong)Interlocked.Increment(ref nextOrderSeq);
    string txnId = $"revival-txn-{orderId}";
    pendingOrders[orderId] = new PendingPurchaseOrder(player.DeviceId, bundleId, txnId);

    return Results.Json(new
    {
        success = true,
        data = new
        {
            order_id = orderId,
            bundle_id = bundleId
        }
    });
});

app.MapPost("/store/purchase/verify/{retailer}", async (string retailer, HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    var d = body?["data"];
    ulong orderId = (ulong)Math.Max(0, JsonHelpers.GetLong(d?["order_id"]));
    if (orderId == 0) orderId = (ulong)Math.Max(0, JsonHelpers.GetLong(d?["OrderID"]));
    int bundleId = JsonHelpers.GetInt(d?["bundle_id"]);
    if (bundleId <= 0) bundleId = JsonHelpers.GetInt(d?["BundleID"]);

    if (orderId == 0)
        orderId = (ulong)Interlocked.Increment(ref nextOrderSeq);

    string txnId = JsonHelpers.GetString(d?["transaction_id"])
                   ?? JsonHelpers.GetString(d?["TransactionID"])
                   ?? $"revival-txn-{orderId}";

    if (pendingOrders.TryGetValue(orderId, out var existing))
    {
        if (bundleId <= 0) bundleId = existing.BundleId;
        txnId = existing.TransactionId;
    }
    pendingOrders[orderId] = new PendingPurchaseOrder(player.DeviceId, bundleId, txnId);

    return Results.Json(new
    {
        success = true,
        data = new
        {
            order_id = orderId,
            transaction_id = txnId
        }
    });
});

app.MapPost("/api/user/purchase/redeem", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    var d = body?["data"];
    ulong orderId = (ulong)Math.Max(0, JsonHelpers.GetLong(d?["order_id"]));
    if (orderId == 0) orderId = (ulong)Math.Max(0, JsonHelpers.GetLong(d?["OrderID"]));
    string? reqTxn = JsonHelpers.GetString(d?["transaction_id"]) ?? JsonHelpers.GetString(d?["TransactionID"]);
    int bundleId = JsonHelpers.GetInt(d?["bundle_id"]);

    string txnId = reqTxn ?? $"revival-txn-{orderId}";
    if (orderId != 0 && pendingOrders.TryRemove(orderId, out var order))
    {
        if (bundleId <= 0) bundleId = order.BundleId;
        if (string.IsNullOrEmpty(reqTxn)) txnId = order.TransactionId;
    }
    if (bundleId <= 0 && !string.IsNullOrEmpty(reqTxn))
    {
        var match = pendingOrders.FirstOrDefault(kv => kv.Value.TransactionId == reqTxn);
        if (match.Key != 0 && pendingOrders.TryRemove(match.Key, out var byTxn))
        {
            orderId = match.Key;
            bundleId = byTxn.BundleId;
        }
    }
    if (bundleId <= 0) bundleId = 6;

    staticStore.StoreBundles.TryGetValue(bundleId, out var bundle);
    var updates = new List<object>();
    object[] packItems = Array.Empty<object>();
    players.Mutate(() =>
    {
        packItems = StoreRewardGenerator.GenerateRewards(player, staticStore, bundleId, bundle, updates);
    });

    return Results.Json(new
    {
        success = true,
        inventory = updates,
        data = new
        {
            transaction_id = txnId,
            bundle_id = bundleId,
            order_id = orderId,
            pack_items = packItems,
            item_series = packItems.Length > 0 ? new[] { packItems.Length } : Array.Empty<int>()
        }
    });
});

app.MapPost("/api/user/key/redeem", () =>
    Results.Json(new { success = true, inventory = Array.Empty<object>() }));

app.MapPost("/api/user/chroma", () =>
    Results.Json(new { success = true, inventory = Array.Empty<object>() }));

app.MapPost("/api/ads/redeem", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    players.Mutate(() => { player.Gold += 500; });
    return Results.Json(new
    {
        success = true,
        inventory = new object[] { new { path = "profile.gold", amount = player.Gold } }
    });
});

app.MapPost("/api/user/milestone/collect", () =>
    Results.Json(new { success = true, inventory = Array.Empty<object>(), data = Array.Empty<object>() }));
app.MapPost("/api/user/stagereward/collect", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var player = players.ResolveFromAuth(body, staticStore);
    int rewardId = JsonHelpers.GetInt(body?["data"]?["stage_reward_id"],
        JsonHelpers.GetInt(body?["data"]?["id"],
        JsonHelpers.GetInt(body?["stage_reward_id"], JsonHelpers.GetInt(body?["id"]))));

    var updates = new List<object>();
    players.Mutate(() =>
    {
        if (rewardId > player.LastStageRewardId)
            player.LastStageRewardId = rewardId;
        updates.Add(new { path = "profile.last_stage_reward_id", amount = player.LastStageRewardId });
        if (rewardId > 0 && staticStore.StageRewards.TryGetValue(rewardId, out var sr))
            player.AddCurrency(sr.ItemTypeId, sr.Amount, updates);
    });

    return Results.Json(new
    {
        success = true,
        inventory = updates,
        data = Array.Empty<object>()
    });
});
app.MapPost("/api/user/seasonreward/collect", () =>
    Results.Json(new { success = true, inventory = Array.Empty<object>(), data = Array.Empty<object>() }));
app.MapPost("/api/user/seasontier/collect", () =>
    Results.Json(new { success = true, inventory = Array.Empty<object>(), data = Array.Empty<object>() }));
app.MapPost("/api/user/seasontier/skip", () =>
    Results.Json(new { success = true, inventory = Array.Empty<object>(), data = Array.Empty<object>() }));
app.MapPost("/api/user/challenge/refresh", () =>
    Results.Json(new { success = true, data = Array.Empty<object>() }));
app.MapPost("/api/user/challenge/skip", () =>
    Results.Json(new { success = true, data = new { challenges = Array.Empty<object>(), inventory = Array.Empty<object>() } }));
app.MapPost("/api/user/challenge/collect", () =>
    Results.Json(new { success = true, data = new { challenges = Array.Empty<object>(), inventory = Array.Empty<object>(), pack_items = Array.Empty<object>() } }));

app.MapPost("/api/user/search", () =>
    Results.Json(new { success = true, data = players.AllSummaries() }));

app.MapPost("/api/user/save-preferences", () => Results.Json(new { }));
app.MapPost("/api/user/register-notification-token", () => Results.Json(new { success = true }));
app.MapPost("/api/leaderboard/current-season", () => BuildLeaderboardResponse(staticStore.SeasonIds.LastOrDefault(6)));
app.MapPost("/api/leaderboard/previous-season", () => BuildLeaderboardResponse(Math.Max(1, staticStore.SeasonIds.LastOrDefault(6) - 1)));
app.MapPost("/api/presence/{userId:int}/update", () => Results.Json(new { }));

// --- Social / Party / Clan / Friend REST stubs ---
app.MapPost("/api/party/ask-to-join", () => Results.Json(new { success = true, data = new { } }));
app.MapPost("/api/party/cancel-ask-to-join", () => Results.Json(new { success = true, data = new { } }));
app.MapPost("/api/party/reject-ask-to-join", () => Results.Json(new { success = true, data = new { } }));
app.MapPost("/api/party/reject-invite", () => Results.Json(new { success = true, data = new { } }));
app.MapPost("/api/friend/get-suggested", () => Results.Json(new { success = true, data = Array.Empty<object>() }));
app.MapPost("/api/friend/{**rest}", () => Results.Json(new { success = true, data = new { } }));
app.MapPost("/api/clan/{**rest}", () => Results.Json(new { success = true, data = new { } }));

// --- Dedicated / Loopback Server Auth & Score Endpoints ---
app.MapPost("/api/server/user/data", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var entries = body?["data"] as JsonArray;
    var list = new List<object>();
    if (entries != null)
    {
        foreach (var entry in entries)
        {
            int uid = JsonHelpers.GetInt(entry?["user_id"]);
            var player = players.GetById(uid) ?? players.GetOrCreate($"user_{uid}", staticStore);
            list.Add(player.ToServerUserData(staticStore));
        }
    }
    return Results.Json(new { success = true, data = list });
});

app.MapPost("/api/server/rooms/submit-scores", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var payload = body?["data"] ?? body?["Data"] ?? body;
    var scoresArr = (payload?["scores"] ?? payload?["Scores"]) as JsonArray;
    var statsArr = (payload?["stats"] ?? payload?["Stats"]) as JsonArray;
    int stageId = JsonHelpers.GetInt(payload?["stage_id"], JsonHelpers.GetInt(payload?["StageID"]));
    int gameModeId = JsonHelpers.GetInt(payload?["gamemode_id"], JsonHelpers.GetInt(payload?["GameModeID"]));

    var responseUsers = new List<object>();
    var updatesByUser = new Dictionary<int, List<object>>();

    List<object> GetOrCreateUpdates(int uid)
    {
        if (!updatesByUser.TryGetValue(uid, out var list))
        {
            list = new List<object>();
            updatesByUser[uid] = list;
        }
        return list;
    }

    players.Mutate(() =>
    {
        if (scoresArr != null)
        {
            foreach (var entry in scoresArr)
            {
                int uid = JsonHelpers.GetInt(entry?["user_id"], JsonHelpers.GetInt(entry?["UserID"]));
                if (uid <= 0) continue;
                var player = players.GetById(uid);
                if (player == null) continue;

                var updates = GetOrCreateUpdates(uid);
                int itemId = JsonHelpers.GetInt(entry?["item_id"], JsonHelpers.GetInt(entry?["ItemID"]));
                int action = JsonHelpers.GetInt(entry?["action"], JsonHelpers.GetInt(entry?["Action"]));
                int amount = Math.Max(1, JsonHelpers.GetInt(entry?["amount"], JsonHelpers.GetInt(entry?["Amount"], 1)));
                int entryXp = Math.Max(0, JsonHelpers.GetInt(entry?["xp"], JsonHelpers.GetInt(entry?["XP"])));

                if (itemId > 0)
                {
                    int wtId = staticStore.WeaponTypeByWeaponId.TryGetValue(itemId, out int mappedWt)
                        ? mappedWt
                        : (staticStore.WeaponTypes.ContainsKey(itemId) ? itemId : 0);
                    if (wtId > 0)
                    {
                        int curXp = player.GetWeaponTypeXp(wtId, staticStore);
                        int nextXp = curXp + Math.Max(1, entryXp > 0 ? entryXp : 15);
                        player.WeaponTypeXp[wtId] = nextXp;
                        int nextLvl = staticStore.ResolveWeaponTypeLevel(wtId, nextXp);
                        updates.Add(new { path = $"weapon_types({wtId}).xp", amount = nextXp });
                        updates.Add(new { path = $"weapon_types({wtId}).level_id", amount = nextLvl });
                    }

                    if (action is 1 or 5)
                    {
                        int nextKills = player.GetWeaponKills(itemId) + amount;
                        player.WeaponKills[itemId] = nextKills;
                        updates.Add(new { path = $"weapons({itemId}).weapon_kills", amount = nextKills });
                    }
                }
            }
        }

        if (statsArr != null)
        {
            foreach (var entry in statsArr)
            {
                int uid = JsonHelpers.GetInt(entry?["user_id"], JsonHelpers.GetInt(entry?["UserID"]));
                if (uid <= 0) continue;
                var player = players.GetById(uid);
                if (player == null) continue;

                var updates = GetOrCreateUpdates(uid);
                int score = Math.Max(0, JsonHelpers.GetInt(entry?["score"], JsonHelpers.GetInt(entry?["Score"])));
                int kills = Math.Max(0, JsonHelpers.GetInt(entry?["kills"], JsonHelpers.GetInt(entry?["Kills"])));
                int deaths = Math.Max(0, JsonHelpers.GetInt(entry?["deaths"], JsonHelpers.GetInt(entry?["Deaths"])));
                int assists = Math.Max(0, JsonHelpers.GetInt(entry?["assists"], JsonHelpers.GetInt(entry?["Assists"])));
                int goldEarned = Math.Max(0, JsonHelpers.GetInt(entry?["gold"], JsonHelpers.GetInt(entry?["Gold"])));
                int lastWave = Math.Max(0, JsonHelpers.GetInt(entry?["last_wave"], JsonHelpers.GetInt(entry?["LastWave"])));
                bool isWin = entry?["won"]?.GetValue<bool>() == true ||
                             entry?["Won"]?.GetValue<bool>() == true ||
                             entry?["win"]?.GetValue<bool>() == true ||
                             entry?["is_winner"]?.GetValue<bool>() == true;
                bool isTied = entry?["tied"]?.GetValue<bool>() == true ||
                              entry?["Tied"]?.GetValue<bool>() == true;

                player.TotalGames++;
                player.TotalScore += score;
                player.BestScore = Math.Max(player.BestScore, score);
                player.TotalKills += kills;
                player.BestKills = Math.Max(player.BestKills, kills);
                player.TotalDeaths += deaths;
                player.TotalAssists += assists;
                player.Xp += Math.Max(50, score);
                player.Gold += goldEarned;
                if (isWin) player.TotalWins++;
                else if (!isTied) player.TotalLosses++;

                updates.Add(new { path = "profile.xp", amount = player.Xp });
                updates.Add(new { path = "profile.gold", amount = player.Gold });

                if ((stageId > 0 || gameModeId == 7) && lastWave > 0)
                {
                    int resolvedStage = stageId > 0 ? stageId : 1;
                    int prevWave = player.GetStageHighestWave(resolvedStage);
                    int bestWave = Math.Max(prevWave, lastWave);
                    player.StageHighestWaves[resolvedStage] = bestWave;
                    updates.Add(new { path = $"stages({resolvedStage}).highest_wave", amount = bestWave });
                }
            }
        }
    });

    foreach (var kv in updatesByUser)
    {
        var p = players.GetById(kv.Key);
        if (p == null) continue;
        responseUsers.Add(new
        {
            user_id = p.UserId,
            level_id = p.LevelId,
            won_bounty = false,
            valor_delta = 0,
            event_bonus = 0,
            inventory_updates = kv.Value,
            first_win_xp = 0,
            squad_size_bonus_xp_percent = 0f,
            play_again_bonus_xp_percent = 0f
        });
    }

    Console.WriteLine($"  [SubmitScores] stage={stageId} mode={gameModeId} stats={statsArr?.Count ?? 0} scores={scoresArr?.Count ?? 0}");
    return Results.Json(new { success = true, data = responseUsers });
});

// --- Custom Game / Portal Server Directory (Radmin VPN Host-and-Play) ---
app.MapPost("/portal/servers", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var room = rooms.CreateOrUpdateFromRequest(body, req.HttpContext.Connection.RemoteIpAddress);
    Console.WriteLine($"  [Room Created] Code={room.ShortCode} Addr={room.NetworkAddress} HostUID={room.HostUid}");
    return Results.Json(room.ToJson());
});

app.MapGet("/portal/servers", (HttpRequest req) =>
{
    int maxAgeSec = int.TryParse(req.Query["maxAgeSeconds"].FirstOrDefault(), out int ma) && ma > 0 ? ma : 0;
    return Results.Json(rooms.GetAll(maxAgeSec).Select(r => r.ToJson()));
});

app.MapGet("/portal/servers/{idOrCode}", (string idOrCode) =>
{
    var room = rooms.Find(idOrCode);
    if (room == null)
        return Results.NotFound(new { error = "Server not found", statusCode = 404 });

    Console.WriteLine($"  [Room Lookup] {idOrCode} -> {room.NetworkAddress}");
    return Results.Json(room.ToJson());
});

app.MapPut("/portal/servers/{uid}", async (string uid, HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    rooms.UpdateFromServer(uid, body);
    return Results.Json(new { });
});

app.MapPost("/revival/host/register", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var networkAddress = JsonHelpers.GetString(body?["networkAddress"]);
    var shortCode = JsonHelpers.GetString(body?["shortCode"]) ?? "ARMA1";
    int hostUid = JsonHelpers.GetInt(body?["hostUid"], 1001);
    var room = rooms.RegisterDirect(networkAddress, shortCode, hostUid, body?["criteria"] as JsonArray, JsonHelpers.GetInt(body?["teamSize"], 4), JsonHelpers.GetInt(body?["numTeams"], 2));
    Console.WriteLine($"  [Host Registered] Code={room.ShortCode} Addr={room.NetworkAddress}");
    return Results.Json(room.ToJson());
});

app.MapPost("/revival/host/heartbeat", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var shortCode = JsonHelpers.GetString(body?["shortCode"]) ?? "ARMA1";
    long serverTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    if (rooms.TouchHeartbeat(shortCode))
        return Results.Json(new { ok = true, serverTime });

    var networkAddress = JsonHelpers.GetString(body?["networkAddress"]);
    if (!string.IsNullOrWhiteSpace(networkAddress))
    {
        int hostUid = JsonHelpers.GetInt(body?["hostUid"], 1001);
        var room = rooms.RegisterDirect(networkAddress, shortCode, hostUid, body?["criteria"] as JsonArray, JsonHelpers.GetInt(body?["teamSize"], 4), JsonHelpers.GetInt(body?["numTeams"], 2), preserveUid: true);
        return Results.Json(new { ok = true, reregistered = true, shortCode = room.ShortCode, serverTime });
    }
    return Results.NotFound(new { ok = false, serverTime });
});

app.MapPost("/revival/host/unregister", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var shortCode = JsonHelpers.GetString(body?["shortCode"]);
    int hostUid = JsonHelpers.GetInt(body?["hostUid"]);
    bool removed = false;
    if (!string.IsNullOrWhiteSpace(shortCode))
    {
        removed = rooms.Remove(shortCode, hostUid);
        if (removed)
            await partyHub.ClearServerIdAsync(shortCode);
    }
    return Results.Json(new { ok = true, removed });
});

app.MapPost("/revival/survival/wave", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    int uid = JsonHelpers.GetInt(body?["userId"], JsonHelpers.GetInt(body?["user_id"]));
    int stageId = Math.Max(1, JsonHelpers.GetInt(body?["stageId"], JsonHelpers.GetInt(body?["stage_id"], 1)));
    int wave = Math.Max(0, JsonHelpers.GetInt(body?["wave"]));
    if (uid <= 0 || wave <= 0)
        return Results.BadRequest(new { ok = false, error = "Invalid userId or wave" });

    var player = players.GetById(uid);
    if (player == null)
        return Results.NotFound(new { ok = false, error = "Player not found" });

    int highest = 0;
    players.Mutate(() =>
    {
        int prev = player.GetStageHighestWave(stageId);
        highest = Math.Max(prev, wave);
        player.StageHighestWaves[stageId] = highest;
    });

    Console.WriteLine($"  [Survival Wave] UID={uid} Stage={stageId} Wave={wave} Best={highest}");
    return Results.Json(new { ok = true, stageId, highestWave = highest });
});

// --- Launcher Status & Mod Auto-Distribution ---
app.MapGet("/revival/status", () =>
{
    var activeRooms = rooms.GetAll(0).ToList();
    var modPath = LauncherFileHelpers.ResolveLauncherFile("ArmajetRevival.dll", streamingAssetsDir);
    var packPath = LauncherFileHelpers.ResolveLauncherFile("bepinex-pack.zip", streamingAssetsDir);
    string? modSha256 = modPath != null ? LauncherFileHelpers.GetCachedFileHash(modPath) : null;
    long? modSize = modPath != null ? new FileInfo(modPath).Length : null;
    long? packSize = packPath != null ? new FileInfo(packPath).Length : null;

    return Results.Json(new
    {
        ok = true,
        version = staticStore.Hash,
        serverTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        activeRooms = activeRooms.Count,
        rooms = activeRooms.Select(r => new
        {
            code = r.ShortCode,
            status = r.ServerStatus,
            address = r.NetworkAddress,
            maxPlayers = r.TeamSize * r.NumTeams
        }),
        modAvailable = modPath != null,
        modSha256,
        modSize,
        packAvailable = packPath != null,
        packSize
    });
});

app.MapGet("/revival/files/ArmajetRevival.dll", (HttpResponse resp) =>
{
    var modPath = LauncherFileHelpers.ResolveLauncherFile("ArmajetRevival.dll", streamingAssetsDir);
    if (modPath == null || !File.Exists(modPath))
        return Results.NotFound(new { error = "ArmajetRevival.dll not found on server" });

    var sha256 = LauncherFileHelpers.GetCachedFileHash(modPath);
    if (!string.IsNullOrEmpty(sha256))
        resp.Headers["X-File-Sha256"] = sha256;

    return Results.File(modPath, "application/octet-stream", "ArmajetRevival.dll");
});

app.MapGet("/revival/files/bepinex-pack.zip", () =>
{
    var packPath = LauncherFileHelpers.ResolveLauncherFile("bepinex-pack.zip", streamingAssetsDir);
    if (packPath == null || !File.Exists(packPath))
        return Results.NotFound(new { error = "bepinex-pack.zip not found on server" });

    return Results.File(packPath, "application/zip", "bepinex-pack.zip");
});

// --- Matchmaker Tickets ---
app.MapPost("/matcher/tickets", async (HttpRequest req) =>
{
    var body = await ReadJsonAsync(req);
    var ticket = rooms.CreateTicket(body);
    return Results.Json(ticket);
});

app.MapGet("/matcher/tickets/{ticketId}", (string ticketId) =>
{
    var ticket = rooms.GetTicket(ticketId);
    return ticket != null ? Results.Json(ticket) : Results.NotFound(new { error = "Ticket not found" });
});

app.MapGet("/matcher/tickets/user/{userId:int}", (int userId) =>
{
    var ticket = rooms.GetTicketByUser(userId);
    return ticket != null ? Results.Json(ticket) : Results.NotFound(new { error = "No active ticket" });
});

app.MapDelete("/matcher/tickets/{ticketId}/user/{userId:int}", (string ticketId, int userId) =>
{
    rooms.DeleteTicket(ticketId);
    return Results.Json(new { });
});

// --- Socket.IO / Engine.IO v3 Real-Time Party & Notifications ---
app.Map("/party/connect/socket.io/{**rest}", async (HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        await ctx.Response.WriteAsync("0{\"sid\":\"revival\",\"upgrades\":[\"websocket\"],\"pingInterval\":25000,\"pingTimeout\":60000}");
        return;
    }
    await partyHub.HandleSocketAsync(ctx);
});

app.Map("/notifications/connect/socket.io/{**rest}", async (HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        await ctx.Response.WriteAsync("0{\"sid\":\"revival_rtn\",\"upgrades\":[\"websocket\"],\"pingInterval\":25000,\"pingTimeout\":60000}");
        return;
    }
    await PartyHub.HandleSimpleSocketAsync(ctx);
});

app.Run();

/// <summary>
/// Builds a non-null LeaderboardData payload matching the client wire schema so Array.Sort cannot throw.
/// </summary>
static IResult BuildLeaderboardResponse(int seasonId) => Results.Json(new
{
    success = true,
    data = new
    {
        valor = 1200,
        season = new
        {
            id = seasonId,
            previous_winners = Array.Empty<object>()
        },
        users = Array.Empty<object>(),
        clans = Array.Empty<object>(),
        survival = Array.Empty<object>(),
        gamemodes = Array.Empty<object>()
    }
});

static async Task<JsonNode?> ReadJsonAsync(HttpRequest req)
{
    using var reader = new StreamReader(req.Body, Encoding.UTF8);
    var text = await reader.ReadToEndAsync();
    if (string.IsNullOrWhiteSpace(text)) return null;
    try { return JsonNode.Parse(text); } catch { return null; }
}

static string? ExtractCliArgValue(string[] rawArgs, string flag, out string[] remaining)
{
    string? value = null;
    var list = new List<string>(rawArgs.Length);
    for (int i = 0; i < rawArgs.Length; i++)
    {
        var arg = rawArgs[i];
        if (arg.Equals(flag, StringComparison.OrdinalIgnoreCase))
        {
            if (i + 1 < rawArgs.Length)
                value = rawArgs[++i];
        }
        else if (arg.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase))
        {
            value = arg[(flag.Length + 1)..];
        }
        else
        {
            list.Add(arg);
        }
    }
    remaining = list.ToArray();
    return string.IsNullOrWhiteSpace(value) ? null : value.Trim().Trim('"');
}

static IEnumerable<string> EnumerateArmajetGameDirs(string? cliGameDir)
{
    if (!string.IsNullOrWhiteSpace(cliGameDir))
        yield return cliGameDir;

    var envDir = Environment.GetEnvironmentVariable("ARMAJET_DIR");
    if (!string.IsNullOrWhiteSpace(envDir))
        yield return envDir.Trim().Trim('"');

    yield return AppContext.BaseDirectory;
    yield return Directory.GetParent(AppContext.BaseDirectory)?.FullName ?? "";
    yield return Environment.CurrentDirectory;
    yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steamapps", "common", "Armajet");

    foreach (var drive in DriveInfo.GetDrives())
    {
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady)
            continue;
        yield return Path.Combine(drive.RootDirectory.FullName, "SteamLibrary", "steamapps", "common", "Armajet");
        yield return Path.Combine(drive.RootDirectory.FullName, "Steam", "steamapps", "common", "Armajet");
    }
}

static string? ResolveStaticDataPath(string? cliGameDir)
{
    var directCandidates = new[]
    {
        Path.Combine(AppContext.BaseDirectory, "StaticData.dat"),
        Path.Combine(Environment.CurrentDirectory, "StaticData.dat")
    };
    foreach (var direct in directCandidates)
    {
        if (File.Exists(direct))
            return direct;
    }

    foreach (var root in EnumerateArmajetGameDirs(cliGameDir))
    {
        if (string.IsNullOrWhiteSpace(root))
            continue;
        var candidate = Path.Combine(root, "Armajet_Data", "StreamingAssets", "DataFiles", "AppData", "StaticData.dat");
        if (File.Exists(candidate))
            return candidate;
    }
    return null;
}

static string? ResolveStreamingAssetsDir(string? staticDataPath, string? cliGameDir)
{
    if (staticDataPath != null)
    {
        var dir = Path.GetDirectoryName(staticDataPath);
        if (dir != null)
        {
            var sa = Path.GetFullPath(Path.Combine(dir, "..", ".."));
            if (Directory.Exists(Path.Combine(sa, "AssetBundles")))
                return sa;
        }
    }

    foreach (var root in EnumerateArmajetGameDirs(cliGameDir))
    {
        if (string.IsNullOrWhiteSpace(root))
            continue;
        var sa = Path.Combine(root, "Armajet_Data", "StreamingAssets");
        if (Directory.Exists(sa))
            return sa;
    }
    return null;
}

static class LauncherFileHelpers
{
    private static readonly ConcurrentDictionary<string, (long Ticks, long Len, string Hash)> HashCache =
        new(StringComparer.OrdinalIgnoreCase);

    public static string? ResolveLauncherFile(string fileName, string? streamingAssetsDir)
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "files", fileName),
            Path.Combine(AppContext.BaseDirectory, fileName),
            Path.Combine(Environment.CurrentDirectory, "files", fileName),
            Path.Combine(Environment.CurrentDirectory, fileName)
        };

        if (fileName.Equals("ArmajetRevival.dll", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(streamingAssetsDir))
        {
            var gameDir = Directory.GetParent(streamingAssetsDir)?.Parent?.FullName;
            if (!string.IsNullOrWhiteSpace(gameDir))
                candidates.Add(Path.Combine(gameDir, "BepInEx", "plugins", "ArmajetRevival.dll"));
        }

        var cursor = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 5 && cursor != null; i++, cursor = cursor.Parent)
        {
            candidates.Add(Path.Combine(cursor.FullName, "files", fileName));
            candidates.Add(Path.Combine(cursor.FullName, fileName));
            if (fileName.Equals("ArmajetRevival.dll", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(Path.Combine(cursor.FullName, "ArmajetClientMod", "bin", "Release", "net6.0", "ArmajetRevival.dll"));
                candidates.Add(Path.Combine(cursor.FullName, "Armajet_Arkadaslar_Kurulum", "BepInEx", "plugins", "ArmajetRevival.dll"));
            }
        }

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }
        return null;
    }

    public static string GetCachedFileHash(string path)
    {
        var info = new FileInfo(path);
        long ticks = info.LastWriteTimeUtc.Ticks;
        long len = info.Length;
        if (HashCache.TryGetValue(path, out var cached) && cached.Ticks == ticks && cached.Len == len)
            return cached.Hash;

        byte[] bytes = File.ReadAllBytes(path);
        string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        HashCache[path] = (ticks, len, hash);
        return hash;
    }
}

/// <summary>
/// Safe JsonNode value accessors that tolerate missing, null, or mismatched primitive JSON values.
/// </summary>
static class JsonHelpers
{
    public static int GetInt(JsonNode? node, int fallback = 0)
    {
        if (node is not JsonValue val) return fallback;
        if (val.TryGetValue<int>(out int i)) return i;
        if (val.TryGetValue<long>(out long l)) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
        if (val.TryGetValue<string>(out var s) && int.TryParse(s, out int parsed)) return parsed;
        return fallback;
    }

    public static long GetLong(JsonNode? node, long fallback = 0)
    {
        if (node is not JsonValue val) return fallback;
        if (val.TryGetValue<long>(out long l)) return l;
        if (val.TryGetValue<int>(out int i)) return i;
        if (val.TryGetValue<string>(out var s) && long.TryParse(s, out long parsed)) return parsed;
        return fallback;
    }

    public static string? GetString(JsonNode? node)
    {
        if (node is not JsonValue val) return null;
        if (val.TryGetValue<string>(out var s)) return s;
        return val.ToString();
    }
}

sealed record WeaponTypeMeta(int Id, bool IsPrimary, int BlueprintsNeeded, int RarityId);
sealed record WeaponMeta(int Id, int WeaponTypeId, int RarityId, bool InPacks);
sealed record BundleItemMeta(int ItemId, int ItemTypeId, int Amount);
sealed record PendingPurchaseOrder(string DeviceId, int BundleId, string TransactionId);
sealed record StoreBundleMeta(int Id, int CategoryId, string Name, int PriceGold, int PriceParagon, int PriceShards, List<BundleItemMeta> Items);
sealed record PackSpecMeta(int BundleId, int ItemAmount, int RareGuaranteed, int EpicGuaranteed, int LegendaryGuaranteed);
sealed record UpgradeConfigMeta(int PrimaryWeaponCostGoldLevel = 300, int SecondaryWeaponCostGoldLevel = 500, int AvatarTypeCostGoldLevel = 800, int ParagonToGoldRatio = 20);

sealed class StaticGameData
{
    public string Hash { get; init; } = "revival-v10";
    public string WrappedResponseTemplate { get; init; } = "{\"success\":true,\"data\":{\"hash\":\"revival-v10\",\"cached\":false,\"cdn_url\":\"__ARMAJET_CDN_URL__\"}}";
    public List<int> AvatarIds { get; init; } = new() { 1 };
    public List<int> AvatarTypeIds { get; init; } = new() { 1 };
    public List<int> BadgeIds { get; init; } = new() { 1 };
    public List<int> JetIds { get; init; } = new() { 1 };
    public List<int> PerkIds { get; init; } = new() { 1, 2, 3 };
    public List<int> WeaponIds { get; init; } = new() { 1, 21 };
    public List<int> WeaponTypeIds { get; init; } = new() { 1, 21 };
    public List<int> SeasonIds { get; init; } = new() { 6 };
    public List<int> StageIds { get; init; } = new() { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
    public List<int> MedalIds { get; init; } = new() { 1 };
    public int MapCount { get; init; }
    public int GameModeCount { get; init; }
    public int MutatorCount { get; init; }
    public Dictionary<int, WeaponTypeMeta> WeaponTypes { get; init; } = new();
    public List<WeaponMeta> Weapons { get; init; } = new();
    public Dictionary<int, int> DefaultWeaponByType { get; init; } = new();
    public Dictionary<int, int> AvatarTypeByAvatarId { get; init; } = new();
    public Dictionary<int, int> WeaponTypeByWeaponId { get; init; } = new();
    public Dictionary<int, StoreBundleMeta> StoreBundles { get; init; } = new();
    public Dictionary<int, PackSpecMeta> PackSpecs { get; init; } = new();
    public Dictionary<int, List<(int LevelId, int XpRequired)>> WeaponGoalsByType { get; init; } = new();
    public Dictionary<int, (int StageId, int WavesRequired, int ItemTypeId, int Amount)> StageRewards { get; init; } = new();
    public List<int> DailyDealBundleIds { get; init; } = new();
    public UpgradeConfigMeta Upgrades { get; init; } = new();

    public int GetAvatarTypeId(int avatarId) =>
        AvatarTypeByAvatarId.TryGetValue(avatarId, out int atId) && atId > 0 ? atId : avatarId;

    public int GetWeaponTypeId(int weaponId) =>
        WeaponTypeByWeaponId.TryGetValue(weaponId, out int wtId) && wtId > 0 ? wtId : weaponId;

    public int ResolveWeaponTypeLevel(int weaponTypeId, int xp)
    {
        if (!WeaponGoalsByType.TryGetValue(weaponTypeId, out var goals) || goals.Count == 0)
            return Math.Max(1, xp >= 9000 ? 100 : 1);

        int best = 1;
        foreach (var g in goals)
        {
            if (g.XpRequired <= xp && g.LevelId > best)
                best = g.LevelId;
        }
        return best;
    }

    public int GetXpRequiredForWeaponLevel(int weaponTypeId, int targetLevel)
    {
        if (!WeaponGoalsByType.TryGetValue(weaponTypeId, out var goals) || goals.Count == 0)
            return 10000;

        int req = 0;
        foreach (var g in goals)
        {
            if (g.LevelId <= targetLevel && g.XpRequired > req)
                req = g.XpRequired;
        }
        return req > 0 ? req : 10000;
    }

    private static readonly HashSet<string> CommonWeaponSkins = new(StringComparer.OrdinalIgnoreCase)
    {
        "Woodland", "Urban", "Steppe", "Prairie", "Arctic",
        "Rust", "Autumn", "Undergrowth", "Static", "ForresT",
        "Shade", "Dune", "Grassland", "Cavern", "Thorn"
    };

    private static readonly HashSet<string> RareWeaponSkins = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ocean", "Ember", "Peppermint", "Fire", "Neon", "Bubblegum"
    };

    private static readonly HashSet<string> LegendaryWeaponSkins = new(StringComparer.OrdinalIgnoreCase)
    {
        "Boomslang", "Cerberus", "Chimera", "Cholla", "Chroma", "Exothermic",
        "FancyBear", "Hellbender", "Intimidator", "JudgementDay", "KillerBee",
        "Kraken", "LongWeekend", "Methuselah", "Mjolnir", "MoneyShot",
        "OleReliable", "Patient0", "Primal", "Pyromaniac", "Relic",
        "RoosterSauce", "Saxon", "Summon", "Supreme", "SweetCrush",
        "SweetNectar", "Tesseract", "That'sAmore", "Tiki", "Virtual",
        "Wipeout", "Y2K", "Gold", "Plunder", "Frost", "Copperized",
        "Hearts", "Pineapple", "Blackheart", "Gingerbread", "CurseClaw",
        "TheLongclover", "TheFirecracker", "FortuneFrag", "Calavera",
        "Medal", "Bunch", "Omlet", "KandyKane", "Krimson"
    };

    private static readonly (int Id, int WeaponTypeId, string Name, string Description)[] UnlistedWeaponSkins =
    {
        (1839, 9, "weapons/name.9.KandyKane", "weapons/description.9.KandyKane"),
        (1906, 2, "weapons/name.2.Krimson", "weapons/description.2.Krimson"),
        (1907, 5, "weapons/name.5.Krimson", "weapons/description.5.Krimson"),
        (1908, 9, "weapons/name.9.Krimson", "weapons/description.9.Krimson"),
        (1909, 18, "weapons/name.18.Krimson", "weapons/description.18.Krimson"),
        (1910, 20, "weapons/name.20.Krimson", "weapons/description.20.Krimson"),
        (1911, 21, "weapons/name.21.Krimson", "weapons/description.21.Krimson"),
        (1912, 22, "weapons/name.22.Krimson", "weapons/description.22.Krimson"),
        (1913, 26, "weapons/name.26.Krimson", "weapons/description.26.Krimson")
    };

    private static readonly HashSet<string> CommonAvatarColors = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cyan", "Blue", "Green", "Mint", "Orange", "Pink", "Purple", "Red", "Yellow"
    };

    private static readonly HashSet<string> RareAvatarCamos = new(StringComparer.OrdinalIgnoreCase)
    {
        "Woodland", "Marine", "Hive", "Dune", "Sea", "Snow"
    };

    private static readonly HashSet<string> EpicAvatarSeries = new(StringComparer.OrdinalIgnoreCase)
    {
        "Underworld", "TriHard", "Blacklight", "Streak", "Neuro", "Equalizer"
    };

    private static readonly (int Id, string Name, int RarityId)[] AllJetTrails =
    {
        (1, "jets/Default", 0),
        (2, "jets/BlueBubble", 2),
        (3, "jets/Cards", 4),
        (4, "jets/Confetti", 4),
        (5, "jets/Lightning", 3),
        (6, "jets/Floral", 4),
        (7, "jets/GreenGoo", 2),
        (8, "jets/Moola", 4),
        (9, "jets/MovieFilm", 4),
        (10, "jets/Music", 4),
        (11, "jets/Plasma", 3),
        (12, "jets/Rainbow", 4),
        (13, "jets/Snowflake", 4),
        (14, "jets/YellowFairy", 2),
        (15, "jets/StinkBubble", 2),
        (16, "jets/BlueJet", 1),
        (17, "jets/GreenJet", 1),
        (18, "jets/OrangeJet", 1),
        (19, "jets/PinkJet", 1),
        (20, "jets/PurpleJet", 1),
        (21, "jets/RedJet", 1),
        (22, "jets/YellowJet", 1),
        (23, "jets/GreenPlasma", 3),
        (24, "jets/OrangePlasma", 3),
        (25, "jets/PinkPlasma", 3),
        (26, "jets/PurplePlasma", 3),
        (27, "jets/RedPlasma", 3),
        (28, "jets/YellowPlasma", 3),
        (29, "jets/WhiteSmoke", 2),
        (30, "jets/BlueSmoke", 2),
        (31, "jets/GreenSmoke", 2),
        (32, "jets/OrangeSmoke", 2),
        (33, "jets/PinkSmoke", 2),
        (34, "jets/PurpleSmoke", 2),
        (35, "jets/RedSmoke", 2),
        (36, "jets/YellowSmoke", 2),
        (37, "jets/BlueFairy", 2),
        (38, "jets/GreenFairy", 2),
        (39, "jets/OrangeFairy", 2),
        (40, "jets/PinkFairy", 2),
        (41, "jets/PurpleFairy", 2),
        (42, "jets/RedFairy", 2),
        (43, "jets/Splash", 2),
        (44, "jets/PinkBubble", 2),
        (45, "jets/PurpleBubble", 2),
        (46, "jets/BlueGoo", 2),
        (47, "jets/OrangeGoo", 2),
        (48, "jets/Glue", 2),
        (49, "jets/OilMan", 2),
        (50, "jets/Sprinkles", 4),
        (51, "jets/CherryBlossom", 4),
        (52, "jets/Hearts", 4),
        (53, "jets/BlueCoil", 3),
        (54, "jets/GreenCoil", 3),
        (55, "jets/RedCoil", 3),
        (56, "jets/Superlaser", 3),
        (57, "jets/Binary", 3),
        (58, "jets/Datastream", 3),
        (59, "jets/USA", 4),
        (60, "jets/Spooky", 3),
        (61, "jets/SpookyLight", 3),
        (62, "jets/SpookyDark", 3),
        (63, "jets/Bifrost", 3),
        (64, "jets/Disc", 4),
        (65, "jets/Gems", 4),
        (66, "jets/Grass", 4),
        (67, "jets/Retro", 3),
        (68, "jets/PurpleCoil", 3),
        (69, "jets/AutumnLeaves", 4),
        (70, "jets/PixelPumpkinSpice", 4),
        (71, "jets/SBM", 3)
    };

    private static string ExtractSkinSuffix(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        int slash = name.LastIndexOf('/');
        string tail = slash >= 0 ? name[(slash + 1)..] : name;
        int dot = tail.LastIndexOf('.');
        return dot >= 0 ? tail[(dot + 1)..] : tail;
    }

    private static int ClassifyWeaponSkinRarity(string suffix)
    {
        if (CommonWeaponSkins.Contains(suffix)) return 1;
        if (RareWeaponSkins.Contains(suffix)) return 2;
        if (LegendaryWeaponSkins.Contains(suffix)) return 4;
        return 3;
    }

    /// <summary>
    /// Restores Rare/Epic/Legendary rarity tiers from bundled VisualData metadata and unlocks
    /// Eli's modeled skins plus all 71 bundled jet trails.
    /// </summary>
    private static void EnrichCatalogRaritiesAndMissingItems(JsonObject data)
    {
        if (data["weapons"] is JsonArray weaponsArr)
        {
            var existingWeaponIds = new HashSet<int>();
            var stockByWt = new Dictionary<int, JsonObject>();
            foreach (var node in weaponsArr)
            {
                if (node is not JsonObject obj) continue;
                int id = JsonHelpers.GetInt(obj["id"]);
                int wtId = JsonHelpers.GetInt(obj["weapon_type_id"]);
                if (id > 0) existingWeaponIds.Add(id);
                if (wtId > 0)
                {
                    string n = JsonHelpers.GetString(obj["name"]) ?? "";
                    if (!stockByWt.ContainsKey(wtId) || n.Contains(".Stock", StringComparison.OrdinalIgnoreCase))
                        stockByWt[wtId] = obj;
                }
            }

            foreach (var (id, wtId, name, desc) in UnlistedWeaponSkins)
            {
                if (existingWeaponIds.Contains(id) || !stockByWt.TryGetValue(wtId, out var template))
                    continue;
                var clone = template.DeepClone().AsObject();
                clone["id"] = id;
                clone["weapon_type_id"] = wtId;
                clone["name"] = name;
                clone["description"] = desc;
                clone["level"] = 100;
                clone["rarity_id"] = 4;
                clone["is_visible"] = true;
                clone["in_packs"] = true;
                weaponsArr.Add(clone);
                existingWeaponIds.Add(id);
            }

            foreach (var node in weaponsArr)
            {
                if (node is not JsonObject obj) continue;
                int wtId = JsonHelpers.GetInt(obj["weapon_type_id"]);
                string name = JsonHelpers.GetString(obj["name"]) ?? "";
                string suffix = ExtractSkinSuffix(name);
                if (wtId <= 0 || suffix.Equals("Stock", StringComparison.OrdinalIgnoreCase))
                {
                    obj["rarity_id"] = 0;
                    continue;
                }
                obj["rarity_id"] = ClassifyWeaponSkinRarity(suffix);
            }
        }

        if (data["avatars"] is JsonArray avatarsArr)
        {
            var existingAvatarIds = new HashSet<int>();
            foreach (var node in avatarsArr)
            {
                if (node is JsonObject obj)
                {
                    int id = JsonHelpers.GetInt(obj["id"]);
                    if (id > 0) existingAvatarIds.Add(id);
                }
            }

            if (!existingAvatarIds.Contains(153))
            {
                avatarsArr.Add(new JsonObject
                {
                    ["avatar_type_id"] = 6,
                    ["rarity_id"] = 4,
                    ["level_id"] = 0,
                    ["in_packs"] = true,
                    ["is_mystery"] = 0,
                    ["is_visible"] = true,
                    ["name"] = "avatars/name.6.VanHelsing",
                    ["description"] = null,
                    ["id"] = 153
                });
            }
            if (!existingAvatarIds.Contains(154))
            {
                avatarsArr.Add(new JsonObject
                {
                    ["avatar_type_id"] = 6,
                    ["rarity_id"] = 4,
                    ["level_id"] = 0,
                    ["in_packs"] = true,
                    ["is_mystery"] = 0,
                    ["is_visible"] = true,
                    ["name"] = "avatars/name.6.NightWatch",
                    ["description"] = null,
                    ["id"] = 154
                });
            }

            foreach (var node in avatarsArr)
            {
                if (node is not JsonObject obj) continue;
                obj["is_visible"] = true;
                string suffix = ExtractSkinSuffix(JsonHelpers.GetString(obj["name"]) ?? "");
                if (suffix.Equals("Base", StringComparison.OrdinalIgnoreCase))
                    obj["rarity_id"] = 0;
                else if (CommonAvatarColors.Contains(suffix))
                    obj["rarity_id"] = 1;
                else if (RareAvatarCamos.Contains(suffix))
                    obj["rarity_id"] = 2;
                else if (EpicAvatarSeries.Contains(suffix))
                    obj["rarity_id"] = 3;
                else
                    obj["rarity_id"] = 4;
            }
        }

        if (data["jets"] is JsonArray jetsArr)
        {
            var byId = new Dictionary<int, JsonObject>();
            foreach (var node in jetsArr)
            {
                if (node is JsonObject obj)
                {
                    int id = JsonHelpers.GetInt(obj["id"]);
                    if (id > 0) byId[id] = obj;
                }
            }

            foreach (var (id, name, rarityId) in AllJetTrails)
            {
                if (byId.TryGetValue(id, out var existing))
                {
                    existing["rarity_id"] = rarityId;
                    existing["is_visible"] = true;
                }
                else
                {
                    jetsArr.Add(new JsonObject
                    {
                        ["jet_id"] = 0,
                        ["name"] = name,
                        ["rarity_id"] = rarityId,
                        ["in_packs"] = id != 1,
                        ["is_visible"] = true,
                        ["id"] = id
                    });
                }
            }
        }

        if (data["perks"] is JsonArray perksArr)
        {
            bool hasCloakRing = perksArr.Any(p => JsonHelpers.GetInt(p?["id"]) == 16);
            if (!hasCloakRing)
            {
                perksArr.Add(new JsonObject
                {
                    ["category_id"] = 1,
                    ["tier_id"] = 3,
                    ["bundle_id"] = 0,
                    ["rarity_id"] = 4,
                    ["level_id"] = 0,
                    ["in_packs"] = false,
                    ["is_mystery"] = false,
                    ["is_visible"] = true,
                    ["duration_time"] = 15,
                    ["blueprints_needed"] = 0,
                    ["cooldown_time"] = 20.0,
                    ["name"] = "perks/name.CloakRing",
                    ["description"] = "perks/description.CloakRing",
                    ["id"] = 16
                });
            }
        }

        if (data["maps"] is JsonArray mapsArr)
        {
            bool hasOffworld = false;
            foreach (var node in mapsArr)
            {
                if (node is not JsonObject obj) continue;
                int id = JsonHelpers.GetInt(obj["id"]);
                if (id == 7) obj["is_visible"] = true;
                if (id == 13)
                {
                    obj["is_visible"] = true;
                    hasOffworld = true;
                }
            }
            if (!hasOffworld)
            {
                mapsArr.Add(new JsonObject
                {
                    ["name"] = "maps/Offworld",
                    ["asset"] = "Offworld",
                    ["weight"] = 1,
                    ["size"] = null,
                    ["is_visible"] = true,
                    ["id"] = 13
                });
            }
        }

        if (data["gamemodes"] is JsonArray modesArr)
        {
            const string allArenaMaps = "1,2,3,4,5,6,7,8,9,10,11,12,13";
            bool hasInfected = false;
            foreach (var node in modesArr)
            {
                if (node is not JsonObject obj) continue;
                int id = JsonHelpers.GetInt(obj["id"]);
                if (id == 8) hasInfected = true;
                if (id is 1 or 2 or 3 or 4 or 5 or 7 or 8 or 9)
                {
                    obj["is_visible"] = true;
                    obj["map_list"] = allArenaMaps;
                }
                if (id == 7)
                    obj["max_rounds"] = 25;
            }
            if (!hasInfected)
            {
                modesArr.Add(new JsonObject
                {
                    ["asset"] = "ModeFFA",
                    ["key"] = "INF",
                    ["max_rounds"] = 1,
                    ["time_limit"] = 3,
                    ["goal_limit"] = 20,
                    ["goal_type"] = "Kills",
                    ["map_list"] = allArenaMaps,
                    ["is_teambased"] = true,
                    ["is_visible"] = true,
                    ["name"] = "gamemodes/name.infected",
                    ["description"] = "gamemodes/description.infected",
                    ["id"] = 8
                });
            }
        }

        if (data["mutators"] is JsonArray mutatorsArr)
        {
            bool hasMicro = false;
            foreach (var node in mutatorsArr)
            {
                if (node is not JsonObject obj) continue;
                obj["is_visible"] = true;
                obj["valor_required"] = 0;
                if (JsonHelpers.GetInt(obj["id"]) == 16)
                    hasMicro = true;
            }
            if (!hasMicro)
            {
                mutatorsArr.Add(new JsonObject
                {
                    ["name"] = "mutators/name.micro",
                    ["description"] = "mutators/description.micro",
                    ["valor_required"] = 0,
                    ["weight"] = 5,
                    ["is_visible"] = true,
                    ["id"] = 16
                });
            }
        }
    }

    public static StaticGameData Load(string? path)
    {
        if (path == null) return new StaticGameData();
        var raw = Encoding.UTF8.GetString(File.ReadAllBytes(path));
        int idx = raw.IndexOf("{\"data\"", StringComparison.Ordinal);
        if (idx < 0) return new StaticGameData();
        var json = raw[idx..].TrimEnd('\0', '\x0B', '\r', '\n', ' ');
        var root = JsonNode.Parse(json)?.AsObject();
        var data = root?["data"]?.AsObject();
        if (root == null || data == null) return new StaticGameData();

        const string revHash = "revival-v10";
        data["hash"] = revHash;
        data["cached"] = false;
        data["cdn_url"] = "__ARMAJET_CDN_URL__";
        // Unhide full equipment catalog (weapontypes, avatartypes, avatars, perks, jets, badges, valid weapons) whose AssetBundles ship locally.
        foreach (var tableName in new[] { "weapontypes", "avatartypes", "avatars", "perks", "jets", "badges" })
        {
            if (data[tableName] is JsonArray tArr)
            {
                foreach (var node in tArr)
                {
                    if (node is JsonObject obj)
                        obj["is_visible"] = true;
                }
            }
        }
        if (data["weapons"] is JsonArray visWArr)
        {
            foreach (var node in visWArr)
            {
                if (node is JsonObject obj && JsonHelpers.GetInt(obj["weapon_type_id"]) > 0)
                    obj["is_visible"] = true;
            }
        }
        EnrichCatalogRaritiesAndMissingItems(data);
        if (data["regions"] is JsonArray regions)
        {
            foreach (var region in regions)
            {
                if (region is JsonObject rObj)
                    rObj["hostname"] = "__ARMAJET_REGION_HOST__";
            }
        }
        // SurvivalMenu prefab ships 12 stage entries; StaticData.dat ships 11 stages (55 rewards).
        // Keep all 11 and synthesize stage 12 + rewards 56..60 so stages.Count == _stageEntries.Count (12).
        if (data["stages"] is JsonArray stagesArr && stagesArr.Count == 11)
        {
            stagesArr.Add(new JsonObject
            {
                ["map_id"] = 13,
                ["waves_to_advance"] = 25,
                ["upgrade_level_cap"] = 84,
                ["difficulty"] = 0,
                ["name"] = "stages/name.stage12",
                ["description"] = null,
                ["id"] = 12
            });
        }
        if (data["stagerewards"] is JsonArray rewardsArr && !rewardsArr.Any(r => JsonHelpers.GetInt(r?["stage_id"]) == 12))
        {
            int nextRewardId = rewardsArr.Select(r => JsonHelpers.GetInt(r?["id"])).DefaultIfEmpty(55).Max() + 1;
            int[] waves = { 5, 10, 15, 20, 25 };
            int[] amounts = { 50000, 100000, 150000, 200000, 3000 };
            int[] types = { 2, 2, 2, 2, 1 }; // Gold, Gold, Gold, Gold, Paragon
            for (int i = 0; i < waves.Length; i++)
            {
                rewardsArr.Add(new JsonObject
                {
                    ["stage_id"] = 12,
                    ["waves_required"] = waves[i],
                    ["item_type_id"] = types[i],
                    ["item_id"] = 0,
                    ["amount"] = amounts[i],
                    ["id"] = nextRewardId + i
                });
            }
        }
        root["success"] = true;

        var wtMap = new Dictionary<int, WeaponTypeMeta>();
        if (data["weapontypes"] is JsonArray wtArr)
        {
            foreach (var wt in wtArr)
            {
                int id = wt?["id"]?.GetValue<int>() ?? 0;
                if (id <= 0) continue;
                bool isPrimary = wt?["is_primary"]?.GetValue<bool>() ?? true;
                int bpNeeded = wt?["blueprints_needed"]?.GetValue<int>() ?? 3;
                int rarity = wt?["rarity_id"]?.GetValue<int>() ?? 1;
                wtMap[id] = new WeaponTypeMeta(id, isPrimary, bpNeeded, rarity);
            }
        }

        var weapons = new List<WeaponMeta>();
        var defaultWeaponByType = new Dictionary<int, int>();
        var weaponTypeByWeaponId = new Dictionary<int, int>();
        if (data["weapons"] is JsonArray wArr)
        {
            foreach (var w in wArr)
            {
                int id = w?["id"]?.GetValue<int>() ?? 0;
                if (id <= 0) continue;
                int wtId = w?["weapon_type_id"]?.GetValue<int>() ?? 0;
                int rarity = Math.Max(1, w?["rarity_id"]?.GetValue<int>() ?? 1);
                bool inPacks = w?["in_packs"]?.GetValue<bool>() ?? true;
                string wName = w?["name"]?.GetValue<string>() ?? "";
                int resolvedWt = wtId > 0 ? wtId : 1;
                if (wtId > 0)
                {
                    bool isStock = wName.Contains(".Stock", StringComparison.OrdinalIgnoreCase);
                    if (!defaultWeaponByType.ContainsKey(wtId) || isStock)
                        defaultWeaponByType[wtId] = id;
                }
                weaponTypeByWeaponId[id] = resolvedWt;
                weapons.Add(new WeaponMeta(id, resolvedWt, rarity, inPacks));
            }
        }

        var avatarTypeByAvatarId = new Dictionary<int, int>();
        if (data["avatars"] is JsonArray avArr)
        {
            foreach (var av in avArr)
            {
                int id = av?["id"]?.GetValue<int>() ?? 0;
                int atId = av?["avatar_type_id"]?.GetValue<int>() ?? 0;
                if (id > 0 && atId > 0)
                    avatarTypeByAvatarId[id] = atId;
            }
        }

        var bundles = new Dictionary<int, StoreBundleMeta>();
        var dailyDeals = new List<int>();
        if (data["storebundles"] is JsonArray bArr)
        {
            foreach (var b in bArr)
            {
                int id = b?["id"]?.GetValue<int>() ?? 0;
                if (id <= 0) continue;
                int cat = b?["category_id"]?.GetValue<int>() ?? 0;
                string name = b?["name"]?.GetValue<string>() ?? $"Bundle {id}";
                int pg = b?["price_gold"]?.GetValue<int>() ?? 0;
                int pp = b?["price_paragon"]?.GetValue<int>() ?? 0;
                int ps = b?["price_shards"]?.GetValue<int>() ?? 0;
                var items = new List<BundleItemMeta>();
                if (b?["items"] is JsonArray biArr)
                {
                    foreach (var bi in biArr)
                    {
                        items.Add(new BundleItemMeta(
                            bi?["item_id"]?.GetValue<int>() ?? 0,
                            bi?["item_type_id"]?.GetValue<int>() ?? 0,
                            bi?["amount"]?.GetValue<int>() ?? 1));
                    }
                }
                bundles[id] = new StoreBundleMeta(id, cat, name, pg, pp, ps, items);
                if (cat == 3 && dailyDeals.Count < 6 && items.Count > 0)
                    dailyDeals.Add(id);
            }
        }

        var packSpecs = new Dictionary<int, PackSpecMeta>();
        var gc = data["gameconfig"];
        if (gc?["pack_specs"] is JsonArray psArr)
        {
            foreach (var ps in psArr)
            {
                int bid = ps?["bundle_id"]?.GetValue<int>() ?? 0;
                if (bid <= 0) continue;
                packSpecs[bid] = new PackSpecMeta(
                    bid,
                    ps?["item_amount"]?.GetValue<int>() ?? 2,
                    ps?["rare_guaranteed"]?.GetValue<int>() ?? 0,
                    ps?["epic_guaranteed"]?.GetValue<int>() ?? 0,
                    ps?["legendary_guaranteed"]?.GetValue<int>() ?? 0);
            }
        }

        var upg = gc?["upgrades"];
        var upgrades = new UpgradeConfigMeta(
            upg?["primary_weapon_cost_gold_level"]?.GetValue<int>() ?? 300,
            upg?["secondary_weapon_cost_gold_level"]?.GetValue<int>() ?? 500,
            upg?["avatar_type_cost_gold_level"]?.GetValue<int>() ?? 800,
            upg?["paragon_to_gold_ratio"]?.GetValue<int>() ?? 20);

        var weaponGoalsByType = new Dictionary<int, List<(int LevelId, int XpRequired)>>();
        if (data["weapongoals"] is JsonArray wgArr)
        {
            foreach (var wg in wgArr)
            {
                int wtId = JsonHelpers.GetInt(wg?["weapon_type_id"]);
                int lvlId = JsonHelpers.GetInt(wg?["weapon_level_id"], JsonHelpers.GetInt(wg?["id"]));
                int xpReq = JsonHelpers.GetInt(wg?["xp_required"]);
                if (wtId <= 0 || lvlId <= 0) continue;
                if (!weaponGoalsByType.TryGetValue(wtId, out var list))
                {
                    list = new List<(int LevelId, int XpRequired)>();
                    weaponGoalsByType[wtId] = list;
                }
                list.Add((lvlId, xpReq));
            }
            foreach (var list in weaponGoalsByType.Values)
                list.Sort((a, b) => a.XpRequired.CompareTo(b.XpRequired));
        }

        var stageRewards = new Dictionary<int, (int StageId, int WavesRequired, int ItemTypeId, int Amount)>();
        if (data["stagerewards"] is JsonArray srArr)
        {
            foreach (var sr in srArr)
            {
                int id = JsonHelpers.GetInt(sr?["id"]);
                if (id <= 0) continue;
                stageRewards[id] = (
                    JsonHelpers.GetInt(sr?["stage_id"]),
                    JsonHelpers.GetInt(sr?["waves_required"]),
                    JsonHelpers.GetInt(sr?["item_type_id"], 2),
                    JsonHelpers.GetInt(sr?["amount"]));
            }
        }

        return new StaticGameData
        {
            Hash = revHash,
            WrappedResponseTemplate = root.ToJsonString(),
            AvatarIds = ExtractIds(data["avatars"]),
            AvatarTypeIds = ExtractIds(data["avatartypes"]),
            BadgeIds = ExtractIds(data["badges"]),
            JetIds = ExtractIds(data["jets"]),
            PerkIds = ExtractIds(data["perks"]),
            WeaponIds = ExtractIds(data["weapons"]),
            WeaponTypeIds = ExtractIds(data["weapontypes"]),
            SeasonIds = ExtractIds(data["seasons"]),
            StageIds = ExtractIds(data["stages"]),
            MedalIds = ExtractIds(data["medals"]),
            MapCount = (data["maps"] as JsonArray)?.Count ?? 0,
            GameModeCount = (data["gamemodes"] as JsonArray)?.Count ?? 0,
            MutatorCount = (data["mutators"] as JsonArray)?.Count ?? 0,
            WeaponTypes = wtMap,
            Weapons = weapons,
            DefaultWeaponByType = defaultWeaponByType,
            AvatarTypeByAvatarId = avatarTypeByAvatarId,
            WeaponTypeByWeaponId = weaponTypeByWeaponId,
            StoreBundles = bundles,
            PackSpecs = packSpecs,
            WeaponGoalsByType = weaponGoalsByType,
            StageRewards = stageRewards,
            DailyDealBundleIds = dailyDeals,
            Upgrades = upgrades
        };
    }

    private static void FilterJsonArray(JsonObject parent, string key, Func<JsonNode?, bool> predicate)
    {
        if (parent[key] is not JsonArray arr) return;
        var filtered = new JsonArray();
        foreach (var item in arr)
        {
            if (item != null && predicate(item))
                filtered.Add(item.DeepClone());
        }
        parent[key] = filtered;
    }

    private static List<int> ExtractIds(JsonNode? node)
    {
        var list = new List<int>();
        if (node is not JsonArray arr) return list;
        foreach (var item in arr)
        {
            var idNode = item?["id"];
            if (idNode != null && idNode.GetValue<int>() is int id && id > 0)
                list.Add(id);
        }
        return list.Count > 0 ? list : new List<int> { 1 };
    }
}

sealed record DynamicSlotView(int Id, int BundleId, bool IsPurchased);

sealed class LoadoutSlot
{
    public int Id { get; set; }
    public string Name { get; set; } = "Loadout";
    public int PrimaryId { get; set; } = 1;
    public int SecondaryId { get; set; } = 21;
}

sealed class PlayerRecord
{
    public const int UnlimitedBalance = 999999;

    public string DeviceId { get; set; } = "";
    public int UserId { get; set; }
    public string Token { get; set; } = "";
    public string Alias { get; set; } = "Pilot";
    public int LevelId { get; set; } = 100;
    public int Xp { get; set; } = 100000;
    public int Gold { get; set; } = UnlimitedBalance;
    public int Paragon { get; set; } = UnlimitedBalance;
    public int Shards { get; set; } = UnlimitedBalance;
    public int AvatarId { get; set; } = 1;
    public int JetId { get; set; } = 1;
    public int BadgeId { get; set; } = 1;
    public int Perk1Id { get; set; } = 1;
    public int Perk2Id { get; set; } = 2;
    public int Perk3Id { get; set; } = 3;
    public int TotalGames { get; set; } = 1;
    public int TotalScore { get; set; }
    public int TotalWins { get; set; }
    public int TotalLosses { get; set; }
    public int TotalKills { get; set; }
    public int TotalDeaths { get; set; }
    public int TotalAssists { get; set; }
    public int BestScore { get; set; }
    public int BestKills { get; set; }
    public Dictionary<int, int> WeaponUpgradeLevels { get; set; } = new();
    public Dictionary<int, int> AvatarUpgradeLevels { get; set; } = new();
    public Dictionary<int, int> WeaponAmounts { get; set; } = new();
    public Dictionary<int, int> WeaponTypeXp { get; set; } = new();
    public Dictionary<int, int> WeaponKills { get; set; } = new();
    public Dictionary<int, int> StageHighestWaves { get; set; } = new();
    public int LastStageRewardId { get; set; } = 0;
    public HashSet<int> PurchasedStoreSlotIds { get; set; } = new();
    public List<LoadoutSlot> Loadouts { get; set; } = BuildDefaultLoadouts();

    private static List<LoadoutSlot> BuildDefaultLoadouts() => new()
    {
        new LoadoutSlot { Id = 1, Name = "Loadout 1", PrimaryId = 1, SecondaryId = 21 },
        new LoadoutSlot { Id = 2, Name = "Loadout 2", PrimaryId = 2, SecondaryId = 22 },
        new LoadoutSlot { Id = 3, Name = "Loadout 3", PrimaryId = 3, SecondaryId = 23 },
        new LoadoutSlot { Id = 4, Name = "Survival", PrimaryId = 1, SecondaryId = 21 }
    };

    public int GetWeaponUpgradeLevel(int wtId) =>
        WeaponUpgradeLevels.TryGetValue(wtId, out int lvl) && lvl > 0 ? lvl : 1;

    public int GetAvatarUpgradeLevel(int atId) =>
        AvatarUpgradeLevels.TryGetValue(atId, out int lvl) && lvl > 0 ? lvl : 1;

    public int GetWeaponAmount(int weaponId) =>
        WeaponAmounts.TryGetValue(weaponId, out int amt) && amt > 0 ? amt : 1;

    public int GetWeaponTypeXp(int weaponTypeId, StaticGameData s)
    {
        int floor = s.GetXpRequiredForWeaponLevel(weaponTypeId, Math.Max(LevelId, 100));
        int stored = WeaponTypeXp.TryGetValue(weaponTypeId, out int xp) ? xp : 0;
        return Math.Max(stored, floor);
    }

    public int GetWeaponKills(int weaponId) =>
        WeaponKills.TryGetValue(weaponId, out int k) ? k : 0;

    public int GetStageHighestWave(int stageId) =>
        StageHighestWaves.TryGetValue(stageId, out int w) ? w : 0;

    /// <summary>
    /// Ensures deserialized collections and default loadouts are non-null and valid.
    /// </summary>
    public void Normalize()
    {
        DeviceId ??= "";
        Token ??= "";
        Alias = string.IsNullOrWhiteSpace(Alias) ? $"Pilot{UserId}" : Alias;
        if (LevelId < 100) LevelId = 100;
        if (Gold < UnlimitedBalance) Gold = UnlimitedBalance;
        if (Paragon < UnlimitedBalance) Paragon = UnlimitedBalance;
        if (Shards < UnlimitedBalance) Shards = UnlimitedBalance;
        WeaponUpgradeLevels ??= new();
        AvatarUpgradeLevels ??= new();
        WeaponAmounts ??= new();
        WeaponTypeXp ??= new();
        WeaponKills ??= new();
        StageHighestWaves ??= new();
        PurchasedStoreSlotIds ??= new();
        if (Loadouts == null || Loadouts.Count == 0)
        {
            Loadouts = BuildDefaultLoadouts();
        }
        else
        {
            foreach (var l in Loadouts)
            {
                if (l.PrimaryId <= 0) l.PrimaryId = 1;
                if (l.SecondaryId <= 0) l.SecondaryId = 21;
            }

            // Survival expects index 3 (LoadoutData.SurvivalLoadoutIndex == 3)
            while (Loadouts.Count < 4)
            {
                int nextId = Loadouts.Count + 1;
                Loadouts.Add(new LoadoutSlot { Id = nextId, Name = nextId == 4 ? "Survival" : $"Loadout {nextId}", PrimaryId = 1, SecondaryId = 21 });
            }
        }
    }

    public void SpendGold(int cost)
    {
        if (Gold < UnlimitedBalance) Gold = UnlimitedBalance;
    }

    public int DeductCurrency(int currency, int cost, List<object> updates) =>
        AdjustCurrency(currency, 0, updates);

    public int AddCurrency(int currency, int amount, List<object> updates) =>
        AdjustCurrency(currency, Math.Max(0, amount), updates);

    private int AdjustCurrency(int currency, int addAmount, List<object> updates)
    {
        switch (currency)
        {
            case 2: // Gold
                Gold = Math.Max(UnlimitedBalance, Gold + addAmount);
                updates.Add(new { path = "profile.gold", amount = Gold });
                return Gold;
            case 3: // Shards
                Shards = Math.Max(UnlimitedBalance, Shards + addAmount);
                updates.Add(new { path = "profile.shards", amount = Shards });
                return Shards;
            default: // 1 = Paragon
                Paragon = Math.Max(UnlimitedBalance, Paragon + addAmount);
                updates.Add(new { path = "profile.paragon", amount = Paragon });
                return Paragon;
        }
    }

    public List<DynamicSlotView> GetSlotViews(StaticGameData s)
    {
        var list = new List<DynamicSlotView>();
        int idx = 1;
        foreach (int bid in s.DailyDealBundleIds.Take(6))
        {
            list.Add(new DynamicSlotView(idx, bid, PurchasedStoreSlotIds.Contains(idx)));
            idx++;
        }
        return list;
    }

    public object[] BuildDynamicStoreSlots(StaticGameData s)
    {
        long expires = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds();
        var list = new List<object>();
        foreach (var sv in GetSlotViews(s))
        {
            s.StoreBundles.TryGetValue(sv.BundleId, out var b);
            var item = b?.Items.FirstOrDefault();
            int mappedType = item?.ItemTypeId ?? 2;
            int mappedId = item?.ItemId ?? 0;
            int mappedAmt = item?.Amount ?? 500;
            if (mappedType is 8 or 9)
            {
                mappedType = 3; // concrete Weapon display for store slot tile
                mappedId = s.Weapons.FirstOrDefault(w => w.Id == ((sv.Id * 7) % s.Weapons.Count + 1))?.Id ?? s.WeaponIds[0];
                mappedAmt = 1;
            }

            list.Add(new
            {
                id = sv.Id,
                is_purchased = sv.IsPurchased,
                bundle_id = sv.BundleId,
                item_id = mappedId,
                item_type = mappedType,
                item_amount = mappedAmt,
                expires,
                offer = (object?)null,
                item2_type = 0,
                item2_id = 0,
                item2_amount = 0,
                item3_type = 0,
                item3_id = 0,
                item3_amount = 0
            });
        }
        return list.ToArray();
    }

    public object ToUserData(StaticGameData s)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new
        {
            profile = new
            {
                user_id = UserId,
                clan_id = 0,
                alias = Alias,
                level_id = LevelId,
                xp = Xp,
                valor = 3000,
                valor_highest = 3000,
                played_together = 0,
                valor_ranked = "1",
                gold = Gold,
                paragon = Paragon,
                badge_id = BadgeId,
                avatar_id = AvatarId,
                jet_id = JetId,
                perk1_id = Perk1Id,
                perk2_id = Perk2Id,
                perk3_id = Perk3Id,
                total_games = TotalGames,
                total_time = 0L,
                total_score = TotalScore,
                total_wins = TotalWins,
                total_losses = TotalLosses,
                total_ties = 0,
                winloss_history = "",
                total_kills = TotalKills,
                total_deaths = TotalDeaths,
                total_suicides = 0,
                total_assists = TotalAssists,
                total_medals = 0,
                best_score = BestScore,
                best_kills = BestKills,
                best_deaths = 0,
                best_suicides = 0,
                best_assists = 0,
                best_medals = 0,
                best_killstreak = 0,
                best_kdratio = 0f,
                best_accuracy = 0f,
                avg_medals = 0f,
                avg_kills = 0f,
                avg_killstreak = 0f,
                avg_accuracy = 0f,
                avg_score = 0f,
                avg_deaths = 0f,
                kd_round1 = 0f,
                kd_round2 = 0f,
                kd_round3 = 0f,
                kd_round4 = 0f,
                kd_round5 = 0f,
                need_new_alias = false,
                need_invite_friends = false,
                total_medal_unlocks = 0,
                total_armory_unlocks = s.WeaponIds.Count,
                top_weapon = 1,
                top_weapon_kills = 0,
                top_medal = 1,
                is_admin = true,
                log_level = false,
                date_last_login = now,
                date_last_alias_edit = 0L,
                last_milestone_id = 0,
                last_stage_reward_id = LastStageRewardId,
                shards = Shards,
                shards_play = Shards,
                shards_doubler = 0,
                date_last_shards_update = now,
                shards_won = 0,
                party_id = (string?)null,
                free_name_change = true,
                league_id = 1,
                installs_attributed = 0,
                installs_to_collect = 0
            },
            clan = (object?)null,
            avatars = s.AvatarIds.Select(id => new { id, is_owned = true }),
            avatar_types = s.AvatarTypeIds.Select(id => new { id, is_owned = true, upgrade_level_id = GetAvatarUpgradeLevel(id), blueprints_collected = 20 }),
            badges = s.BadgeIds.Select(id => new { id, is_owned = true }),
            store_slots = BuildDynamicStoreSlots(s),
            loadouts = Loadouts.Select(l => new { id = l.Id, name = l.Name, primary_id = l.PrimaryId, secondary_id = l.SecondaryId }),
            medals = Array.Empty<object>(),
            perks = s.PerkIds.Select(id => new { id, is_owned = true, blueprints_collected = 20 }),
            seasons = s.SeasonIds.Select(id => new { id, valor_ranking = 1, last_tier_id = 0, last_pass_tier_id = 0, times_bonus_collected = 0, pass_purchased = true, progress_amount = 0, reward_paragon = 0, reward_collected = false }),
            stages = s.StageIds.Select(id => new { id, highest_wave = GetStageHighestWave(id) }),
            weapons = s.WeaponIds.Select(id => new { id, weapon_kills = GetWeaponKills(id), amount = GetWeaponAmount(id) }),
            weapon_types = s.WeaponTypeIds.Select(id =>
            {
                int xp = GetWeaponTypeXp(id, s);
                int lvl = s.ResolveWeaponTypeLevel(id, xp);
                return new
                {
                    id,
                    blueprints_collected = 20,
                    is_owned = true,
                    level_id = lvl,
                    upgrade_level_id = GetWeaponUpgradeLevel(id),
                    weapon_selected = s.DefaultWeaponByType.TryGetValue(id, out int sel) ? sel : 1,
                    xp
                };
            }),
            friends = Array.Empty<object>(),
            friend_presence = Array.Empty<object>(),
            friends_clans = Array.Empty<object>(),
            clan_member_presence = Array.Empty<object>(),
            inbox = Array.Empty<object>(),
            pending_redemptions = Array.Empty<uint>(),
            jets = s.JetIds.Select(id => new { id, is_owned = true }),
            preferences = new
            {
                alerts = new Dictionary<string, List<int>>(),
                newsViewed = 0L,
                storeViewed = 0L,
                offerPopupBundleViewed = 0,
                dailyChallengesViewed = 0,
                weeklyChallengesViewed = 0,
                seasonalChallengesViewed = 0,
                lastViewedUniqueMedals = 0,
                firstLoginTime = now,
                hasSentDayOneRetention = true,
                hasSentDaySevenRetention = true
            },
            tutorial_list = new[] { "_ArmoryTutorial", "_LoadoutTutorial", "ArmoryTutorial", "LoadoutTutorial" },
            challenges = Array.Empty<object>(),
            game_version = 61
        };
    }

    public object ToServerUserData(StaticGameData s) => new
    {
        is_admin = 1,
        user_id = UserId,
        alias = Alias,
        level_id = LevelId,
        xp = Xp,
        league_id = 1,
        valor = 1200,
        badge_id = BadgeId,
        is_pass_holder = true,
        avatar_id = AvatarId,
        avatar_type_upgrade_level_id = GetAvatarUpgradeLevel(s.GetAvatarTypeId(AvatarId)),
        jet_id = JetId,
        perk1_id = Perk1Id,
        perk2_id = Perk2Id,
        perk3_id = Perk3Id,
        clan = (object?)null,
        loadout = Loadouts.Select(l => new
        {
            id = l.Id,
            primary_id = l.PrimaryId,
            secondary_id = l.SecondaryId,
            primary_upgrade_level_id = GetWeaponUpgradeLevel(s.GetWeaponTypeId(l.PrimaryId)),
            secondary_upgrade_level_id = GetWeaponUpgradeLevel(s.GetWeaponTypeId(l.SecondaryId))
        }),
        has_bounty = false,
        bounty_rarity = 0,
        bounty_time = 0,
        total_games = TotalGames,
        shards_play = Shards,
        challenges = Array.Empty<object>(),
        party_id = (string?)null
    };
}

static class StoreRewardGenerator
{
    public static object[] GenerateRewards(PlayerRecord player, StaticGameData s, int bundleId, StoreBundleMeta? bundle, List<object> updates)
    {
        var rewards = new List<object>();
        if (s.PackSpecs.TryGetValue(bundleId, out var spec))
        {
            var rarities = new List<int>();
            for (int i = 0; i < spec.LegendaryGuaranteed; i++) rarities.Add(4);
            for (int i = 0; i < spec.EpicGuaranteed; i++) rarities.Add(3);
            for (int i = 0; i < spec.RareGuaranteed; i++) rarities.Add(2);
            while (rarities.Count < Math.Max(1, spec.ItemAmount)) rarities.Add(1);

            foreach (int rarity in rarities.Take(spec.ItemAmount))
                rewards.Add(RollSingleWeaponReward(player, s, rarity, updates));

            return rewards.ToArray();
        }

        if (bundle != null && bundle.Items.Count > 0)
        {
            foreach (var item in bundle.Items)
            {
                switch (item.ItemTypeId)
                {
                    case 2: // Gold
                        player.Gold += item.Amount;
                        updates.Add(new { path = "profile.gold", amount = player.Gold });
                        rewards.Add(new { type = 2, rarity = 1, id = 0, amount = item.Amount, rolled_type = 0, rolled_id = 0 });
                        break;
                    case 1: // Paragon
                        player.Paragon += item.Amount;
                        updates.Add(new { path = "profile.paragon", amount = player.Paragon });
                        rewards.Add(new { type = 1, rarity = 1, id = 0, amount = item.Amount, rolled_type = 0, rolled_id = 0 });
                        break;
                    case 3: // Weapon
                    {
                        int wid = item.ItemId > 0 ? item.ItemId : 1;
                        int newAmt = player.GetWeaponAmount(wid) + Math.Max(1, item.Amount);
                        player.WeaponAmounts[wid] = newAmt;
                        updates.Add(new { path = $"weapons({wid}).amount", amount = newAmt });
                        int wRarity = s.Weapons.FirstOrDefault(w => w.Id == wid)?.RarityId ?? 1;
                        rewards.Add(new { type = 3, rarity = Math.Clamp(wRarity, 1, 4), id = wid, amount = Math.Max(1, item.Amount), rolled_type = 0, rolled_id = 0 });
                        break;
                    }
                    case 13: // Shards
                        player.Shards += item.Amount;
                        updates.Add(new { path = "profile.shards", amount = player.Shards });
                        rewards.Add(new { type = 13, rarity = 2, id = 0, amount = item.Amount, rolled_type = 0, rolled_id = 0 });
                        break;
                    case 8:
                    case 9:
                        rewards.Add(RollSingleWeaponReward(player, s, Random.Shared.Next(2, 5), updates));
                        break;
                    default:
                        rewards.Add(new { type = item.ItemTypeId, rarity = 1, id = item.ItemId, amount = item.Amount, rolled_type = 0, rolled_id = 0 });
                        break;
                }
            }
            return rewards.ToArray();
        }

        rewards.Add(RollSingleWeaponReward(player, s, 2, updates));
        return rewards.ToArray();
    }

    private static object RollSingleWeaponReward(PlayerRecord player, StaticGameData s, int targetRarity, List<object> updates)
    {
        var pool = s.Weapons.Where(w => w.RarityId == targetRarity && w.InPacks).ToList();
        if (pool.Count == 0) pool = s.Weapons.Where(w => w.RarityId == targetRarity).ToList();
        if (pool.Count == 0) pool = s.Weapons;
        var chosen = pool.Count > 0 ? pool[Random.Shared.Next(pool.Count)] : new WeaponMeta(1, 1, 1, true);
        int newAmt = player.GetWeaponAmount(chosen.Id) + 1;
        player.WeaponAmounts[chosen.Id] = newAmt;
        updates.Add(new { path = $"weapons({chosen.Id}).amount", amount = newAmt });

        return new
        {
            type = 3, // StoreBundleItemType.Weapon
            rarity = Math.Clamp(chosen.RarityId, 1, 4),
            id = chosen.Id,
            amount = 1,
            rolled_type = 0,
            rolled_id = 0
        };
    }
}

sealed class PlayerStore
{
    private static readonly JsonSerializerOptions JsonWriteOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<string, PlayerRecord> _byDevice = new(StringComparer.OrdinalIgnoreCase);
    private int _nextUserId = 1001;

    private PlayerStore(string path, List<PlayerRecord> records)
    {
        _path = path;
        foreach (var r in records)
        {
            if (r == null) continue;
            r.Normalize();
            if (string.IsNullOrWhiteSpace(r.DeviceId)) continue;
            _byDevice[r.DeviceId] = r;
            if (r.UserId >= _nextUserId) _nextUserId = r.UserId + 1;
        }
    }

    /// <summary>
    /// Loads players from disk, creating an empty store file if missing and logging IO/parse errors safely.
    /// </summary>
    public static PlayerStore Load(string path, StaticGameData s)
    {
        if (File.Exists(path))
        {
            try
            {
                var list = JsonSerializer.Deserialize<List<PlayerRecord>>(File.ReadAllText(path, Encoding.UTF8));
                if (list != null)
                {
                    var loaded = new PlayerStore(path, list);
                    loaded.Save();
                    return loaded;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [PlayerStore] Failed to load '{path}': {ex}");
            }
        }

        var store = new PlayerStore(path, new List<PlayerRecord>());
        if (!File.Exists(path))
            store.Save();
        return store;
    }

    public PlayerRecord GetOrCreate(string deviceId, StaticGameData s)
    {
        lock (_lock)
        {
            if (_byDevice.TryGetValue(deviceId, out var existing)) return existing;
            int id = _nextUserId++;
            var rec = new PlayerRecord
            {
                DeviceId = deviceId,
                UserId = id,
                Token = $"tok_{id}",
                Alias = $"Pilot{id}"
            };
            _byDevice[deviceId] = rec;
            SaveLocked();
            return rec;
        }
    }

    public PlayerRecord? GetById(int userId)
    {
        lock (_lock) return _byDevice.Values.FirstOrDefault(p => p.UserId == userId);
    }

    public IEnumerable<object> AllSummaries()
    {
        lock (_lock)
            return _byDevice.Values.Select(p => (object)new { user_id = p.UserId, alias = p.Alias, level_id = p.LevelId, avatar_id = p.AvatarId, badge_id = p.BadgeId }).ToList();
    }

    public PlayerRecord ResolveFromAuth(JsonNode? body, StaticGameData s)
    {
        int uid = JsonHelpers.GetInt(body?["auth"]?["user_id"]);
        if (uid > 0 && GetById(uid) is { } found) return found;
        return GetOrCreate(uid > 0 ? $"user_{uid}" : "local-default", s);
    }

    public void Save()
    {
        lock (_lock) SaveLocked();
    }

    /// <summary>
    /// Executes a player state mutation and persists atomically under the store lock.
    /// </summary>
    public void Mutate(Action action)
    {
        lock (_lock)
        {
            action();
            SaveLocked();
        }
    }

    /// <summary>
    /// Atomically persists player records via a temporary file and move/copy fallback without throwing.
    /// </summary>
    private void SaveLocked()
    {
        string? tmpPath = null;
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(_byDevice.Values.ToList(), JsonWriteOptions);
            var tempFile = Path.Combine(string.IsNullOrEmpty(dir) ? AppContext.BaseDirectory : dir, $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
            tmpPath = tempFile;
            File.WriteAllText(tempFile, json, Encoding.UTF8);

            try
            {
                File.Move(tempFile, _path, overwrite: true);
                tmpPath = null;
            }
            catch (Exception moveEx)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [PlayerStore] Atomic move fallback for '{_path}': {moveEx.Message}");
                File.Copy(tempFile, _path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [PlayerStore] Failed to save '{_path}': {ex}");
        }
        finally
        {
            if (tmpPath != null)
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }
}

sealed class PartyMember
{
    public WebSocket Socket { get; set; } = null!;
    public int UserUid { get; set; }
    public JsonObject UserState { get; set; } = new();
    public SemaphoreSlim SendLock { get; } = new(1, 1);
}

sealed class PartyRoom
{
    public object Gate { get; } = new();
    public string PartyId { get; set; } = "";
    public string InviteCode { get; set; } = "";
    public int HostUid { get; set; }
    public int PlayModeId { get; set; } = 1;
    public string PlaySelection { get; set; } = "1,2,3,4";
    public string? ActiveServerId { get; set; }
    public List<PartyMember> Members { get; } = new();
    public List<JsonObject> ChatHistory { get; } = new();

    public JsonObject ToStatePayload()
    {
        var users = new JsonArray();
        foreach (var m in Members)
            users.Add(JsonNode.Parse(m.UserState.ToJsonString()));

        return new JsonObject
        {
            ["partyId"] = PartyId,
            ["hostUid"] = HostUid,
            ["inviteCode"] = InviteCode,
            ["playModeId"] = PlayModeId,
            ["playSelection"] = PlaySelection,
            ["users"] = users,
            ["invited"] = new JsonArray()
        };
    }
}

sealed class PartyHub
{
    private readonly ConcurrentDictionary<string, PartyRoom> _byPartyId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PartyRoom> _byInviteCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _createLock = new();

    public Action<int>? OnHostDisconnected { get; set; }

    public async Task HandleSocketAsync(HttpContext ctx)
    {
        var q = ctx.Request.Query;
        string? partyIdReq = q["party_id"].FirstOrDefault();
        string? inviteReq = q["invite_code"].FirstOrDefault();
        string? userStateRaw = q["user_state"].FirstOrDefault();

        JsonObject userState;
        try { userState = JsonNode.Parse(userStateRaw ?? "{}")?.AsObject() ?? new JsonObject(); }
        catch { userState = new JsonObject(); }

        userState["initialized"] = true;
        SanitizeUserState(userState);
        int uid = JsonHelpers.GetInt(userState["userUid"], 1001);

        if (string.IsNullOrWhiteSpace(partyIdReq) && string.IsNullOrWhiteSpace(inviteReq))
            await EvictUidFromOtherRoomsAsync(uid, null);

        var room = ResolveOrCreateRoom(partyIdReq, inviteReq, uid);
        await EvictUidFromOtherRoomsAsync(uid, room);
        var member = new PartyMember { Socket = await ctx.WebSockets.AcceptWebSocketAsync(), UserUid = uid, UserState = userState };
        string sid = Guid.NewGuid().ToString("N")[..12];

        lock (room.Gate)
        {
            room.Members.RemoveAll(m => m.UserUid == uid);
            room.Members.Add(member);
            if (room.HostUid == 0) room.HostUid = uid;
        }

        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [Party] UID={uid} joined PartyId={room.PartyId} InviteCode={room.InviteCode} (members={room.Members.Count})");

        // Engine.IO v3 handshake + Socket.IO namespace connect + initial state
        await SendTextAsync(member, $"0{{\"sid\":\"{sid}\",\"upgrades\":[],\"pingInterval\":25000,\"pingTimeout\":60000}}");
        await SendTextAsync(member, "40");
        await BroadcastEventAsync(room, "state", room.ToStatePayload());

        try
        {
            var buf = new byte[16384];
            var sb = new StringBuilder();
            while (member.Socket.State == WebSocketState.Open)
            {
                var res = await member.Socket.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                if (res.MessageType == WebSocketMessageType.Close) break;

                sb.Append(Encoding.UTF8.GetString(buf, 0, res.Count));
                if (!res.EndOfMessage) continue;

                var msg = sb.ToString();
                sb.Clear();

                if (msg == "2")
                {
                    await SendTextAsync(member, "3");
                }
                else if (msg.StartsWith("2probe", StringComparison.Ordinal))
                {
                    await SendTextAsync(member, "3probe");
                }
                else if (msg == "40")
                {
                    await SendTextAsync(member, "42" + JsonSerializer.Serialize(new object[] { "state", room.ToStatePayload() }));
                }
                else if (msg == "41")
                {
                    break;
                }
                else if (msg.StartsWith("42", StringComparison.Ordinal))
                {
                    await HandleEventAsync(room, member, msg[2..]);
                }
            }
        }
        catch { }
        finally
        {
            await RemoveMemberAndCleanupAsync(room, member);
            if (member.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await member.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
            }
        }
    }

    public static async Task HandleSimpleSocketAsync(HttpContext ctx)
    {
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        string sid = Guid.NewGuid().ToString("N")[..10];
        var hello = Encoding.UTF8.GetBytes($"0{{\"sid\":\"{sid}\",\"upgrades\":[],\"pingInterval\":25000,\"pingTimeout\":60000}}");
        await ws.SendAsync(hello, WebSocketMessageType.Text, true, CancellationToken.None);
        await ws.SendAsync(Encoding.UTF8.GetBytes("40"), WebSocketMessageType.Text, true, CancellationToken.None);

        var buf = new byte[4096];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                if (res.MessageType == WebSocketMessageType.Close) break;
                var msg = Encoding.UTF8.GetString(buf, 0, res.Count);
                if (msg == "2")
                    await ws.SendAsync(Encoding.UTF8.GetBytes("3"), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        catch { }
    }

    private async Task EvictUidFromOtherRoomsAsync(int uid, PartyRoom? activeRoom)
    {
        if (uid <= 0)
            return;

        foreach (var other in _byPartyId.Values.ToArray())
        {
            if (ReferenceEquals(other, activeRoom))
                continue;

            PartyMember? stale;
            lock (other.Gate)
            {
                stale = other.Members.FirstOrDefault(m => m.UserUid == uid);
            }
            if (stale != null)
            {
                await RemoveMemberAndCleanupAsync(other, stale);
                try { stale.Socket.Abort(); } catch { }
            }
        }
    }

    private string AllocateInviteCodeLocked()
    {
        for (int n = 1111; n <= 9999; n++)
        {
            string digits = n.ToString();
            if (digits.Contains('0'))
                continue;
            string candidate = $"P{digits}";
            if (!_byInviteCode.ContainsKey(candidate))
                return candidate;
        }
        return $"P{Random.Shared.Next(1111, 9999)}";
    }

    private PartyRoom ResolveOrCreateRoom(string? partyIdReq, string? inviteReq, int hostUid)
    {
        lock (_createLock)
        {
            if (!string.IsNullOrWhiteSpace(partyIdReq) && _byPartyId.TryGetValue(partyIdReq, out var byId))
                return byId;
            if (!string.IsNullOrWhiteSpace(inviteReq))
            {
                string trimmed = inviteReq.Trim().ToUpperInvariant();
                if (_byInviteCode.TryGetValue(trimmed, out var byCode))
                    return byCode;
                if (trimmed.Contains('O') && _byInviteCode.TryGetValue(trimmed.Replace('O', '0'), out var byZeroFallback))
                    return byZeroFallback;
            }

            string pid = string.IsNullOrWhiteSpace(partyIdReq) ? $"party_{Guid.NewGuid():N}"[..14] : partyIdReq;
            string code = string.IsNullOrWhiteSpace(inviteReq) ? AllocateInviteCodeLocked() : inviteReq.Trim().ToUpperInvariant();
            var created = new PartyRoom { PartyId = pid, InviteCode = code, HostUid = hostUid };
            _byPartyId[pid] = created;
            _byInviteCode[code] = created;
            return created;
        }
    }

    private async Task RemoveMemberAndCleanupAsync(PartyRoom room, PartyMember member)
    {
        bool removed;
        bool wasHost;
        bool empty;
        lock (room.Gate)
        {
            removed = room.Members.Remove(member);
            if (!removed)
                return;

            wasHost = room.HostUid == member.UserUid;
            if (wasHost)
            {
                room.ActiveServerId = null;
                foreach (var remaining in room.Members)
                {
                    remaining.UserState["serverID"] = null;
                    if (JsonHelpers.GetInt(remaining.UserState["status"]) == 5)
                        remaining.UserState["status"] = 1;
                }
                if (room.Members.Count > 0)
                    room.HostUid = room.Members[0].UserUid;
            }

            empty = room.Members.Count == 0;
            if (empty)
                room.ActiveServerId = null;
        }

        if (wasHost || empty)
        {
            try { OnHostDisconnected?.Invoke(member.UserUid); } catch { }
        }

        if (empty)
        {
            _byPartyId.TryRemove(room.PartyId, out _);
            _byInviteCode.TryRemove(room.InviteCode, out _);
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [Party] Closed empty PartyId={room.PartyId} InviteCode={room.InviteCode}");
        }
        else
        {
            await BroadcastEventAsync(room, "state", room.ToStatePayload());
        }
    }

    private async Task HandleEventAsync(PartyRoom room, PartyMember sender, string json)
    {
        JsonArray? arr;
        try { arr = JsonNode.Parse(json) as JsonArray; } catch { return; }
        if (arr == null || arr.Count == 0) return;
        string? evt = JsonHelpers.GetString(arr[0]);
        if (string.IsNullOrEmpty(evt)) return;

        switch (evt)
        {
            case "selectPlayMode":
                if (arr.Count > 1 && arr[1] != null) room.PlayModeId = JsonHelpers.GetInt(arr[1], room.PlayModeId);
                if (arr.Count > 2 && arr[2] != null) room.PlaySelection = JsonHelpers.GetString(arr[2]) ?? room.PlaySelection;
                await BroadcastEventAsync(room, "state", room.ToStatePayload());
                break;

            case "stateUser":
                if (arr.Count > 1 && arr[1] is JsonObject st)
                {
                    st["initialized"] = true;
                    SanitizeUserState(st);
                    lock (room.Gate)
                    {
                        int status = JsonHelpers.GetInt(st["status"]);
                        if (sender.UserUid == room.HostUid)
                        {
                            if (status != 5)
                            {
                                room.ActiveServerId = null;
                                st["serverID"] = null;
                            }
                            else if (string.IsNullOrEmpty(JsonHelpers.GetString(st["serverID"])) && !string.IsNullOrEmpty(room.ActiveServerId))
                            {
                                st["serverID"] = room.ActiveServerId;
                            }
                        }
                        else if (status != 5)
                        {
                            st["serverID"] = null;
                        }
                        sender.UserState = st;
                    }
                    await BroadcastEventAsync(room, "state", room.ToStatePayload());
                }
                break;

            case "serverId":
                if (arr.Count > 1 && JsonHelpers.GetString(arr[1]) is { } serverId && !string.IsNullOrWhiteSpace(serverId))
                {
                    bool accepted = false;
                    lock (room.Gate)
                    {
                        if (sender.UserUid == room.HostUid)
                        {
                            room.ActiveServerId = serverId;
                            sender.UserState["serverID"] = serverId;
                            sender.UserState["status"] = 5;
                            accepted = true;
                        }
                    }
                    if (accepted)
                    {
                        await BroadcastEventAsync(room, "state", room.ToStatePayload());
                        await BroadcastEventAsync(room, "serverId", serverId);
                    }
                }
                break;

            case "ticketId":
                if (arr.Count > 1 && JsonHelpers.GetString(arr[1]) is { } ticketId)
                    await BroadcastEventAsync(room, "ticketId", ticketId);
                break;

            case "chat":
                if (arr.Count > 1 && arr[1] is JsonObject chatReq)
                {
                    var chatPayload = new JsonObject
                    {
                        ["userUid"] = sender.UserUid,
                        ["alias"] = JsonHelpers.GetString(sender.UserState["alias"]) ?? $"Pilot{sender.UserUid}",
                        ["message"] = JsonHelpers.GetString(chatReq["message"]) ?? "",
                        ["emojiId"] = JsonHelpers.GetInt(chatReq["emojiId"]),
                        ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                    lock (room.Gate) { room.ChatHistory.Add(chatPayload); }
                    await BroadcastEventAsync(room, "chat", chatPayload);
                }
                break;

            case "leave":
                await RemoveMemberAndCleanupAsync(room, sender);
                break;
        }
    }

    private static void SanitizeUserState(JsonObject st)
    {
        if (JsonHelpers.GetInt(st["avatarID"]) <= 0)
            st["avatarID"] = 1;
        if (JsonHelpers.GetInt(st["jetID"]) <= 0)
            st["jetID"] = 1;
        if (JsonHelpers.GetInt(st["badgeID"]) <= 0)
            st["badgeID"] = 1;
    }

    public async Task ClearServerIdAsync(string? serverId)
    {
        foreach (var room in _byPartyId.Values.ToArray())
        {
            bool changed = false;
            lock (room.Gate)
            {
                if (!string.IsNullOrEmpty(room.ActiveServerId) &&
                    (string.IsNullOrEmpty(serverId) || string.Equals(room.ActiveServerId, serverId, StringComparison.OrdinalIgnoreCase)))
                {
                    room.ActiveServerId = null;
                    changed = true;
                }
                foreach (var m in room.Members)
                {
                    var cur = JsonHelpers.GetString(m.UserState["serverID"]);
                    if (!string.IsNullOrEmpty(cur) &&
                        (string.IsNullOrEmpty(serverId) || string.Equals(cur, serverId, StringComparison.OrdinalIgnoreCase)))
                    {
                        m.UserState["serverID"] = null;
                        if (JsonHelpers.GetInt(m.UserState["status"]) == 5)
                            m.UserState["status"] = 1;
                        changed = true;
                    }
                }
            }
            if (changed)
                await BroadcastEventAsync(room, "state", room.ToStatePayload());
        }
    }

    private static async Task BroadcastEventAsync(PartyRoom room, string eventName, object? payload)
    {
        var packet = "42" + JsonSerializer.Serialize(new[] { eventName, payload });
        List<PartyMember> snapshot;
        lock (room.Gate) { snapshot = room.Members.ToList(); }
        foreach (var m in snapshot)
            await SendTextAsync(m, packet);
    }

    private static async Task SendTextAsync(PartyMember member, string text)
    {
        if (member.Socket.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        await member.SendLock.WaitAsync();
        try
        {
            if (member.Socket.State == WebSocketState.Open)
                await member.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch { }
        finally { member.SendLock.Release(); }
    }
}

sealed class RoomRecord
{
    public string Uid { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string ShortCode { get; set; } = "ARMA1";
    public string NetworkAddress { get; set; } = "127.0.0.1:7777";
    public string ServerStatus { get; set; } = "AWAITING_CONNECTIONS";
    public string ServerVersion { get; set; } = "1.EU.0.0";
    public int HostUid { get; set; } = 1001;
    public int TeamSize { get; set; } = 4;
    public int NumTeams { get; set; } = 2;
    public DateTime DateCreated { get; set; } = DateTime.UtcNow;
    public DateTime DateModified { get; set; } = DateTime.UtcNow;
    public JsonArray Criteria { get; set; } = new();
    public JsonArray Teams { get; set; } = new();

    public object ToJson() => new
    {
        uid = Uid,
        dateCreated = DateCreated,
        dateModified = DateModified,
        serverStatus = ServerStatus,
        serverVersion = ServerVersion,
        networkAddress = NetworkAddress,
        version = 1,
        teamSize = TeamSize,
        numTeams = NumTeams,
        hostUid = HostUid,
        criteria = Criteria,
        teams = Teams,
        shortCode = ShortCode
    };
}

sealed class RoomStore
{
    private readonly ConcurrentDictionary<string, RoomRecord> _byCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, JsonObject> _tickets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _stableUidByHostCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _roomLock = new();

    private void PurgeExpiredLocked(int maxAgeSeconds = 60)
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-maxAgeSeconds);
        foreach (var kv in _byCode.ToArray())
        {
            if (kv.Value.DateModified < cutoff)
            {
                if (_byCode.TryRemove(kv.Key, out var removed))
                    Console.WriteLine($"  [Room Expired] Code={removed.ShortCode} HostUID={removed.HostUid}");
            }
        }
    }

    private string AllocateShortCodeLocked(string? requestedCode, int hostUid)
    {
        var raw = (requestedCode ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(raw) || raw == "AUTO")
            raw = hostUid == 1001 ? "ARMA1" : $"RM{Math.Abs(hostUid) % 1000:000}";

        if (raw.Length != 5)
            raw = raw.PadRight(5, '1')[..5];

        if (!_byCode.TryGetValue(raw, out var holder) || holder.HostUid == hostUid)
            return raw;

        string preferred = $"RM{Math.Abs(hostUid) % 1000:000}";
        if (!_byCode.TryGetValue(preferred, out holder) || holder.HostUid == hostUid)
            return preferred;

        for (int i = 1; i <= 999; i++)
        {
            string candidate = $"RM{i:000}";
            if (!_byCode.ContainsKey(candidate))
                return candidate;
        }
        return raw;
    }

    public RoomRecord RegisterDirect(string? networkAddress, string shortCode, int hostUid, JsonArray? criteria, int teamSize, int numTeams, bool preserveUid = false)
    {
        lock (_roomLock)
        {
            PurgeExpiredLocked();
            RemoveByHostUidLocked(hostUid);
            string code = AllocateShortCodeLocked(shortCode, hostUid);
            string key = $"{hostUid}:{code}";
            string uid = (preserveUid && _stableUidByHostCode.TryGetValue(key, out var prevUid))
                ? prevUid
                : Guid.NewGuid().ToString("N")[..12];
            _stableUidByHostCode[key] = uid;

            var room = new RoomRecord
            {
                Uid = uid,
                ShortCode = code,
                NetworkAddress = string.IsNullOrWhiteSpace(networkAddress) ? "127.0.0.1:7777" : networkAddress,
                HostUid = hostUid,
                TeamSize = teamSize,
                NumTeams = numTeams,
                Criteria = criteria ?? DefaultCriteria(),
                DateModified = DateTime.UtcNow
            };
            _byCode[code] = room;
            return room;
        }
    }

    public RoomRecord CreateOrUpdateFromRequest(JsonNode? body, IPAddress? remoteIp)
    {
        lock (_roomLock)
        {
            PurgeExpiredLocked();
            var hostUid = JsonHelpers.GetInt(body?["hostUid"], 1001);
            var existing = _byCode.Values.FirstOrDefault(r => r.HostUid == hostUid);
            var ipStr = remoteIp?.MapToIPv4().ToString() ?? "127.0.0.1";
            var room = existing ?? new RoomRecord
            {
                ShortCode = AllocateShortCodeLocked("AUTO", hostUid),
                NetworkAddress = $"{ipStr}:7777",
                HostUid = hostUid
            };
            room.TeamSize = JsonHelpers.GetInt(body?["teamSize"], room.TeamSize);
            room.NumTeams = JsonHelpers.GetInt(body?["numTeams"], room.NumTeams);
            if (body?["criteria"] is JsonArray arr) room.Criteria = JsonNode.Parse(arr.ToJsonString())!.AsArray();
            room.DateModified = DateTime.UtcNow;
            _byCode[room.ShortCode] = room;
            return room;
        }
    }

    public RoomRecord? Find(string idOrCode)
    {
        lock (_roomLock)
        {
            PurgeExpiredLocked();
            return _byCode.TryGetValue(idOrCode, out var byCode)
                ? byCode
                : _byCode.Values.FirstOrDefault(r => r.Uid.Equals(idOrCode, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IEnumerable<RoomRecord> GetAll(int maxAgeSeconds = 0)
    {
        lock (_roomLock)
        {
            PurgeExpiredLocked();
            if (maxAgeSeconds <= 0)
                return _byCode.Values.ToList();

            var cutoff = DateTime.UtcNow.AddSeconds(-maxAgeSeconds);
            return _byCode.Values.Where(r => r.DateModified >= cutoff).ToList();
        }
    }

    public bool TouchHeartbeat(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;
        if (_byCode.TryGetValue(code.Trim(), out var room))
        {
            room.DateModified = DateTime.UtcNow;
            return true;
        }
        return false;
    }

    public void UpdateFromServer(string uid, JsonNode? body)
    {
        var room = Find(uid);
        if (room == null || body == null) return;
        room.ServerStatus = JsonHelpers.GetString(body["serverStatus"]) ?? room.ServerStatus;
        room.DateModified = DateTime.UtcNow;
    }

    private void RemoveByHostUidLocked(int hostUid)
    {
        if (hostUid <= 0)
            return;
        foreach (var kv in _byCode.ToArray())
        {
            if (kv.Value.HostUid == hostUid)
                _byCode.TryRemove(kv.Key, out _);
        }
    }

    public void RemoveByHostUid(int hostUid)
    {
        lock (_roomLock)
        {
            RemoveByHostUidLocked(hostUid);
        }
    }

    public bool Remove(string? code, int requesterHostUid = 0)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;
        string trimmed = code.Trim();
        lock (_roomLock)
        {
            if (!_byCode.TryGetValue(trimmed, out var room))
                return false;
            if (requesterHostUid > 0 && room.HostUid != requesterHostUid)
            {
                Console.WriteLine($"  [Room Unregister Ignored] Code={room.ShortCode} Owner={room.HostUid} Requester={requesterHostUid}");
                return false;
            }
            if (_byCode.TryRemove(trimmed, out var removed))
            {
                _stableUidByHostCode.Remove($"{removed.HostUid}:{removed.ShortCode}");
                return true;
            }
            return false;
        }
    }

    private static int? GetCriterionInt(JsonArray? criteria, string name)
    {
        if (criteria == null) return null;
        foreach (var item in criteria)
        {
            if (string.Equals(JsonHelpers.GetString(item?["name"]), name, StringComparison.OrdinalIgnoreCase))
                return JsonHelpers.GetInt(item?["value"]);
        }
        return null;
    }

    private RoomRecord? FindMatchingPublicRoomLocked(JsonArray? reqCriteria)
    {
        PurgeExpiredLocked();
        int? requestedPlaylist = GetCriterionInt(reqCriteria, "Playlist");
        RoomRecord? fallback = null;
        foreach (var room in _byCode.Values)
        {
            if (!string.Equals(room.ServerStatus, "AWAITING_CONNECTIONS", StringComparison.OrdinalIgnoreCase))
                continue;
            if ((GetCriterionInt(room.Criteria, "IsPrivate") ?? 0) != 0)
                continue;

            int? roomPlaylist = GetCriterionInt(room.Criteria, "Playlist");
            if (requestedPlaylist.HasValue)
            {
                if (roomPlaylist == requestedPlaylist.Value)
                    return room;
            }
            else
            {
                fallback ??= room;
            }
        }
        return fallback;
    }

    public JsonObject CreateTicket(JsonNode? body)
    {
        var tid = Guid.NewGuid().ToString("N")[..12];
        var reqCriteria = body?["criteria"] as JsonArray;
        RoomRecord? room;
        lock (_roomLock)
        {
            room = FindMatchingPublicRoomLocked(reqCriteria);
        }
        var users = body?["users"] as JsonArray ?? new JsonArray();
        var ticket = new JsonObject
        {
            ["uid"] = tid,
            ["dateCreated"] = DateTime.UtcNow,
            ["dateModified"] = DateTime.UtcNow,
            ["version"] = 1,
            ["status"] = room != null ? "MATCHED" : "SEARCHING",
            ["teamSize"] = JsonHelpers.GetInt(body?["teamSize"], 4),
            ["numTeams"] = JsonHelpers.GetInt(body?["numTeams"], 2),
            ["hostUid"] = JsonHelpers.GetInt(body?["hostUid"], 1001),
            ["criteria"] = reqCriteria != null ? JsonNode.Parse(reqCriteria.ToJsonString()) : DefaultCriteria(),
            ["statistics"] = new JsonArray(),
            ["users"] = JsonNode.Parse(users.ToJsonString()),
            ["serverUid"] = room?.Uid ?? "",
            ["slotsUsed"] = 1
        };
        _tickets[tid] = ticket;
        return ticket;
    }

    public JsonObject? GetTicket(string tid)
    {
        if (!_tickets.TryGetValue(tid, out var ticket)) return null;
        RoomRecord? room;
        lock (_roomLock)
        {
            room = FindMatchingPublicRoomLocked(ticket["criteria"] as JsonArray);
        }
        if (room != null)
        {
            ticket["status"] = "MATCHED";
            ticket["serverUid"] = room.Uid;
        }
        return ticket;
    }

    public JsonObject? GetTicketByUser(int userId) =>
        _tickets.Values.LastOrDefault(t =>
            (t["users"] as JsonArray)?.Any(u =>
                JsonHelpers.GetInt(u?["userId"]) == userId ||
                JsonHelpers.GetInt(u?["UserID"]) == userId) == true);

    public void DeleteTicket(string tid) => _tickets.TryRemove(tid, out _);

    private static JsonArray DefaultCriteria() => new()
    {
        new JsonObject { ["name"] = "Playlist", ["value"] = 3 },
        new JsonObject { ["name"] = "GameMode", ["value"] = 2 },
        new JsonObject { ["name"] = "Map", ["value"] = 1 },
        new JsonObject { ["name"] = "PlayerCount", ["value"] = 8 },
        new JsonObject { ["name"] = "FillBots", ["value"] = 1 }
    };
}

static class NetworkHelpers
{
    public static IEnumerable<string> GetLocalIPv4s()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    yield return $"{ua.Address} ({ni.Name})";
            }
        }
    }
}
