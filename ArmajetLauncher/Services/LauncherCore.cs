using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ArmajetLauncher.Services;

public sealed class LauncherSettings
{
    public string GameDir { get; set; } = string.Empty;
    public string Mode { get; set; } = "Player"; // "Player" or "Host"
    public string ServerUrl { get; set; } = "http://127.0.0.1:5050/";
    public string HostPublicIp { get; set; } = "AUTO";
    public int UdpPort { get; set; } = 7777;
    public string RoomCode { get; set; } = "ARMA1";
    public string InputMode { get; set; } = "AUTO"; // "AUTO", "KEYBOARD", "GAMEPAD"
    public bool LaunchViaSteam { get; set; } = false;
}

public sealed class LauncherDefaults
{
    public string DefaultServerUrl { get; set; } = "http://127.0.0.1:5050/";
    public string DefaultMode { get; set; } = "Player";
    public string GitHubRepo { get; set; } = "MuhammedGulgonul/ArmajetRevival";

    public static LauncherDefaults Load()
    {
        var defaults = new LauncherDefaults();
        var iniPath = Path.Combine(AppContext.BaseDirectory, "launcher_defaults.ini");
        if (!File.Exists(iniPath))
            return defaults;

        try
        {
            foreach (var rawLine in File.ReadAllLines(iniPath))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                    continue;

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var val = line[(eq + 1)..].Trim();

                if (key.Equals("DefaultServerUrl", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                    defaults.DefaultServerUrl = LauncherCore.NormalizeServerUrl(val);
                else if (key.Equals("DefaultMode", StringComparison.OrdinalIgnoreCase) &&
                         (val.Equals("Player", StringComparison.OrdinalIgnoreCase) || val.Equals("Host", StringComparison.OrdinalIgnoreCase)))
                    defaults.DefaultMode = val.Equals("Host", StringComparison.OrdinalIgnoreCase) ? "Host" : "Player";
                else if (key.Equals("GitHubRepo", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                    defaults.GitHubRepo = val;
            }
        }
        catch
        {
            // Ignore malformed optional defaults file.
        }
        return defaults;
    }
}

public sealed class InstallState
{
    public bool GameFound { get; init; }
    public bool BepInExInstalled { get; init; }
    public bool ModInstalled { get; init; }
    public string? ModSha256 { get; init; }
    public string? CurrentIniApiUrl { get; init; }
    public string? CurrentIniHostPublicIp { get; init; }
    public int? CurrentIniUdpPort { get; init; }
    public string? CurrentIniRoomCode { get; init; }
    public string? CurrentIniInputMode { get; init; }
}

public sealed class ActiveRoomSummary
{
    public string Code { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public int MaxPlayers { get; init; } = 8;
}

public sealed class ServerStatusResult
{
    public bool Online { get; init; }
    public long PingMs { get; init; }
    public string? Version { get; init; }
    public int ActiveRooms { get; init; }
    public List<ActiveRoomSummary> Rooms { get; init; } = new();
    public bool ModAvailable { get; init; }
    public string? ModSha256 { get; init; }
    public long? ModSize { get; init; }
    public bool PackAvailable { get; init; }
    public long? PackSize { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class LocalNetworkIpInfo
{
    public string Ip { get; init; } = string.Empty;
    public string InterfaceName { get; init; } = string.Empty;
    public bool IsPreferredVpn { get; init; }
    public override string ToString() => $"{Ip} ({InterfaceName})";
}

public static class LauncherCore
{
    public const string ArmajetSteamAppId = "895670";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(3)
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static string SettingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ArmajetRevival");

    private static string SettingsPath => Path.Combine(SettingsDir, "launcher_settings.json");

    public static LauncherSettings LoadSettings(LauncherDefaults defaults)
    {
        bool hadSaved = false;
        LauncherSettings settings;
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath, Encoding.UTF8);
                settings = JsonSerializer.Deserialize<LauncherSettings>(json, JsonOptions) ?? new LauncherSettings();
                hadSaved = true;
            }
            else
            {
                settings = new LauncherSettings();
            }
        }
        catch
        {
            settings = new LauncherSettings();
        }

        if (!hadSaved)
        {
            settings.ServerUrl = defaults.DefaultServerUrl;
            settings.Mode = defaults.DefaultMode;
        }

        if (string.IsNullOrWhiteSpace(settings.GameDir) || !IsValidArmajetDir(settings.GameDir))
        {
            settings.GameDir = DetectArmajetGameDir() ?? settings.GameDir;
        }

        // If first run without launcher_defaults.ini, adopt existing armajet_server.ini ApiUrl when valid
        if (!hadSaved &&
            defaults.DefaultServerUrl == "http://127.0.0.1:5050/" &&
            IsValidArmajetDir(settings.GameDir))
        {
            var state = InspectInstallState(settings.GameDir);
            if (!string.IsNullOrWhiteSpace(state.CurrentIniApiUrl))
            {
                settings.ServerUrl = NormalizeServerUrl(state.CurrentIniApiUrl);
                if (!string.IsNullOrWhiteSpace(state.CurrentIniHostPublicIp))
                    settings.HostPublicIp = state.CurrentIniHostPublicIp;
                if (state.CurrentIniUdpPort is > 0 and <= 65535)
                    settings.UdpPort = state.CurrentIniUdpPort.Value;
                if (!string.IsNullOrWhiteSpace(state.CurrentIniRoomCode))
                    settings.RoomCode = state.CurrentIniRoomCode;
                if (!string.IsNullOrWhiteSpace(state.CurrentIniInputMode))
                    settings.InputMode = state.CurrentIniInputMode;
            }
        }

        settings.Mode = settings.Mode.Equals("Host", StringComparison.OrdinalIgnoreCase) ? "Host" : "Player";
        settings.InputMode = NormalizeInputMode(settings.InputMode);
        settings.ServerUrl = NormalizeServerUrl(settings.ServerUrl);
        if (string.IsNullOrWhiteSpace(settings.HostPublicIp))
            settings.HostPublicIp = "AUTO";
        if (settings.UdpPort <= 0 || settings.UdpPort > 65535)
            settings.UdpPort = 7777;
        if (string.IsNullOrWhiteSpace(settings.RoomCode))
            settings.RoomCode = "ARMA1";

        return settings;
    }

    public static void SaveSettings(LauncherSettings settings)
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsPath, json, Encoding.UTF8);
        }
        catch
        {
            // Non-fatal if settings folder is read-only.
        }
    }

    public static string NormalizeInputMode(string? raw)
    {
        var v = (raw ?? string.Empty).Trim().ToUpperInvariant();
        if (v is "KEYBOARD" or "KB" or "KBM" or "STANDALONE")
            return "KEYBOARD";
        if (v is "GAMEPAD" or "CONTROLLER" or "PAD")
            return "GAMEPAD";
        return "AUTO";
    }

    public static string NormalizeServerUrl(string? raw)
    {
        var s = (raw ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(s))
            return "http://127.0.0.1:5050/";

        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            s = "http://" + s;
        }

        // Append default port 5050 when http:// is given without an explicit :port
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            bool hasExplicitPort = Regex.IsMatch(s, @"^https?://\[?[^\s/\]]+\]?:\d+", RegexOptions.IgnoreCase);
            if (!hasExplicitPort && uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            {
                var ub = new UriBuilder(uri) { Port = 5050 };
                uri = ub.Uri;
            }

            var text = uri.GetLeftPart(UriPartial.Path);
            if (!text.EndsWith('/'))
                text += "/";
            return text;
        }

        return s.EndsWith('/') ? s : s + "/";
    }

    public static bool IsValidArmajetDir(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "Armajet.exe"));

    public static string? DetectArmajetGameDir()
    {
        var candidates = new List<string>();
        var steamPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var cu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (cu?.GetValue("SteamPath") is string p1 && !string.IsNullOrWhiteSpace(p1))
                steamPaths.Add(p1.Replace('/', '\\'));
        }
        catch { }

        try
        {
            using var lm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            if (lm?.GetValue("InstallPath") is string p2 && !string.IsNullOrWhiteSpace(p2))
                steamPaths.Add(p2.Replace('/', '\\'));
        }
        catch { }

        steamPaths.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"));

        foreach (var steamPath in steamPaths)
        {
            candidates.Add(Path.Combine(steamPath, "steamapps", "common", "Armajet"));

            foreach (var vdfPath in new[]
            {
                Path.Combine(steamPath, "steamapps", "libraryfolders.vdf"),
                Path.Combine(steamPath, "config", "libraryfolders.vdf")
            })
            {
                if (!File.Exists(vdfPath))
                    continue;
                try
                {
                    var text = File.ReadAllText(vdfPath);
                    foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase))
                    {
                        var libPath = m.Groups[1].Value.Replace("\\\\", "\\");
                        if (!string.IsNullOrWhiteSpace(libPath))
                            candidates.Add(Path.Combine(libPath, "steamapps", "common", "Armajet"));
                    }
                }
                catch { }
            }
        }

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    continue;
                var root = drive.RootDirectory.FullName;
                candidates.Add(Path.Combine(root, "SteamLibrary", "steamapps", "common", "Armajet"));
                candidates.Add(Path.Combine(root, "Steam", "steamapps", "common", "Armajet"));
                candidates.Add(Path.Combine(root, "Program Files (x86)", "Steam", "steamapps", "common", "Armajet"));
                candidates.Add(Path.Combine(root, "Games", "Armajet"));
            }
        }
        catch { }

        foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsValidArmajetDir(dir))
                return Path.GetFullPath(dir);
        }

        return null;
    }

    public static InstallState InspectInstallState(string? gameDir)
    {
        if (!IsValidArmajetDir(gameDir))
            return new InstallState { GameFound = false };

        var root = Path.GetFullPath(gameDir!);
        bool bepInEx =
            File.Exists(Path.Combine(root, "winhttp.dll")) &&
            File.Exists(Path.Combine(root, "doorstop_config.ini")) &&
            File.Exists(Path.Combine(root, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll")) &&
            Directory.Exists(Path.Combine(root, "dotnet"));

        var modPath = Path.Combine(root, "BepInEx", "plugins", "ArmajetRevival.dll");
        bool modInstalled = File.Exists(modPath);
        string? modHash = modInstalled ? ComputeFileSha256(modPath) : null;

        string? iniApiUrl = null, iniHostIp = null, iniRoom = null, iniInputMode = null;
        int? iniUdp = null;
        var iniPath = Path.Combine(root, "armajet_server.ini");
        if (File.Exists(iniPath))
        {
            try
            {
                foreach (var rawLine in File.ReadAllLines(iniPath))
                {
                    var line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                        continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var k = line[..eq].Trim();
                    var v = line[(eq + 1)..].Trim();
                    if (k.Equals("ApiUrl", StringComparison.OrdinalIgnoreCase)) iniApiUrl = v;
                    else if (k.Equals("HostPublicIp", StringComparison.OrdinalIgnoreCase)) iniHostIp = v;
                    else if (k.Equals("UdpPort", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out int port)) iniUdp = port;
                    else if (k.Equals("RoomCode", StringComparison.OrdinalIgnoreCase)) iniRoom = v;
                    else if (k.Equals("InputMode", StringComparison.OrdinalIgnoreCase)) iniInputMode = NormalizeInputMode(v);
                    else if (k.Equals("ForceKeyboardMouse", StringComparison.OrdinalIgnoreCase) &&
                             (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1"))
                        iniInputMode = "KEYBOARD";
                }
            }
            catch { }
        }

        return new InstallState
        {
            GameFound = true,
            BepInExInstalled = bepInEx,
            ModInstalled = modInstalled,
            ModSha256 = modHash,
            CurrentIniApiUrl = iniApiUrl,
            CurrentIniHostPublicIp = iniHostIp,
            CurrentIniUdpPort = iniUdp,
            CurrentIniRoomCode = iniRoom,
            CurrentIniInputMode = iniInputMode
        };
    }

    public static async Task<ServerStatusResult> QueryServerStatusAsync(string apiUrl, CancellationToken ct = default)
    {
        var baseUrl = NormalizeServerUrl(apiUrl);
        var sw = Stopwatch.StartNew();

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));

            using var resp = await Http.GetAsync($"{baseUrl}revival/status", cts.Token);
            sw.Stop();

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                // Fallback for older ArmajetServer builds that only expose /portal/servers
                using var portalResp = await Http.GetAsync($"{baseUrl}portal/servers", cts.Token);
                if (portalResp.IsSuccessStatusCode)
                {
                    var portalText = await portalResp.Content.ReadAsStringAsync(cts.Token);
                    using var pDoc = JsonDocument.Parse(portalText);
                    int count = pDoc.RootElement.ValueKind == JsonValueKind.Array ? pDoc.RootElement.GetArrayLength() : 0;
                    return new ServerStatusResult
                    {
                        Online = true,
                        PingMs = sw.ElapsedMilliseconds,
                        Version = "legacy",
                        ActiveRooms = count
                    };
                }
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new ServerStatusResult
                {
                    Online = false,
                    PingMs = sw.ElapsedMilliseconds,
                    ErrorMessage = $"HTTP {(int)resp.StatusCode}"
                };
            }

            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var roomsList = new List<ActiveRoomSummary>();
            if (root.TryGetProperty("rooms", out var roomsEl) && roomsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in roomsEl.EnumerateArray())
                {
                    roomsList.Add(new ActiveRoomSummary
                    {
                        Code = item.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "",
                        Status = item.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "",
                        Address = item.TryGetProperty("address", out var a) ? a.GetString() ?? "" : "",
                        MaxPlayers = item.TryGetProperty("maxPlayers", out var m) && m.TryGetInt32(out int mp) ? mp : 8
                    });
                }
            }

            return new ServerStatusResult
            {
                Online = !root.TryGetProperty("ok", out var okEl) || okEl.GetBoolean(),
                PingMs = sw.ElapsedMilliseconds,
                Version = root.TryGetProperty("version", out var vEl) ? vEl.GetString() : null,
                ActiveRooms = root.TryGetProperty("activeRooms", out var arEl) && arEl.TryGetInt32(out int ar) ? ar : roomsList.Count,
                Rooms = roomsList,
                ModAvailable = root.TryGetProperty("modAvailable", out var maEl) && maEl.GetBoolean(),
                ModSha256 = root.TryGetProperty("modSha256", out var msEl) ? msEl.GetString() : null,
                ModSize = root.TryGetProperty("modSize", out var mszEl) && mszEl.TryGetInt64(out long msz) ? msz : null,
                PackAvailable = root.TryGetProperty("packAvailable", out var paEl) && paEl.GetBoolean(),
                PackSize = root.TryGetProperty("packSize", out var pszEl) && pszEl.TryGetInt64(out long psz) ? psz : null
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ServerStatusResult
            {
                Online = false,
                PingMs = sw.ElapsedMilliseconds,
                ErrorMessage = ex.Message
            };
        }
    }

    public static async Task EnsureInstalledAndUpdatedAsync(
        LauncherSettings settings,
        LauncherDefaults defaults,
        ServerStatusResult? serverStatus,
        IProgress<(double Percent, string Message)> progress,
        CancellationToken ct = default)
    {
        if (!IsValidArmajetDir(settings.GameDir))
            throw new DirectoryNotFoundException("Geçerli bir Armajet oyun klasörü seçilmedi (Armajet.exe bulunamadı).");

        var gameDir = Path.GetFullPath(settings.GameDir);
        var state = InspectInstallState(gameDir);

        string targetApiUrl = settings.Mode.Equals("Host", StringComparison.OrdinalIgnoreCase)
            ? "http://127.0.0.1:5050/"
            : NormalizeServerUrl(settings.ServerUrl);

        bool needsBepInEx = !state.BepInExInstalled;
        bool needsMod = !state.ModInstalled ||
                        (serverStatus?.ModAvailable == true &&
                         !string.IsNullOrWhiteSpace(serverStatus.ModSha256) &&
                         !string.Equals(state.ModSha256, serverStatus.ModSha256, StringComparison.OrdinalIgnoreCase));

        if ((needsBepInEx || needsMod) && Process.GetProcessesByName("Armajet").Length > 0)
        {
            throw new InvalidOperationException("Armajet şu anda açık. Kurulum veya güncelleme yapmak için önce oyunu kapatın.");
        }

        if (needsBepInEx)
        {
            progress.Report((10, "BepInEx 6 (IL2CPP) paketi hazırlanıyor..."));
            await InstallBepInExAsync(gameDir, targetApiUrl, defaults.GitHubRepo, progress, ct);
        }

        // Re-check mod DLL after possible BepInEx pack extraction
        var modDestPath = Path.Combine(gameDir, "BepInEx", "plugins", "ArmajetRevival.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(modDestPath)!);
        var currentModHash = File.Exists(modDestPath) ? ComputeFileSha256(modDestPath) : null;

        bool stillNeedsMod = !File.Exists(modDestPath) ||
                             (serverStatus?.ModAvailable == true &&
                              !string.IsNullOrWhiteSpace(serverStatus.ModSha256) &&
                              !string.Equals(currentModHash, serverStatus.ModSha256, StringComparison.OrdinalIgnoreCase));

        if (stillNeedsMod)
        {
            progress.Report((70, "ArmajetRevival.dll indiriliyor / güncelleniyor..."));
            await InstallOrUpdateModDllAsync(modDestPath, targetApiUrl, defaults.GitHubRepo, serverStatus?.ModSha256, ct);
        }

        progress.Report((92, "armajet_server.ini yapılandırılıyor..."));
        WriteArmajetServerIni(gameDir, settings, targetApiUrl);
        SaveSettings(settings);
        progress.Report((100, "Hazır!"));
    }

    private static async Task InstallBepInExAsync(
        string gameDir,
        string apiUrl,
        string gitHubRepo,
        IProgress<(double Percent, string Message)> progress,
        CancellationToken ct)
    {
        // 1) Local bepinex-pack.zip near launcher
        var localZip = FindLocalArtifact("bepinex-pack.zip");
        if (localZip != null)
        {
            progress.Report((30, "Yerel BepInEx paketi çıkarılıyor..."));
            ExtractZipSafely(localZip, gameDir, progress, ct);
            return;
        }

        // 2) Local unpacked Armajet_Arkadaslar_Kurulum folder near launcher
        var localBundleDir = FindLocalBundleFolder();
        if (localBundleDir != null)
        {
            progress.Report((30, "Yerel kurulum klasöründen BepInEx kopyalanıyor..."));
            CopyBundleDirectory(localBundleDir, gameDir);
            return;
        }

        // 3) Download from ArmajetServer /revival/files/bepinex-pack.zip, then GitHub Releases fallback
        var tempZip = Path.Combine(Path.GetTempPath(), $"armajet_bepinex_{Guid.NewGuid():N}.zip");
        try
        {
            var serverPackUrl = $"{NormalizeServerUrl(apiUrl)}revival/files/bepinex-pack.zip";
            bool downloaded = await TryDownloadFileWithProgressAsync(
                serverPackUrl,
                tempZip,
                (pct, msg) => progress.Report((15 + pct * 0.40, $"Sunucudan indiriliyor: {msg}")),
                ct);

            if (!downloaded && !string.IsNullOrWhiteSpace(gitHubRepo))
            {
                var ghUrl = $"https://github.com/{gitHubRepo}/releases/latest/download/bepinex-pack.zip";
                downloaded = await TryDownloadFileWithProgressAsync(
                    ghUrl,
                    tempZip,
                    (pct, msg) => progress.Report((15 + pct * 0.40, $"GitHub'dan indiriliyor: {msg}")),
                    ct);
            }

            if (!downloaded)
                throw new InvalidOperationException("BepInEx paketi sunucudan veya yerel klasörden alınamadı. Sunucunun açık olduğundan ve 'bepinex-pack.zip' dosyasını sunduğundan emin olun.");

            progress.Report((58, "BepInEx dosyaları oyun klasörüne açılıyor..."));
            ExtractZipSafely(tempZip, gameDir, progress, ct);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    private static async Task InstallOrUpdateModDllAsync(
        string modDestPath,
        string apiUrl,
        string gitHubRepo,
        string? expectedSha256,
        CancellationToken ct)
    {
        var tempDll = modDestPath + ".tmp";
        try
        {
            // 1) Try ArmajetServer first so client matches server protocol/catalog version
            var serverModUrl = $"{NormalizeServerUrl(apiUrl)}revival/files/ArmajetRevival.dll";
            if (await TryDownloadFileWithProgressAsync(serverModUrl, tempDll, null, ct))
            {
                if (!string.IsNullOrWhiteSpace(expectedSha256))
                {
                    var actual = ComputeFileSha256(tempDll);
                    if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("İndirilen ArmajetRevival.dll bütünlük kontrolünden (SHA-256) geçemedi.");
                }
                File.Move(tempDll, modDestPath, overwrite: true);
                return;
            }

            // 2) Local fallback near launcher
            var localDll = FindLocalArtifact("ArmajetRevival.dll");
            if (localDll != null)
            {
                File.Copy(localDll, modDestPath, overwrite: true);
                return;
            }

            // 3) GitHub Releases fallback
            if (!string.IsNullOrWhiteSpace(gitHubRepo))
            {
                var ghUrl = $"https://github.com/{gitHubRepo}/releases/latest/download/ArmajetRevival.dll";
                if (await TryDownloadFileWithProgressAsync(ghUrl, tempDll, null, ct))
                {
                    File.Move(tempDll, modDestPath, overwrite: true);
                    return;
                }
            }

            throw new FileNotFoundException("ArmajetRevival.dll sunucudan veya yerel kaynaktan bulunamadı.");
        }
        finally
        {
            try { if (File.Exists(tempDll)) File.Delete(tempDll); } catch { }
        }
    }

    private static async Task<bool> TryDownloadFileWithProgressAsync(
        string url,
        string destPath,
        Action<double, string>? onProgress,
        CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                return false;

            long totalBytes = resp.Content.Headers.ContentLength ?? -1;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            long readTotal = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                readTotal += read;
                if (onProgress != null)
                {
                    double pct = totalBytes > 0 ? Math.Clamp((double)readTotal / totalBytes * 100.0, 0, 100) : 50;
                    string mbText = totalBytes > 0
                        ? $"{readTotal / 1048576.0:0.0} / {totalBytes / 1048576.0:0.0} MB"
                        : $"{readTotal / 1048576.0:0.0} MB";
                    onProgress(pct, mbText);
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ExtractZipSafely(
        string zipPath,
        string gameDir,
        IProgress<(double Percent, string Message)> progress,
        CancellationToken ct)
    {
        var fullGameDir = Path.GetFullPath(gameDir);
        if (!fullGameDir.EndsWith(Path.DirectorySeparatorChar))
            fullGameDir += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        int total = Math.Max(1, archive.Entries.Count);
        int done = 0;

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            done++;

            var rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(rel))
                continue;

            var fileName = Path.GetFileName(rel);
            if (fileName.Equals("armajet_server.ini", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("ArmajetLauncher.exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var destPath = Path.GetFullPath(Path.Combine(fullGameDir, rel));
            if (!destPath.StartsWith(fullGameDir, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Güvensiz arşiv yolu engellendi: {entry.FullName}");

            if (entry.FullName.EndsWith('/') || string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            entry.ExtractToFile(destPath, overwrite: true);

            if (done % 25 == 0 || done == total)
                progress.Report((58 + (double)done / total * 12, $"Dosyalar açılıyor ({done}/{total})..."));
        }
    }

    private static void CopyBundleDirectory(string sourceDir, string gameDir)
    {
        var fullSource = Path.GetFullPath(sourceDir);
        foreach (var dir in Directory.GetDirectories(fullSource, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(fullSource, dir);
            Directory.CreateDirectory(Path.Combine(gameDir, rel));
        }

        foreach (var file in Directory.GetFiles(fullSource, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (name.Equals("armajet_server.ini", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("ArmajetLauncher.exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var rel = Path.GetRelativePath(fullSource, file);
            var dst = Path.Combine(gameDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite: true);
        }
    }

    private static string? FindLocalArtifact(string fileName)
    {
        var cursor = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 4 && cursor != null; i++, cursor = cursor.Parent)
        {
            var direct = Path.Combine(cursor.FullName, fileName);
            if (File.Exists(direct)) return direct;

            var inFiles = Path.Combine(cursor.FullName, "files", fileName);
            if (File.Exists(inFiles)) return inFiles;

            if (fileName.Equals("ArmajetRevival.dll", StringComparison.OrdinalIgnoreCase))
            {
                var inKurulum = Path.Combine(cursor.FullName, "Armajet_Arkadaslar_Kurulum", "BepInEx", "plugins", fileName);
                if (File.Exists(inKurulum)) return inKurulum;

                var inRelease = Path.Combine(cursor.FullName, "ArmajetClientMod", "bin", "Release", "net6.0", fileName);
                if (File.Exists(inRelease)) return inRelease;
            }
        }
        return null;
    }

    private static string? FindLocalBundleFolder()
    {
        var cursor = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 4 && cursor != null; i++, cursor = cursor.Parent)
        {
            var dir = Path.Combine(cursor.FullName, "Armajet_Arkadaslar_Kurulum");
            if (File.Exists(Path.Combine(dir, "winhttp.dll")) &&
                File.Exists(Path.Combine(dir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll")))
            {
                return dir;
            }
        }
        return null;
    }

    public static void WriteArmajetServerIni(string gameDir, LauncherSettings settings, string targetApiUrl)
    {
        var iniPath = Path.Combine(gameDir, "armajet_server.ini");
        int udp = settings.UdpPort is > 0 and <= 65535 ? settings.UdpPort : 7777;
        string inputMode = NormalizeInputMode(settings.InputMode);
        string content;

        if (settings.Mode.Equals("Host", StringComparison.OrdinalIgnoreCase))
        {
            string hostIp = string.IsNullOrWhiteSpace(settings.HostPublicIp) ? "AUTO" : settings.HostPublicIp.Trim();
            string code = string.IsNullOrWhiteSpace(settings.RoomCode) ? "ARMA1" : settings.RoomCode.Trim().ToUpperInvariant();
            content =
                "# Armajet Revival Host Config (Managed by ArmajetLauncher)\r\n" +
                $"ApiUrl={targetApiUrl}\r\n" +
                $"HostPublicIp={hostIp}\r\n" +
                $"UdpPort={udp}\r\n" +
                $"RoomCode={code}\r\n" +
                $"InputMode={inputMode}\r\n";
        }
        else
        {
            content =
                "# Armajet Revival Player Config (Managed by ArmajetLauncher)\r\n" +
                $"ApiUrl={targetApiUrl}\r\n" +
                $"UdpPort={udp}\r\n" +
                "RoomCode=AUTO\r\n" +
                $"InputMode={inputMode}\r\n";
        }

        File.WriteAllText(iniPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static void LaunchGame(LauncherSettings settings)
    {
        if (!IsValidArmajetDir(settings.GameDir))
            throw new DirectoryNotFoundException("Armajet oyun klasörü geçersiz.");

        if (settings.LaunchViaSteam)
        {
            Process.Start(new ProcessStartInfo($"steam://rungameid/{ArmajetSteamAppId}")
            {
                UseShellExecute = true
            });
            return;
        }

        var exePath = Path.Combine(settings.GameDir, "Armajet.exe");
        Process.Start(new ProcessStartInfo(exePath)
        {
            WorkingDirectory = settings.GameDir,
            UseShellExecute = true
        });
    }

    public static void UninstallMod(string gameDir)
    {
        if (!Directory.Exists(gameDir))
            return;

        if (Process.GetProcessesByName("Armajet").Length > 0)
            throw new InvalidOperationException("Armajet şu anda açık. Modu kaldırmak için önce oyunu kapatın.");

        foreach (var relFile in new[] { "winhttp.dll", "doorstop_config.ini", ".doorstop_version", "armajet_server.ini" })
        {
            var p = Path.Combine(gameDir, relFile);
            if (File.Exists(p))
                File.Delete(p);
        }

        foreach (var relDir in new[] { "BepInEx", "dotnet" })
        {
            var d = Path.Combine(gameDir, relDir);
            if (Directory.Exists(d))
                Directory.Delete(d, recursive: true);
        }
    }

    public static string? FindLocalServerExe()
    {
        var cursor = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 5 && cursor != null; i++, cursor = cursor.Parent)
        {
            foreach (var rel in new[]
            {
                "ArmajetServer.exe",
                Path.Combine("ArmajetServer", "ArmajetServer.exe"),
                Path.Combine("ArmajetServer", "bin", "Release", "net8.0", "ArmajetServer.exe")
            })
            {
                var p = Path.Combine(cursor.FullName, rel);
                if (File.Exists(p))
                    return Path.GetFullPath(p);
            }
        }
        return null;
    }

    public static bool IsServerProcessRunning() =>
        Process.GetProcessesByName("ArmajetServer").Length > 0;

    public static List<LocalNetworkIpInfo> DetectLocalNetworkIps()
    {
        var result = new List<LocalNetworkIpInfo>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var desc = $"{ni.Name} {ni.Description}";
                if (desc.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Docker", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address))
                        continue;

                    var ipStr = ua.Address.ToString();
                    if (ipStr.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;

                    bool isVpn =
                        ipStr.StartsWith("26.", StringComparison.Ordinal) ||
                        desc.Contains("Radmin", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Hamachi", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase);

                    result.Add(new LocalNetworkIpInfo
                    {
                        Ip = ipStr,
                        InterfaceName = ni.Name,
                        IsPreferredVpn = isVpn
                    });
                }
            }
        }
        catch { }

        return result
            .OrderByDescending(x => x.IsPreferredVpn)
            .ThenByDescending(x => x.Ip.StartsWith("26.", StringComparison.Ordinal))
            .ToList();
    }

    public static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    public static async Task RunCliCheckAsync(string[] args)
    {
        string? customUrl = null;
        string? outPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--check-out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                outPath = args[++i];
            else if (args[i].Equals("--check", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                customUrl = args[++i];
        }

        var defaults = LauncherDefaults.Load();
        var settings = LoadSettings(defaults);
        var urlToCheck = NormalizeServerUrl(customUrl ?? settings.ServerUrl);
        var state = InspectInstallState(settings.GameDir);
        var status = await QueryServerStatusAsync(urlToCheck);

        bool modUpToDate = state.ModInstalled &&
                           status.Online &&
                           (!status.ModAvailable ||
                            string.Equals(state.ModSha256, status.ModSha256, StringComparison.OrdinalIgnoreCase));

        var report = new
        {
            gameDir = settings.GameDir,
            gameFound = state.GameFound,
            bepInExInstalled = state.BepInExInstalled,
            modInstalled = state.ModInstalled,
            modSha256 = state.ModSha256,
            serverUrl = urlToCheck,
            serverOnline = status.Online,
            serverPingMs = status.PingMs,
            serverVersion = status.Version,
            serverModSha256 = status.ModSha256,
            modUpToDate,
            packAvailable = status.PackAvailable,
            activeRooms = status.ActiveRooms
        };

        var json = JsonSerializer.Serialize(report, JsonOptions);
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            File.WriteAllText(outPath, json, Encoding.UTF8);
        }
        else
        {
            Console.WriteLine(json);
        }
    }
}
