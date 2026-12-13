using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using RiftDM.Engine;

namespace RiftDM;

public partial class SettingsDialog : Window
{
    public const string CurrentVersion = "1.0.0";
    private static string DefaultUpdateRepo => RiftBuildInfo.RepoSlug;
    private const string BugReportPlaceholderUrl = "";
    private const string FeatureRequestPlaceholderUrl = "";

    private readonly List<(Button Btn, Control Panel)> _tabs = new();
    private string _origThemeMode = "Dark";
    private string _origBgHex = ThemeManager.DefaultDarkBg;
    private string _origAccentHex = ThemeManager.DefaultAccent;
    private string _origEffect = ThemeManager.DefaultEffect;

    private string _selectedMode = "Dark";
    private string _selectedBgHex = ThemeManager.DefaultDarkBg;
    private string _selectedAccentHex = ThemeManager.DefaultAccent;
    private string _selectedEffect = ThemeManager.DefaultEffect;
    private string _selectedProgressStyle = "Standard";
    private string _selectedProxyMode = "System";
    private bool _saved;
    private string? _latestReleaseUrl;

    public SettingsDialog()
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);

        _tabs.Add((TabGeneralBtn, PanelGeneral));
        _tabs.Add((TabTransfersBtn, PanelTransfers));
        _tabs.Add((TabNetworkBtn, PanelNetwork));
        _tabs.Add((TabAppearanceBtn, PanelAppearance));
        _tabs.Add((TabBrowserBtn, PanelBrowser));
        _tabs.Add((TabAboutBtn, PanelAbout));

        foreach (var (btn, _) in _tabs)
            btn.Click += OnTabClick;

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        GlobalSpeedLimitCheck.IsCheckedChanged += (_, _) =>
        {
            GlobalSpeedLimitBox.IsEnabled = GlobalSpeedLimitCheck.IsChecked == true;
        };

        ModeDarkBtn.Click += (_, _) => SelectThemeMode("Dark");
        ModeLightBtn.Click += (_, _) => SelectThemeMode("Light");

        EffectSolidBtn.Click += (_, _) => SelectEffect("Solid");
        EffectMicaBtn.Click += (_, _) => SelectEffect("Mica");
        EffectAcrylicBtn.Click += (_, _) => SelectEffect("Acrylic");
        EffectFrostedBtn.Click += (_, _) => SelectEffect("Frosted");

        ProgressStandardBtn.Click += (_, _) => SelectProgressStyle("Standard");
        ProgressRadialBtn.Click += (_, _) => SelectProgressStyle("Radial");

        ProxySystemBtn.Click += (_, _) => SelectProxyMode("System");
        ProxyDirectBtn.Click += (_, _) => SelectProxyMode("Direct");
        ProxyManualBtn.Click += (_, _) => SelectProxyMode("Manual");
        ProxyAuthCheck.IsCheckedChanged += (_, _) => UpdateProxyUiState();

        foreach (var child in BgSwatchesPanel.Children)
        {
            if (child is Button sw)
                sw.Click += OnBgSwatchClick;
        }
        foreach (var child in AccentSwatchesPanel.Children)
        {
            if (child is Button sw)
                sw.Click += OnAccentSwatchClick;
        }

        ResetThemeBtn.Click += OnResetThemeClick;

        BrowseDirBtn.Click += OnBrowseDirClick;
        InstallExtBtn.Click += OnInstallExtensionClick;
        RegisterHostBtn.Click += OnRegisterHostClick;
        OpenExtFolderBtn.Click += OnOpenExtFolderClick;
        CheckUpdatesBtn.Click += OnCheckUpdatesClick;
        OpenReleaseBtn.Click += OnOpenReleaseClick;
        ReportBugBtn.Click += (_, _) => OpenFeedbackLink(BugReportPlaceholderUrl, "bug", "Report a Bug");
        SuggestFeatureBtn.Click += (_, _) => OpenFeedbackLink(FeatureRequestPlaceholderUrl, "enhancement", "Suggest a Feature");

        CloseBtn.Click += (_, _) => Close();
        CancelBtn.Click += (_, _) => Close();
        SaveBtn.Click += OnSaveClick;

        Closed += (_, _) =>
        {
            if (!_saved)
            {
                ThemeManager.ApplyPalette(ThemeManager.BuildPalette(_origThemeMode, _origBgHex, _origAccentHex, _origEffect));
            }
        };

        LoadFromSettings();
    }

    private void OnTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked) return;
        foreach (var (btn, panel) in _tabs)
        {
            bool active = btn == clicked;
            panel.IsVisible = active;
            if (active) btn.Classes.Add("tabNavBtnActive");
            else btn.Classes.Remove("tabNavBtnActive");
        }
    }

    private void LoadFromSettings()
    {
        var s = DownloadManager.Instance.Settings;
        DefaultDirBox.Text = s.DefaultSaveDir;
        DefaultConnBox.Value = s.DefaultConnections;
        AdaptiveCheck.IsChecked = s.AdaptiveConnections;
        MaxConcBox.Value = s.MaxConcurrentDownloads;
        MoveCompletedCheck.IsChecked = s.MoveCompletedToCompletedTab;
        ShowCompleteDialogCheck.IsChecked = s.ShowDownloadCompleteDialog;

        GlobalSpeedLimitCheck.IsChecked = s.SpeedLimitEnabled;
        GlobalSpeedLimitBox.Value = s.SpeedLimitKBps;
        GlobalSpeedLimitBox.IsEnabled = s.SpeedLimitEnabled;

        StartWithWindowsCheck.IsChecked = s.StartWithWindows || StartupHelper.IsRegistered();
        CloseToTrayCheck.IsChecked = s.CloseToTray;
        MinimizeToTrayCheck.IsChecked = s.MinimizeToTray;
        AskBeforeDeleteCheck.IsChecked = !s.SkipRemoveConfirm;
        DeleteFilesFromDiskCheck.IsChecked = s.RemoveAlsoDeleteFiles;

        string targetTag = s.DuplicateDownloadAction.ToString();
        int selIdx = 0;
        for (int i = 0; i < DuplicateActionBox.Items.Count; i++)
        {
            if (DuplicateActionBox.Items[i] is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), targetTag, StringComparison.OrdinalIgnoreCase))
            {
                selIdx = i;
                break;
            }
        }
        DuplicateActionBox.SelectedIndex = selIdx;

        _origThemeMode = string.Equals(s.ThemeMode, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        _origBgHex = ThemeManager.NormalizeHex(s.BackgroundColor, _origThemeMode == "Light" ? ThemeManager.DefaultLightBg : ThemeManager.DefaultDarkBg);
        _origAccentHex = ThemeManager.NormalizeHex(s.AccentColor, ThemeManager.DefaultAccent);
        _origEffect = ThemeManager.NormalizeEffect(s.TransparencyEffect);

        _selectedMode = _origThemeMode;
        _selectedBgHex = _origBgHex;
        _selectedAccentHex = _origAccentHex;
        _selectedEffect = _origEffect;
        _selectedProgressStyle = string.Equals(s.ProgressDialogStyle, "Radial", StringComparison.OrdinalIgnoreCase) ? "Radial" : "Standard";

        _selectedProxyMode = ProxyConfig.NormalizeMode(s.ProxyMode);
        string pProto = ProxyConfig.NormalizeProtocol(s.ProxyProtocol);
        int protoIdx = 0;
        for (int i = 0; i < ProxyProtocolBox.Items.Count; i++)
        {
            if (ProxyProtocolBox.Items[i] is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), pProto, StringComparison.OrdinalIgnoreCase))
            {
                protoIdx = i;
                break;
            }
        }
        ProxyProtocolBox.SelectedIndex = protoIdx;
        ProxyHostBox.Text = s.ProxyHost ?? string.Empty;
        ProxyPortBox.Value = Math.Clamp(s.ProxyPort <= 0 ? 8080 : s.ProxyPort, 1, 65535);
        ProxyBypassLocalCheck.IsChecked = s.ProxyBypassLocal;
        ProxyAuthCheck.IsChecked = s.ProxyUseAuth;
        ProxyUserBox.Text = s.ProxyUsername ?? string.Empty;
        ProxyPassBox.Text = CookieProtector.Unprotect(s.ProxyPasswordEncrypted) ?? string.Empty;
        UpdateProxyUiState();
        HighlightSwatches();

        ExtStatusText.Text = File.Exists(NativeHostRegistrar.ManifestPath)
            ? "Browser connection is active (Chrome, Edge & Brave)"
            : "Browser connection not active — click Reconnect Browser";
        PopulateDetectedBrowsers();

        AboutVersionText.Text = $"Version {CurrentVersion}  •  Windows x64 (Native AOT)";
    }

    private void SelectThemeMode(string mode)
    {
        _selectedMode = mode;
        if (mode == "Light" && ThemeManager.TryParseRgb(_selectedBgHex, out byte r1, out byte g1, out byte b1))
        {
            double lum = (0.2126 * r1 + 0.7152 * g1 + 0.0722 * b1) / 255.0;
            if (lum <= 0.52) _selectedBgHex = ThemeManager.DefaultLightBg;
        }
        else if (mode == "Dark" && ThemeManager.TryParseRgb(_selectedBgHex, out byte r2, out byte g2, out byte b2))
        {
            double lum = (0.2126 * r2 + 0.7152 * g2 + 0.0722 * b2) / 255.0;
            if (lum > 0.52) _selectedBgHex = ThemeManager.DefaultDarkBg;
        }

        HighlightSwatches();
        PreviewTheme();
    }

    private void OnBgSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        _selectedBgHex = ThemeManager.NormalizeHex(hex, ThemeManager.DefaultDarkBg);
        if (ThemeManager.TryParseRgb(_selectedBgHex, out byte r, out byte g, out byte b))
        {
            double lum = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
            _selectedMode = lum > 0.52 ? "Light" : "Dark";
        }
        HighlightSwatches();
        PreviewTheme();
    }

    private void OnAccentSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        _selectedAccentHex = ThemeManager.NormalizeHex(hex, ThemeManager.DefaultAccent);
        HighlightSwatches();
        PreviewTheme();
    }

    private void SelectEffect(string effect)
    {
        _selectedEffect = ThemeManager.NormalizeEffect(effect);
        HighlightSwatches();
        PreviewTheme();
    }

    private void SelectProgressStyle(string style)
    {
        _selectedProgressStyle = string.Equals(style, "Radial", StringComparison.OrdinalIgnoreCase) ? "Radial" : "Standard";
        HighlightSwatches();
    }

    private void SelectProxyMode(string mode)
    {
        _selectedProxyMode = ProxyConfig.NormalizeMode(mode);
        UpdateProxyUiState();
    }

    private void UpdateProxyUiState()
    {
        SetEffectBtnState(ProxySystemBtn, _selectedProxyMode == "System");
        SetEffectBtnState(ProxyDirectBtn, _selectedProxyMode == "Direct");
        SetEffectBtnState(ProxyManualBtn, _selectedProxyMode == "Manual");

        bool isManual = _selectedProxyMode == "Manual";
        ManualProxySection.IsEnabled = isManual;
        ProxyAuthGrid.IsEnabled = isManual && ProxyAuthCheck.IsChecked == true;
    }

    private void OnResetThemeClick(object? sender, RoutedEventArgs e)
    {
        _selectedMode = "Dark";
        _selectedBgHex = ThemeManager.DefaultDarkBg;
        _selectedAccentHex = ThemeManager.DefaultAccent;
        _selectedEffect = ThemeManager.DefaultEffect;
        _selectedProgressStyle = "Standard";
        HighlightSwatches();
        PreviewTheme();
    }

    private void HighlightSwatches()
    {
        bool isLight = _selectedMode == "Light";
        ModeDarkBtn.Classes.Set("primaryBtn", !isLight);
        ModeDarkBtn.Classes.Set("toolBtn", isLight);
        ModeLightBtn.Classes.Set("primaryBtn", isLight);
        ModeLightBtn.Classes.Set("toolBtn", !isLight);

        SetEffectBtnState(EffectSolidBtn, _selectedEffect == "Solid");
        SetEffectBtnState(EffectMicaBtn, _selectedEffect == "Mica");
        SetEffectBtnState(EffectAcrylicBtn, _selectedEffect == "Acrylic");
        SetEffectBtnState(EffectFrostedBtn, _selectedEffect == "Frosted");

        SetEffectBtnState(ProgressStandardBtn, _selectedProgressStyle == "Standard");
        SetEffectBtnState(ProgressRadialBtn, _selectedProgressStyle == "Radial");

        foreach (var child in BgSwatchesPanel.Children)
        {
            if (child is Button sw)
                sw.Classes.Set("swatchBtnSelected", string.Equals(sw.Tag?.ToString(), _selectedBgHex, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var child in AccentSwatchesPanel.Children)
        {
            if (child is Button sw)
                sw.Classes.Set("swatchBtnSelected", string.Equals(sw.Tag?.ToString(), _selectedAccentHex, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void SetEffectBtnState(Button btn, bool active)
    {
        btn.Classes.Set("primaryBtn", active);
        btn.Classes.Set("toolBtn", !active);
    }

    private void PreviewTheme()
    {
        ThemeManager.ApplyPalette(ThemeManager.BuildPalette(_selectedMode, _selectedBgHex, _selectedAccentHex, _selectedEffect));
    }

    private async void OnBrowseDirClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Default Download Folder",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            string? path = folders[0].TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
                DefaultDirBox.Text = path;
        }
    }

    private void PopulateDetectedBrowsers()
    {
        var detected = BrowserExtensionHelper.DetectInstalledBrowsers();
        InstallBrowserTargetBox.Items.Clear();

        var def = detected.Find(b => b.IsDefault) ?? (detected.Count > 0 ? detected[0] : null);
        InstallBrowserTargetBox.Items.Add(new ComboBoxItem
        {
            Content = def != null ? $"Default Browser ({def.DisplayName})" : "Default Browser",
            Tag = "default"
        });

        if (detected.Count > 1)
        {
            InstallBrowserTargetBox.Items.Add(new ComboBoxItem
            {
                Content = $"All Installed Browsers ({detected.Count})",
                Tag = "all"
            });
        }

        foreach (var b in detected)
        {
            InstallBrowserTargetBox.Items.Add(new ComboBoxItem
            {
                Content = b.DisplayName,
                Tag = b.Kind.ToString()
            });
        }

        InstallBrowserTargetBox.SelectedIndex = 0;
        DetectedBrowsersText.Text = detected.Count > 0
            ? "Detected: " + string.Join(", ", detected.ConvertAll(b => b.IsDefault ? $"{b.DisplayName} (Default)" : b.DisplayName))
            : "No Chromium browser detected automatically — Install Extension will open the Extension folder.";
    }

    private void OnInstallExtensionClick(object? sender, RoutedEventArgs e)
    {
        string target = (InstallBrowserTargetBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "default";
        var res = BrowserExtensionHelper.InstallExtension(target, DownloadManager.Instance.Settings.ExtraExtensionId);
        ExtStatusText.Text = res.Summary;
    }

    private void OnRegisterHostClick(object? sender, RoutedEventArgs e)
    {
        bool ok = NativeHostRegistrar.RegisterForCurrentUser(DownloadManager.Instance.Settings.ExtraExtensionId);
        ExtStatusText.Text = ok
            ? "Browser connection repaired for Chrome, Edge & Brave."
            : "Could not reconnect — check Windows permissions.";
    }

    private void OnOpenExtFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            string dir = NativeHostRegistrar.ExtensionFolderPath;
            if (!Directory.Exists(dir)) dir = AppContext.BaseDirectory;
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private async void OnCheckUpdatesClick(object? sender, RoutedEventArgs e)
    {
        string repo = !string.IsNullOrWhiteSpace(DefaultUpdateRepo)
            ? DefaultUpdateRepo.Trim().Trim('/')
            : (DownloadManager.Instance.Settings.UpdateRepo ?? string.Empty).Trim().Trim('/');
        if (repo.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            repo = repo["https://github.com/".Length..].Trim('/');

        if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
        {
            UpdateStatusText.Text = $"You are running RiftDM v{CurrentVersion}. Automatic update checks will activate once the public repository link is connected.";
            OpenReleaseBtn.IsVisible = false;
            return;
        }

        CheckUpdatesBtn.IsEnabled = false;
        OpenReleaseBtn.IsVisible = false;
        UpdateStatusText.Text = "Checking GitHub Releases...";

        try
        {
            using var http = new HttpClient(ProxyConfig.CreateDefaultHandler(4, TimeSpan.FromSeconds(10))) { Timeout = TimeSpan.FromSeconds(12) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"RiftDM/{CurrentVersion}");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            string apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
            using var resp = await http.GetAsync(apiUrl);

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                UpdateStatusText.Text = $"No published GitHub Releases found for {repo}. Installed version: v{CurrentVersion}.";
                return;
            }

            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync();

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? (tEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string htmlUrl = root.TryGetProperty("html_url", out var uEl) && uEl.ValueKind == JsonValueKind.String
                ? (uEl.GetString() ?? string.Empty).Trim()
                : $"https://github.com/{repo}/releases";

            string cleanRemote = tag.TrimStart('v', 'V');
            if (Version.TryParse(cleanRemote, out var remoteVer) &&
                Version.TryParse(CurrentVersion, out var localVer) &&
                remoteVer > localVer)
            {
                _latestReleaseUrl = htmlUrl;
                UpdateStatusText.Text = $"Update available: v{cleanRemote} (installed: v{CurrentVersion}).";
                OpenReleaseBtn.IsVisible = true;
            }
            else
            {
                UpdateStatusText.Text = $"RiftDM is up to date (v{CurrentVersion}).";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Update check failed: {ex.Message}";
        }
        finally
        {
            CheckUpdatesBtn.IsEnabled = true;
        }
    }

    private void OnOpenReleaseClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_latestReleaseUrl)) return;
        if (!Uri.TryCreate(_latestReleaseUrl.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            UpdateStatusText.Text = "Blocked unsafe release URL.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("UpdateChecker", "Failed to open release URL.", ex);
        }
    }

    private void OpenFeedbackLink(string placeholderUrl, string issueLabel, string friendlyName)
    {
        string target = placeholderUrl;
        if (string.IsNullOrWhiteSpace(target))
        {
            string repo = !string.IsNullOrWhiteSpace(DefaultUpdateRepo)
                ? DefaultUpdateRepo.Trim().Trim('/')
                : (DownloadManager.Instance.Settings.UpdateRepo ?? string.Empty).Trim().Trim('/');
            if (repo.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
                repo = repo["https://github.com/".Length..].Trim('/');
            if (!string.IsNullOrWhiteSpace(repo) && repo.Contains('/'))
                target = $"https://github.com/{repo}/issues/new?labels={issueLabel}";
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            UpdateStatusText.Text = $"{friendlyName} link will be connected once the public repository URL is finalized.";
            return;
        }

        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception ex) { RiftLogger.Warn("Feedback", "Failed to open feedback URL.", ex); }
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        var s = DownloadManager.Instance.Settings;
        string dir = DefaultDirBox.Text?.Trim() ?? string.Empty;
        s.DefaultSaveDir = string.IsNullOrWhiteSpace(dir) ? AppSettings.DefaultDownloadsFolder : dir;
        AppSettings.EnsureCategoryFolders(s.DefaultSaveDir);

        s.DefaultConnections = DefaultConnBox.Value;
        s.AdaptiveConnections = AdaptiveCheck.IsChecked == true;
        s.MaxConcurrentDownloads = MaxConcBox.Value;
        DownloadManager.Instance.SyncMainQueueConcurrency(s.MaxConcurrentDownloads);
        s.MoveCompletedToCompletedTab = MoveCompletedCheck.IsChecked == true;
        s.ShowDownloadCompleteDialog = ShowCompleteDialogCheck.IsChecked == true;

        if (DuplicateActionBox.SelectedItem is ComboBoxItem cbi &&
            Enum.TryParse<DuplicateAction>(cbi.Tag?.ToString(), true, out var dupAct))
        {
            s.DuplicateDownloadAction = dupAct;
        }

        bool startWin = StartWithWindowsCheck.IsChecked == true;
        StartupHelper.SetEnabled(startWin);
        s.StartWithWindows = startWin;

        s.CloseToTray = CloseToTrayCheck.IsChecked == true;
        s.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        bool skipConfirm = AskBeforeDeleteCheck.IsChecked != true;
        bool deleteFromDisk = DeleteFilesFromDiskCheck.IsChecked == true;
        s.SkipRemoveConfirm = skipConfirm;
        s.RemoveAlsoDeleteFiles = deleteFromDisk;
        s.SkipClearCompletedConfirm = skipConfirm;
        s.ClearCompletedAlsoDeleteFiles = deleteFromDisk;

        s.ThemeMode = _selectedMode;
        s.BackgroundColor = _selectedBgHex;
        s.AccentColor = _selectedAccentHex;
        s.TransparencyEffect = _selectedEffect;
        s.ProgressDialogStyle = _selectedProgressStyle;

        s.ProxyMode = _selectedProxyMode;
        s.ProxyProtocol = (ProxyProtocolBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "HTTP";
        s.ProxyHost = (ProxyHostBox.Text ?? string.Empty).Trim();
        s.ProxyPort = ProxyPortBox.Value;
        s.ProxyBypassLocal = ProxyBypassLocalCheck.IsChecked == true;
        s.ProxyUseAuth = ProxyAuthCheck.IsChecked == true;
        s.ProxyUsername = s.ProxyUseAuth ? (ProxyUserBox.Text ?? string.Empty).Trim() : string.Empty;
        string rawProxyPass = s.ProxyUseAuth ? (ProxyPassBox.Text ?? string.Empty) : string.Empty;
        s.ProxyPasswordEncrypted = string.IsNullOrEmpty(rawProxyPass) ? null : CookieProtector.Protect(rawProxyPass);

        ProxyConfig.Apply(s);
        ThemeManager.ApplyToApplication(s);
        DownloadManager.Instance.SetGlobalSpeedLimit(
            GlobalSpeedLimitCheck.IsChecked == true,
            GlobalSpeedLimitBox.Value);

        _saved = true;
        Close();
    }
}
