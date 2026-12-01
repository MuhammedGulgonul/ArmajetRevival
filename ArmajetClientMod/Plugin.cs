// ArmajetClientMod - BepInEx 6 IL2CPP Client Plugin
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using ArmajetGame.Core;
using ArmajetGame.Server;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Neon.Core.IO;
using Neon.Core.Server;
using NetcodeIO.NET;
using NetcodeIO.NET.Utils;
using NetcodeIO.NET.Utils.IO;
using SBM.Matchmaking.Data;
using SBM.WebServices.Data;
using Source.Core.ArmajetClientService;
using Source.Core.AssetBundleServices;
using Source.Core.Boot;
using Source.Core.Caches;
using Source.Core.Connectivity;
using Source.Core.NeonService;
using Source.Core.Overlays;
using Source.Core.Party;
using Source.Core.Purchasing;
using Source.Core.ResourceServices;
using Source.Core.Settings;
using Source.Core.WebServices;
using Source.Core.WebServices.Data;
using Source.Core.WebServices.Payloads.Server;
using Source.Core.WebServices.Responses;
using Source.Core.WebServices.Responses.User;
using Source.Game.Data;
using Source.Game.Home;
using Source.Game.InputDevices;
using Source.Game.Objects.Pawns.View;
using Source.Game.Objects.Weapons;
using Source.Game.UI.Gameplay;
using Source.Game.UI.Gameplay.Reconnect;
using Source.Game.UI.Menus;
using Source.Game.UI.Menus.Armory;
using Source.Game.UI.Menus.CustomGames;
using Source.Game.UI.Menus.Home;
using Source.Game.UI.Navigation;
using Source.Game.UI.Overlay;
using Source.Game.UI.Scoreboard;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.UI;

namespace ArmajetClientMod;

[BepInPlugin("com.armajet.revival", "Armajet Revival", "1.1.0")]
public sealed class Plugin : BasePlugin
{
    internal static ManualLogSource Logger = null!;
    internal static RevivalConfig ConfigData = new();
    internal static string? ActiveHostedRoomCode;
    internal static bool LastHostedMatchWasCustom;
    internal static string? LastJoinAttemptRoomCode;
    internal static MatcherService? LastMatcherService;
    internal static PartyService? LastPartyService;
    internal static NeonService? LastNeonService;
    internal static AssetBundleService? LastAssetBundleService;
    internal static double ServerClockOffsetSeconds;
    internal static string? PendingAutoQuickPlayRoomCode;
    internal static long PendingAutoQuickPlayTickMs;
    internal static readonly Dictionary<string, long> FailedExternalRoomCooldowns = new(System.StringComparer.OrdinalIgnoreCase);
    private static bool _loggedTokenFactorySync;
    private static object? _lastHostedHeartbeatPayload;
    private static readonly object _hostStateLock = new();
    private static Timer? _heartbeatTimer;
    private static int _heartbeatInFlight;
    private static long _lastMatchLaunchTickMs;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public override void Load()
    {
        Logger = Log;
        ConfigData = RevivalConfig.LoadOrCreate(Path.Combine(Paths.GameRootPath, "armajet_server.ini"));
        Logger.LogInfo($"Armajet Revival loaded. ApiUrl={ConfigData.ApiUrl}, HostPublicIp={ConfigData.HostPublicIp}, UdpPort={ConfigData.UdpPort}, RoomCode={ConfigData.RoomCode}, InputMode={ConfigData.InputMode}");

        var harmony = new Harmony("com.armajet.revival");
        harmony.PatchAll(typeof(Patches));
        DiagnosticPatches.ApplyAll(harmony);

        _heartbeatTimer = new Timer(_ => SendRoomHeartbeatTick(), null, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(8));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => UnregisterRoomAsync();
    }

    internal static string RegisterRoomAsync(int hostUid, int playlistId, CustomGameParameters p, int udpPort = 0)
    {
        string requestedCode = string.IsNullOrWhiteSpace(ConfigData.RoomCode) ? "AUTO" : ConfigData.RoomCode.Trim().ToUpperInvariant();
        string actualCode = requestedCode == "AUTO" ? (hostUid == 1001 ? "ARMA1" : $"RM{Math.Abs(hostUid) % 1000:000}") : requestedCode;
        try
        {
            var prevHosted = ActiveHostedRoomCode;
            if (!string.IsNullOrEmpty(prevHosted))
                UnregisterRoomAsync(prevHosted);

            var criteria = new List<object>
            {
                new { name = "Playlist", value = playlistId },
                new { name = "GameMode", value = (int)p.GameModeID },
                new { name = "Map", value = (int)p.MapID },
                new { name = "PlayerCount", value = (int)p.MaxPlayerCount },
                new { name = "IsPrivate", value = p.IsPrivate ? 1 : 0 },
                new { name = "AreSpectatorsAllowed", value = p.AllowSpectators ? 1 : 0 }
            };
            var sp = p.SessionParameters;
            if (sp != null)
            {
                if (sp.HasDurationSeconds) criteria.Add(new { name = "Duration", value = sp.DurationSeconds });
                if (sp.HasGoalLimit) criteria.Add(new { name = "GoalLimit", value = sp.GoalLimit });
                if (sp.HasFuelCap) criteria.Add(new { name = "FuelCap", value = sp.FuelCap });
                if (sp.HasPowerupSetting) criteria.Add(new { name = "Powerups", value = (int)sp.PowerupSetting });
                if (sp.HasMutatorType) criteria.Add(new { name = "Mutator", value = (int)sp.MutatorType });
                if (sp.HasFillBots) criteria.Add(new { name = "FillBots", value = sp.FillBots ? 1 : 0 });
                criteria.Add(new { name = "PauseOnDisconnect", value = sp.PauseOnDisconnect ? 1 : 0 });
            }

            int boundPort = udpPort > 0 ? udpPort : ConfigData.UdpPort;
            int teamSize = Math.Max(1, p.MaxPlayerCount / 2);
            var regBody = new
            {
                networkAddress = $"{ConfigData.HostPublicIp}:{boundPort}",
                shortCode = requestedCode,
                hostUid,
                teamSize,
                numTeams = 2,
                criteria
            };
            var payload = JsonSerializer.Serialize(regBody);

            var url = $"{ConfigData.ApiUrl.TrimEnd('/')}/revival/host/register";
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            var resp = Http.PostAsync(url, content).GetAwaiter().GetResult();
            if (resp.IsSuccessStatusCode)
            {
                var respJson = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                try
                {
                    using var doc = JsonDocument.Parse(respJson);
                    if (doc.RootElement.TryGetProperty("shortCode", out var scEl) && scEl.GetString() is { } assigned && !string.IsNullOrWhiteSpace(assigned))
                        actualCode = assigned.Trim().ToUpperInvariant();
                }
                catch { }
            }

            lock (_hostStateLock)
            {
                ActiveHostedRoomCode = actualCode;
                _lastHostedHeartbeatPayload = new
                {
                    networkAddress = $"{ConfigData.HostPublicIp}:{boundPort}",
                    shortCode = actualCode,
                    hostUid,
                    teamSize,
                    numTeams = 2,
                    criteria
                };
            }
            Logger.LogInfo($"Registered Radmin room {actualCode} -> {ConfigData.HostPublicIp}:{boundPort} (HTTP {(int)resp.StatusCode})");
        }
        catch (Exception ex)
        {
            Logger.LogWarning($"Failed to register room: {ex.Message}");
            lock (_hostStateLock)
            {
                ActiveHostedRoomCode = actualCode;
            }
        }
        return actualCode;
    }

    private static void SendRoomHeartbeatTick()
    {
        if (string.IsNullOrEmpty(ActiveHostedRoomCode))
            return;
        if (Interlocked.CompareExchange(ref _heartbeatInFlight, 1, 0) != 0)
            return;
        object? payloadObj;
        lock (_hostStateLock)
        {
            if (string.IsNullOrEmpty(ActiveHostedRoomCode))
            {
                Interlocked.Exchange(ref _heartbeatInFlight, 0);
                return;
            }
            payloadObj = _lastHostedHeartbeatPayload ?? new { shortCode = ActiveHostedRoomCode };
        }
        try
        {
            var json = JsonSerializer.Serialize(payloadObj);
            var url = $"{ConfigData.ApiUrl.TrimEnd('/')}/revival/host/heartbeat";
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var resp = Http.PostAsync(url, content, cts.Token).GetAwaiter().GetResult();
            if (resp.IsSuccessStatusCode)
            {
                var body = resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("serverTime", out var stEl) && stEl.TryGetInt64(out long serverTs) && serverTs > 1_000_000_000L)
                    ServerClockOffsetSeconds = serverTs - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _heartbeatInFlight, 0);
        }
    }

    internal static ServerUserData FetchOrBuildServerUserData(int uid, string? fallbackPartyId = null)
    {
        var data = new ServerUserData
        {
            IsAdmin = 1,
            UserID = uid,
            Alias = $"Pilot{uid}",
            LevelID = 100,
            XP = 0,
            LeagueID = 1,
            Valor = 1000,
            BadgeID = 1,
            IsPassHolder = true,
            AvatarID = 1,
            AvatarTypeUpgradeLevelID = 1,
            JetID = 1,
            Perk1ID = 1,
            Perk2ID = 2,
            Perk3ID = 3,
            Clan = null,
            HasBounty = false,
            BountyRarity = 0,
            BountyTime = 0,
            TotalGames = 1,
            PlayShards = 5000,
            Challenges = new Il2CppReferenceArray<Challenge>(0),
            PartyID = fallbackPartyId,
            Loadout = new Il2CppSystem.Collections.Generic.List<UserLoadoutData>()
        };

        bool fetchedFromServer = false;
        try
        {
            var url = $"{ConfigData.ApiUrl.TrimEnd('/')}/v61/api/server/user/data";
            var reqBody = JsonSerializer.Serialize(new { data = new[] { new { user_id = uid } } });
            using var content = new StringContent(reqBody, Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            using var resp = Http.PostAsync(url, content, cts.Token).GetAwaiter().GetResult();
            if (resp.IsSuccessStatusCode)
            {
                var json = resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                JsonElement item = default;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                    item = arr[0];
                else if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                    item = root[0];

                if (item.ValueKind == JsonValueKind.Object)
                {
                    fetchedFromServer = true;
                    if (item.TryGetProperty("is_admin", out var p) && p.ValueKind == JsonValueKind.Number) data.IsAdmin = p.GetInt32();
                    if (item.TryGetProperty("user_id", out p) && p.ValueKind == JsonValueKind.Number) data.UserID = p.GetInt32();
                    if (item.TryGetProperty("alias", out p) && p.ValueKind == JsonValueKind.String) data.Alias = p.GetString() ?? data.Alias;
                    if (item.TryGetProperty("level_id", out p) && p.ValueKind == JsonValueKind.Number) data.LevelID = Math.Max(1, p.GetInt32());
                    if (item.TryGetProperty("xp", out p) && p.ValueKind == JsonValueKind.Number) data.XP = p.GetInt32();
                    if (item.TryGetProperty("league_id", out p) && p.ValueKind == JsonValueKind.Number) data.LeagueID = Math.Max(1, p.GetInt32());
                    if (item.TryGetProperty("valor", out p) && p.ValueKind == JsonValueKind.Number) data.Valor = p.GetInt32();
                    if (item.TryGetProperty("badge_id", out p) && p.ValueKind == JsonValueKind.Number) data.BadgeID = Math.Max(1, p.GetInt32());
                    if (item.TryGetProperty("is_pass_holder", out p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False)) data.IsPassHolder = p.GetBoolean();
                    if (item.TryGetProperty("avatar_id", out p) && p.ValueKind == JsonValueKind.Number) data.AvatarID = Math.Max(1, p.GetInt32());
                    if (item.TryGetProperty("avatar_type_upgrade_level_id", out p) && p.ValueKind == JsonValueKind.Number) data.AvatarTypeUpgradeLevelID = Math.Max(1, p.GetInt32());
                    if (item.TryGetProperty("jet_id", out p) && p.ValueKind == JsonValueKind.Number) data.JetID = Math.Max(1, p.GetInt32());
                    if (item.TryGetProperty("perk1_id", out p) && p.ValueKind == JsonValueKind.Number) data.Perk1ID = Math.Max(1, p.GetInt32());
                    if (item.TryGetProperty("perk2_id", out p) && p.ValueKind == JsonValueKind.Number) data.Perk2ID = Math.Max(1, p.GetInt32());
                    if (item.TryGetProperty("perk3_id", out p) && p.ValueKind == JsonValueKind.Number) data.Perk3ID = Math.Max(1, p.GetInt32());
                    if (item.TryGetProperty("has_bounty", out p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False)) data.HasBounty = p.GetBoolean();
                    if (item.TryGetProperty("bounty_rarity", out p) && p.ValueKind == JsonValueKind.Number) data.BountyRarity = p.GetInt32();
                    if (item.TryGetProperty("bounty_time", out p) && p.ValueKind == JsonValueKind.Number) data.BountyTime = p.GetInt32();
                    if (item.TryGetProperty("total_games", out p) && p.ValueKind == JsonValueKind.Number) data.TotalGames = p.GetInt32();
                    if (item.TryGetProperty("shards_play", out p) && p.ValueKind == JsonValueKind.Number) data.PlayShards = p.GetInt32();
                    if (item.TryGetProperty("party_id", out p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(p.GetString())) data.PartyID = p.GetString();

                    if (item.TryGetProperty("loadout", out var loArr) && loArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var lo in loArr.EnumerateArray())
                        {
                            int id = ReadJsonInt(lo, data.Loadout.Count + 1, "id", "ID");
                            int pri = ReadJsonInt(lo, 1, "primary_id", "primaryID", "PrimaryID");
                            int sec = ReadJsonInt(lo, 21, "secondary_id", "secondaryID", "SecondaryID");
                            int pu = ReadJsonInt(lo, 1, "primary_upgrade_level_id", "primaryUpgradeLevelID", "PrimaryUpgradeLevelID");
                            int su = ReadJsonInt(lo, 1, "secondary_upgrade_level_id", "secondaryUpgradeLevelID", "SecondaryUpgradeLevelID");
                            data.Loadout.Add(new UserLoadoutData
                            {
                                ID = id,
                                PrimaryID = pri > 0 ? pri : 1,
                                SecondaryID = sec > 0 ? sec : 21,
                                PrimaryUpgradeLevelID = Math.Max(1, pu),
                                SecondaryUpgradeLevelID = Math.Max(1, su)
                            });
                        }
                    }
                    Logger.LogInfo($"Fetched ServerUserData for uid={data.UserID} ({data.Alias}), avatar={data.AvatarID}, avatarUpg={data.AvatarTypeUpgradeLevelID}, loadouts={data.Loadout.Count}");
                }
            }
            else
            {
                Logger.LogWarning($"ServerUserData HTTP {(int)resp.StatusCode} for uid={uid}, using fallback profile");
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning($"ServerUserData fetch failed for uid={uid} ({ex.Message}), using fallback profile");
        }

        if (!fetchedFromServer)
        {
            try
            {
                var cache = LastNeonService?.PlayerCache;
                var profile = cache?.UserData?.Profile;
                if (profile != null && (profile.UserID == uid || cache?.UserID == uid))
                {
                    if (!string.IsNullOrWhiteSpace(profile.Alias)) data.Alias = profile.Alias;
                    if (profile.LevelID > 0) data.LevelID = profile.LevelID;
                    data.XP = profile.XP;
                    if (profile.BadgeID > 0) data.BadgeID = profile.BadgeID;
                    if (profile.AvatarID > 0) data.AvatarID = profile.AvatarID;
                    if (profile.JetID > 0) data.JetID = profile.JetID;
                    if (profile.Perk1ID > 0) data.Perk1ID = profile.Perk1ID;
                    if (profile.Perk2ID > 0) data.Perk2ID = profile.Perk2ID;
                    if (profile.Perk3ID > 0) data.Perk3ID = profile.Perk3ID;

                    var localLoadouts = cache?.UserData?.Loadouts;
                    if (localLoadouts != null)
                    {
                        for (int i = 0; i < localLoadouts.Length; i++)
                        {
                            var lo = localLoadouts[i];
                            if (lo == null) continue;
                            data.Loadout.Add(new UserLoadoutData
                            {
                                ID = lo.ID > 0 ? lo.ID : i + 1,
                                PrimaryID = lo.PrimaryID > 0 ? lo.PrimaryID : 1,
                                SecondaryID = lo.SecondaryID > 0 ? lo.SecondaryID : 21,
                                PrimaryUpgradeLevelID = 1,
                                SecondaryUpgradeLevelID = 1
                            });
                        }
                    }
                    Logger.LogInfo($"Populated ServerUserData fallback from local PlayerCache for uid={uid} (avatar={data.AvatarID}, loadouts={data.Loadout.Count})");
                }
            }
            catch { }
        }

        EnsureFourLoadoutSlots(data.Loadout);

        return data;
    }

    internal static void EnsureFourLoadoutSlots(Il2CppSystem.Collections.Generic.List<UserLoadoutData>? loadouts)
    {
        if (loadouts == null)
            return;

        // Survival reads index 3 (LoadoutData.SurvivalLoadoutIndex == 3), so guarantee at least 4 slots.
        int[] defaultPrimaries = { 1, 2, 6, 1 };
        int[] defaultSecondaries = { 21, 23, 23, 21 };
        while (loadouts.Count < 4)
        {
            int idx = loadouts.Count;
            int pri = idx > 0 && loadouts[0].PrimaryID > 0 ? loadouts[0].PrimaryID : defaultPrimaries[idx];
            int sec = idx > 0 && loadouts[0].SecondaryID > 0 ? loadouts[0].SecondaryID : defaultSecondaries[idx];
            int pu = idx > 0 && loadouts[0].PrimaryUpgradeLevelID > 0 ? loadouts[0].PrimaryUpgradeLevelID : 1;
            int su = idx > 0 && loadouts[0].SecondaryUpgradeLevelID > 0 ? loadouts[0].SecondaryUpgradeLevelID : 1;
            loadouts.Add(new UserLoadoutData
            {
                ID = idx + 1,
                PrimaryID = pri,
                SecondaryID = sec,
                PrimaryUpgradeLevelID = pu,
                SecondaryUpgradeLevelID = su
            });
        }
    }

    private static int ReadJsonInt(JsonElement obj, int fallback, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (obj.TryGetProperty(k, out var prop) && prop.ValueKind == JsonValueKind.Number)
                return prop.GetInt32();
        }
        return fallback;
    }

    internal static void MarkExternalRoomFailed(string? code, int cooldownMs = 45000)
    {
        if (string.IsNullOrWhiteSpace(code))
            return;
        string normalized = code.Trim().ToUpperInvariant();
        lock (FailedExternalRoomCooldowns)
        {
            FailedExternalRoomCooldowns[normalized] = Environment.TickCount64 + cooldownMs;
        }
    }

    internal static bool IsExternalRoomCoolingDown(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;
        string normalized = code.Trim().ToUpperInvariant();
        lock (FailedExternalRoomCooldowns)
        {
            if (FailedExternalRoomCooldowns.TryGetValue(normalized, out long until))
            {
                if (Environment.TickCount64 < until)
                    return true;
                FailedExternalRoomCooldowns.Remove(normalized);
            }
        }
        return false;
    }

    internal static bool IsExternalRoomLive(string? serverIdOrCode, int excludeHostUid)
    {
        if (string.IsNullOrWhiteSpace(serverIdOrCode))
            return false;
        string normalized = serverIdOrCode.Trim().ToUpperInvariant();
        if (string.Equals(normalized, ActiveHostedRoomCode, StringComparison.OrdinalIgnoreCase))
            return false;
        if (IsExternalRoomCoolingDown(normalized))
            return false;

        try
        {
            var url = $"{ConfigData.ApiUrl.TrimEnd('/')}/portal/servers/{Uri.EscapeDataString(normalized)}";
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
            using var resp = Http.GetAsync(url, cts.Token).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
                return false;

            var json = resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            int hostUid = doc.RootElement.TryGetProperty("hostUid", out var hu) && hu.TryGetInt32(out int h) ? h : 0;
            if (excludeHostUid > 0 && hostUid == excludeHostUid)
                return false;

            if (doc.RootElement.TryGetProperty("dateModified", out var dmEl) &&
                dmEl.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(dmEl.GetString(), out var modifiedAt))
            {
                if ((DateTimeOffset.UtcNow - modifiedAt).TotalSeconds > 55)
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string? FindExternalJoinableRoomCode(int localUid, int requestedPlaylist)
    {
        try
        {
            var url = $"{ConfigData.ApiUrl.TrimEnd('/')}/portal/servers?maxAgeSeconds=45";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            using var resp = Http.GetAsync(url, cts.Token).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
                return null;

            var json = resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult().Trim();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var room in doc.RootElement.EnumerateArray())
            {
                int hostUid = room.TryGetProperty("hostUid", out var hu) && hu.TryGetInt32(out int h) ? h : 0;
                if (hostUid == localUid)
                    continue;

                var status = room.TryGetProperty("serverStatus", out var st) ? st.GetString() : null;
                if (!string.IsNullOrEmpty(status) && !string.Equals(status, "AWAITING_CONNECTIONS", StringComparison.OrdinalIgnoreCase))
                    continue;

                int playlist = -1;
                int isPrivate = 0;
                if (room.TryGetProperty("criteria", out var crit) && crit.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in crit.EnumerateArray())
                    {
                        var name = c.TryGetProperty("name", out var n) ? n.GetString() : null;
                        if (string.Equals(name, "Playlist", StringComparison.OrdinalIgnoreCase) &&
                            c.TryGetProperty("value", out var v) && v.TryGetInt32(out int pv))
                        {
                            playlist = pv;
                        }
                        else if (string.Equals(name, "IsPrivate", StringComparison.OrdinalIgnoreCase) &&
                            c.TryGetProperty("value", out var vp) && vp.TryGetInt32(out int privVal))
                        {
                            isPrivate = privVal;
                        }
                    }
                }

                if (isPrivate != 0)
                    continue;

                if (playlist == requestedPlaylist)
                {
                    var code = room.TryGetProperty("shortCode", out var sc) ? sc.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(code))
                    {
                        var normalized = code.Trim().ToUpperInvariant();
                        if (!IsExternalRoomCoolingDown(normalized))
                            return normalized;
                    }
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    internal static void UnregisterRoomAsync(string? overrideCode = null)
    {
        string? code;
        lock (_hostStateLock)
        {
            if (!string.IsNullOrWhiteSpace(overrideCode))
            {
                if (string.IsNullOrEmpty(ActiveHostedRoomCode) ||
                    !string.Equals(ActiveHostedRoomCode, overrideCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                code = ActiveHostedRoomCode;
            }
            else
            {
                code = ActiveHostedRoomCode;
            }

            if (string.IsNullOrWhiteSpace(code) || string.Equals(code, "AUTO", StringComparison.OrdinalIgnoreCase))
                return;

            ActiveHostedRoomCode = null;
            _lastHostedHeartbeatPayload = null;
        }
        try
        {
            int hostUid = LastNeonService?.PlayerCache?.UserID ?? 0;
            var payload = JsonSerializer.Serialize(new { shortCode = code, hostUid });
            var url = $"{ConfigData.ApiUrl.TrimEnd('/')}/revival/host/unregister";
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            Http.PostAsync(url, content, cts.Token).GetAwaiter().GetResult();
        }
        catch { }
    }

    internal static bool AreAllOtherPartyMembersReady(PartyService? party)
    {
        if (party == null)
            return true;
        try
        {
            var users = party.Users;
            if (users == null || users.Count <= 1)
                return true;

            int localUid = party.LocalUserState?.UserID ?? 0;
            foreach (var u in users)
            {
                if (u == null)
                    continue;
                if (localUid > 0 && u.UserID == localUid)
                    continue;
                if (!u.IsReady)
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void SanitizePartyUser(PartyUserStatePayload? u)
    {
        if (u == null)
            return;
        if (u.AvatarID <= 0) u.AvatarID = 1;
        if (u.JetID <= 0) u.JetID = 1;
        if (u.BadgeID <= 0) u.BadgeID = 1;
        if (u.LevelID <= 0) u.LevelID = 1;
        if (string.IsNullOrEmpty(u.Alias)) u.Alias = $"Pilot{(u.UserID > 0 ? u.UserID : 1001)}";
    }

    internal static bool ShouldSkipRapidLaunch(string source)
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref _lastMatchLaunchTickMs);
        if (now - prev < 1200)
        {
            Logger.LogInfo($"{source} -> ignoring duplicate launch within {now - prev}ms");
            return true;
        }
        Interlocked.Exchange(ref _lastMatchLaunchTickMs, now);
        return false;
    }

    internal static bool MarkPartyMemberReadyImmediately(MatcherService matcher, PartyService party, int playlistId)
    {
        try
        {
            LastMatcherService = matcher;
            LastPartyService = party;

            if (matcher.CurrentState != MatcherService.State.Idle)
                matcher.SetState(MatcherService.State.Idle);

            matcher._ticket = null;
            matcher._ticketID = null;
            if (playlistId >= 0)
                matcher._playlistID = playlistId;
            if (matcher.MatchmakingContext != null)
                matcher.MatchmakingContext.HidePlayerSearch = matcher._playlistID == 2;
            matcher.IsMatchingWithParty = true;
            matcher._isOptInRematching = false;

            try { matcher.RequestingGameSignal?.Fire(); } catch { }
            matcher.SetState(MatcherService.State.WaitingForParty);

            var pingDict = new Il2CppSystem.Collections.Generic.Dictionary<string, int>();
            pingDict["eu"] = 15;
            var roPings = new Il2CppSystem.Collections.ObjectModel.ReadOnlyDictionary<string, int>(
                pingDict.Cast<Il2CppSystem.Collections.Generic.IDictionary<string, int>>());
            party.SetGameServerPings(roPings);

            Logger.LogInfo($"Party Ready activated immediately (playlist={matcher._playlistID}, isHost={party.IsLocalPlayerHost}, members={party.Users?.Count ?? 0})");
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogWarning($"MarkPartyMemberReadyImmediately failed: {ex.Message}");
            return false;
        }
    }

    internal static Il2CppSystem.Collections.Generic.Dictionary<string, Il2CppSystem.Object> BuildMatchDict(
        int playlistId, byte gameModeId, byte mapId, byte maxPlayers, bool isPrivate, bool allowSpectators, bool fillBots, DynamicSessionParameters? sp = null)
    {
        var dict = new Il2CppSystem.Collections.Generic.Dictionary<string, Il2CppSystem.Object>();
        dict["Playlist"] = new Il2CppSystem.Int32 { m_value = playlistId }.BoxIl2CppObject();
        dict["GameMode"] = new Il2CppSystem.Int32 { m_value = gameModeId }.BoxIl2CppObject();
        dict["Map"] = new Il2CppSystem.Int32 { m_value = mapId }.BoxIl2CppObject();
        dict["PlayerCount"] = new Il2CppSystem.Int32 { m_value = maxPlayers }.BoxIl2CppObject();
        dict["IsPrivate"] = new Il2CppSystem.Int32 { m_value = isPrivate ? 1 : 0 }.BoxIl2CppObject();
        dict["AreSpectatorsAllowed"] = new Il2CppSystem.Int32 { m_value = allowSpectators ? 1 : 0 }.BoxIl2CppObject();
        dict["FillBots"] = new Il2CppSystem.Int32 { m_value = fillBots ? 1 : 0 }.BoxIl2CppObject();

        if (sp != null)
        {
            if (sp.HasDurationSeconds) dict["Duration"] = new Il2CppSystem.Int32 { m_value = sp.DurationSeconds }.BoxIl2CppObject();
            if (sp.HasGoalLimit) dict["GoalLimit"] = new Il2CppSystem.Int32 { m_value = sp.GoalLimit }.BoxIl2CppObject();
            if (sp.HasFuelCap) dict["FuelCap"] = new Il2CppSystem.Int32 { m_value = sp.FuelCap }.BoxIl2CppObject();
            if (sp.HasPowerupSetting) dict["Powerups"] = new Il2CppSystem.Int32 { m_value = (int)sp.PowerupSetting }.BoxIl2CppObject();
            if (sp.HasMutatorType) dict["Mutator"] = new Il2CppSystem.Int32 { m_value = (int)sp.MutatorType }.BoxIl2CppObject();
            if (sp.HasFillBots) dict["FillBots"] = new Il2CppSystem.Int32 { m_value = sp.FillBots ? 1 : 0 }.BoxIl2CppObject();
            dict["PauseOnDisconnect"] = new Il2CppSystem.Int32 { m_value = sp.PauseOnDisconnect ? 1 : 0 }.BoxIl2CppObject();
        }
        return dict;
    }

    internal static void LaunchLocalMatch(
        NeonService neon,
        MatcherService? matcher,
        PartyService? party,
        int playlistId,
        Il2CppSystem.Collections.Generic.Dictionary<string, Il2CppSystem.Object> dict,
        bool registerRoom,
        CustomGameParameters roomParams)
    {
        LastNeonService = neon;
        if (matcher != null) LastMatcherService = matcher;
        if (party != null) LastPartyService = party;

        if (neon._loopbackService == null)
        {
            Logger.LogError("LaunchLocalMatch aborted: NeonService._loopbackService is null");
            return;
        }

        // Stop any stale previous loopback server before starting a new match.
        try
        {
            if (neon._loopbackService.IsRunning)
                neon._loopbackService.Stop();
        }
        catch { }

        LastHostedMatchWasCustom = playlistId == 0;

        // ArmajetServer.CreateRoom forces Map=7/Mode=2 whenever Playlist != 0 or OfflineMode == true.
        // Force Playlist=0 and OfflineMode=false on the loopback server so Custom, Survival, and Versus keep their selected map/mode.
        try
        {
            if (neon.UserSettingsData != null && neon.UserSettingsData.OfflineMode)
            {
                neon.UserSettingsData.OfflineMode = false;
                Logger.LogInfo("Cleared UserSettingsData.OfflineMode before starting loopback host.");
            }
        }
        catch { }

        Plugin.ResetSurvivalWaveReporting();
        dict["Playlist"] = new Il2CppSystem.Int32 { m_value = 0 }.BoxIl2CppObject();
        neon._requestingGameSignal?.Fire();
        neon._loopbackService.Start(0, dict, false, false);

        int actualPort = ConfigData.UdpPort;
        try
        {
            var netServer = neon._loopbackService._server?.Server?.Server;
            if (netServer != null && netServer.Port > 0)
            {
                actualPort = netServer.Port;
                neon._loopbackService._listenPort = actualPort;
            }
            else if (neon._loopbackService.ListenPort > 0)
            {
                actualPort = neon._loopbackService.ListenPort;
            }
            Logger.LogInfo($"Loopback started -> addr={neon._loopbackService.ListenAddress}, port={actualPort}, isRunning={neon._loopbackService.IsRunning}");
        }
        catch (Exception ex)
        {
            Logger.LogWarning($"Loopback port inspect failed: {ex.Message}");
        }

        if (registerRoom)
        {
            int hostUid = neon.PlayerCache?.UserID ?? 1001;
            string actualRoomCode = RegisterRoomAsync(hostUid, playlistId, roomParams, actualPort);
            if (party != null && party.IsLocalPlayerInParty && party.IsLocalPlayerHost)
            {
                try
                {
                    party.SendServerID(actualRoomCode);
                    Logger.LogInfo($"Broadcasted room code {actualRoomCode} to party members.");
                }
                catch (Exception ex)
                {
                    Logger.LogWarning($"Failed to broadcast party serverId: {ex.Message}");
                }
            }
        }
        else
        {
            UnregisterRoomAsync();
        }

        var token = GenerateHostSelfConnectToken(neon, actualPort);
        Logger.LogInfo($"Calling NeonService.Connect(tokenLen={token?.Length ?? -1}) -> target={neon._loopbackService.ListenAddress}:{actualPort}");
        neon.Connect(token);
        if (matcher != null)
        {
            matcher.IsMatchingWithParty = false;
            if (matcher.CurrentState != MatcherService.State.Idle)
                matcher.SetState(MatcherService.State.Idle);
        }
    }

    internal static Il2CppStructArray<byte>? GenerateHostSelfConnectToken(NeonService neon, int port)
    {
        var loopback = neon._loopbackService;
        if (loopback == null)
            return null;

        if (Math.Abs(ServerClockOffsetSeconds) < 5.0)
            return loopback.GetConnectToken(false);

        try
        {
            var tf = loopback._tokenFactory;
            var cache = neon.PlayerCache;
            if (tf != null && cache != null)
            {
                int uid = cache.UserID > 0 ? cache.UserID : 1001;
                string tok = cache.UserJWT ?? "";
                string invite = neon.PartyService?.InviteCode ?? "";
                var userData = ArmajetLoopbackService.GenerateUserDataForConnectToken(uid, tok, invite);
                var ep = new Il2CppSystem.Net.IPEndPoint(Il2CppSystem.Net.IPAddress.Loopback, port);
                var eps = new Il2CppReferenceArray<Il2CppSystem.Net.IPEndPoint>(new[] { ep });
                double serverNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ServerClockOffsetSeconds;
                return tf.GenerateConnectToken(eps, serverNow, 600, 10, (ulong)DateTimeOffset.UtcNow.Ticks, (ulong)uid, userData);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning($"Clock-adjusted loopback token generation failed, falling back to default: {ex.Message}");
        }
        return loopback.GetConnectToken(false);
    }

    internal static void SyncTokenFactoryWithLoopbackSettings(NeonService? neon)
    {
        if (neon == null || neon._isSkillzBuild)
            return;

        var settings = neon._neonSettings;
        var key = settings?.LoopbackPrivateKey;
        if (settings == null || key == null || key.Length != 32)
            return;

        ulong proto = settings.ProtocolID;
        var tf = neon._tokenFactory;
        bool updated = false;
        if (tf == null)
        {
            tf = new TokenFactory(proto, key);
            neon._tokenFactory = tf;
            updated = true;
        }
        else if (tf.protocolID != proto || !Il2CppBytesEqual(tf.privateKey, key))
        {
            tf.protocolID = proto;
            tf.privateKey = key;
            updated = true;
        }

        if (updated || !_loggedTokenFactorySync)
        {
            _loggedTokenFactorySync = true;
            var rawKey = (byte[])key;
            var hash = System.Security.Cryptography.SHA256.HashData(rawKey);
            Logger.LogInfo($"Synced NeonService.TokenFactory -> protocolID={proto}, keyLen={key.Length}, sha256={Convert.ToHexString(hash)[..12]}");
        }
    }

    private static bool Il2CppBytesEqual(Il2CppStructArray<byte>? a, Il2CppStructArray<byte>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    internal static bool JoinExternalRoomByCode(NeonService neon, MatcherService? matcher, string code, int playlistId, bool trackAutoQuickPlay)
    {
        if (matcher == null || string.IsNullOrWhiteSpace(code))
            return false;

        string normalized = code.Trim().ToUpperInvariant();
        if (trackAutoQuickPlay)
        {
            PendingAutoQuickPlayRoomCode = normalized;
            PendingAutoQuickPlayTickMs = Environment.TickCount64;
        }
        else
        {
            PendingAutoQuickPlayRoomCode = null;
        }

        matcher.IsMatchingWithParty = false;
        matcher._isOptInRematching = false;
        matcher._playlistID = playlistId;
        if (matcher.CurrentState != MatcherService.State.Idle && (int)matcher.CurrentState != 9)
            matcher.SetState(MatcherService.State.Idle);

        try { neon._requestingGameSignal?.Fire(); } catch { }
        matcher.JoinServerWithServerCode(normalized);
        Logger.LogInfo($"Joining external Radmin room {normalized} directly (playlist={playlistId}, autoQuickPlay={trackAutoQuickPlay})");
        return true;
    }

    internal static int PendingSurvivalStageId;
    private static int _lastReportedWaveStageId;
    private static int _lastReportedWaveValue;

    internal static void ResetSurvivalWaveReporting()
    {
        _lastReportedWaveStageId = 0;
        _lastReportedWaveValue = 0;
    }

    internal static void ReportSurvivalWave(ArmajetGameCore? core, int wave)
    {
        if (wave <= 0)
            return;

        int stageId = PendingSurvivalStageId;
        if (stageId <= 0)
            try { stageId = core?.Stage?.ID ?? 0; } catch { }
        if (stageId <= 0)
        {
            try { stageId = LastNeonService?.PlayerCache?.GetSurvivalStageSelection() ?? 1; } catch { stageId = 1; }
        }
        stageId = Math.Max(1, stageId);

        int uid = 0;
        try
        {
            var cache = LastNeonService?.PlayerCache;
            if (cache != null)
            {
                uid = cache.UserID;
                var stages = cache.UserData?.Stages;
                if (stages != null)
                {
                    for (int i = 0; i < stages.Length; i++)
                    {
                        var st = stages[i];
                        if (st != null && st.ID == stageId)
                        {
                            if (wave > st.HighestWave)
                                st.HighestWave = wave;
                            break;
                        }
                    }
                }
            }
        }
        catch { }

        if (_lastReportedWaveStageId == stageId && wave <= _lastReportedWaveValue)
            return;

        _lastReportedWaveStageId = stageId;
        _lastReportedWaveValue = wave;
        if (uid <= 0) uid = 1001;

        var payloadJson = JsonSerializer.Serialize(new { userId = uid, stageId, wave });
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var url = $"{ConfigData.ApiUrl.TrimEnd('/')}/revival/survival/wave";
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
                using var resp = Http.PostAsync(url, content, cts.Token).GetAwaiter().GetResult();
                Logger.LogInfo($"[SurvivalWave] Reported stage={stageId}, wave={wave}, uid={uid} -> HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"[SurvivalWave] Report failed: {ex.Message}");
            }
        });
    }

    internal static void LaunchCustomGame(
        NeonService neon,
        MatcherService? matcher,
        PartyService? party,
        CustomGameParameters customParams,
        string source)
    {
        if (ShouldSkipRapidLaunch(source))
            return;

        var sp = customParams.SessionParameters;
        byte gameMode = customParams.GameModeID > 0 ? customParams.GameModeID : (byte)2;
        PendingSurvivalStageId = gameMode == 7 ? Math.Max(1, neon.PlayerCache?.GetSurvivalStageSelection() ?? 1) : 0;
        byte mapId = customParams.MapID;
        byte maxPlayers = customParams.MaxPlayerCount > 0 ? customParams.MaxPlayerCount : (byte)8;
        bool fillBots = sp?.HasFillBots == true ? sp.FillBots : true;
        bool inPartyHost = party != null && party.IsLocalPlayerInParty && party.IsLocalPlayerHost;
        bool allowSpecs = customParams.AllowSpectators || inPartyHost || !customParams.IsPrivate;
        var dict = BuildMatchDict(0, gameMode, mapId, maxPlayers, customParams.IsPrivate, allowSpecs, fillBots, sp);

        Logger.LogInfo($"{source} -> local custom host mode={gameMode}, map={mapId}, maxPlayers={maxPlayers}, isPrivate={customParams.IsPrivate}, allowSpecs={allowSpecs}, survivalStage={PendingSurvivalStageId}");
        LaunchLocalMatch(neon, matcher, party, 0, dict, true, customParams);
    }

    /// <summary>
    /// Resolves a Survival stage ID to its authoritative MapID via DataService (e.g. stage 5 -> map 8, stage 6 -> map 5).
    /// </summary>
    internal static byte ResolveSurvivalMapId(NeonService neon, int stage)
    {
        try
        {
            var stageData = neon.DataService?.GetStage(stage);
            if (stageData != null && stageData.MapID > 0)
            {
                Logger.LogInfo($"Survival stage {stage} -> MapID {stageData.MapID}");
                return (byte)Math.Clamp(stageData.MapID, 1, 255);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning($"GetStage({stage}) lookup failed: {ex.Message}");
        }

        byte fallback = (byte)Math.Clamp(stage, 1, 255);
        Logger.LogWarning($"Survival stage {stage} missing from DataService; using fallback MapID {fallback}");
        return fallback;
    }

    /// <summary>
    /// Resolves the active versus mode ID and a valid default map ID for bot/local matches.
    /// </summary>
    private static (byte modeId, byte mapId) ResolveVersusSelection(NeonService neon)
    {
        byte selectedMode = 2;
        try
        {
            var modes = neon.PlayerCache?.GetVersusModeSelection();
            if (modes != null && modes.Count > 0)
                selectedMode = (byte)modes[0];
        }
        catch { }

        byte selectedMap = 1;
        try
        {
            var parsedMaps = neon.DataService?.GetGameMode(selectedMode)?.ParsedMapIDs;
            if (parsedMaps != null && parsedMaps.Length > 0 && parsedMaps[0] > 0)
                selectedMap = (byte)Math.Clamp(parsedMaps[0], 1, 255);
        }
        catch { }

        return (selectedMode, selectedMap);
    }

    /// <summary>
    /// Shared entry point for launching Custom (0), Survival (2), Versus (3), or Tutorial (7) locally
    /// unless an external friend room code or quick-play server should be joined via the matchmaker.
    /// </summary>
    internal static bool TryLaunchPlaylistMatch(
        NeonService? neon,
        MatcherService? matcher,
        PartyService? party,
        int playlistId,
        string source,
        bool bypassPartyWait = false)
    {
        if (neon != null) LastNeonService = neon;
        if (matcher != null) LastMatcherService = matcher;
        if (party != null) LastPartyService = party;

        if (neon == null || neon._loopbackService == null)
        {
            Logger.LogWarning($"{source} -> cannot bypass matchmaking (neon or _loopbackService is null)");
            return false;
        }

        int localUid = neon.PlayerCache?.UserID ?? 1001;

        if (party != null && party.IsLocalPlayerInParty)
        {
            var spectateId = party.SpectateableServerID;
            if (!string.IsNullOrEmpty(spectateId) && IsExternalRoomLive(spectateId, localUid))
            {
                Logger.LogInfo($"{source} -> live SpectateableServerID={spectateId}, keeping matchmaker join");
                return false;
            }
            if (!string.IsNullOrEmpty(spectateId))
            {
                Logger.LogInfo($"{source} -> ignoring stale/local SpectateableServerID={spectateId}");
            }
            if (!party.IsLocalPlayerHost)
            {
                Logger.LogInfo($"{source} -> party member (non-host) keeping Ready/auto-join flow");
                return false;
            }
            if (!bypassPartyWait && !AreAllOtherPartyMembersReady(party))
            {
                Logger.LogInfo($"{source} -> party host waiting for party members to Ready first");
                return false;
            }
        }

        if (playlistId == 0)
        {
            var cg = neon.PlayerCache != null ? neon.PlayerCache.GetCustomGameModeSelection() : new CustomGameParameters();
            if (!string.IsNullOrEmpty(cg?.ServerCode))
            {
                Logger.LogInfo($"{source} -> ServerCode={cg.ServerCode}, keeping matchmaker join");
                return false;
            }

            LaunchCustomGame(neon, matcher, party, cg ?? new CustomGameParameters(), source);
            return true;
        }

        if (!bypassPartyWait && ShouldSkipRapidLaunch(source))
            return true;

        bool inParty = party != null && party.IsLocalPlayerInParty;
        bool inPartyHost = inParty && party!.IsLocalPlayerHost;
        int resolvedPlaylist = playlistId > 0 ? playlistId : 3;

        if (!inParty && (resolvedPlaylist == 2 || resolvedPlaylist == 3) && matcher != null)
        {
            var joinCode = FindExternalJoinableRoomCode(localUid, resolvedPlaylist);
            if (!string.IsNullOrEmpty(joinCode) && JoinExternalRoomByCode(neon, matcher, joinCode, resolvedPlaylist, trackAutoQuickPlay: true))
                return true;
        }

        PendingAutoQuickPlayRoomCode = null;
        bool registerRoom = resolvedPlaylist != 7;
        byte selectedMode;
        byte selectedMap;
        bool fillBots = true;

        if (resolvedPlaylist == 2)
        {
            selectedMode = 7;
            int stage = neon.PlayerCache?.GetSurvivalStageSelection() ?? 1;
            PendingSurvivalStageId = Math.Max(1, stage);
            selectedMap = ResolveSurvivalMapId(neon, stage);
            fillBots = false;
        }
        else if (resolvedPlaylist == 7)
        {
            selectedMode = 6;
            PendingSurvivalStageId = 0;
            selectedMap = 7;
            fillBots = false;
        }
        else
        {
            PendingSurvivalStageId = 0;
            (selectedMode, selectedMap) = ResolveVersusSelection(neon);
            fillBots = true;
        }

        var dict = BuildMatchDict(resolvedPlaylist, selectedMode, selectedMap, 8, false, registerRoom, fillBots);
        var hostParams = new CustomGameParameters
        {
            GameModeID = selectedMode,
            MapID = selectedMap,
            MaxPlayerCount = 8,
            IsPrivate = false,
            AllowSpectators = registerRoom
        };

        Logger.LogInfo($"{source} -> instant local bot match (playlist={resolvedPlaylist}, mode={selectedMode}, map={selectedMap}, fillBots={fillBots}, uid={localUid}, partyHost={inPartyHost}, registerRoom={registerRoom})");
        LaunchLocalMatch(neon, matcher, party, resolvedPlaylist, dict, registerRoom, hostParams);
        return true;
    }
}

internal sealed class RevivalConfig
{
    public string ApiUrl { get; set; } = "http://127.0.0.1:5050/";
    public string HostPublicIp { get; set; } = "127.0.0.1";
    public int UdpPort { get; set; } = 7777;
    public string RoomCode { get; set; } = "AUTO";
    public string InputMode { get; set; } = "AUTO";

    public static string NormalizeInputMode(string? raw)
    {
        var v = (raw ?? string.Empty).Trim().ToUpperInvariant();
        if (v is "KEYBOARD" or "KB" or "KBM" or "STANDALONE")
            return "KEYBOARD";
        if (v is "GAMEPAD" or "CONTROLLER" or "PAD")
            return "GAMEPAD";
        return "AUTO";
    }

    public static RevivalConfig LoadOrCreate(string path)
    {
        var cfg = new RevivalConfig { HostPublicIp = DetectBestLanIp() };
        if (!File.Exists(path))
        {
            File.WriteAllText(path,
                $"# Armajet Revival Server Config\r\n" +
                $"# HOST: keep ApiUrl=http://127.0.0.1:5050/ and HostPublicIp=AUTO (or your VPN/LAN IP)\r\n" +
                $"# NORMAL PLAYER (CLIENT): set ApiUrl=http://YOUR_HOST_IP:5050/\r\n" +
                $"ApiUrl={cfg.ApiUrl}\r\n" +
                $"HostPublicIp=AUTO\r\n" +
                $"UdpPort={cfg.UdpPort}\r\n" +
                $"RoomCode={cfg.RoomCode}\r\n" +
                $"InputMode={cfg.InputMode}\r\n");
            return cfg;
        }

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var k = line[..eq].Trim();
            var v = line[(eq + 1)..].Trim();
            if (k.Equals("ApiUrl", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v))
                cfg.ApiUrl = v.EndsWith('/') ? v : v + "/";
            else if (k.Equals("HostPublicIp", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v))
            {
                if (v.Equals("AUTO", StringComparison.OrdinalIgnoreCase))
                    cfg.HostPublicIp = DetectBestLanIp();
                else if (IPAddress.TryParse(v, out _))
                    cfg.HostPublicIp = v;
                else
                    Plugin.Logger.LogWarning($"Ignoring invalid HostPublicIp '{v}', using detected LAN/VPN IP '{cfg.HostPublicIp}'.");
            }
            else if (k.Equals("UdpPort", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out int port) && port > 0)
                cfg.UdpPort = port;
            else if (k.Equals("RoomCode", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v))
                cfg.RoomCode = v.ToUpperInvariant();
            else if (k.Equals("InputMode", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v))
                cfg.InputMode = NormalizeInputMode(v);
            else if (k.Equals("ForceKeyboardMouse", StringComparison.OrdinalIgnoreCase) &&
                     (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1"))
                cfg.InputMode = "KEYBOARD";
        }
        return cfg;
    }

    private static bool IsVirtualHypervisorAdapter(string name, string description)
    {
        foreach (var token in new[] { "vEthernet", "WSL", "Hyper-V", "VirtualBox", "VMware", "Docker", "Loopback", "Bluetooth", "Npcap", "Virtual Adapter" })
        {
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                description.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsTailscaleIp(IPAddress addr)
    {
        var b = addr.GetAddressBytes();
        return b.Length == 4 && b[0] == 100 && (b[1] & 0xC0) == 64;
    }

    private static string DetectBestLanIp()
    {
        string? vpnBest = null;
        string? physWithGateway = null;
        string? nonVirtualOther = null;
        string? lastFallback = null;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var props = ni.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Count > 0;
                bool isVirtualHypervisor = IsVirtualHypervisorAdapter(ni.Name, ni.Description);
                bool isPhysical = ni.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211;

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address)) continue;
                    var ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;

                    if (ip.StartsWith("26.", StringComparison.Ordinal) ||
                        ni.Name.Contains("Radmin", StringComparison.OrdinalIgnoreCase) ||
                        ni.Description.Contains("Radmin", StringComparison.OrdinalIgnoreCase))
                        return ip;

                    if (vpnBest == null && (
                        ni.Name.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
                        ni.Description.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
                        ni.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                        IsTailscaleIp(ua.Address) ||
                        ip.StartsWith("25.", StringComparison.Ordinal) ||
                        ni.Name.Contains("Hamachi", StringComparison.OrdinalIgnoreCase) ||
                        ni.Name.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
                        ni.Name.Contains("OpenVPN", StringComparison.OrdinalIgnoreCase) ||
                        ni.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase)))
                    {
                        vpnBest = ip;
                    }
                    else if (!isVirtualHypervisor)
                    {
                        if (isPhysical && hasGateway && physWithGateway == null)
                            physWithGateway = ip;
                        else
                            nonVirtualOther ??= ip;
                    }
                    lastFallback ??= ip;
                }
            }
        }
        catch { }
        return vpnBest ?? physWithGateway ?? nonVirtualOther ?? lastFallback ?? "127.0.0.1";
    }
}

internal static class Patches
{
    [HarmonyPatch(typeof(APIService), nameof(APIService.ReloadSettings))]
    [HarmonyPrefix]
    private static void ReloadSettingsPrefix(APIService __instance)
    {
        if (__instance._settings != null)
        {
            var baseUrl = Plugin.ConfigData.ApiUrl.TrimEnd('/');
            __instance._settings.APIURL = baseUrl;
            __instance._settings.OverrideCDNURL = baseUrl + "/cdn/";
        }
    }

    [HarmonyPatch(typeof(APIService), nameof(APIService.GetFullURL))]
    [HarmonyPrefix]
    private static void GetFullUrlPrefix(APIService __instance)
    {
        var baseUrl = Plugin.ConfigData.ApiUrl.TrimEnd('/');
        if (__instance._url != baseUrl && __instance._settings != null)
        {
            __instance._settings.APIURL = baseUrl;
            __instance._settings.OverrideCDNURL = baseUrl + "/cdn/";
            __instance.ReloadSettings();
        }
    }

    private static int _bootCount;

    [HarmonyPatch(typeof(BootLoader), nameof(BootLoader.StartBootSequence))]
    [HarmonyPrefix]
    private static void StartBootSequencePrefix(BootLoader __instance)
    {
        var baseUrl = Plugin.ConfigData.ApiUrl.TrimEnd('/');
        if (__instance._buildSettings?.APISettings != null)
        {
            __instance._buildSettings.APISettings.APIURL = baseUrl;
            __instance._buildSettings.APISettings.OverrideCDNURL = baseUrl + "/cdn/";
        }
        Patches.ForceVerifierNetVerified(__instance._verifier);
        int count = Interlocked.Increment(ref _bootCount);
        Plugin.Logger.LogInfo($"BootLoader.StartBootSequence #{count} -> APIURL={baseUrl}, CDN={baseUrl}/cdn/");
        if (count > 1)
        {
            Plugin.Logger.LogWarning($"BootLoader.StartBootSequence re-entered! Stack:\n{Environment.StackTrace}");
        }
    }

    [HarmonyPatch(typeof(Neon.Core.Server.GameServer), nameof(Neon.Core.Server.GameServer.Start))]
    [HarmonyPrefix]
    private static void GameServerStartPrefix(Neon.Core.Server.GameServer __instance)
    {
        if (__instance == null)
            return;

        if (__instance._remoteClients == null || __instance._remoteClients.Length < 8)
        {
            __instance._remoteClients = new Il2CppReferenceArray<Neon.Core.Server.IServerClient>(8);
            Plugin.Logger.LogInfo("GameServer.Start -> expanded _remoteClients capacity to 8");
        }
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Server), nameof(NetcodeIO.NET.Server.Start), typeof(bool))]
    [HarmonyPrefix]
    private static void NetcodeServerStartPrefix(NetcodeIO.NET.Server __instance)
    {
        if (__instance.maxSlots < 8)
        {
            __instance.maxSlots = 8;
            __instance.clientSlots = new Il2CppReferenceArray<NetcodeIO.NET.RemoteClient>(8);
            __instance.maxConnectTokenEntries = 64;
            __instance.connectTokenHistory = new Il2CppReferenceArray<NetcodeIO.NET.Server.usedConnectToken>(64);
            __instance.InitConnectTokenHistory();
            __instance.encryptionManager = new NetcodeIO.NET.EncryptionManager(8);
            Plugin.Logger.LogInfo("NetcodeIO.NET.Server.Start -> expanded server capacity from 1 to 8 slots");
        }

        int port = Plugin.ConfigData.UdpPort;
        __instance.listenEndpoint = new Il2CppSystem.Net.IPEndPoint(Il2CppSystem.Net.IPAddress.Any, port);
        __instance.portMin = port;
        __instance.portMax = port + 20;
        Plugin.Logger.LogInfo($"NetcodeIO.NET.Server.Start -> binding 0.0.0.0:{port}..{port + 20} (maxSlots={__instance.maxSlots}, public={Plugin.ConfigData.HostPublicIp}:{port})");
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Server), "Log", typeof(string), typeof(NetcodeLogLevel))]
    [HarmonyPrefix]
    private static void NetcodeServerLogPrefix(string log, NetcodeLogLevel logLevel)
    {
        if (logLevel <= NetcodeLogLevel.Info && !string.IsNullOrEmpty(log))
            Plugin.Logger.LogInfo($"[NetcodeServer:{logLevel}] {log}");
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Server), "Log", typeof(string), typeof(NetcodeLogLevel), typeof(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Il2CppSystem.Object>))]
    [HarmonyPrefix]
    private static void NetcodeServerLogArgsRefPrefix(string log, NetcodeLogLevel logLevel, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Il2CppSystem.Object> args)
    {
        if (logLevel > NetcodeLogLevel.Info || string.IsNullOrEmpty(log)) return;
        string msg = log;
        try
        {
            if (args != null && args.Length > 0)
            {
                var managed = new object?[args.Length];
                for (int i = 0; i < args.Length; i++)
                    managed[i] = args[i]?.ToString();
                msg = string.Format(log, managed);
            }
        }
        catch { }
        Plugin.Logger.LogInfo($"[NetcodeServer:{logLevel}] {msg}");
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Server), "DisconnectClient", typeof(NetcodeIO.NET.RemoteClient), typeof(string))]
    [HarmonyPrefix]
    private static void NetcodeServerDisconnectClientPrefix(NetcodeIO.NET.RemoteClient client, string reason)
    {
        try
        {
            Plugin.Logger.LogWarning($"[NetcodeServer] DisconnectClient(slot={client?.ClientIndex}, id={client?.ClientID}, ep={client?.RemoteEndpoint}, connected={client?.Connected}, reason='{reason ?? ""}')\n{Environment.StackTrace}");
        }
        catch { }
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Client), "Log", typeof(string))]
    [HarmonyPrefix]
    private static void NetcodeClientLogPrefix(string message)
    {
        if (!string.IsNullOrEmpty(message))
            Plugin.Logger.LogInfo($"[NetcodeClient] {message}");
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Client), "Disconnect", typeof(NetcodeIO.NET.ClientState))]
    [HarmonyPrefix]
    private static void NetcodeClientDisconnectStatePrefix(NetcodeIO.NET.Client __instance, NetcodeIO.NET.ClientState disconnectState)
    {
        try
        {
            Plugin.Logger.LogWarning($"[NetcodeClient] Disconnect(target={disconnectState}, current={__instance?.State}, ep={__instance?.CurrentServerEndpoint}, cause='{__instance?.DisconnectCause ?? ""}')\n{Environment.StackTrace}");
        }
        catch { }
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Client), "StartReconnection")]
    [HarmonyPrefix]
    private static void NetcodeClientStartReconnectionPrefix(NetcodeIO.NET.Client __instance)
    {
        try
        {
            Plugin.Logger.LogWarning($"[NetcodeClient] StartReconnection(state={__instance?.State}, ep={__instance?.CurrentServerEndpoint})\n{Environment.StackTrace}");
        }
        catch { }
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Client), "CreateSocket", typeof(Il2CppSystem.Net.EndPoint))]
    [HarmonyPostfix]
    private static void NetcodeClientCreateSocketPostfix(NetcodeIO.NET.Client __instance, Il2CppSystem.Net.EndPoint endpoint)
    {
        try
        {
            int port = -1;
            try { port = __instance?.Port ?? -1; } catch { }
            Plugin.Logger.LogInfo($"[NetcodeClient] CreateSocket(ep={endpoint}, boundPort={port})");
        }
        catch { }
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Utils.IO.UDPSocketContext), "CreateNewSocketObj")]
    [HarmonyPostfix]
    private static void UdpSocketCreateNewPostfix(NetcodeIO.NET.Utils.IO.UDPSocketContext __instance, Il2CppSystem.Net.Sockets.Socket __result)
    {
        if (__result == null) return;
        try
        {
            // Disable Windows SIO_UDP_CONNRESET (-1744830452) so ICMP Port Unreachable doesn't poison UDP socket
            const int SIO_UDP_CONNRESET = -1744830452;
            var falseBytes = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<byte>(4);
            falseBytes[0] = 0; falseBytes[1] = 0; falseBytes[2] = 0; falseBytes[3] = 0;
            try { __result.IOControl(SIO_UDP_CONNRESET, falseBytes, null); } catch (Exception ex) { Plugin.Logger.LogWarning($"[UDP] IOControl(SIO_UDP_CONNRESET) failed: {ex.Message}"); }

            bool isIpv4 = __result.AddressFamily == Il2CppSystem.Net.Sockets.AddressFamily.InterNetwork;
            if (isIpv4)
            {
                try { __result.DontFragment = false; } catch { }
            }
            Plugin.Logger.LogInfo($"[UDP] CreateNewSocketObj(af={__instance?.addressFamily}, actualAf={__result.AddressFamily}, isOpen={__instance?.IsOpen}, lastBound={__instance?.lastBoundEndpoint})");
        }
        catch { }
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Utils.IO.UDPSocketContext), "CreateSocket")]
    [HarmonyPrefix]
    private static void UdpSocketCreateSocketPrefix(NetcodeIO.NET.Utils.IO.UDPSocketContext __instance)
    {
        try
        {
            if (__instance != null && __instance.IsOpen)
            {
                Plugin.Logger.LogWarning($"[UDP] CreateSocket RECREATING open socket! boundPort={__instance.BoundPort}, lastBound={__instance.lastBoundEndpoint}");
            }
        }
        catch { }
    }

    [HarmonyPatch(typeof(Il2CppSystem.Console), "WriteLine", typeof(string))]
    [HarmonyPrefix]
    private static void Il2CppConsoleWriteLinePrefix(string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (value.Contains("socket", StringComparison.OrdinalIgnoreCase)
            || value.Contains("SendTo", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Server", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Client", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Recreating", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Failed", StringComparison.OrdinalIgnoreCase)
            || value.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Exception", StringComparison.OrdinalIgnoreCase))
        {
            Plugin.Logger.LogInfo($"[Il2CppConsole] {value}");
        }
    }

    [HarmonyPatch(typeof(NeonService), nameof(NeonService.Initialize))]
    [HarmonyPostfix]
    private static void NeonServiceInitPostfix(NeonService __instance)
    {
        Plugin.SyncTokenFactoryWithLoopbackSettings(__instance);
    }

    [HarmonyPatch(typeof(NeonService), nameof(NeonService.Connect), typeof(Il2CppReferenceArray<Il2CppSystem.Net.IPEndPoint>))]
    [HarmonyPrefix]
    private static void NeonServiceConnectEndpointsPrefix(NeonService __instance, Il2CppReferenceArray<Il2CppSystem.Net.IPEndPoint>? ipEndPoints)
    {
        Plugin.SyncTokenFactoryWithLoopbackSettings(__instance);
        try
        {
            if (ipEndPoints != null && ipEndPoints.Length > 0)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < ipEndPoints.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(ipEndPoints[i]?.ToString() ?? "<null>");
                }
                Plugin.Logger.LogInfo($"NeonService.Connect(IPEndPoint[]) -> targets=[{sb}], Proto={__instance?._tokenFactory?.protocolID}");
            }
        }
        catch { }
    }

    [HarmonyPatch(typeof(ClientAPIService), "OnAuthenticationReceived", typeof(Source.Core.WebServices.Responses.Game.AccountAccessResponse))]
    [HarmonyPostfix]
    private static void ClientApiOnAuthReceivedPostfix(Source.Core.WebServices.Responses.Game.AccountAccessResponse? response)
    {
        try
        {
            long serverTs = response?.Data?.CurrentTime ?? 0;
            if (serverTs > 1_000_000_000L)
            {
                double localTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Plugin.ServerClockOffsetSeconds = serverTs - localTs;
                if (Math.Abs(Plugin.ServerClockOffsetSeconds) >= 5.0)
                    Plugin.Logger.LogWarning($"Clock offset vs API server detected: {Plugin.ServerClockOffsetSeconds:F1}s (compensating Netcode tokens/server tick)");
            }
        }
        catch { }
    }

    [HarmonyPatch(typeof(ServerTime), nameof(ServerTime.TryGetServerTime), new[] { typeof(long) }, new[] { ArgumentType.Out })]
    [HarmonyPostfix]
    private static void TryGetServerTimePostfix(ref long unixTime, ref bool __result)
    {
        if (!__result || unixTime < 1_000_000_000L)
        {
            unixTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (long)Math.Round(Plugin.ServerClockOffsetSeconds);
            __result = true;
        }
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Server), nameof(NetcodeIO.NET.Server.Start), typeof(bool))]
    [HarmonyPostfix]
    private static void NetcodeServerStartPostfix(NetcodeIO.NET.Server __instance)
    {
        try
        {
            Plugin.Logger.LogInfo($"NetcodeIO.NET.Server.Start done -> isRunning={__instance.isRunning}, Port={__instance.Port}, ep={__instance.listenEndpoint}");
        }
        catch { }
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Server), nameof(NetcodeIO.NET.Server.Stop))]
    [HarmonyPostfix]
    private static void NetcodeServerStopPostfix(NetcodeIO.NET.Server __instance)
    {
        try
        {
            var udp = __instance?.listenSocket?.TryCast<UDPSocketContext>();
            if (udp?.internalSocket != null)
            {
                try { udp.internalSocket.Close(0); } catch { }
                try { udp.internalSocket.Dispose(); } catch { }
                udp.internalSocket = null;
                Plugin.Logger.LogInfo("NetcodeIO.NET.Server.Stop -> closed UDP socket handle immediately");
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"NetcodeServerStopPostfix: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Client), nameof(NetcodeIO.NET.Client.Connect), typeof(Il2CppStructArray<byte>), typeof(bool))]
    [HarmonyPostfix]
    private static void NetcodeClientConnectPostfix(NetcodeIO.NET.Client __instance, Il2CppStructArray<byte> connectToken, bool autoTick)
    {
        try
        {
            Plugin.Logger.LogInfo($"NetcodeIO.NET.Client.Connect done -> state={__instance.State}, ep={__instance.CurrentServerEndpoint}, cause={__instance.DisconnectCause}, tokenLen={connectToken?.Length ?? -1}, autoTick={autoTick}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"NetcodeClientConnectPostfix: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(Neon.Core.Client.GameClient), nameof(Neon.Core.Client.GameClient.Connect), typeof(Il2CppStructArray<byte>))]
    [HarmonyPostfix]
    private static void GameClientConnectPostfix(Neon.Core.Client.GameClient __instance, Il2CppStructArray<byte> connectToken)
    {
        try
        {
            Plugin.Logger.LogInfo($"GameClient.Connect done -> status={__instance.Status}, netcodeState={__instance._client?.State}, ep={__instance._client?.CurrentServerEndpoint}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"GameClientConnectPostfix: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(NeonService), nameof(NeonService.OnConnectedToServer))]
    [HarmonyPrefix]
    private static void NeonOnConnectedPrefix()
    {
        Plugin.PendingAutoQuickPlayRoomCode = null;
        Plugin.LastJoinAttemptRoomCode = null;
        Plugin.Logger.LogInfo("NeonService.OnConnectedToServer fired!");
    }

    [HarmonyPatch(typeof(NeonService), nameof(NeonService.OnConnectionFailed), typeof(Neon.Core.Client.ConnectionStatus), typeof(string))]
    [HarmonyPrefix]
    private static void NeonOnConnectionFailedPrefix(Neon.Core.Client.ConnectionStatus status, string message)
    {
        Plugin.Logger.LogWarning($"NeonService.OnConnectionFailed(status={status}, message={message})");
        var pendingCode = Plugin.PendingAutoQuickPlayRoomCode;
        var lastCode = Plugin.LastJoinAttemptRoomCode;
        Plugin.LastJoinAttemptRoomCode = null;

        if (!string.IsNullOrEmpty(pendingCode) && (Environment.TickCount64 - Plugin.PendingAutoQuickPlayTickMs) < 25000)
        {
            Plugin.PendingAutoQuickPlayRoomCode = null;
            Plugin.MarkExternalRoomFailed(pendingCode);
            Plugin.Logger.LogWarning($"QuickPlay auto-join to {pendingCode} failed ({message}); cooling down locally so next Play starts local bots without removing host room.");
        }
        else if (!string.IsNullOrEmpty(lastCode))
        {
            Plugin.MarkExternalRoomFailed(lastCode, 15000);
        }

        try
        {
            if (Plugin.LastMatcherService != null)
            {
                Plugin.LastMatcherService.IsMatchingWithParty = false;
                if (Plugin.LastMatcherService.CurrentState != MatcherService.State.Idle)
                    Plugin.LastMatcherService.SetState(MatcherService.State.Idle);
            }
            if (Plugin.LastPartyService != null && Plugin.LastPartyService.IsLocalPlayerInParty)
                Plugin.LastPartyService.SetGameServerPings(null);
        }
        catch { }
    }

    [HarmonyPatch(typeof(NeonService), nameof(NeonService.OnDisconnected), typeof(Neon.Core.Client.ConnectionStatus), typeof(string))]
    [HarmonyPrefix]
    private static void NeonOnDisconnectedPrefix(Neon.Core.Client.ConnectionStatus status, string message)
    {
        Plugin.Logger.LogWarning($"NeonService.OnDisconnected(status={status}, message={message})");
    }

    [HarmonyPatch(typeof(ArmajetGame.Server.ArmajetServer), nameof(ArmajetGame.Server.ArmajetServer.ServerOnApproveClient))]
    [HarmonyPrefix]
    private static bool ArmajetServerApprovePrefix(ArmajetGame.Server.ArmajetServer __instance, Neon.Core.Server.ServerClientApproval approval)
    {
        try
        {
            var baseUrl = Plugin.ConfigData.ApiUrl.TrimEnd('/');
            var api = __instance?._apiService?.TryCast<APIService>();
            if (api != null && api._url != baseUrl && api._settings != null)
            {
                api._settings.APIURL = baseUrl;
                api._settings.OverrideCDNURL = baseUrl + "/cdn/";
                api.ReloadSettings();
            }

            int uid = 1001;
            string? partyId = null;
            int userDataLen = approval?.Client?.UserData?.Length ?? -1;

            if (approval != null)
            {
                approval.Suspend();
                var reader = approval.GetUserDataSimpleReader();
                if (reader != null)
                {
                    uid = reader.ReadInt32();
                    if (!__instance!.IsSkillzServer)
                    {
                        try
                        {
                            int tokLen = reader.ReadInt32();
                            if (tokLen > 0 && tokLen < 16384)
                                _ = reader.ReadBytes(tokLen);
                            int partyLen = reader.ReadInt32();
                            if (partyLen > 0 && partyLen < 4096)
                                partyId = Encoding.UTF8.GetString(reader.ReadBytes(partyLen));
                        }
                        catch { }
                    }
                }
            }

            if (uid <= 0)
                uid = 1001;

            Plugin.Logger.LogInfo($"ArmajetServer.ServerOnApproveClient -> offline={__instance?.IsOfflineMode}, running={__instance?.IsRunning}, uid={uid}, userDataLen={userDataLen}, partyId={partyId ?? "<none>"}");

            if (__instance != null && approval != null)
            {
                var userData = Plugin.FetchOrBuildServerUserData(uid, partyId);
                __instance.ApproveForAnyRoom(approval, userData, true, uid);
                Plugin.Logger.LogInfo($"ArmajetServer.ApproveForAnyRoom done -> state={approval.ApprovalState}, deny={approval.DenyReason ?? "<none>"}, clientApproved={approval.Client?.Approved}");
                return false;
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"ArmajetServerApprovePrefix error: {ex}");
        }
        return true;
    }

    private static void SanitizePlayerLoadouts(PlayerCache? cache)
    {
        try
        {
            var loadouts = cache?.UserData?.Loadouts;
            if (loadouts == null)
                return;
            for (int i = 0; i < loadouts.Length; i++)
            {
                var lo = loadouts[i];
                if (lo == null) continue;
                if (lo.PrimaryID <= 0) lo.PrimaryID = 1;
                if (lo.SecondaryID <= 0) lo.SecondaryID = 21;
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"SanitizePlayerLoadouts error: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(ArmoryMenu), nameof(ArmoryMenu.SetUILoadout), typeof(int))]
    [HarmonyPrefix]
    private static void ArmorySetUILoadoutPrefix(ArmoryMenu __instance)
    {
        SanitizePlayerLoadouts(__instance?.PlayerCache);
    }

    [HarmonyPatch(typeof(ArmoryMenu), nameof(ArmoryMenu.SetUILoadout), typeof(int))]
    [HarmonyFinalizer]
    private static Exception? ArmorySetUILoadoutFinalizer(Exception? __exception) =>
        GuardMenuException("ArmoryMenu.SetUILoadout", __exception);

    [HarmonyPatch(typeof(ArmoryMenu), nameof(ArmoryMenu.RefreshAlerts), typeof(AlertType))]
    [HarmonyPrefix]
    private static void ArmoryRefreshAlertsPrefix(ArmoryMenu __instance)
    {
        SanitizePlayerLoadouts(__instance?.PlayerCache);
    }

    private static readonly HashSet<int> LoggedMissingAvatarTypes = new();
    private static readonly HashSet<int> LoggedMissingAvatars = new();

    private static Exception? GuardMenuException(string hookName, Exception? __exception)
    {
        if (__exception != null)
            Plugin.Logger.LogWarning($"{hookName} exception guarded: {__exception.GetType().Name}: {__exception.Message}");
        return null;
    }

    [HarmonyPatch(typeof(ArmoryMenu), nameof(ArmoryMenu.RefreshAlerts), typeof(AlertType))]
    [HarmonyFinalizer]
    private static Exception? ArmoryRefreshAlertsFinalizer(Exception? __exception) =>
        GuardMenuException("ArmoryMenu.RefreshAlerts", __exception);

    [HarmonyPatch(typeof(ArmoryMenu), "OnMenuTransitionOut")]
    [HarmonyFinalizer]
    private static Exception? ArmoryOnMenuTransitionOutFinalizer(ArmoryMenu __instance, Exception? __exception)
    {
        if (__exception != null)
        {
            int avId = __instance?.PlayerCache?.UserData?.Profile?.AvatarID ?? -1;
            int jetId = __instance?.PlayerCache?.UserData?.Profile?.JetID ?? -1;
            Plugin.Logger.LogWarning($"ArmoryMenu.OnMenuTransitionOut exception guarded (avatar={avId}, jet={jetId}): {__exception.GetType().Name}: {__exception.Message}");
        }
        return null;
    }

    [HarmonyPatch(typeof(ArmoryMenu), "OnMenuActive")]
    [HarmonyFinalizer]
    private static Exception? ArmoryOnMenuActiveFinalizer(Exception? __exception) =>
        GuardMenuException("ArmoryMenu.OnMenuActive", __exception);

    [HarmonyPatch(typeof(ArmoryMenu), "OnMenuDeactivated")]
    [HarmonyFinalizer]
    private static Exception? ArmoryOnMenuDeactivatedFinalizer(Exception? __exception) =>
        GuardMenuException("ArmoryMenu.OnMenuDeactivated", __exception);

    [HarmonyPatch(typeof(ArmoryPilotMenu), "OnMenuTransitionOut")]
    [HarmonyFinalizer]
    private static Exception? ArmoryPilotOnMenuTransitionOutFinalizer(Exception? __exception) =>
        GuardMenuException("ArmoryPilotMenu.OnMenuTransitionOut", __exception);

    [HarmonyPatch(typeof(VisualDataService), nameof(VisualDataService.GetAvatarType), typeof(int))]
    [HarmonyPostfix]
    private static void VisualGetAvatarTypePostfix(VisualDataService __instance, int __0, ref AvatarTypeVisualData? __result)
    {
        if (__result != null || __0 == 1 || __instance == null)
            return;

        if (LoggedMissingAvatarTypes.Add(__0))
            Plugin.Logger.LogWarning($"VisualDataService.GetAvatarType({__0}) returned null; falling back to id=1");
        __result = __instance.GetAvatarType(1);
    }

    [HarmonyPatch(typeof(VisualDataService), nameof(VisualDataService.GetAvatar), typeof(int))]
    [HarmonyPostfix]
    private static void VisualGetAvatarPostfix(VisualDataService __instance, int __0, ref AvatarVisualData? __result)
    {
        if (__result != null || __0 == 1 || __instance == null)
            return;

        if (LoggedMissingAvatars.Add(__0))
            Plugin.Logger.LogWarning($"VisualDataService.GetAvatar({__0}) returned null; falling back to id=1");
        __result = __instance.GetAvatar(1);
    }

    private static readonly HashSet<int> LoggedMissingDataAvatars = new();

    [HarmonyPatch(typeof(DataService), nameof(DataService.GetAvatar), typeof(int))]
    [HarmonyPostfix]
    private static void DataGetAvatarPostfix(DataService __instance, int __0, ref Source.Core.WebServices.Data.Avatar? __result)
    {
        if (__result != null || __0 == 1 || __instance == null)
            return;

        if (LoggedMissingDataAvatars.Add(__0))
            Plugin.Logger.LogWarning($"DataService.GetAvatar({__0}) returned null; falling back to id=1");
        __result = __instance.GetAvatar(1);
    }

    [HarmonyPatch(typeof(PlayerCache), nameof(PlayerCache.ProcessInventoryUpdates))]
    [HarmonyPrefix]
    private static void ProcessInventoryUpdatesPrefix(Il2CppReferenceArray<InventoryUpdate>? updates)
    {
        if (updates == null)
            return;

        for (int i = 0; i < updates.Length; i++)
        {
            var u = updates[i];
            if (u.Path == null)
                continue;
            if ((u.Path.EndsWith("_id", StringComparison.OrdinalIgnoreCase)) && u.Amount == null)
            {
                Plugin.Logger.LogWarning($"Guarding null InventoryUpdate for {u.Path} -> clamping to 1");
                u.Amount = new Il2CppSystem.Int32 { m_value = 1 }.BoxIl2CppObject();
                updates[i] = u;
            }
        }
    }

    [HarmonyPatch(typeof(VisualDataService), nameof(VisualDataService.LoadAvatarIcon), typeof(AvatarTypeVisualData), typeof(AssetLoadedHandler<Sprite>))]
    [HarmonyPrefix]
    private static bool LoadAvatarIconPrefix(AvatarTypeVisualData? __0)
    {
        return __0 != null;
    }

    [HarmonyPatch(typeof(VisualDataService), nameof(VisualDataService.ReleaseAvatarIcon), typeof(AvatarTypeVisualData), typeof(Sprite))]
    [HarmonyPrefix]
    private static bool ReleaseAvatarTypeIconPrefix(AvatarTypeVisualData? __0, Sprite? __1)
    {
        return __0 != null && __1 != null;
    }

    [HarmonyPatch(typeof(VisualDataService), nameof(VisualDataService.ReleaseAvatarIcon), typeof(AvatarVisualData), typeof(Sprite))]
    [HarmonyPrefix]
    private static bool ReleaseAvatarIconPrefix(AvatarVisualData? __0, Sprite? __1)
    {
        return __0 != null && __1 != null;
    }

    [HarmonyPatch(typeof(VisualDataService), nameof(VisualDataService.ReleaseAvatarJetTrailIcon), typeof(JetTrailVisualData), typeof(Sprite))]
    [HarmonyPrefix]
    private static bool ReleaseJetTrailIconPrefix(JetTrailVisualData? __0, Sprite? __1)
    {
        return __0 != null && __1 != null;
    }

    [HarmonyPatch(typeof(Neon.Core.Server.GameServer), nameof(Neon.Core.Server.GameServer.EndpointTick))]
    [HarmonyFinalizer]
    private static Exception? GameServerEndpointTickFinalizer(Exception? __exception)
    {
        if (__exception != null)
            Plugin.Logger.LogError($"GameServer.EndpointTick exception: {__exception}");
        return __exception;
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Server), nameof(NetcodeIO.NET.Server.Tick), typeof(double))]
    [HarmonyPrefix]
    private static void NetcodeServerTickPrefix(ref double time)
    {
        if (Math.Abs(Plugin.ServerClockOffsetSeconds) >= 5.0)
            time += Plugin.ServerClockOffsetSeconds;
    }

    [HarmonyPatch(typeof(NetcodeIO.NET.Server), nameof(NetcodeIO.NET.Server.Tick), typeof(double))]
    [HarmonyFinalizer]
    private static Exception? NetcodeServerTickFinalizer(Exception? __exception)
    {
        if (__exception != null)
            Plugin.Logger.LogError($"NetcodeIO.NET.Server.Tick exception: {__exception}");
        return __exception;
    }

    [HarmonyPatch(typeof(MiscUtils), nameof(MiscUtils.CompareEndpoint))]
    [HarmonyPrefix]
    private static bool CompareEndpointPrefix(Il2CppSystem.Net.IPEndPoint lhs, int port, ref bool __result)
    {
        __result = lhs != null && lhs.Port == port;
        return false;
    }

    [HarmonyPatch(typeof(HomeActionView), nameof(HomeActionView.OnPlayPressed))]
    [HarmonyPrefix]
    private static void OnPlayPressedPrefix(HomeActionView __instance)
    {
        int sel = -1;
        bool offline = false;
        try
        {
            sel = __instance.PlayerCache?.GetPlaylistSelection() ?? -1;
            offline = __instance.UserSettingsData?.OfflineMode ?? false;
        }
        catch { }
        Plugin.Logger.LogInfo($"HomeActionView.OnPlayPressed (playlist={sel}, offlineMode={offline})");
    }

    [HarmonyPatch(typeof(HomeActionView), nameof(HomeActionView.OnPlayModePressed))]
    [HarmonyPrefix]
    private static void OnPlayModePressedPrefix()
    {
        Plugin.Logger.LogInfo("HomeActionView.OnPlayModePressed -> opening PlayMode selection");
    }

    [ThreadStatic]
    private static int _matcherSetStateDepth;

    [HarmonyPatch(typeof(HomeActionView), nameof(HomeActionView.DoMatchmaking), typeof(int))]
    [HarmonyPrefix]
    private static bool DoMatchmakingPrefix(HomeActionView __instance, int playlistID)
    {
        if (__instance == null)
            return true;

        var party = __instance.PartyService;
        if (party != null) Plugin.LastPartyService = party;
        if (__instance.MatcherService != null) Plugin.LastMatcherService = __instance.MatcherService;
        var neon = __instance.NeonService?.TryCast<NeonService>();
        if (neon != null) Plugin.LastNeonService = neon;

        int localUid = __instance.PlayerCache?.UserID ?? neon?.PlayerCache?.UserID ?? 1001;

        if (party != null && party.IsLocalPlayerInParty)
        {
            try
            {
                if (!party.IsLocalPlayerHost && party.LocalUserState != null && party.LocalUserState.IsReady)
                {
                    Plugin.Logger.LogInfo($"HomeActionView.DoMatchmaking({playlistID}) -> party member ready, keeping vanilla handler");
                    return true;
                }
                if (!string.IsNullOrEmpty(party.SpectateableServerID) && Plugin.IsExternalRoomLive(party.SpectateableServerID, localUid))
                {
                    Plugin.Logger.LogInfo($"HomeActionView.DoMatchmaking({playlistID}) -> live spectate={party.SpectateableServerID}, keeping vanilla handler");
                    return true;
                }
            }
            catch { }
        }

        if (!Plugin.TryLaunchPlaylistMatch(neon, __instance.MatcherService, party, playlistID, $"HomeActionView.DoMatchmaking({playlistID})"))
            return true;

        try { __instance.GameplayStartRequested?.Fire(); } catch { }
        return false;
    }

    [HarmonyPatch(typeof(NeonService), nameof(NeonService.ConnectViaMatchmaking), typeof(int))]
    [HarmonyPrefix]
    private static bool ConnectViaMatchmakingPrefix(NeonService __instance, int playlistID)
    {
        if (__instance == null)
            return true;

        return !Plugin.TryLaunchPlaylistMatch(__instance, __instance.MatcherService, __instance.PartyService, playlistID, $"NeonService.ConnectViaMatchmaking({playlistID})");
    }

    [HarmonyPatch(typeof(NeonService), nameof(NeonService.CreateCustomGame), typeof(CustomGameParameters))]
    [HarmonyPrefix]
    private static bool NeonCreateCustomGamePrefix(NeonService __instance, CustomGameParameters customGameParams)
    {
        if (__instance == null || __instance._loopbackService == null)
            return true;

        if (!string.IsNullOrEmpty(customGameParams?.ServerCode))
        {
            Plugin.Logger.LogInfo($"NeonService.CreateCustomGame joining code={customGameParams.ServerCode}");
            return true;
        }

        Plugin.LaunchCustomGame(__instance, __instance.MatcherService, __instance.PartyService, customGameParams!, "NeonService.CreateCustomGame");
        return false;
    }

    [HarmonyPatch(typeof(MatcherService), nameof(MatcherService.CreateCustomGame), typeof(CustomGameParameters))]
    [HarmonyPrefix]
    private static bool MatcherCreateCustomGamePrefix(MatcherService __instance, CustomGameParameters customGameParams)
    {
        if (__instance == null)
            return true;

        // Non-empty ServerCode means joining a friend's room by code -> let vanilla GetServer() resolve /portal/servers/{code}.
        if (!string.IsNullOrEmpty(customGameParams?.ServerCode))
        {
            Plugin.Logger.LogInfo($"MatcherService.CreateCustomGame joining code={customGameParams.ServerCode}");
            return true;
        }

        var neon = __instance.NeonService?.TryCast<NeonService>();
        if (neon == null || neon._loopbackService == null)
            return true;

        Plugin.LaunchCustomGame(neon, __instance, __instance.PartyService, customGameParams!, "MatcherService.CreateCustomGame");
        return false;
    }

    [HarmonyPatch(typeof(MatcherService), nameof(MatcherService.StartMatching), typeof(int))]
    [HarmonyPrefix]
    private static bool StartMatchingPrefix(MatcherService __instance, int playlistID)
    {
        if (__instance == null)
            return true;

        var neon = __instance.NeonService?.TryCast<NeonService>();
        if (neon != null) Plugin.LastNeonService = neon;

        if (Plugin.TryLaunchPlaylistMatch(neon, __instance, __instance.PartyService, playlistID, $"MatcherService.StartMatching({playlistID})"))
            return false;

        var party = __instance.PartyService;
        int localUid = neon?.PlayerCache?.UserID ?? party?.LocalUserState?.UserID ?? 1001;
        bool spectateLive = party != null &&
                            !string.IsNullOrEmpty(party.SpectateableServerID) &&
                            Plugin.IsExternalRoomLive(party.SpectateableServerID, localUid);

        if (party != null && party.IsLocalPlayerInParty && !spectateLive)
        {
            if (Plugin.MarkPartyMemberReadyImmediately(__instance, party, playlistID))
                return false;
        }

        if (playlistID == 0 && neon?.PlayerCache != null)
        {
            var cg = neon.PlayerCache.GetCustomGameModeSelection();
            if (!string.IsNullOrEmpty(cg?.ServerCode))
            {
                if (Plugin.JoinExternalRoomByCode(neon, __instance, cg.ServerCode, 0, trackAutoQuickPlay: false))
                    return false;
            }
        }

        if (__instance.CurrentState != MatcherService.State.Idle)
            __instance.SetState(MatcherService.State.Idle);

        return true;
    }

    [HarmonyPatch(typeof(MatcherService), nameof(MatcherService.JoinServerWithServerCode), typeof(string))]
    [HarmonyPrefix]
    private static void JoinServerWithCodePrefix(MatcherService __instance, ref string serverCode)
    {
        if (__instance == null)
            return;

        Plugin.LastMatcherService = __instance;
        serverCode = (serverCode ?? "").Trim().ToUpperInvariant();
        Plugin.LastJoinAttemptRoomCode = serverCode;
        var st = __instance.CurrentState;
        Plugin.Logger.LogInfo($"MatcherService.JoinServerWithServerCode(code={serverCode}) state={st}");
        if (st != MatcherService.State.Idle && (int)st != 9)
        {
            Plugin.Logger.LogInfo($"Resetting MatcherService state {st} -> Idle before JoinServerWithServerCode");
            __instance.SetState(MatcherService.State.Idle);
        }
    }

    [HarmonyPatch(typeof(MatcherService), "CreateTicket")]
    [HarmonyPrefix]
    private static bool MatcherCreateTicketPrefix(MatcherService __instance)
    {
        if (__instance == null)
            return true;

        var party = __instance.PartyService;
        if (party != null && party.IsLocalPlayerInParty && !party.IsLocalPlayerHost)
        {
            Plugin.Logger.LogInfo("MatcherService.CreateTicket suppressed on non-host party member (awaiting host serverId)");
            return false;
        }

        var neon = __instance.NeonService?.TryCast<NeonService>();
        int pl = __instance._playlistID;
        if (Plugin.TryLaunchPlaylistMatch(neon, __instance, party, pl, $"MatcherService.CreateTicket({pl})", bypassPartyWait: true))
            return false;

        return true;
    }

    [HarmonyPatch(typeof(MatcherService), nameof(MatcherService.JoinServerWithServerID), typeof(string))]
    [HarmonyPrefix]
    private static void JoinServerWithServerIDPrefix(MatcherService __instance, string serverID)
    {
        if (__instance == null)
            return;

        Plugin.LastMatcherService = __instance;
        Plugin.LastJoinAttemptRoomCode = serverID;
        var st = __instance.CurrentState;
        Plugin.Logger.LogInfo($"MatcherService.JoinServerWithServerID(serverID={serverID}) state={st} matchingWithParty={__instance.IsMatchingWithParty}");
        if (st != MatcherService.State.Idle &&
            st != MatcherService.State.InitialPinging &&
            st != MatcherService.State.WaitingForParty)
        {
            Plugin.Logger.LogInfo($"Resetting MatcherService state {st} -> Idle before JoinServerWithServerID");
            __instance.SetState(MatcherService.State.Idle);
        }
    }

    [HarmonyPatch(typeof(MatcherService), "JoinServerWithInfo", typeof(ServerInfo))]
    [HarmonyPrefix]
    private static void JoinServerWithInfoPrefix(MatcherService __instance, ServerInfo? serverData)
    {
        Plugin.Logger.LogInfo($"MatcherService.JoinServerWithInfo(uid={serverData?.UID}, code={serverData?.ShortCode}, addr={serverData?.NetworkAddress})");
        try
        {
            var neon = __instance?.NeonService?.TryCast<NeonService>();
            if (neon?._loopbackService != null && neon._loopbackService.IsRunning)
            {
                Plugin.Logger.LogInfo("Stopping local loopback before joining external host server");
                neon._loopbackService.Stop();
            }
        }
        catch { }
    }

    [HarmonyPatch(typeof(MatcherService), "SetState", typeof(MatcherService.State))]
    [HarmonyPrefix]
    private static void MatcherSetStatePrefix(MatcherService __instance)
    {
        if (__instance != null)
        {
            Plugin.LastMatcherService = __instance;
            _matcherSetStateDepth++;
        }
    }

    [HarmonyPatch(typeof(MatcherService), "SetState", typeof(MatcherService.State))]
    [HarmonyFinalizer]
    private static void MatcherSetStateFinalizer()
    {
        if (_matcherSetStateDepth > 0)
            _matcherSetStateDepth--;
    }

    [HarmonyPatch(typeof(MatcherService), "DeleteSelfFromTicket")]
    [HarmonyPrefix]
    private static bool DeleteSelfFromTicketPrefix(MatcherService __instance)
    {
        if (__instance == null)
            return true;

        if (string.IsNullOrEmpty(__instance._ticketID))
        {
            Plugin.Logger.LogInfo("MatcherService.DeleteSelfFromTicket -> no active ticket, resetting to Idle");
            __instance.IsMatchingWithParty = false;
            if (__instance.CurrentState != MatcherService.State.Idle)
                __instance.SetState(MatcherService.State.Idle);
            return false;
        }
        return true;
    }

    [HarmonyPatch(typeof(MatcherService), "CancelMatching")]
    [HarmonyPostfix]
    private static void CancelMatchingPostfix(MatcherService __instance)
    {
        if (__instance == null)
            return;

        __instance.IsMatchingWithParty = false;
        if (string.IsNullOrEmpty(__instance._ticketID) && __instance.CurrentState != MatcherService.State.Idle)
            __instance.SetState(MatcherService.State.Idle);
        Plugin.Logger.LogInfo($"MatcherService.CancelMatching completed -> state={__instance.CurrentState}");
    }

    [HarmonyPatch(typeof(MatcherService), "OnMatchmakingExitPressed")]
    [HarmonyPostfix]
    private static void OnMatchmakingExitPressedPostfix(MatcherService __instance)
    {
        if (__instance == null)
            return;

        __instance.IsMatchingWithParty = false;
        if (string.IsNullOrEmpty(__instance._ticketID) && __instance.CurrentState != MatcherService.State.Idle)
            __instance.SetState(MatcherService.State.Idle);
        Plugin.Logger.LogInfo($"MatcherService.OnMatchmakingExitPressed completed -> state={__instance.CurrentState}");
    }

    [HarmonyPatch(typeof(PartyService), nameof(PartyService.SetGameServerPings))]
    [HarmonyPostfix]
    private static void SetGameServerPingsPostfix(PartyService __instance, Il2CppSystem.Collections.ObjectModel.ReadOnlyDictionary<string, int>? gameServerPings)
    {
        if (__instance != null) Plugin.LastPartyService = __instance;
        if (_matcherSetStateDepth == 0 && gameServerPings == null && Plugin.LastMatcherService != null)
        {
            var st = Plugin.LastMatcherService.CurrentState;
            if (st == MatcherService.State.InitialPinging || st == MatcherService.State.WaitingForParty || (int)st == 10)
                Plugin.LastMatcherService.SetState(MatcherService.State.Idle);
        }
    }

    [HarmonyPatch(typeof(PartyService), "CreateUserPayload")]
    [HarmonyPostfix]
    private static void CreateUserPayloadPostfix(PartyService __instance, PartyUserStatePayload? __result)
    {
        if (__result == null)
            return;

        Plugin.SanitizePartyUser(__result);
        try
        {
            if (__result.Status != PartyMemberStatus.InGame)
            {
                __result.ServerID = null;
            }
            else if (__instance != null &&
                     __instance.IsLocalPlayerHost &&
                     !string.IsNullOrEmpty(Plugin.ActiveHostedRoomCode) &&
                     string.IsNullOrEmpty(__result.ServerID))
            {
                __result.ServerID = Plugin.ActiveHostedRoomCode;
            }
        }
        catch { }
    }

    [HarmonyPatch(typeof(PartyDisplayView), nameof(PartyDisplayView.PopulatePartyEntries))]
    [HarmonyPrefix]
    private static void PopulatePartyEntriesPrefix(Il2CppSystem.Collections.Generic.List<PartyUserStatePayload>? users)
    {
        if (users == null)
            return;
        for (int i = 0; i < users.Count; i++)
            Plugin.SanitizePartyUser(users[i]);
    }

    [HarmonyPatch(typeof(PartyDisplayView), nameof(PartyDisplayView.PopulatePartyEntries))]
    [HarmonyFinalizer]
    private static Exception? PopulatePartyEntriesFinalizer(Exception? __exception)
    {
        if (__exception != null)
            Plugin.Logger.LogWarning($"PartyDisplayView.PopulatePartyEntries guarded: {__exception.GetType().Name}: {__exception.Message}");
        return null;
    }

    [HarmonyPatch(typeof(CreateCustomGameController), nameof(CreateCustomGameController.OnCreateGameClicked))]
    [HarmonyPrefix]
    private static void OnCreateGameClickedPrefix()
    {
        Plugin.Logger.LogInfo("CreateCustomGameController.OnCreateGameClicked -> saving custom game selection");
    }

    [HarmonyPatch(typeof(JoinCustomGameController), nameof(JoinCustomGameController.OnJoinGameClicked))]
    [HarmonyPrefix]
    private static void OnJoinGameClickedPrefix()
    {
        Plugin.Logger.LogInfo("JoinCustomGameController.OnJoinGameClicked -> validating server code");
    }

    [HarmonyPatch(typeof(SurvivalStageEntry), nameof(SurvivalStageEntry.OnStagePressed), typeof(PressedButton))]
    [HarmonyPrefix]
    private static void OnStagePressedPrefix(SurvivalStageEntry __instance)
    {
        try
        {
            var stage = __instance._stage;
            Plugin.Logger.LogInfo($"SurvivalStageEntry.OnStagePressed (stageId={stage?.ID ?? -1}, mapId={stage?.MapID ?? -1})");
        }
        catch
        {
            Plugin.Logger.LogInfo("SurvivalStageEntry.OnStagePressed");
        }
    }

    [HarmonyPatch(typeof(MenuController), nameof(MenuController.DisplayScreen), typeof(ScreenTransitionType), typeof(ScreenId), typeof(Il2CppSystem.Object))]
    [HarmonyPrefix]
    private static void DisplayScreenPrefix(ScreenTransitionType transition, ScreenId requestedScreen)
    {
        Plugin.Logger.LogInfo($"MenuController.DisplayScreen (transition={transition}, screen={requestedScreen} ({(int)requestedScreen}))");
    }

    [HarmonyPatch(typeof(ArmoryWeaponMenu), nameof(ArmoryWeaponMenu.OnUpgradePressed), typeof(PressedButton))]
    [HarmonyPrefix]
    private static void WeaponUpgradePressedPrefix(ArmoryWeaponMenu __instance)
    {
        Plugin.Logger.LogInfo($"ArmoryWeaponMenu.OnUpgradePressed (viewID={__instance?.ArmoryContext?.ViewID ?? -1})");
    }

    [HarmonyPatch(typeof(ArmoryWeaponMenu), nameof(ArmoryWeaponMenu.OnUpgradeConfirmed), typeof(int))]
    [HarmonyPrefix]
    private static void WeaponUpgradeConfirmedPrefix(int weaponTypeID)
    {
        Plugin.Logger.LogInfo($"ArmoryWeaponMenu.OnUpgradeConfirmed (weaponTypeID={weaponTypeID})");
    }

    private static int TryParseUpgradeLevelFromResponse(APIResponse<UpgradeResponse>? apiResponse, string prefix, int targetId)
    {
        try
        {
            var updates = apiResponse?.Data?.InventoryUpdates;
            if (updates == null) return 0;
            string needle = $"{prefix}({targetId}).upgrade_level_id";
            for (int i = 0; i < updates.Length; i++)
            {
                var u = updates[i];
                if (u.Path != null &&
                    u.Path.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                    u.Amount != null &&
                    int.TryParse(u.Amount.ToString(), out int lvl) &&
                    lvl > 0)
                {
                    return lvl;
                }
            }
        }
        catch { }
        return 0;
    }

    [HarmonyPatch(typeof(ArmoryWeaponMenu), nameof(ArmoryWeaponMenu.OnWeaponUpgraded), typeof(APIResponse<UpgradeResponse>))]
    [HarmonyPrefix]
    private static void OnWeaponUpgradedPrefix(ArmoryWeaponMenu __instance, APIResponse<UpgradeResponse> apiResponse, out int __state)
    {
        __state = 0;
        try
        {
            int wtId = __instance?._contextWeapon?.WeaponTypeID ?? 0;
            if (wtId > 0)
                __state = __instance?.PlayerCache?.GetWeaponType(wtId)?.UpgradeLevelID ?? 0;
        }
        catch { }
        Plugin.Logger.LogInfo($"ArmoryWeaponMenu.OnWeaponUpgraded (success={apiResponse?.Success ?? false}, status={apiResponse?.StatusCode ?? -1}, prevLvl={__state})");
    }

    [HarmonyPatch(typeof(ArmoryWeaponMenu), nameof(ArmoryWeaponMenu.OnWeaponUpgraded), typeof(APIResponse<UpgradeResponse>))]
    [HarmonyPostfix]
    private static void OnWeaponUpgradedPostfix(ArmoryWeaponMenu __instance, APIResponse<UpgradeResponse> apiResponse, int __state)
    {
        if (__instance == null || apiResponse == null || !apiResponse.Success)
            return;
        try
        {
            var cw = __instance._contextWeapon;
            if (cw == null || cw.WeaponTypeID <= 0) return;
            var wtData = __instance.PlayerCache?.GetWeaponType(cw.WeaponTypeID);
            if (wtData != null)
            {
                int parsed = TryParseUpgradeLevelFromResponse(apiResponse, "weapon_types", cw.WeaponTypeID);
                int maxLvl = Math.Max(1, __instance.PlayerCache?.UserData?.Profile?.LevelID ?? 100);
                if (parsed > wtData.UpgradeLevelID)
                    wtData.UpgradeLevelID = Math.Min(parsed, maxLvl);
                else if (__state > 0 && wtData.UpgradeLevelID <= __state)
                    wtData.UpgradeLevelID = Math.Min(__state + 1, maxLvl);
            }
            __instance.UpdateStats(cw.ID);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"ArmoryWeaponMenu.OnWeaponUpgradedPostfix: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(ArmoryPilotMenu), nameof(ArmoryPilotMenu.OnUpgradePressed), typeof(PressedButton))]
    [HarmonyPrefix]
    private static void PilotUpgradePressedPrefix(ArmoryPilotMenu __instance)
    {
        Plugin.Logger.LogInfo($"ArmoryPilotMenu.OnUpgradePressed (avatarTypeID={__instance?._selectedAvatarType?.ID ?? -1})");
    }

    [HarmonyPatch(typeof(ArmoryPilotMenu), nameof(ArmoryPilotMenu.OnUpgradeConfirmed))]
    [HarmonyPrefix]
    private static void PilotUpgradeConfirmedPrefix(ArmoryPilotMenu __instance)
    {
        Plugin.Logger.LogInfo($"ArmoryPilotMenu.OnUpgradeConfirmed (avatarTypeID={__instance?._selectedAvatarType?.ID ?? -1})");
    }

    [HarmonyPatch(typeof(ArmoryPilotMenu), nameof(ArmoryPilotMenu.OnAvatarUpgraded), typeof(APIResponse<UpgradeResponse>))]
    [HarmonyPrefix]
    private static void OnAvatarUpgradedPrefix(ArmoryPilotMenu __instance, APIResponse<UpgradeResponse> apiResponse, out int __state)
    {
        __state = 0;
        try
        {
            int atId = __instance?._selectedAvatarType?.ID ?? 0;
            if (atId > 0)
                __state = __instance?.PlayerCache?.GetAvatarTypeData(atId)?.UpgradeLevelID ?? 0;
        }
        catch { }
        Plugin.Logger.LogInfo($"ArmoryPilotMenu.OnAvatarUpgraded (success={apiResponse?.Success ?? false}, status={apiResponse?.StatusCode ?? -1}, prevLvl={__state})");
    }

    [HarmonyPatch(typeof(ArmoryPilotMenu), nameof(ArmoryPilotMenu.OnAvatarUpgraded), typeof(APIResponse<UpgradeResponse>))]
    [HarmonyPostfix]
    private static void OnAvatarUpgradedPostfix(ArmoryPilotMenu __instance, APIResponse<UpgradeResponse> apiResponse, int __state)
    {
        if (__instance == null || apiResponse == null || !apiResponse.Success)
            return;
        try
        {
            int atId = __instance._selectedAvatarType?.ID ?? 0;
            if (atId <= 0) return;

            var atData = __instance.PlayerCache?.GetAvatarTypeData(atId);
            if (atData != null)
            {
                int parsed = TryParseUpgradeLevelFromResponse(apiResponse, "avatar_types", atId);
                int maxLvl = Math.Max(1, __instance.PlayerCache?.UserData?.Profile?.LevelID ?? 100);
                if (parsed > atData.UpgradeLevelID)
                    atData.UpgradeLevelID = Math.Min(parsed, maxLvl);
                else if (__state > 0 && atData.UpgradeLevelID <= __state)
                    atData.UpgradeLevelID = Math.Min(__state + 1, maxLvl);
            }
            __instance.UpdateStats(atId);
            Plugin.Logger.LogInfo($"ArmoryPilotMenu.OnAvatarUpgraded -> synced avatarTypeID={atId} to level {atData?.UpgradeLevelID}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"ArmoryPilotMenu.OnAvatarUpgradedPostfix: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(ClientAPIService), nameof(ClientAPIService.UpgradeWeapon), typeof(int), typeof(APIResponseHandler<UpgradeResponse>))]
    [HarmonyPrefix]
    private static void ApiUpgradeWeaponPrefix(int weaponTypeId)
    {
        Plugin.Logger.LogInfo($"ClientAPIService.UpgradeWeapon (weaponTypeId={weaponTypeId})");
    }

    [HarmonyPatch(typeof(ClientAPIService), nameof(ClientAPIService.UpgradeAvatar), typeof(int), typeof(APIResponseHandler<UpgradeResponse>))]
    [HarmonyPrefix]
    private static void ApiUpgradeAvatarPrefix(int avatarTypeId)
    {
        Plugin.Logger.LogInfo($"ClientAPIService.UpgradeAvatar (avatarTypeId={avatarTypeId})");
    }

    [HarmonyPatch(typeof(ClientAPIService), nameof(ClientAPIService.OnUpgradeResponse), typeof(APIResponse<UpgradeResponse>))]
    [HarmonyPrefix]
    private static void ApiOnUpgradeResponsePrefix(APIResponse<UpgradeResponse> response)
    {
        Plugin.Logger.LogInfo($"ClientAPIService.OnUpgradeResponse (success={response?.Success ?? false}, status={response?.StatusCode ?? -1}, err={response?.ErrorMessage ?? ""})");
    }

    [HarmonyPatch(typeof(PurchaseHelper), nameof(PurchaseHelper.Purchase), typeof(StoreBundleData), typeof(SpinnerTarget), typeof(ResponseHandler<PurchaseWithGameCurrencyResponse>))]
    [HarmonyPrefix]
    private static void PurchaseHelperPurchasePrefix(StoreBundleData bundle)
    {
        if (bundle == null)
        {
            Plugin.Logger.LogInfo("PurchaseHelper.Purchase (bundle=null)");
            return;
        }
        Plugin.Logger.LogInfo($"PurchaseHelper.Purchase (bundleId={bundle.ID}, sku={bundle.SKU}, gold={bundle.PriceGold}, paragon={bundle.PriceParagon})");
    }

    [HarmonyPatch(typeof(PurchaseHelper), nameof(PurchaseHelper.OnPurchaseWithGameCurrency), typeof(PurchaseWithGameCurrencyResponse))]
    [HarmonyPrefix]
    private static void OnPurchaseWithGameCurrencyPrefix(PurchaseWithGameCurrencyResponse response)
    {
        var data = response?.Data;
        Plugin.Logger.LogInfo($"PurchaseHelper.OnPurchaseWithGameCurrency (success={response?.Success ?? false}, currency={data?.Currency ?? -1}, left={data?.CurrencyAmountLeft ?? -1}, updates={response?.InventoryUpdates?.Length ?? 0})");
    }

    [HarmonyPatch(typeof(ArmajetLoopbackService), nameof(ArmajetLoopbackService.Stop))]
    [HarmonyPostfix]
    private static void LoopbackStopPostfix()
    {
        Plugin.UnregisterRoomAsync();
    }

    [HarmonyPatch(typeof(SurvivalMenu), nameof(SurvivalMenu.Initialize))]
    [HarmonyPostfix]
    private static void SurvivalMenuInitPostfix(SurvivalMenu __instance)
    {
        Plugin.Logger.LogInfo($"SurvivalMenu.Initialize done -> stageEntries={__instance?._stageEntries?.Count ?? -1}");
    }

    private static void EnsureSurvivalStage(ArmajetGameCore? core, int? modeId = null)
    {
        if (core == null)
            return;

        int stageId = Plugin.PendingSurvivalStageId;
        if (stageId <= 0 && modeId == 7)
            stageId = 1;
        if (stageId <= 0)
            return;

        try
        {
            if (core.Stage == null || (Plugin.PendingSurvivalStageId > 0 && core.Stage.ID != Plugin.PendingSurvivalStageId))
            {
                var stage = core.GameData?.GetStage(stageId) ?? core.GameData?.GetStage(1);
                if (stage != null)
                {
                    core.Stage = stage;
                    Plugin.Logger.LogInfo($"Applied Survival Stage {stage.ID} (map={stage.MapID}) on ArmajetGameCore");
                }
            }

            if (core.Session != null && (modeId == 7 || core.Session.ModeID == 7))
            {
                int targetWaves = Math.Max(25, core.Stage?.WavesToAdvance ?? 25);
                if (core.Session.MaxRounds > 0 && core.Session.MaxRounds < targetWaves)
                {
                    core.Session.MaxRounds = targetWaves;
                    Plugin.Logger.LogInfo($"Raised Survival Session.MaxRounds -> {targetWaves} for Stage {core.Stage?.ID ?? stageId}");
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"EnsureSurvivalStage({stageId}) failed: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(ArmajetGameCore), nameof(ArmajetGameCore.LoadStage), typeof(int))]
    [HarmonyPrefix]
    private static void ArmajetGameCoreLoadStageIntPrefix(ref int __0)
    {
        if (Plugin.PendingSurvivalStageId > 0 && __0 != Plugin.PendingSurvivalStageId)
        {
            Plugin.Logger.LogInfo($"Overriding LoadStage(int) {__0} -> {Plugin.PendingSurvivalStageId}");
            __0 = Plugin.PendingSurvivalStageId;
        }
    }

    [HarmonyPatch(typeof(ArmajetGameCore), nameof(ArmajetGameCore.LoadStage), typeof(Stage))]
    [HarmonyPrefix]
    private static void ArmajetGameCoreLoadStageObjPrefix(ArmajetGameCore __instance, ref Stage __0)
    {
        if (Plugin.PendingSurvivalStageId > 0 && __0 != null && __0.ID != Plugin.PendingSurvivalStageId)
        {
            var resolved = __instance?.GameData?.GetStage(Plugin.PendingSurvivalStageId);
            if (resolved != null)
            {
                Plugin.Logger.LogInfo($"Overriding LoadStage(Stage) {__0.ID} -> {resolved.ID}");
                __0 = resolved;
            }
        }
    }

    [HarmonyPatch(typeof(ArmajetGameCore), nameof(ArmajetGameCore.SpawnGameMode), typeof(GameMode))]
    [HarmonyPrefix]
    private static void SpawnGameModePrefix(ArmajetGameCore __instance, GameMode info)
    {
        EnsureSurvivalStage(__instance, info?.ID);
    }

    [HarmonyPatch(typeof(GameModeSurvival), nameof(GameModeSurvival.OnStart))]
    [HarmonyPrefix]
    private static void GameModeSurvivalOnStartPrefix(GameModeSurvival __instance)
    {
        Plugin.ResetSurvivalWaveReporting();
        EnsureSurvivalStage(__instance?.GameInstance, 7);
    }

    [HarmonyPatch(typeof(GameModeSurvival), nameof(GameModeSurvival.StartWave), typeof(int))]
    [HarmonyPostfix]
    private static void GameModeSurvivalStartWavePostfix(GameModeSurvival __instance, int wave)
    {
        if (__instance != null && wave > 0)
            Plugin.ReportSurvivalWave(__instance.GameInstance, wave);
    }

    [HarmonyPatch(typeof(GameModeSurvival), nameof(GameModeSurvival.GiveWaveCompleteAward))]
    [HarmonyPostfix]
    private static void GameModeSurvivalGiveWaveCompleteAwardPostfix(GameModeSurvival __instance)
    {
        if (__instance == null)
            return;

        int completed = Math.Max(1, __instance.Wave + 1);
        Plugin.Logger.LogInfo($"[SurvivalWave] Wave complete award fired (rawWave={__instance.Wave}, round={__instance.Round}, completed={completed})");
        Plugin.ReportSurvivalWave(__instance.GameInstance, completed);
    }

    private const string BlacktuskKrimsonTexAssetPath = "assets/contents/weapons/primary/blacktusk/blacktusklegendary04/lr/lr_blacktusk_32_d_tex.tga";
    private const string BlacktuskKrimsonTexName = "LR_Blacktusk_32_D_Tex";
    private static Texture2D? _cachedBlacktuskKrimsonTex;
    private static readonly HashSet<string> _loggedBlacktuskMaterials = new(System.StringComparer.OrdinalIgnoreCase);
    private static bool _loggedBlacktuskKrimsonFix;
    private static bool _loggedBlacktuskKrimsonMiss;

    [HarmonyPatch(typeof(AssetBundleService), nameof(AssetBundleService.Initialize))]
    [HarmonyPrefix]
    private static void AssetBundleServiceInitializePrefix(AssetBundleService __instance)
    {
        if (__instance != null)
            Plugin.LastAssetBundleService = __instance;
    }

    private static Texture2D? TryLoadTextureFromBundle(AssetBundle? bundle)
    {
        if (bundle == null || bundle.Pointer == IntPtr.Zero)
            return null;

        bool hasPath = bundle.Contains(BlacktuskKrimsonTexAssetPath);
        bool hasName = !hasPath && bundle.Contains(BlacktuskKrimsonTexName);
        if (!hasPath && !hasName)
            return null;

        var texType = Il2CppType.Of<Texture2D>();
        string key = hasPath ? BlacktuskKrimsonTexAssetPath : BlacktuskKrimsonTexName;
        var req = bundle.LoadAssetAsync(key, texType);
        var tex = req?.asset?.TryCast<Texture2D>();
        if (tex == null)
            tex = bundle.LoadAsset(key, texType)?.TryCast<Texture2D>();

        if (tex != null)
        {
            tex.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            return tex;
        }

        return null;
    }

    private static Texture2D? ResolveBlacktuskKrimsonTexture()
    {
        if (_cachedBlacktuskKrimsonTex != null
            && _cachedBlacktuskKrimsonTex.Pointer != IntPtr.Zero
            && (bool)_cachedBlacktuskKrimsonTex)
        {
            return _cachedBlacktuskKrimsonTex;
        }

        var loadedBundles = Plugin.LastAssetBundleService?.LoadedAssetBundles;
        if (loadedBundles != null && loadedBundles.TryGetValue("weapons_shared", out var loaded) && loaded?.Bundle != null)
        {
            _cachedBlacktuskKrimsonTex = TryLoadTextureFromBundle(loaded.Bundle);
            if (_cachedBlacktuskKrimsonTex != null)
                return _cachedBlacktuskKrimsonTex;
        }

        var bundles = AssetBundle.GetAllLoadedAssetBundles_Native();
        if (bundles != null)
        {
            for (int i = 0; i < bundles.Length; i++)
            {
                _cachedBlacktuskKrimsonTex = TryLoadTextureFromBundle(bundles[i]);
                if (_cachedBlacktuskKrimsonTex != null)
                    return _cachedBlacktuskKrimsonTex;
            }
        }

        return null;
    }

    private static void FixBlacktuskKrimsonMaterial(Material? material, string source)
    {
        if (material == null || material.Pointer == IntPtr.Zero)
            return;

        try
        {
            string matName = material.name ?? "";
            if (matName.IndexOf("Blacktusk", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (_loggedBlacktuskMaterials.Add(source + "|" + matName))
                    Plugin.Logger.LogInfo($"[SkinFix] Seen mat='{matName}' curTex='{material.mainTexture?.name ?? "<null>"}' via {source}");
            }

            if (!matName.StartsWith("LR_Mat_Blacktusk32", StringComparison.OrdinalIgnoreCase))
                return;

            var curTex = material.mainTexture;
            if (curTex != null && string.Equals(curTex.name, BlacktuskKrimsonTexName, StringComparison.OrdinalIgnoreCase))
                return;

            var tex32 = ResolveBlacktuskKrimsonTexture();
            if (tex32 != null)
            {
                material.mainTexture = tex32;
                material.SetTexture("_MainTex", tex32);
                if (!_loggedBlacktuskKrimsonFix)
                {
                    _loggedBlacktuskKrimsonFix = true;
                    Plugin.Logger.LogInfo($"[SkinFix] Remapped '{matName}' (oldTex='{curTex?.name ?? "<null>"}') -> '{tex32.name}' via {source}");
                }
            }
            else if (!_loggedBlacktuskKrimsonMiss)
            {
                _loggedBlacktuskKrimsonMiss = true;
                int nativeCount = AssetBundle.GetAllLoadedAssetBundles_Native()?.Length ?? -1;
                bool hasWeaponsShared = Plugin.LastAssetBundleService?.LoadedAssetBundles?.ContainsKey("weapons_shared") == true;
                Plugin.Logger.LogWarning($"[SkinFix] Could not locate {BlacktuskKrimsonTexName} (nativeBundles={nativeCount}, hasWeaponsShared={hasWeaponsShared}) via {source}");
            }
        }
        catch (Exception ex)
        {
            if (!_loggedBlacktuskKrimsonMiss)
            {
                _loggedBlacktuskKrimsonMiss = true;
                Plugin.Logger.LogWarning($"[SkinFix] FixBlacktuskKrimsonMaterial via {source} failed: {ex.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(PawnWeapon), "OnMaterialLoad", typeof(Material), typeof(bool))]
    [HarmonyPrefix]
    private static void PawnWeaponOnMaterialLoadPrefix(Material __0)
    {
        FixBlacktuskKrimsonMaterial(__0, "PawnWeapon.OnMaterialLoad");
    }

    [HarmonyPatch(typeof(PawnWeapon), "HandleMaterialLoaded", typeof(Material))]
    [HarmonyPrefix]
    private static void PawnWeaponHandleMaterialLoadedPrefix(Material __0)
    {
        FixBlacktuskKrimsonMaterial(__0, "PawnWeapon.HandleMaterialLoaded");
    }

    [HarmonyPatch(typeof(PawnView), "OnWeaponMaterialLoaded", typeof(Material))]
    [HarmonyPrefix]
    private static void PawnViewOnWeaponMaterialLoadedPrefix(Material __0)
    {
        FixBlacktuskKrimsonMaterial(__0, "PawnView.OnWeaponMaterialLoaded");
    }

    [HarmonyPatch(typeof(VisualWeapon), nameof(VisualWeapon.SetMaterial), typeof(Material))]
    [HarmonyPrefix]
    private static void VisualWeaponSetMaterialPrefix(Material __0)
    {
        FixBlacktuskKrimsonMaterial(__0, "VisualWeapon.SetMaterial.Pre");
    }

    [HarmonyPatch(typeof(VisualWeapon), nameof(VisualWeapon.SetMaterial), typeof(Material))]
    [HarmonyPostfix]
    private static void VisualWeaponSetMaterialPostfix(VisualWeapon __instance)
    {
        var sharedMat = __instance?._renderer?.sharedMaterial;
        FixBlacktuskKrimsonMaterial(sharedMat, "VisualWeapon.SetMaterial.Post");
    }

    private static bool IsCompetitiveVersusOrCustomMode(ArmajetGameCore? core)
    {
        var gm = core?.GameMode;
        if (gm == null || gm.IsPvE)
            return false;
        return gm.TryCast<GameModePractice>() == null;
    }

    [HarmonyPatch(typeof(ArmajetRoom), "InitLoadouts", typeof(PlayerEntity), typeof(ServerUserData))]
    [HarmonyPrefix]
    private static void ArmajetRoomInitLoadoutsPrefix(ArmajetRoom __instance, ServerUserData userData)
    {
        EnsureSurvivalStage(__instance?.GameInstance);
        Plugin.EnsureFourLoadoutSlots(userData?.Loadout);
    }

    [HarmonyPatch(typeof(ArmajetRoom), "InitLoadouts", typeof(PlayerEntity), typeof(ServerUserData))]
    [HarmonyPostfix]
    private static void ArmajetRoomInitLoadoutsPostfix(ArmajetRoom __instance, PlayerEntity player)
    {
        try
        {
            var bot = player?.TryCast<BotPlayerEntity>();
            if (bot == null || !IsCompetitiveVersusOrCustomMode(__instance?.GameInstance))
                return;

            // FillBots runs at InitGame before the human client joins, so vanilla sets Valor=0 -> BotDifficulty.Tutorial.
            // Keep Versus/Custom bots at player-equivalent Valor so Hard/Medium combat config (24m range, 1.0s aim, secondaries, dodging) stays active.
            if (bot.Valor < 600)
            {
                bot.Valor = 1500;
                bot.LevelID = Math.Max(bot.LevelID, 50);
                bot.UpdateDifficultyBasedOnValor();
            }
            if (bot.Behavior == BotBehavior.Still)
                bot.Behavior = BotBehavior.Active;
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"ArmajetRoomInitLoadoutsPostfix: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(BotPlayerEntity), nameof(BotPlayerEntity.UpdateDifficultyBasedOnValor))]
    [HarmonyPrefix]
    private static void BotUpdateDifficultyValorPrefix(BotPlayerEntity __instance)
    {
        try
        {
            if (__instance == null || !IsCompetitiveVersusOrCustomMode(__instance.GameInstance))
                return;
            if (__instance.Valor < 600)
                __instance.Valor = 1500;
        }
        catch { }
    }

    [HarmonyPatch(typeof(ArmajetRoom), "FilterWeapons", typeof(Il2CppSystem.Collections.Generic.List<Weapon>), typeof(Il2CppSystem.Collections.Generic.List<Weapon>), typeof(bool), typeof(int), typeof(int))]
    [HarmonyPrefix]
    private static void ArmajetRoomFilterWeaponsPrefix(ref int levelID, ref int valor)
    {
        if (levelID < 50)
            levelID = 50;
        if (valor < 1500)
            valor = 1500;
    }

    [HarmonyPatch(typeof(BotPlayerEntity), nameof(BotPlayerEntity.ChooseTarget), typeof(Il2CppSystem.Collections.Generic.List<TargetAggro>), typeof(float))]
    [HarmonyPrefix]
    private static bool BotChooseTargetPrefix(BotPlayerEntity __instance, Il2CppSystem.Collections.Generic.List<TargetAggro> aggro, float minAggroNeeded, ref TargetAggro __result)
    {
        try
        {
            if (__instance == null || aggro == null)
                return true;

            var gm = __instance.GameInstance?.GameMode;
            int maxBots = gm?.TryCast<GameModeSurvival>() != null ? 5 : 4;
            float bestAggro = minAggroNeeded;
            var best = new TargetAggro(null, 0f);

            for (int i = 0; i < aggro.Count; i++)
            {
                var candidate = aggro[i];
                if (candidate == null || candidate.Aggro <= bestAggro)
                    continue;

                var targetable = candidate.Target?.TryCast<ITargetable>();
                var slots = targetable?.SlotManager;
                if (slots != null && slots.GetTotalTargetting(__instance.Team) > maxBots && candidate.Aggro <= 1f)
                    continue;

                best.Target = candidate.Target;
                bestAggro = candidate.Aggro;
                best.Aggro = bestAggro;
            }

            __result = best;
            return false;
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"BotChooseTargetPrefix fallback: {ex.Message}");
            return true;
        }
    }

    [HarmonyPatch(typeof(ArmoryPilotMenu), "OnAvatarAndSkinEquipped", typeof(EquipPilotItemResponse))]
    [HarmonyPrefix]
    private static void OnAvatarAndSkinEquippedPrefix(ArmoryPilotMenu __instance, EquipPilotItemResponse response)
    {
        try
        {
            Plugin.Logger.LogInfo($"ArmoryPilotMenu.OnAvatarAndSkinEquipped (success={response?.Success ?? false}, updates={response?.InventoryUpdate?.Length ?? 0}, selAvatar={__instance?._selectedAvatar?.ID ?? -1})");
        }
        catch { }
    }

    [HarmonyPatch(typeof(BotPlayerEntity), nameof(BotPlayerEntity.OnStart))]
    [HarmonyPostfix]
    private static void BotPlayerEntityOnStartPostfix(BotPlayerEntity __instance)
    {
        if (__instance != null && __instance.Behavior == BotBehavior.Still)
            __instance.Behavior = BotBehavior.Active;
    }

    [HarmonyPatch(typeof(BotPlayerEntity), "GetTaskDefendGoalPriority")]
    [HarmonyPrefix]
    private static bool BotDefendGoalPriorityPrefix(BotPlayerEntity __instance, ref float __result)
    {
        // Prevent BattleBall teammate bots from camping own goal with "Path Empty" (50f / 2f overrides Chase & EscortBomb).
        if (__instance != null && __instance.Behavior == BotBehavior.Still)
            __instance.Behavior = BotBehavior.Active;
        __result = 0f;
        return false;
    }

    [HarmonyPatch(typeof(BotPlayerEntity), "GetTaskCampBombSpawnPriority")]
    [HarmonyPrefix]
    private static bool BotCampBombSpawnPriorityPrefix(BotPlayerEntity __instance, ref float __result)
    {
        if (__instance != null && __instance.Behavior == BotBehavior.Still)
            __instance.Behavior = BotBehavior.Active;

        bool hasTarget = __instance?._aiEngine?.Target != null;
        __result = hasTarget ? 0f : 0.25f;
        return false;
    }

    [HarmonyPatch(typeof(TopBarUI), nameof(TopBarUI.OnMenuChanged), typeof(MenuChangeData))]
    [HarmonyPostfix]
    private static void TopBarMenuChangedPostfix(TopBarUI __instance, MenuChangeData data)
    {
        if (__instance == null) return;
        try
        {
            if (data.NewScreen == ScreenId.Home && !data.HideNavigation)
            {
                if (__instance._homeButtonLayout != null && !__instance._homeButtonLayout.activeSelf)
                    __instance._homeButtonLayout.SetActive(true);
                if (__instance._settingsHomeButton != null && !__instance._settingsHomeButton.gameObject.activeSelf)
                    __instance._settingsHomeButton.gameObject.SetActive(true);
                if (__instance._settingsHomeButtonImage != null && __instance._settingsIcon != null)
                    __instance._settingsHomeButtonImage.sprite = __instance._settingsIcon;
            }
            Plugin.Logger.LogInfo($"TopBarUI.OnMenuChanged(new={data.NewScreen}, hideNav={data.HideNavigation}, btnActive={__instance._settingsHomeButton?.gameObject.activeInHierarchy}, layoutActive={__instance._homeButtonLayout?.activeInHierarchy}, sprite={__instance._settingsHomeButtonImage?.sprite?.name})");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"TopBarMenuChangedPostfix error: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(NavigationBar), nameof(NavigationBar.Initialize))]
    [HarmonyPostfix]
    private static void NavBarInitPostfix(NavigationBar __instance)
    {
        if (__instance == null) return;
        try
        {
            Plugin.Logger.LogInfo($"NavigationBar.Initialize -> tabs={__instance._tabButtons?.Length ?? -1}");
        }
        catch { }
    }

    [HarmonyPatch(typeof(MenuController), nameof(MenuController.SetLootbombRarity), typeof(ItemRarity))]
    [HarmonyPrefix]
    private static bool SetLootbombRarityPrefix(MenuController __instance, ItemRarity rarity)
    {
        if (__instance == null || __instance._packOpenSequenceAnimator == null)
        {
            Plugin.Logger.LogWarning($"MenuController.SetLootbombRarity({rarity}) skipped (_packOpenSequenceAnimator null)");
            return false;
        }
        Plugin.Logger.LogInfo($"MenuController.SetLootbombRarity({rarity})");
        return true;
    }

    [HarmonyPatch(typeof(RewardsMenu), nameof(RewardsMenu.OnMenuTransitionIn), typeof(Il2CppSystem.Object))]
    [HarmonyPrefix]
    private static void RewardsMenuTransitionInPrefix(RewardsMenu __instance, Il2CppSystem.Object menuContext)
    {
        try
        {
            var data = menuContext?.TryCast<RewardsMenuContext>();
            int itemsCount = data?.Rewards?.Length ?? -1;
            int seriesCount = data?.PackGroupings?.Length ?? -1;
            int rowsCount = __instance?._summaryItemRows?.Length ?? -1;
            bool largeDir = __instance?.MenuController?.LargePackOpeningDirector != null;
            bool medDir = __instance?.MenuController?.MediumPackOpeningDirector != null;
            bool smallDir = __instance?.MenuController?.SmallPackOpeningDirector != null;
            Plugin.Logger.LogInfo($"RewardsMenu.OnMenuTransitionIn items={itemsCount}, series={seriesCount}, rows={rowsCount}, size={data?.Size}, bundle={data?.Bundle?.ID ?? -1}, dirs=[S:{smallDir},M:{medDir},L:{largeDir}], summaryPrefab={__instance?._summaryItemPrefab != null}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"RewardsMenuTransitionInPrefix log error: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(RewardsMenu), nameof(RewardsMenu.OnMenuTransitionIn), typeof(Il2CppSystem.Object))]
    [HarmonyFinalizer]
    private static Exception? RewardsMenuTransitionInFinalizer(RewardsMenu __instance, Exception? __exception)
    {
        if (__exception == null) return null;
        Plugin.Logger.LogError($"RewardsMenu.OnMenuTransitionIn NRE/Exception caught cleanly: {__exception}");
        try { __instance?.SwitchToSummaryDisplay(); } catch { }
        return null;
    }

    [HarmonyPatch(typeof(RewardsMenu), nameof(RewardsMenu.StartRewardGroup), typeof(int))]
    [HarmonyFinalizer]
    private static Exception? RewardsMenuStartGroupFinalizer(RewardsMenu __instance, int index, Exception? __exception)
    {
        if (__exception == null) return null;
        Plugin.Logger.LogError($"RewardsMenu.StartRewardGroup({index}) exception caught: {__exception}");
        try { __instance?.SwitchToSummaryDisplay(); } catch { }
        return null;
    }

    [HarmonyPatch(typeof(RewardsMenu), nameof(RewardsMenu.DisplayNextReward))]
    [HarmonyFinalizer]
    private static Exception? RewardsMenuDisplayNextFinalizer(RewardsMenu __instance, Exception? __exception)
    {
        if (__exception == null) return null;
        Plugin.Logger.LogError($"RewardsMenu.DisplayNextReward exception caught: {__exception}");
        try { __instance?.SwitchToSummaryDisplay(); } catch { }
        return null;
    }

    [HarmonyPatch(typeof(RewardsMenu), nameof(RewardsMenu.CleanupOptionalRewardUI))]
    [HarmonyFinalizer]
    private static Exception? RewardsMenuCleanupFinalizer(Exception? __exception)
    {
        if (__exception == null) return null;
        Plugin.Logger.LogWarning($"RewardsMenu.CleanupOptionalRewardUI guarded: {__exception.Message}");
        return null;
    }

    [HarmonyPatch(typeof(RewardsMenu), nameof(RewardsMenu.SwitchToSummaryDisplay))]
    [HarmonyFinalizer]
    private static Exception? RewardsMenuSummaryFinalizer(Exception? __exception)
    {
        if (__exception == null) return null;
        Plugin.Logger.LogError($"RewardsMenu.SwitchToSummaryDisplay exception caught: {__exception}");
        return null;
    }

    [HarmonyPatch(typeof(SteamPurchasingService), nameof(SteamPurchasingService.Purchase), typeof(int))]
    [HarmonyPrefix]
    private static bool SteamPurchasePrefix(SteamPurchasingService __instance, int productID)
    {
        if (__instance == null) return true;
        try
        {
            Plugin.Logger.LogInfo($"SteamPurchasingService.Purchase(bundleId={productID}, steamInit={__instance._steamService?.Initialized ?? false})");
            if (__instance._steamService == null || !__instance._steamService.Initialized)
            {
                __instance._currentlyPurchasedBundleID = productID;
                try { __instance.NativeDialogOpened?.Invoke(); } catch { }
                ulong orderId = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                __instance.ClientAPIService?.VerifyPurchase("steam", true, 76561198000000001UL, productID, orderId, __instance._onVerifyPurchase);
                return false;
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"SteamPurchasePrefix error: {ex.Message}");
        }
        return true;
    }

    [HarmonyPatch(typeof(SteamPurchasingService), nameof(SteamPurchasingService.OnInitializePurchase), typeof(Response))]
    [HarmonyPostfix]
    private static void SteamOnInitPurchasePostfix(SteamPurchasingService __instance, Response response)
    {
        if (__instance == null || response == null || !response.Success)
            return;

        try
        {
            ulong orderId = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Plugin.Logger.LogInfo($"SteamPurchasingService.OnInitializePurchase succeeded -> completing bundle={__instance._currentlyPurchasedBundleID} locally (orderId={orderId})");
            __instance.OnMicroTxnAuthorizationResponse(true, 895670, orderId);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"SteamOnInitPurchasePostfix error: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(ClientAPIService), nameof(ClientAPIService.OnAPIWebRequestRedirected))]
    [HarmonyPrefix]
    private static void ApiRedirectLogPrefix(WebRequestMethod method, string fullURL)
    {
        Plugin.Logger.LogDebug($"HTTP {method} {fullURL}");
    }

    // --- Connectivity / Check Connection & Join guards ---

    internal static void ForceVerifierNetVerified(InternetReachabilityVerifier? verifier)
    {
        if (verifier == null)
            return;
        try
        {
            verifier.captivePortalDetectionMethod = InternetReachabilityVerifier.CaptivePortalDetectionMethod.Custom;
            verifier.customMethodURL = Plugin.ConfigData.ApiUrl.TrimEnd('/') + "/v61/api/static/news";
            verifier._status = InternetReachabilityVerifier.Status.NetVerified;
        }
        catch { }
    }

    [HarmonyPatch(typeof(InternetReachabilityVerifier), nameof(InternetReachabilityVerifier.Awake))]
    [HarmonyPostfix]
    private static void VerifierAwakePostfix(InternetReachabilityVerifier __instance)
    {
        ForceVerifierNetVerified(__instance);
    }

    [HarmonyPatch(typeof(InternetReachabilityVerifier), nameof(InternetReachabilityVerifier.Start))]
    [HarmonyPostfix]
    private static void VerifierStartPostfix(InternetReachabilityVerifier __instance)
    {
        ForceVerifierNetVerified(__instance);
    }

    [HarmonyPatch(typeof(InternetReachabilityVerifier), nameof(InternetReachabilityVerifier.status), MethodType.Getter)]
    [HarmonyPrefix]
    private static bool VerifierGetStatusPrefix(InternetReachabilityVerifier __instance, ref InternetReachabilityVerifier.Status __result)
    {
        if (__instance != null)
            __instance._status = InternetReachabilityVerifier.Status.NetVerified;
        __result = InternetReachabilityVerifier.Status.NetVerified;
        return false;
    }

    [HarmonyPatch(typeof(InternetReachabilityVerifier), nameof(InternetReachabilityVerifier.status), MethodType.Setter)]
    [HarmonyPrefix]
    private static bool VerifierSetStatusPrefix(InternetReachabilityVerifier __instance, ref InternetReachabilityVerifier.Status value)
    {
        if (value != InternetReachabilityVerifier.Status.NetVerified)
        {
            Plugin.Logger.LogDebug($"InternetReachabilityVerifier.set_status({value}) -> forcing NetVerified");
            value = InternetReachabilityVerifier.Status.NetVerified;
        }

        // Prevent redundant statusChangedDelegate callbacks once already NetVerified
        // (statusChangedDelegate invokes NeonService.OnNetworkStatusChanged -> StartReconnection).
        if (__instance != null && __instance._status == InternetReachabilityVerifier.Status.NetVerified)
            return false;

        return true;
    }

    [HarmonyPatch(typeof(InternetReachabilityVerifier), nameof(InternetReachabilityVerifier.forceReverification))]
    [HarmonyPrefix]
    private static bool VerifierForceReverificationPrefix(InternetReachabilityVerifier __instance)
    {
        // Bypass writing _status=PendingVerification directly and skip invoking statusChangedDelegate(1),
        // which otherwise causes NeonService.OnNetworkStatusChanged to suspend the UDP GameClient.
        ForceVerifierNetVerified(__instance);
        Plugin.Logger.LogDebug("InternetReachabilityVerifier.forceReverification suppressed -> keeping NetVerified");
        return false;
    }

    [HarmonyPatch(typeof(InternetReachabilityVerifier), nameof(InternetReachabilityVerifier.checkCaptivePortalDetectionResult))]
    [HarmonyPrefix]
    private static bool VerifierCheckResultPrefix(ref bool __result)
    {
        __result = true;
        return false;
    }

    [HarmonyPatch(typeof(ApplicationService), nameof(ApplicationService.OnStatusChanged))]
    [HarmonyPrefix]
    private static bool AppServiceOnStatusChangedPrefix(ApplicationService __instance, InternetReachabilityVerifier.Status newStatus)
    {
        ForceVerifierNetVerified(__instance?._verifier);

        if (newStatus != InternetReachabilityVerifier.Status.NetVerified)
        {
            Plugin.Logger.LogWarning($"ApplicationService.OnStatusChanged({newStatus}) suppressed to prevent Check Connection popup/reload");
            return false;
        }
        return true;
    }

    [HarmonyPatch(typeof(ApplicationService), "OnApplicationPause", typeof(bool))]
    [HarmonyPrefix]
    private static void AppServiceOnApplicationPausePrefix(ApplicationService __instance, bool pause)
    {
        // Refresh _timePause on desktop resume so alt-tabbing in a match never exceeds _appTimeOut and forces reload.
        if (!pause && __instance != null)
            __instance._timePause = Il2CppSystem.DateTime.UtcNow;
    }

    [HarmonyPatch(typeof(BootLoader), "OnNetworkStatusChanged", typeof(InternetReachabilityVerifier.Status))]
    [HarmonyPrefix]
    private static bool BootLoaderOnNetworkStatusChangedPrefix(BootLoader __instance, InternetReachabilityVerifier.Status newStatus)
    {
        ForceVerifierNetVerified(__instance?._verifier);
        if (newStatus != InternetReachabilityVerifier.Status.NetVerified)
        {
            Plugin.Logger.LogWarning($"BootLoader.OnNetworkStatusChanged({newStatus}) suppressed to prevent Check Connection popup/reload");
            return false;
        }
        return true;
    }

    [HarmonyPatch(typeof(BootLoader), "FailedInternet")]
    [HarmonyPrefix]
    private static bool BootLoaderFailedInternetPrefix(BootLoader __instance)
    {
        ForceVerifierNetVerified(__instance?._verifier);
        Plugin.Logger.LogWarning("BootLoader.FailedInternet suppressed to prevent Check Connection popup/reload");
        return false;
    }

    [HarmonyPatch(typeof(BootLoader), "OnApplicationPaused", typeof(bool))]
    [HarmonyPrefix]
    private static bool BootLoaderOnApplicationPausedPrefix(BootLoader __instance, bool pause)
    {
        if (!pause && __instance != null)
        {
            bool bootViewActive = __instance._view != null &&
                                  __instance._view.gameObject != null &&
                                  __instance._view.gameObject.activeInHierarchy;
            if (!bootViewActive)
            {
                Plugin.Logger.LogDebug("BootLoader.OnApplicationPaused(false) suppressed outside active boot view");
                return false;
            }
        }
        return true;
    }

    [HarmonyPatch(typeof(NeonService), "OnNetworkStatusChanged", typeof(InternetReachabilityVerifier.Status))]
    [HarmonyPrefix]
    private static bool NeonServiceOnNetworkStatusChangedPrefix(NeonService __instance, InternetReachabilityVerifier.Status newStatus)
    {
        // On LAN/Radmin, both SuspendClient() (when reachability reports NotReachable) and
        // ResumeClient() -> StartReconnection() (even on NetVerified) tear down active UDP matches.
        if (newStatus != InternetReachabilityVerifier.Status.NetVerified)
        {
            Plugin.Logger.LogWarning($"NeonService.OnNetworkStatusChanged({newStatus}) suppressed (preventing SuspendClient)");
            return false;
        }

        var status = __instance?._client?.Status;
        if (status == Neon.Core.Client.ConnectionStatus.Connected ||
            status == Neon.Core.Client.ConnectionStatus.Connecting)
        {
            Plugin.Logger.LogDebug($"NeonService.OnNetworkStatusChanged({newStatus}) suppressed while client state={status}");
            return false;
        }

        return false;
    }

    [HarmonyPatch(typeof(NeonService), "OnApplicationPaused", typeof(bool))]
    [HarmonyPrefix]
    private static bool NeonServiceOnApplicationPausedPrefix(NeonService __instance, bool paused)
    {
        // On Windows PC, alt-tab focus loss suspends and then forces StartReconnection() on resume.
        var status = __instance?._client?.Status;
        if (status == Neon.Core.Client.ConnectionStatus.Connected ||
            status == Neon.Core.Client.ConnectionStatus.Connecting)
        {
            Plugin.Logger.LogDebug($"NeonService.OnApplicationPaused({paused}) suppressed while client state={status}");
            return false;
        }
        return true;
    }

    [HarmonyPatch(typeof(ArmajetGameCore), "HandleMsgPlayerIsReadySet", typeof(IServerClient), typeof(DataReader))]
    [HarmonyPrefix]
    private static bool HandleMsgPlayerIsReadySetPrefix(ArmajetGameCore __instance, IServerClient? sender)
    {
        uint cid = 0;
        int hostUid = -1;
        bool isCustom = false;
        int maxPlayers = -1;
        try
        {
            cid = sender?.ClientID ?? 0;
            hostUid = __instance?.Session?.CustomGameHostUserID ?? -1;
            isCustom = __instance?.Session?.IsCustom ?? false;
            if (__instance != null && __instance._playlist == null)
            {
                // Non-host branch reads _playlist.MaxPlayers; ensure non-null to prevent NullReferenceException.
                int fallbackMax = Math.Max(2, __instance.Session?.MaxPlayers ?? 6);
                __instance._playlist = new Playlist { Name = "ServerPlaylist", MaxPlayers = fallbackMax };
                Plugin.Logger.LogWarning($"HandleMsgPlayerIsReadySet: injected fallback Playlist(MaxPlayers={fallbackMax}) because _playlist was null");
            }
            maxPlayers = __instance?._playlist?.MaxPlayers ?? -1;
        }
        catch { }

        Plugin.Logger.LogInfo($"ArmajetGameCore.HandleMsgPlayerIsReadySet(senderCid={cid}, customHostUid={hostUid}, isCustom={isCustom}, maxPlayers={maxPlayers})");
        return true;
    }

    [HarmonyPatch(typeof(ApplicationService), nameof(ApplicationService.OnSceneChanged))]
    [HarmonyPrefix]
    private static void AppServiceOnSceneChangedPrefix(ApplicationService __instance, string oldScene, string newScene)
    {
        ForceVerifierNetVerified(__instance?._verifier);
        Plugin.Logger.LogInfo($"ApplicationService.OnSceneChanged: {oldScene} -> {newScene}");

        if (string.Equals(newScene, "Menus", StringComparison.Ordinal) &&
            string.Equals(oldScene, "Gameplay", StringComparison.Ordinal))
        {
            try
            {
                if (Plugin.LastNeonService?._loopbackService != null && Plugin.LastNeonService._loopbackService.IsRunning)
                    Plugin.LastNeonService._loopbackService.Stop();
            }
            catch { }

            if (!string.IsNullOrEmpty(Plugin.ActiveHostedRoomCode))
                Plugin.UnregisterRoomAsync();
            Plugin.PendingAutoQuickPlayRoomCode = null;
            Plugin.LastJoinAttemptRoomCode = null;
            try
            {
                if (Plugin.LastMatcherService != null)
                {
                    Plugin.LastMatcherService.IsMatchingWithParty = false;
                    if (Plugin.LastMatcherService.CurrentState != MatcherService.State.Idle)
                        Plugin.LastMatcherService.SetState(MatcherService.State.Idle);
                }
                if (Plugin.LastPartyService != null && Plugin.LastPartyService.IsLocalPlayerInParty)
                    Plugin.LastPartyService.SetGameServerPings(null);
            }
            catch { }
        }
    }

    private static ArmajetRoom? _activeArmajetRoom;

    [HarmonyPatch(typeof(ArmajetRoom), nameof(ArmajetRoom.InitGame))]
    [HarmonyPostfix]
    private static void ArmajetRoomInitGamePostfix(ArmajetRoom __instance)
    {
        _activeArmajetRoom = __instance;
        try
        {
            var sess = __instance?.GameInstance?.Session;
            if (sess != null && !Plugin.LastHostedMatchWasCustom && sess.IsCustom)
            {
                sess.IsCustom = false;
                Plugin.Logger.LogInfo("ArmajetRoom.InitGame -> cleared Session.IsCustom for Versus/Survival (auto-join enabled)");
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"ArmajetRoomInitGamePostfix: {ex.Message}");
        }
    }

    private static void EnsureClientAssignedToServerTeam(ArmajetRoom room, IServerClient? client)
    {
        if (room == null || client == null)
            return;

        var info = room.ServerInfo;
        var core = room.GameInstance;
        if (info == null || core == null || info.NumTeams <= 1)
            return;

        int uid = 0;
        try { uid = room.GameServer?.GetUserData(client)?.Data?.UserID ?? 0; } catch { }
        if (uid <= 0)
            return;

        var teams = info.Teams;
        if (teams == null || teams.Length < 2)
        {
            teams = new Il2CppReferenceArray<MatchmakingTeam>(new[]
            {
                new MatchmakingTeam { ID = 1, Members = new Il2CppStructArray<int>(0) },
                new MatchmakingTeam { ID = 2, Members = new Il2CppStructArray<int>(0) }
            });
            info.Teams = teams;
        }

        for (int i = 0; i < teams.Length; i++)
        {
            var m = teams[i]?.Members;
            if (m == null) continue;
            for (int j = 0; j < m.Length; j++)
            {
                if (m[j] == uid)
                    return;
            }
        }

        var assigned = core.AutoAssignTeam();
        int idx = assigned == GameTeam.Team2 ? 1 : 0;
        var targetTeam = teams[idx];
        if (targetTeam == null)
        {
            targetTeam = new MatchmakingTeam { ID = idx + 1, Members = new Il2CppStructArray<int>(0) };
            teams[idx] = targetTeam;
        }

        var prev = targetTeam.Members;
        int prevLen = prev?.Length ?? 0;
        var next = new Il2CppStructArray<int>(prevLen + 1);
        for (int i = 0; i < prevLen; i++)
            next[i] = prev![i];
        next[prevLen] = uid;
        targetTeam.Members = next;
        Plugin.Logger.LogInfo($"Assigned uid={uid} to balanced ServerInfo team {assigned} (index={idx}) before ProcessRequestJoin");
    }

    [HarmonyPatch(typeof(ArmajetRoom), nameof(ArmajetRoom.OnClientJoined), typeof(IServerClient), typeof(DataWriter))]
    [HarmonyPrefix]
    private static void ArmajetRoomOnClientJoinedPrefix(ArmajetRoom __instance, IServerClient client, out bool __state)
    {
        _activeArmajetRoom = __instance;
        __state = false;
        try
        {
            var sess = __instance?.GameInstance?.Session;
            if (sess != null && sess.IsCustom && !sess.PauseOnDisconnect)
            {
                sess.PauseOnDisconnect = true;
                __state = true;
            }
            if (__instance != null && sess != null && !sess.IsCustom)
                EnsureClientAssignedToServerTeam(__instance, client);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"ArmajetRoomOnClientJoinedPrefix: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(PlayerEntity), nameof(PlayerEntity.InitPlayer))]
    [HarmonyPrefix]
    private static void PlayerEntityInitPlayerPrefix(ref GameTeam preferredTeam, IServerClient? ownerClient)
    {
        try
        {
            if (ownerClient != null && preferredTeam == GameTeam.None)
            {
                var core = _activeArmajetRoom?.GameInstance;
                if (core?.GameMode != null && core.GameMode.IsTeamBased)
                {
                    preferredTeam = core.AutoAssignTeam();
                    Plugin.Logger.LogInfo($"PlayerEntity.InitPlayer auto-assigned human client team -> {preferredTeam}");
                }
            }
        }
        catch { }
    }

    [HarmonyPatch(typeof(ArmajetRoom), nameof(ArmajetRoom.OnClientJoined), typeof(IServerClient), typeof(DataWriter))]
    [HarmonyPostfix]
    private static void ArmajetRoomOnClientJoinedPostfix(ArmajetRoom __instance, IServerClient client, bool __state)
    {
        try
        {
            if (__state && __instance?.GameInstance?.Session != null)
                __instance.GameInstance.Session.PauseOnDisconnect = false;

            uint cid = 0;
            try { cid = client?.ClientID ?? 0; } catch { }
            Plugin.Logger.LogInfo($"ArmajetRoom.OnClientJoined(client={cid}, isCustom={__instance?.GameInstance?.Session?.IsCustom}, joinQueue={__instance?._joinQueue?.Count ?? -1}, spectators={__instance?._spectators?.Count ?? -1})");
        }
        catch { }
    }

    [HarmonyPatch(typeof(ArmajetRoom), nameof(ArmajetRoom.CanAddClient))]
    [HarmonyPostfix]
    private static void ArmajetRoomCanAddClientPostfix(ArmajetRoom __instance, IServerClient client, GameTeam preferredTeam, ref JoinGameStatus __result)
    {
        uint cid = 0;
        try { cid = client?.ClientID ?? 0; } catch { }
        Plugin.Logger.LogInfo($"ArmajetRoom.CanAddClient(client={cid}, team={preferredTeam}) -> {__result}");
        if (__result == JoinGameStatus.InProgress || __result == JoinGameStatus.LastMinute)
        {
            Plugin.Logger.LogInfo($"ArmajetRoom.CanAddClient overriding {__result} -> Allowed");
            __result = JoinGameStatus.Allowed;
        }
    }

    [HarmonyPatch(typeof(JoinCustomGameController), nameof(JoinCustomGameController.OnEnable))]
    [HarmonyPostfix]
    private static void JoinCustomOnEnablePostfix(JoinCustomGameController __instance)
    {
        try
        {
            if (__instance?._joinGameButton != null)
                __instance._joinGameButton.interactable = true;
            Plugin.Logger.LogInfo($"JoinCustomGameController.OnEnable -> btnInteractable={__instance?._joinGameButton?.interactable}");
        }
        catch { }
    }

    private static UIInputController.InputType _lastLoggedInputType = UIInputController.InputType.Standalone;
    private static bool _hasLoggedInputType;
    private static UIInputController.InputType _pendingInputType = UIInputController.InputType.Standalone;
    private static int _pendingInputFrames;
    private static long _pendingInputSinceMs;

    [HarmonyPatch(typeof(UIInputController), nameof(UIInputController.Initialize))]
    [HarmonyPostfix]
    private static void UIInputInitializePostfix(UIInputController __instance)
    {
        if (__instance == null) return;
        if (Plugin.ConfigData.InputMode == "KEYBOARD")
            __instance.ForceStandaloneInput = true;
        else if (Plugin.ConfigData.InputMode == "GAMEPAD")
            __instance.ForceStandaloneInput = false;
    }

    [HarmonyPatch(typeof(UIInputController), "ChooseActiveInput")]
    [HarmonyPostfix]
    private static void UIInputChooseActiveInputPostfix(UIInputController __instance, ref UIInputController.InputType __result)
    {
        if (__instance == null) return;

        var mode = Plugin.ConfigData.InputMode;
        if (mode == "KEYBOARD")
        {
            __instance.ForceStandaloneInput = true;
            __result = UIInputController.InputType.Standalone;
            return;
        }
        if (mode == "GAMEPAD")
        {
            __instance.ForceStandaloneInput = false;
            __result = UIInputController.InputType.Gamepad;
            return;
        }

        // AUTO mode: require sustained input across >= 6 frames or >= 120 ms before switching active device
        var current = __instance.ActiveInput;
        if (__result == current)
        {
            _pendingInputFrames = 0;
            _pendingInputSinceMs = 0;
            return;
        }

        long now = Environment.TickCount64;
        if (_pendingInputFrames == 0 || _pendingInputType != __result)
        {
            _pendingInputType = __result;
            _pendingInputFrames = 1;
            _pendingInputSinceMs = now;
            __result = current;
            return;
        }

        _pendingInputFrames++;
        if (_pendingInputFrames < 6 && (now - _pendingInputSinceMs) < 120)
        {
            __result = current;
            return;
        }

        _pendingInputFrames = 0;
        _pendingInputSinceMs = 0;
        if (!_hasLoggedInputType || _lastLoggedInputType != __result)
        {
            _hasLoggedInputType = true;
            _lastLoggedInputType = __result;
            Plugin.Logger.LogInfo($"[Input] ActiveInput switched: {current} -> {__result}");
        }
    }
}

internal static class DiagnosticPatches
{
    internal static void ApplyAll(Harmony harmony)
    {
        TryPatch(harmony, typeof(MessageBox), nameof(MessageBox.Show), prefix: nameof(MessageBoxShowPrefix));
        TryPatch(harmony, typeof(ReconnectController), nameof(ReconnectController.OnReconnecting), prefix: nameof(ReconnectControllerPrefix));
        TryPatch(harmony, typeof(ReconnectDialog), nameof(ReconnectDialog.Display), prefix: nameof(ReconnectDialogPrefix));
        TryPatch(harmony, typeof(DisconnectPauseDialog), nameof(DisconnectPauseDialog.Display), prefix: nameof(DisconnectPauseDialogPrefix));
        TryPatch(harmony, typeof(ArmajetRoom), nameof(ArmajetRoom.OnUnhandledRoomException), prefix: nameof(ArmajetRoomExceptionPrefix));
        TryPatch(harmony, typeof(ArmajetRoom), nameof(ArmajetRoom.HandleMsgRequestJoin), prefix: nameof(HandleMsgRequestJoinPrefix));
        TryPatch(harmony, typeof(ArmajetClientService), nameof(ArmajetClientService.OnRequestJoin), prefix: nameof(ClientOnRequestJoinPrefix));
        TryPatch(harmony, typeof(ArmajetClientService), nameof(ArmajetClientService.OnJoinRequestResponse), prefix: nameof(ClientOnJoinRequestResponsePrefix));
        TryPatch(harmony, typeof(JoinButtonView), nameof(JoinButtonView.HandleVisibility), postfix: nameof(JoinButtonVisibilityPostfix));
        TryPatch(harmony, typeof(JoinButtonView), nameof(JoinButtonView.OnButtonPressed), prefix: nameof(JoinButtonPressedPrefix));
        TryPatch(harmony, typeof(ScoreboardViewV2), nameof(ScoreboardViewV2.OnJoinButtonPressed), prefix: nameof(ScoreboardJoinPressedPrefix));
        TryPatch(harmony, typeof(JoinCustomGameController), nameof(JoinCustomGameController.OnJoinGameClicked), prefix: nameof(JoinCustomClickedPrefix));
        TryPatch(harmony, typeof(ArmajetGame.Server.ArmajetServer), nameof(ArmajetGame.Server.ArmajetServer.ServerOnClientConnected), prefix: nameof(ServerOnClientConnectedPrefix));
        TryPatch(harmony, typeof(ArmajetGame.Server.ArmajetServer), nameof(ArmajetGame.Server.ArmajetServer.ServerOnClientDisconnected), prefix: nameof(ServerOnClientDisconnectedPrefix));
        TryPatch(harmony, typeof(ArmajetLoopbackService), nameof(ArmajetLoopbackService.Stop), prefix: nameof(LoopbackStopPrefix));
        TryPatch(harmony, typeof(ArmajetGame.Server.ArmajetServer), nameof(ArmajetGame.Server.ArmajetServer.Stop), prefix: nameof(ArmajetServerStopPrefix));
        TryPatch(harmony, typeof(NetcodeIO.NET.Server), nameof(NetcodeIO.NET.Server.Stop), prefix: nameof(NetcodeServerStopLogPrefix));
        TryPatch(harmony, typeof(Application), "get_internetReachability", prefix: nameof(ApplicationInternetReachabilityPrefix));
        TryPatch(harmony, typeof(Neon.Core.Client.GameClient), nameof(Neon.Core.Client.GameClient.SuspendClient), prefix: nameof(GameClientSuspendPrefix));
        TryPatch(harmony, typeof(Neon.Core.Client.GameClient), nameof(Neon.Core.Client.GameClient.ResumeClient), prefix: nameof(GameClientResumePrefix));
        TryPatch(harmony, typeof(BootLoader), "ReloadApp", prefix: nameof(BootLoaderReloadAppPrefix));
        TryPatch(harmony, typeof(ArmajetClientService), nameof(ArmajetClientService.OnCozyBarPressed), prefix: nameof(OnCozyBarPressedPrefix));
        TryPatch(harmony, typeof(ArmajetClientService), "SendMsgPlayerIsReadySet", prefix: nameof(SendMsgPlayerIsReadySetPrefix));
    }

    private static void TryPatch(Harmony harmony, Type targetType, string methodName, string? prefix = null, string? postfix = null)
    {
        try
        {
            var original = AccessTools.Method(targetType, methodName);
            if (original == null)
            {
                Plugin.Logger.LogWarning($"DiagnosticPatch skipped: {targetType.FullName}.{methodName} not found");
                return;
            }
            var pre = prefix != null ? new HarmonyMethod(typeof(DiagnosticPatches), prefix) : null;
            var post = postfix != null ? new HarmonyMethod(typeof(DiagnosticPatches), postfix) : null;
            harmony.Patch(original, prefix: pre, postfix: post);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"DiagnosticPatch skipped ({targetType.FullName}.{methodName}): {ex.Message}");
        }
    }

    private static void MessageBoxShowPrefix(string title, string description, MessageBoxType type)
    {
        Plugin.Logger.LogWarning($"MessageBox.Show(type={type}, title={title}, desc={description})\n{Environment.StackTrace}");
    }

    private static void ReconnectControllerPrefix(bool isUploadIssue)
    {
        Plugin.Logger.LogWarning($"ReconnectController.OnReconnecting(isUploadIssue={isUploadIssue})\n{Environment.StackTrace}");
    }

    private static void ReconnectDialogPrefix(bool active, bool isUploadIssue)
    {
        Plugin.Logger.LogWarning($"ReconnectDialog.Display(active={active}, isUploadIssue={isUploadIssue})");
    }

    private static void DisconnectPauseDialogPrefix(bool active)
    {
        Plugin.Logger.LogWarning($"DisconnectPauseDialog.Display(active={active})");
    }

    private static void ArmajetRoomExceptionPrefix(Il2CppSystem.Exception e)
    {
        try
        {
            string typeName = e?.GetIl2CppType()?.FullName ?? "<null>";
            string msg = e?.Message ?? "<null>";
            string st = e?.StackTrace ?? "<no stack>";
            string inner = e?.InnerException != null ? $"\nInner ({e.InnerException.GetIl2CppType()?.FullName}): {e.InnerException.Message}\n{e.InnerException.StackTrace}" : "";
            Plugin.Logger.LogError($"ArmajetRoom.OnUnhandledRoomException [{typeName}]: {msg}\n{st}{inner}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"ArmajetRoom.OnUnhandledRoomException (failed formatting: {ex.Message})");
        }
    }

    private static void HandleMsgRequestJoinPrefix(IServerClient sender)
    {
        uint cid = 0;
        try { cid = sender?.ClientID ?? 0; } catch { }
        Plugin.Logger.LogInfo($"ArmajetRoom.HandleMsgRequestJoin(sender={cid})");
    }

    private static void ClientOnRequestJoinPrefix(GameTeam preferredTeam)
    {
        Plugin.Logger.LogInfo($"ArmajetClientService.OnRequestJoin(team={preferredTeam})");
    }

    private static void ClientOnJoinRequestResponsePrefix()
    {
        Plugin.Logger.LogInfo("ArmajetClientService.OnJoinRequestResponse called");
    }

    private static void JoinButtonVisibilityPostfix(JoinButtonView __instance, GameState gameState, GameplayUIState uiState)
    {
        try
        {
            bool active = __instance?._pressedButton?.gameObject?.activeSelf ?? false;
            Plugin.Logger.LogDebug($"JoinButtonView.HandleVisibility(gameState={gameState}, uiState={uiState}) -> active={active}");
        }
        catch { }
    }

    private static void JoinButtonPressedPrefix(JoinButtonView __instance)
    {
        Plugin.Logger.LogInfo($"JoinButtonView.OnButtonPressed (hasSignal={__instance?.RequestJoinSignal != null})");
    }

    private static void ScoreboardJoinPressedPrefix(ScoreboardJoinButton button)
    {
        Plugin.Logger.LogInfo($"ScoreboardViewV2.OnJoinButtonPressed(team={button?.Team})");
    }

    private static void JoinCustomClickedPrefix(JoinCustomGameController __instance)
    {
        string code = "";
        bool interactable = false;
        try
        {
            code = __instance?._codeEntry?.text ?? "";
            interactable = __instance?._joinGameButton?.interactable ?? false;
        }
        catch { }
        Plugin.Logger.LogInfo($"JoinCustomGameController.OnJoinGameClicked(code='{code}', interactable={interactable})");
    }

    private static void ServerOnClientConnectedPrefix(ArmajetGame.Server.ArmajetServer __instance, IServerClient client)
    {
        uint cid = 0;
        bool approved = false;
        int rooms = -1;
        try
        {
            cid = client?.ClientID ?? 0;
            approved = client?.Approved ?? false;
            rooms = __instance?.Server?.Rooms?.Count ?? -1;
        }
        catch { }
        Plugin.Logger.LogInfo($"ArmajetServer.ServerOnClientConnected(client={cid}, approved={approved}, rooms={rooms})");
    }

    private static void ServerOnClientDisconnectedPrefix(IServerClient client)
    {
        uint cid = 0;
        try { cid = client?.ClientID ?? 0; } catch { }
        Plugin.Logger.LogWarning($"ArmajetServer.ServerOnClientDisconnected(client={cid})");
    }

    private static void LoopbackStopPrefix()
    {
        Plugin.Logger.LogWarning($"ArmajetLoopbackService.Stop called!\n{Environment.StackTrace}");
    }

    private static void ArmajetServerStopPrefix()
    {
        Plugin.Logger.LogWarning($"ArmajetServer.Stop called!\n{Environment.StackTrace}");
    }

    private static void NetcodeServerStopLogPrefix()
    {
        Plugin.Logger.LogWarning($"NetcodeIO.NET.Server.Stop called!\n{Environment.StackTrace}");
    }

    private static bool ApplicationInternetReachabilityPrefix(ref NetworkReachability __result)
    {
        __result = NetworkReachability.ReachableViaLocalAreaNetwork;
        return false;
    }

    private static bool GameClientSuspendPrefix(Neon.Core.Client.GameClient __instance)
    {
        var st = __instance?.Status ?? Neon.Core.Client.ConnectionStatus.Disconnected;
        if (st == Neon.Core.Client.ConnectionStatus.Connected || st == Neon.Core.Client.ConnectionStatus.Connecting)
        {
            Plugin.Logger.LogWarning($"GameClient.SuspendClient suppressed while status={st}\n{Environment.StackTrace}");
            return false;
        }
        Plugin.Logger.LogInfo($"GameClient.SuspendClient(status={st})");
        return true;
    }

    private static bool GameClientResumePrefix(Neon.Core.Client.GameClient __instance, ref bool __result)
    {
        var st = __instance?.Status ?? Neon.Core.Client.ConnectionStatus.Disconnected;
        if (st == Neon.Core.Client.ConnectionStatus.Connected)
        {
            Plugin.Logger.LogWarning($"GameClient.ResumeClient suppressed while already Connected (preventing StartReconnection)\n{Environment.StackTrace}");
            __result = true;
            return false;
        }
        Plugin.Logger.LogInfo($"GameClient.ResumeClient(status={st})");
        return true;
    }

    private static void BootLoaderReloadAppPrefix()
    {
        Plugin.Logger.LogWarning($"BootLoader.ReloadApp triggered!\n{Environment.StackTrace}");
    }

    private static void OnCozyBarPressedPrefix(ArmajetClientService __instance)
    {
        try
        {
            int uid = __instance?.PlayerCache?.UserID ?? -1;
            int hostUid = __instance?.GameInstance?.Session?.CustomGameHostUserID ?? -1;
            bool isCustom = __instance?.GameInstance?.Session?.IsCustom ?? false;
            bool isReady = __instance?.LocalPlayer?.IsReady ?? false;
            Plugin.Logger.LogInfo($"ArmajetClientService.OnCozyBarPressed(uid={uid}, customHostUid={hostUid}, isCustom={isCustom}, curIsReady={isReady})");
        }
        catch
        {
            Plugin.Logger.LogInfo("ArmajetClientService.OnCozyBarPressed");
        }
    }

    private static void SendMsgPlayerIsReadySetPrefix(bool isReady)
    {
        Plugin.Logger.LogInfo($"ArmajetClientService.SendMsgPlayerIsReadySet(isReady={isReady})");
    }
}
