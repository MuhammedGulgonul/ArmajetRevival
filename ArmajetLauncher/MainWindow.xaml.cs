using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ArmajetLauncher.Services;
using Microsoft.Win32;

namespace ArmajetLauncher;

public partial class MainWindow : Window
{
    private readonly LauncherDefaults _defaults;
    private readonly LauncherSettings _settings;
    private readonly DispatcherTimer _refreshTimer;

    private ServerStatusResult? _lastStatus;
    private string? _detectedBestIp;
    private bool _isBusy;
    private bool _isRefreshing;
    private bool _uiReady;

    private static readonly Brush OnlineBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22C55E"));
    private static readonly Brush OfflineBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444"));
    private static readonly Brush WarnBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F59E0B"));
    private static readonly Brush MutedBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8"));

    public MainWindow()
    {
        InitializeComponent();

        _defaults = LauncherDefaults.Load();
        _settings = LauncherCore.LoadSettings(_defaults);

        ApplySettingsToUi();
        _uiReady = true;

        UpdateModeVisibility();
        RefreshLocalUiState();

        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(8)
        };
        _refreshTimer.Tick += async (_, _) => await RefreshServerStatusAsync();

        Loaded += async (_, _) =>
        {
            await RefreshServerStatusAsync();
            _refreshTimer.Start();
        };
    }

    private void ApplySettingsToUi()
    {
        if (_settings.Mode.Equals("Host", StringComparison.OrdinalIgnoreCase))
            ModeHostRadio.IsChecked = true;
        else
            ModePlayerRadio.IsChecked = true;

        ServerUrlBox.Text = _settings.ServerUrl;
        HostPublicIpBox.Text = _settings.HostPublicIp;
        RoomCodeBox.Text = _settings.RoomCode;
        UdpPortBox.Text = _settings.UdpPort.ToString();
        GameDirBox.Text = _settings.GameDir;
        LaunchViaSteamCheck.IsChecked = _settings.LaunchViaSteam;

        var targetInput = LauncherCore.NormalizeInputMode(_settings.InputMode);
        foreach (ComboBoxItem item in InputModeCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), targetInput, StringComparison.OrdinalIgnoreCase))
            {
                InputModeCombo.SelectedItem = item;
                break;
            }
        }
        if (InputModeCombo.SelectedIndex < 0)
            InputModeCombo.SelectedIndex = 0;
    }

    private void SyncUiToSettings()
    {
        _settings.Mode = ModeHostRadio.IsChecked == true ? "Host" : "Player";
        _settings.ServerUrl = LauncherCore.NormalizeServerUrl(ServerUrlBox.Text);
        _settings.HostPublicIp = string.IsNullOrWhiteSpace(HostPublicIpBox.Text) ? "AUTO" : HostPublicIpBox.Text.Trim();
        _settings.RoomCode = string.IsNullOrWhiteSpace(RoomCodeBox.Text) ? "ARMA1" : RoomCodeBox.Text.Trim().ToUpperInvariant();
        if (int.TryParse(UdpPortBox.Text.Trim(), out int port) && port is > 0 and <= 65535)
            _settings.UdpPort = port;
        _settings.GameDir = GameDirBox.Text.Trim();
        _settings.LaunchViaSteam = LaunchViaSteamCheck.IsChecked == true;
        _settings.InputMode = (InputModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "AUTO";
    }

    private void UpdateModeVisibility()
    {
        if (!_uiReady) return;
        bool isHost = ModeHostRadio.IsChecked == true;
        PlayerPanel.Visibility = isHost ? Visibility.Collapsed : Visibility.Visible;
        HostPanel.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
    }

    private string GetActiveTargetApiUrl()
    {
        if (ModeHostRadio.IsChecked == true)
            return "http://127.0.0.1:5050/";
        return LauncherCore.NormalizeServerUrl(ServerUrlBox.Text);
    }

    private void RefreshLocalUiState()
    {
        if (!_uiReady) return;

        var state = LauncherCore.InspectInstallState(GameDirBox.Text);

        GameFoundText.Text = state.GameFound ? "Oyun: Bulundu" : "Oyun: Bulunamadı";
        GameFoundText.Foreground = state.GameFound ? OnlineBrush : OfflineBrush;
        InstallSteamBtn.Visibility = state.GameFound ? Visibility.Collapsed : Visibility.Visible;

        BepInExText.Text = state.BepInExInstalled ? "BepInEx 6: Kurulu" : "BepInEx 6: Eksik";
        BepInExText.Foreground = state.BepInExInstalled ? OnlineBrush : WarnBrush;

        bool modUpdateAvailable = state.ModInstalled &&
                                  _lastStatus?.Online == true &&
                                  _lastStatus.ModAvailable &&
                                  !string.IsNullOrWhiteSpace(_lastStatus.ModSha256) &&
                                  !string.Equals(state.ModSha256, _lastStatus.ModSha256, StringComparison.OrdinalIgnoreCase);

        if (!state.ModInstalled)
        {
            ModText.Text = "ArmajetRevival.dll: Eksik";
            ModText.Foreground = WarnBrush;
        }
        else if (modUpdateAvailable)
        {
            ModText.Text = "ArmajetRevival.dll: Güncelleme Var";
            ModText.Foreground = WarnBrush;
        }
        else
        {
            ModText.Text = "ArmajetRevival.dll: Güncel";
            ModText.Foreground = OnlineBrush;
        }

        if (!state.GameFound)
        {
            PlayBtn.Content = "OYUN KLASÖRÜ SEÇ";
            PlayBtn.IsEnabled = !_isBusy;
        }
        else if (!state.BepInExInstalled || !state.ModInstalled)
        {
            PlayBtn.Content = "KUR VE OYNA";
            PlayBtn.IsEnabled = !_isBusy;
        }
        else if (modUpdateAvailable)
        {
            PlayBtn.Content = "GÜNCELLE VE OYNA";
            PlayBtn.IsEnabled = !_isBusy;
        }
        else
        {
            PlayBtn.Content = "OYNA";
            PlayBtn.IsEnabled = !_isBusy;
        }

        UpdateOnlyBtn.IsEnabled = !_isBusy && state.GameFound;
        UninstallBtn.IsEnabled = !_isBusy && state.GameFound && (state.BepInExInstalled || state.ModInstalled);

        RefreshHostDiagnostics();
    }

    private void RefreshHostDiagnostics()
    {
        bool running = LauncherCore.IsServerProcessRunning();
        var serverExe = LauncherCore.FindLocalServerExe();

        if (running)
        {
            LocalServerStateText.Text = "Yerel ArmajetServer: Çalışıyor (Port 5050)";
            LocalServerStateText.Foreground = OnlineBrush;
            ToggleLocalServerBtn.Content = "Sunucuyu Durdur";
            ToggleLocalServerBtn.IsEnabled = !_isBusy;
        }
        else if (serverExe != null)
        {
            LocalServerStateText.Text = "Yerel ArmajetServer: Kapalı";
            LocalServerStateText.Foreground = WarnBrush;
            ToggleLocalServerBtn.Content = "Sunucuyu Başlat";
            ToggleLocalServerBtn.IsEnabled = !_isBusy;
        }
        else
        {
            LocalServerStateText.Text = "Yerel ArmajetServer.exe bulunamadı";
            LocalServerStateText.Foreground = MutedBrush;
            ToggleLocalServerBtn.Content = "Sunucu Yok";
            ToggleLocalServerBtn.IsEnabled = false;
        }

        var ips = LauncherCore.DetectLocalNetworkIps();
        _detectedBestIp = ips.FirstOrDefault()?.Ip;
        DetectedIpText.Text = ips.Count > 0
            ? $"Arkadaşlarının gireceği IP: {ips[0]}"
            : "Algılanan Ağ IP: Bulunamadı (Radmin VPN veya LAN açık mı?)";
        CopyIpBtn.IsEnabled = !string.IsNullOrEmpty(_detectedBestIp);
    }

    private async Task RefreshServerStatusAsync()
    {
        if (_isRefreshing) return;
        _isRefreshing = true;
        try
        {
            var url = GetActiveTargetApiUrl();
            var status = await LauncherCore.QueryServerStatusAsync(url);
            _lastStatus = status;

            if (status.Online)
            {
                ServerDot.Fill = OnlineBrush;
                ServerStatusText.Text = $"Sunucu Çevrimiçi ({status.PingMs} ms)";
                ServerMetaText.Text = $"Sürüm: {status.Version ?? "?"}  |  Aktif Oda: {status.ActiveRooms}";

                if (status.Rooms.Count > 0)
                {
                    ActiveRoomsText.Text = string.Join("  •  ", status.Rooms.Select(r => $"{r.Code} ({r.Status})"));
                    ActiveRoomsText.Foreground = OnlineBrush;
                }
                else
                {
                    ActiveRoomsText.Text = "Şu an açık oda yok (oyun içinden oda kurabilirsiniz)";
                    ActiveRoomsText.Foreground = MutedBrush;
                }
            }
            else
            {
                ServerDot.Fill = OfflineBrush;
                ServerStatusText.Text = "Sunucuya Ulaşılamıyor";
                ServerMetaText.Text = string.IsNullOrWhiteSpace(status.ErrorMessage) ? url : status.ErrorMessage;
                ActiveRoomsText.Text = "Sunucu bağlantısı yok";
                ActiveRoomsText.Foreground = OfflineBrush;
            }

            RefreshLocalUiState();
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void SetBusy(bool busy, string? statusText = null)
    {
        _isBusy = busy;
        PlayBtn.IsEnabled = !busy;
        UpdateOnlyBtn.IsEnabled = !busy;
        UninstallBtn.IsEnabled = !busy;
        CheckServerBtn.IsEnabled = !busy;
        BrowseGameDirBtn.IsEnabled = !busy;
        ModePlayerRadio.IsEnabled = !busy;
        ModeHostRadio.IsEnabled = !busy;
        if (!busy)
        {
            ActionProgress.Value = 0;
            ProgressPercentText.Text = "";
        }
        if (statusText != null)
            ProgressLabel.Text = statusText;
        RefreshLocalUiState();
    }

    private async Task RunInstallAndOptionallyLaunchAsync(bool launchAfter)
    {
        SyncUiToSettings();

        if (!LauncherCore.IsValidArmajetDir(_settings.GameDir))
        {
            BrowseForGameDir();
            SyncUiToSettings();
            if (!LauncherCore.IsValidArmajetDir(_settings.GameDir))
                return;
        }

        // In Host mode, optionally auto-start local ArmajetServer.exe if closed and found locally
        if (_settings.Mode.Equals("Host", StringComparison.OrdinalIgnoreCase) &&
            !LauncherCore.IsServerProcessRunning())
        {
            var serverExe = LauncherCore.FindLocalServerExe();
            if (serverExe != null)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(serverExe)
                    {
                        WorkingDirectory = Path.GetDirectoryName(serverExe)!,
                        UseShellExecute = true
                    });
                    await Task.Delay(1200);
                }
                catch { }
            }
        }

        SetBusy(true, "Sunucu ve dosyalar kontrol ediliyor...");
        try
        {
            await RefreshServerStatusAsync();

            var progress = new Progress<(double Percent, string Message)>(p =>
            {
                ActionProgress.Value = p.Percent;
                ProgressLabel.Text = p.Message;
                ProgressPercentText.Text = $"{p.Percent:0}%";
            });

            await LauncherCore.EnsureInstalledAndUpdatedAsync(_settings, _defaults, _lastStatus, progress, CancellationToken.None);
            RefreshLocalUiState();

            if (launchAfter)
            {
                ProgressLabel.Text = "Armajet başlatılıyor...";
                LauncherCore.LaunchGame(_settings);
                ProgressLabel.Text = "Armajet başlatıldı. İyi oyunlar!";
            }
            else
            {
                ProgressLabel.Text = "Kurulum ve güncelleme tamamlandı.";
            }
        }
        catch (Exception ex)
        {
            ProgressLabel.Text = "Hata oluştu.";
            MessageBox.Show(this, ex.Message, "Armajet Revival Launcher", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BrowseForGameDir()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Armajet Oyun Klasörünü Seçin (Armajet.exe içeren klasör)"
        };
        if (Directory.Exists(GameDirBox.Text))
            dialog.InitialDirectory = GameDirBox.Text;

        if (dialog.ShowDialog(this) == true)
        {
            if (!LauncherCore.IsValidArmajetDir(dialog.FolderName))
            {
                MessageBox.Show(this,
                    "Seçilen klasörde 'Armajet.exe' bulunamadı.\nLütfen Steam'deki Armajet klasörünü seçin.",
                    "Geçersiz Klasör", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            GameDirBox.Text = dialog.FolderName;
            SyncUiToSettings();
            LauncherCore.SaveSettings(_settings);
            RefreshLocalUiState();
        }
    }

    private async void ModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateModeVisibility();
        SyncUiToSettings();
        LauncherCore.SaveSettings(_settings);
        await RefreshServerStatusAsync();
    }

    private async void ServerUrlBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        ServerUrlBox.Text = LauncherCore.NormalizeServerUrl(ServerUrlBox.Text);
        SyncUiToSettings();
        LauncherCore.SaveSettings(_settings);
        await RefreshServerStatusAsync();
    }

    private async void CheckServerBtn_Click(object sender, RoutedEventArgs e)
    {
        ServerUrlBox.Text = LauncherCore.NormalizeServerUrl(ServerUrlBox.Text);
        SyncUiToSettings();
        LauncherCore.SaveSettings(_settings);
        ProgressLabel.Text = "Sunucu kontrol ediliyor...";
        await RefreshServerStatusAsync();
        ProgressLabel.Text = _lastStatus?.Online == true ? "Sunucu bağlantısı başarılı." : "Sunucuya ulaşılamadı.";
    }

    private void BrowseGameDirBtn_Click(object sender, RoutedEventArgs e) => BrowseForGameDir();

    private void OpenGameDirBtn_Click(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(GameDirBox.Text))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{GameDirBox.Text}\"")
            {
                UseShellExecute = true
            });
        }
    }

    private void InstallSteamBtn_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo($"steam://install/{LauncherCore.ArmajetSteamAppId}")
        {
            UseShellExecute = true
        });
    }

    private void InputModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        SyncUiToSettings();
        LauncherCore.SaveSettings(_settings);
    }

    private void CopyIpBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_detectedBestIp))
        {
            Clipboard.SetText($"http://{_detectedBestIp}:5050/");
            ProgressLabel.Text = $"Sunucu adresi kopyalandı: http://{_detectedBestIp}:5050/";
        }
    }

    private async void ToggleLocalServerBtn_Click(object sender, RoutedEventArgs e)
    {
        if (LauncherCore.IsServerProcessRunning())
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("ArmajetServer"))
                    p.Kill(entireProcessTree: true);
                await Task.Delay(400);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Sunucu Durdurulamadı", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        else
        {
            var serverExe = LauncherCore.FindLocalServerExe();
            if (serverExe == null) return;
            try
            {
                Process.Start(new ProcessStartInfo(serverExe)
                {
                    WorkingDirectory = Path.GetDirectoryName(serverExe)!,
                    UseShellExecute = true
                });
                await Task.Delay(1200);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Sunucu Başlatılamadı", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        await RefreshServerStatusAsync();
    }

    private async void PlayBtn_Click(object sender, RoutedEventArgs e) =>
        await RunInstallAndOptionallyLaunchAsync(launchAfter: true);

    private async void UpdateOnlyBtn_Click(object sender, RoutedEventArgs e) =>
        await RunInstallAndOptionallyLaunchAsync(launchAfter: false);

    private void UninstallBtn_Click(object sender, RoutedEventArgs e)
    {
        SyncUiToSettings();
        if (!LauncherCore.IsValidArmajetDir(_settings.GameDir))
            return;

        var res = MessageBox.Show(this,
            "BepInEx 6 ve Armajet Revival modu oyun klasöründen kaldırılacak.\nOrijinal Armajet dosyalarına dokunulmayacak. Devam edilsin mi?",
            "Modu Kaldır", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (res != MessageBoxResult.Yes)
            return;

        try
        {
            LauncherCore.UninstallMod(_settings.GameDir);
            ProgressLabel.Text = "Mod kaldırıldı. Oyun orijinal haline döndü.";
            RefreshLocalUiState();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Kaldırma Hatası", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
