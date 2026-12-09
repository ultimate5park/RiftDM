using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FluxDM.Engine;

namespace FluxDM;

public partial class SettingsDialog : Window
{
    public const string CurrentVersion = "17.0.0";

    private readonly List<(Button Btn, Control Panel)> _tabs = new();
    private string _origThemeMode = "Dark";
    private string _origBgHex = ThemeManager.DefaultDarkBg;
    private string _origAccentHex = ThemeManager.DefaultAccent;

    private string _selectedMode = "Dark";
    private string _selectedBgHex = ThemeManager.DefaultDarkBg;
    private string _selectedAccentHex = ThemeManager.DefaultAccent;
    private bool _saved;
    private bool _syncingAppearanceUi;
    private string? _latestReleaseUrl;

    public SettingsDialog()
    {
        InitializeComponent();

        _tabs.Add((TabGeneralBtn, PanelGeneral));
        _tabs.Add((TabTransfersBtn, PanelTransfers));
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

        BgHexBox.TextChanged += OnBgHexChanged;
        AccentHexBox.TextChanged += OnAccentHexChanged;
        ResetThemeBtn.Click += OnResetThemeClick;

        BrowseDirBtn.Click += OnBrowseDirClick;
        RegisterHostBtn.Click += OnRegisterHostClick;
        OpenExtFolderBtn.Click += OnOpenExtFolderClick;
        CheckUpdatesBtn.Click += OnCheckUpdatesClick;
        OpenReleaseBtn.Click += OnOpenReleaseClick;

        CloseBtn.Click += (_, _) => Close();
        CancelBtn.Click += (_, _) => Close();
        SaveBtn.Click += OnSaveClick;

        Closed += (_, _) =>
        {
            if (!_saved)
            {
                ThemeManager.ApplyPalette(ThemeManager.BuildPalette(_origThemeMode, _origBgHex, _origAccentHex));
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
        AutoCloseCheck.IsChecked = s.AutoCloseWhenFinished;

        GlobalSpeedLimitCheck.IsChecked = s.SpeedLimitEnabled;
        GlobalSpeedLimitBox.Value = s.SpeedLimitKBps;
        GlobalSpeedLimitBox.IsEnabled = s.SpeedLimitEnabled;

        StartWithWindowsCheck.IsChecked = s.StartWithWindows || StartupHelper.IsRegistered();
        CloseToTrayCheck.IsChecked = s.CloseToTray;
        MinimizeToTrayCheck.IsChecked = s.MinimizeToTray;
        AskBeforeClearCheck.IsChecked = !s.SkipClearCompletedConfirm;
        ClearDeleteFilesCheck.IsChecked = s.ClearCompletedAlsoDeleteFiles;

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

        _selectedMode = _origThemeMode;
        _selectedBgHex = _origBgHex;
        _selectedAccentHex = _origAccentHex;
        SyncAppearanceControls();

        ExtStatusText.Text = File.Exists(NativeHostRegistrar.ManifestPath)
            ? "Chrome & Edge Native Messaging host is active"
            : "Native Messaging host not registered";
        ExtIdInfoText.Text = $"Extension ID: {NativeHostRegistrar.DefaultExtensionId}";

        AboutVersionText.Text = $"Version {CurrentVersion}  •  Windows x64 (Native AOT)";
        UpdateRepoBox.Text = s.UpdateRepo ?? string.Empty;
    }

    private void SelectThemeMode(string mode)
    {
        _selectedMode = mode;
        if (mode == "Light" && _selectedBgHex is "#0D1119" or "#111114" or "#0B1324" or "#16181D")
            _selectedBgHex = ThemeManager.DefaultLightBg;
        else if (mode == "Dark" && _selectedBgHex is "#F8FAFC" or "#F1F5F9")
            _selectedBgHex = ThemeManager.DefaultDarkBg;

        SyncAppearanceControls();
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
        SyncAppearanceControls();
        PreviewTheme();
    }

    private void OnAccentSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        _selectedAccentHex = ThemeManager.NormalizeHex(hex, ThemeManager.DefaultAccent);
        SyncAppearanceControls();
        PreviewTheme();
    }

    private void OnBgHexChanged(object? sender, TextChangedEventArgs e)
    {
        if (_syncingAppearanceUi) return;
        string raw = BgHexBox.Text?.Trim() ?? string.Empty;
        if (ThemeManager.TryParseRgb(raw, out byte r, out byte g, out byte b))
        {
            _selectedBgHex = ThemeManager.NormalizeHex(raw, _selectedBgHex);
            double lum = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
            _selectedMode = lum > 0.52 ? "Light" : "Dark";
            HighlightSwatches();
            PreviewTheme();
        }
    }

    private void OnAccentHexChanged(object? sender, TextChangedEventArgs e)
    {
        if (_syncingAppearanceUi) return;
        string raw = AccentHexBox.Text?.Trim() ?? string.Empty;
        if (ThemeManager.TryParseRgb(raw, out _, out _, out _))
        {
            _selectedAccentHex = ThemeManager.NormalizeHex(raw, _selectedAccentHex);
            HighlightSwatches();
            PreviewTheme();
        }
    }

    private void OnResetThemeClick(object? sender, RoutedEventArgs e)
    {
        _selectedMode = "Dark";
        _selectedBgHex = ThemeManager.DefaultDarkBg;
        _selectedAccentHex = ThemeManager.DefaultAccent;
        SyncAppearanceControls();
        PreviewTheme();
    }

    private void SyncAppearanceControls()
    {
        _syncingAppearanceUi = true;
        try
        {
            BgHexBox.Text = _selectedBgHex;
            AccentHexBox.Text = _selectedAccentHex;
            HighlightSwatches();
        }
        finally
        {
            _syncingAppearanceUi = false;
        }
    }

    private void HighlightSwatches()
    {
        bool isLight = _selectedMode == "Light";
        ModeDarkBtn.Classes.Set("primaryBtn", !isLight);
        ModeDarkBtn.Classes.Set("toolBtn", isLight);
        ModeLightBtn.Classes.Set("primaryBtn", isLight);
        ModeLightBtn.Classes.Set("toolBtn", !isLight);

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

    private void PreviewTheme()
    {
        ThemeManager.ApplyPalette(ThemeManager.BuildPalette(_selectedMode, _selectedBgHex, _selectedAccentHex));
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

    private void OnRegisterHostClick(object? sender, RoutedEventArgs e)
    {
        bool ok = NativeHostRegistrar.RegisterForCurrentUser(DownloadManager.Instance.Settings.ExtraExtensionId);
        ExtStatusText.Text = ok
            ? "Native Messaging host reinstalled for Chrome, Edge & Brave."
            : "Registration failed — check user permissions.";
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
        string repo = (UpdateRepoBox.Text ?? string.Empty).Trim().Trim('/');
        if (repo.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            repo = repo["https://github.com/".Length..].Trim('/');

        if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
        {
            UpdateStatusText.Text = "Enter your GitHub repository as owner/repo (for example, yourname/FluxDM) to check GitHub Releases.";
            OpenReleaseBtn.IsVisible = false;
            return;
        }

        CheckUpdatesBtn.IsEnabled = false;
        OpenReleaseBtn.IsVisible = false;
        UpdateStatusText.Text = "Checking GitHub Releases...";

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"FluxDM/{CurrentVersion}");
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
                UpdateStatusText.Text = $"FluxDM is up to date (v{CurrentVersion}).";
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
        try
        {
            Process.Start(new ProcessStartInfo(_latestReleaseUrl) { UseShellExecute = true });
        }
        catch { }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        var s = DownloadManager.Instance.Settings;
        string dir = DefaultDirBox.Text?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(dir))
            s.DefaultSaveDir = dir;

        s.DefaultConnections = DefaultConnBox.Value;
        s.AdaptiveConnections = AdaptiveCheck.IsChecked == true;
        s.MaxConcurrentDownloads = MaxConcBox.Value;
        s.AutoCloseWhenFinished = AutoCloseCheck.IsChecked == true;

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
        s.SkipClearCompletedConfirm = AskBeforeClearCheck.IsChecked != true;
        s.ClearCompletedAlsoDeleteFiles = ClearDeleteFilesCheck.IsChecked == true;

        s.ThemeMode = _selectedMode;
        s.BackgroundColor = _selectedBgHex;
        s.AccentColor = _selectedAccentHex;
        s.UpdateRepo = (UpdateRepoBox.Text ?? string.Empty).Trim();

        ThemeManager.ApplyToApplication(s);
        DownloadManager.Instance.SetGlobalSpeedLimit(
            GlobalSpeedLimitCheck.IsChecked == true,
            GlobalSpeedLimitBox.Value);

        _saved = true;
        Close();
    }
}
