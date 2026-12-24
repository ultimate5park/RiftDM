using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using RiftDM.Engine;

namespace RiftDM;

public partial class SettingsDialog : Window
{
    public const string CurrentVersion = AppVersionInfo.Current;
    private static string DefaultUpdateRepo => RiftBuildInfo.RepoSlug;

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
    private UpdateCheckResult? _pendingUpdate;
    private CancellationTokenSource? _updateCts;

    public SettingsDialog() : this(null) { }

    public SettingsDialog(string? initialTabTag)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);

        _tabs.Add((TabGeneralBtn, PanelGeneral));
        _tabs.Add((TabTransfersBtn, PanelTransfers));
        _tabs.Add((TabNetworkBtn, PanelNetwork));
        _tabs.Add((TabAppearanceBtn, PanelAppearance));
        _tabs.Add((TabBrowserBtn, PanelBrowser));
        _tabs.Add((TabUpdatesBtn, PanelUpdates));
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
        ResetFileTypesBtn.Click += (_, _) =>
        {
            InterceptFileTypesBox.Text = AppSettings.DefaultInterceptFileTypes;
            MinInterceptSizeBox.Value = 0;
        };
        PopulateHourCombo(UpdateCheckHourBox);
        PopulateHourCombo(ActiveHoursStartBox);
        PopulateHourCombo(ActiveHoursEndBox);

        UpdateModeBox.SelectionChanged += (_, _) => UpdateAutoUpdateUiVisibility();
        UpdateFrequencyBox.SelectionChanged += (_, _) => UpdateAutoUpdateUiVisibility();

        CheckUpdatesBtn.Click += OnCheckUpdatesClick;
        DownloadUpdateBtn.Click += OnDownloadInstallUpdateClick;
        CancelUpdateBtn.Click += OnCancelUpdateClick;
        OpenReleaseBtn.Click += OnOpenReleaseClick;
        SendFeedbackBtn.Click += OnSendFeedbackClick;

        CloseBtn.Click += (_, _) => Close();
        CancelBtn.Click += (_, _) => Close();
        SaveBtn.Click += OnSaveClick;

        Closed += (_, _) =>
        {
            try { _updateCts?.Cancel(); } catch { }
            _updateCts?.Dispose();
            _updateCts = null;

            if (!_saved)
            {
                ThemeManager.ApplyPalette(ThemeManager.BuildPalette(_origThemeMode, _origBgHex, _origAccentHex, _origEffect));
            }
        };

        LoadFromSettings();
        if (!string.IsNullOrWhiteSpace(initialTabTag))
            SelectTabByTag(initialTabTag);
    }

    private void SelectTabByTag(string tag)
    {
        foreach (var (btn, panel) in _tabs)
        {
            bool active = string.Equals(btn.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase);
            panel.IsVisible = active;
            if (active) btn.Classes.Add("tabNavBtnActive");
            else btn.Classes.Remove("tabNavBtnActive");
        }
    }

    private static void PopulateHourCombo(ComboBox box)
    {
        box.Items.Clear();
        for (int h = 0; h < 24; h++)
        {
            box.Items.Add(new ComboBoxItem { Content = $"{h:00}:00", Tag = h.ToString() });
        }
    }

    private static void SelectComboByTag(ComboBox box, string tag, int fallbackIndex = 0)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedIndex = i;
                return;
            }
        }
        if (box.Items.Count > 0)
            box.SelectedIndex = Math.Clamp(fallbackIndex, 0, box.Items.Count - 1);
    }

    private void UpdateAutoUpdateUiVisibility()
    {
        string mode = (UpdateModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? AutoUpdateScheduler.ModeCheckAndNotify;
        string freq = (UpdateFrequencyBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? AutoUpdateScheduler.FreqWeekly;

        bool isAuto = !string.Equals(mode, AutoUpdateScheduler.ModeManual, StringComparison.OrdinalIgnoreCase);
        bool isDaily = isAuto && string.Equals(freq, AutoUpdateScheduler.FreqDaily, StringComparison.OrdinalIgnoreCase);
        bool isIdleInstall = string.Equals(mode, AutoUpdateScheduler.ModeAutoInstallIdle, StringComparison.OrdinalIgnoreCase);

        UpdateScheduleRow.IsVisible = isAuto;
        UpdateTimeLabel.IsVisible = isDaily;
        UpdateCheckHourBox.IsVisible = isDaily;
        UpdateActiveHoursPanel.IsVisible = isIdleInstall;
    }

    private void SetUpdateStatusMessage(string message)
    {
        UpdateStatusText.Text = message;
        UpdateStatusText.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private void RefreshLastCheckedLabel(DateTime? lastUtc)
    {
        if (!lastUtc.HasValue)
        {
            LastCheckedText.Text = "Last checked: Never";
            return;
        }
        var local = DateTime.SpecifyKind(lastUtc.Value, DateTimeKind.Utc).ToLocalTime();
        LastCheckedText.Text = $"Last checked: {local:MMM d, yyyy • HH:mm}";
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
        ShowProgressDialogCheck.IsChecked = s.ShowDownloadProgressDialog;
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
        InterceptFileTypesBox.Text = AppSettings.FormatInterceptFileTypes(s.InterceptFileTypes);
        MinInterceptSizeBox.Value = Math.Clamp(s.MinInterceptSizeKB, 0, 1_048_576);
        ExcludedSitesBox.Text = AppSettings.FormatExcludedSites(s.ExcludedSites);

        AboutVersionText.Text = $"Version {AppVersionInfo.DisplayVersion}  •  Windows x64 (Native AOT)";
        UpdatesVersionHeaderText.Text = $"RiftDM {AppVersionInfo.DisplayVersionWithV}";
        RefreshLastCheckedLabel(s.LastUpdateCheckUtc);

        SelectComboByTag(UpdateModeBox, AutoUpdateScheduler.NormalizeMode(s.UpdateMode), 1);
        SelectComboByTag(UpdateFrequencyBox, AutoUpdateScheduler.NormalizeFrequency(s.UpdateCheckFrequency), 1);
        SelectComboByTag(UpdateCheckHourBox, Math.Clamp(s.UpdateCheckHour, 0, 23).ToString(), 10);
        SelectComboByTag(ActiveHoursStartBox, Math.Clamp(s.UpdateActiveHoursStart, 0, 23).ToString(), 8);
        SelectComboByTag(ActiveHoursEndBox, Math.Clamp(s.UpdateActiveHoursEnd, 0, 23).ToString(), 22);
        AutoUpdateYtDlpCheck.IsChecked = s.AutoUpdateYtDlp;
        UpdateAutoUpdateUiVisibility();

        // Hydrate any already-detected or pre-downloaded update from AutoUpdateScheduler
        var notif = AutoUpdateScheduler.Instance.CurrentNotification;
        if (notif.Kind != AutoUpdateBannerKind.None && notif.UpdateInfo is { UpdateAvailable: true } knownUpdate)
        {
            _pendingUpdate = knownUpdate;
            SetUpdateStatusMessage(notif.Message);
            bool readyOnDisk = !string.IsNullOrWhiteSpace(notif.VerifiedInstallerPath) && File.Exists(notif.VerifiedInstallerPath);
            bool canOneClick = readyOnDisk || (!string.IsNullOrWhiteSpace(knownUpdate.InstallerDownloadUrl) && !string.IsNullOrWhiteSpace(knownUpdate.ChecksumsDownloadUrl));
            DownloadUpdateBtn.Content = readyOnDisk
                ? $"Install v{knownUpdate.LatestVersion} Now"
                : (knownUpdate.InstallerSizeBytes > 0
                    ? $"Download & Install v{knownUpdate.LatestVersion} ({FastEngine.FormatBytes(knownUpdate.InstallerSizeBytes)})"
                    : $"Download & Install v{knownUpdate.LatestVersion}");
            DownloadUpdateBtn.IsVisible = canOneClick;
            DownloadUpdateBtn.IsEnabled = true;
            OpenReleaseBtn.IsVisible = !string.IsNullOrWhiteSpace(knownUpdate.ReleasePageUrl);
        }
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
        DetectedBrowsersText.Text = detected.Count > 0
            ? "Detected: " + string.Join(", ", detected.ConvertAll(b => b.IsDefault ? $"{b.DisplayName} (Default)" : b.DisplayName))
            : "No Chromium browser detected automatically — Install Extension will open the Extension folder.";
    }

    private async void OnInstallExtensionClick(object? sender, RoutedEventArgs e)
    {
        var res = BrowserExtensionHelper.InstallExtension("default", DownloadManager.Instance.Settings.ExtraExtensionId);
        ExtStatusText.Text = res.Summary;

        if (!res.UsedStoreAutoInstall)
        {
            await ShowManualExtensionInstallDialogAsync(res);
        }
    }

    private async Task ShowManualExtensionInstallDialogAsync(BrowserInstallResult res)
    {
        static IBrush GetThemeBrush(string key, string fallbackHex) =>
            Application.Current?.TryGetResource(key, null, out var v) == true && v is IBrush b
                ? b
                : new SolidColorBrush(Color.Parse(fallbackHex));

        string extPageUrl = string.IsNullOrWhiteSpace(res.ExtensionsPageUrl) ? "chrome://extensions" : res.ExtensionsPageUrl;
        var dlg = new Window
        {
            Title = "Install Browser Extension",
            Width = 440,
            Height = 265,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SystemDecorations = SystemDecorations.BorderOnly,
            Background = GetThemeBrush("BrushWindowBg", "#0D1119")
        };
        ThemeManager.AttachWindow(dlg);

        var statusNote = new TextBlock
        {
            Text = res.ClipboardCopied ? $"Copied {extPageUrl} to clipboard." : $"Copy {extPageUrl} and open it in your browser.",
            FontSize = 11,
            Foreground = GetThemeBrush("BrushAccentText", "#38BDF8"),
            TextWrapping = TextWrapping.Wrap
        };

        var copyUrlBtn = new Button { Content = $"Copy {extPageUrl}", Classes = { "primaryBtn" }, Height = 28, Padding = new Thickness(12, 0) };
        copyUrlBtn.Click += (_, _) =>
        {
            BrowserExtensionHelper.TryCopyTextToClipboard(extPageUrl);
            statusNote.Text = $"Copied {extPageUrl} to clipboard.";
        };

        var openFolderBtn = new Button { Content = "Open Extension Folder", Classes = { "toolBtn" }, Height = 28, Padding = new Thickness(12, 0) };
        openFolderBtn.Click += (_, _) =>
        {
            try
            {
                if (Directory.Exists(res.ExtensionFolderPath))
                {
                    Process.Start(new ProcessStartInfo(SystemPowerHelper.ExplorerExePath, $"\"{res.ExtensionFolderPath}\"")
                    {
                        UseShellExecute = true
                    });
                }
            }
            catch { }
        };

        var copyPathBtn = new Button { Content = "Copy Folder Path", Classes = { "toolBtn" }, Height = 28, Padding = new Thickness(10, 0) };
        copyPathBtn.Click += (_, _) =>
        {
            BrowserExtensionHelper.TryCopyTextToClipboard(res.ExtensionFolderPath);
            statusNote.Text = "Copied Extension folder path to clipboard.";
        };

        var doneBtn = new Button { Content = "Done", Classes = { "toolBtn" }, Width = 78, Height = 28 };
        doneBtn.Click += (_, _) => dlg.Close();

        dlg.Content = new Border
        {
            BorderBrush = GetThemeBrush("BrushBorder", "#1E293B"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(16),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "Install RiftDM Browser Extension", FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = GetThemeBrush("BrushTextPrimary", "#F1F5F9") },
                    new TextBlock { Text = $"1. Open a new tab and paste {extPageUrl} (modern browsers block launching this page automatically).", FontSize = 11.5, Foreground = GetThemeBrush("BrushTextSecondary", "#CBD5E1"), TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "2. Turn on Developer mode, click Load unpacked, and select the Extension folder that was just opened.", FontSize = 11.5, Foreground = GetThemeBrush("BrushTextSecondary", "#CBD5E1"), TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = res.ExtensionFolderPath, FontSize = 10.5, Foreground = GetThemeBrush("BrushTextMuted", "#94A3B8"), TextWrapping = TextWrapping.Wrap },
                    statusNote,
                    new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { copyUrlBtn, openFolderBtn, copyPathBtn } },
                    new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Children = { doneBtn } }
                }
            }
        };

        await dlg.ShowDialog(this);
    }

    private void OnRegisterHostClick(object? sender, RoutedEventArgs e)
    {
        bool ok = NativeHostRegistrar.RegisterForCurrentUser(DownloadManager.Instance.Settings.ExtraExtensionId);
        ExtStatusText.Text = ok
            ? "Browser connection repaired for Chrome, Edge & Brave."
            : "Could not reconnect — check Windows permissions.";
    }

    private async void OnCheckUpdatesClick(object? sender, RoutedEventArgs e)
    {
        string repo = !string.IsNullOrWhiteSpace(DefaultUpdateRepo)
            ? DefaultUpdateRepo.Trim().Trim('/')
            : (DownloadManager.Instance.Settings.UpdateRepo ?? string.Empty).Trim().Trim('/');

        _pendingUpdate = null;
        DownloadUpdateBtn.IsVisible = false;
        CancelUpdateBtn.IsVisible = false;
        OpenReleaseBtn.IsVisible = false;
        UpdateProgressBar.IsVisible = false;
        CheckUpdatesBtn.IsEnabled = false;
        SetUpdateStatusMessage("Checking GitHub Releases...");

        try
        {
            var result = await AppUpdater.CheckForUpdatesAsync(repo, CurrentVersion);
            AutoUpdateScheduler.Instance.RecordManualCheckResult(result);
            RefreshLastCheckedLabel(DownloadManager.Instance.Settings.LastUpdateCheckUtc);
            SetUpdateStatusMessage(result.StatusMessage);

            if (result.UpdateAvailable)
            {
                _pendingUpdate = result;
                bool readyOnDisk = AutoUpdateScheduler.Instance.TryGetReadyPackageForVersion(result.LatestVersion, out _);
                bool canOneClick = readyOnDisk || (!string.IsNullOrWhiteSpace(result.InstallerDownloadUrl) &&
                                                   !string.IsNullOrWhiteSpace(result.ChecksumsDownloadUrl));

                DownloadUpdateBtn.Content = readyOnDisk
                    ? $"Install v{result.LatestVersion} Now"
                    : (result.InstallerSizeBytes > 0
                        ? $"Download & Install v{result.LatestVersion} ({FastEngine.FormatBytes(result.InstallerSizeBytes)})"
                        : $"Download & Install v{result.LatestVersion}");
                DownloadUpdateBtn.IsVisible = canOneClick;
                DownloadUpdateBtn.IsEnabled = true;
                OpenReleaseBtn.IsVisible = true;
            }
        }
        catch (Exception ex)
        {
            SetUpdateStatusMessage($"Update check failed: {ex.Message}");
        }
        finally
        {
            CheckUpdatesBtn.IsEnabled = true;
        }
    }

    private async void OnDownloadInstallUpdateClick(object? sender, RoutedEventArgs e)
    {
        var update = _pendingUpdate;
        if (update == null || !update.UpdateAvailable) return;

        // If AutoUpdateScheduler already downloaded & SHA-256 verified this version, launch directly!
        if (AutoUpdateScheduler.Instance.TryGetReadyPackageForVersion(update.LatestVersion, out var cachedPkg) && cachedPkg != null)
        {
            try
            {
                SetUpdateStatusMessage($"Verified SHA-256 ({cachedPkg.ActualSha256[..12]}...). Launching RiftDM v{update.LatestVersion} Setup...");
                AppUpdater.LaunchInstaller(cachedPkg.InstallerPath, cachedPkg.ActualSha256);
                return;
            }
            catch (Exception ex)
            {
                RiftLogger.Warn("AppUpdater", "Cached installer launch failed; re-downloading.", ex);
            }
        }

        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var ct = _updateCts.Token;

        CheckUpdatesBtn.IsEnabled = false;
        DownloadUpdateBtn.IsEnabled = false;
        CancelUpdateBtn.IsVisible = true;
        UpdateProgressBar.IsVisible = true;
        UpdateProgressBar.IsIndeterminate = true;
        UpdateProgressBar.Value = 0;
        SetUpdateStatusMessage("Preparing verified update download...");

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            SetUpdateStatusMessage(p.Stage);
            if (p.Stage.Contains("Verifying", StringComparison.OrdinalIgnoreCase) || p.TotalBytes <= 0)
            {
                UpdateProgressBar.IsIndeterminate = true;
            }
            else
            {
                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = p.Percent;
            }
        });

        try
        {
            var pkg = await AppUpdater.DownloadAndVerifyInstallerAsync(update, progress, ct);
            AutoUpdateScheduler.Instance.RecordVerifiedPackageReady(update, pkg);
            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = 100;
            SetUpdateStatusMessage($"Verified SHA-256 ({pkg.ActualSha256[..12]}...). Launching RiftDM v{update.LatestVersion} Setup...");

            AppUpdater.LaunchInstaller(pkg.InstallerPath, pkg.ActualSha256);
            // Installer auto-closes RiftDM cleanly via InitializeSetup() when launched
            CancelUpdateBtn.IsVisible = false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            UpdateProgressBar.IsVisible = false;
            CancelUpdateBtn.IsVisible = false;
            SetUpdateStatusMessage("Update download cancelled.");
            DownloadUpdateBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("AppUpdater", "In-app update download/verification failed.", ex);
            UpdateProgressBar.IsVisible = false;
            CancelUpdateBtn.IsVisible = false;
            SetUpdateStatusMessage($"Update failed: {ex.Message}");
            DownloadUpdateBtn.IsEnabled = true;
        }
        finally
        {
            CheckUpdatesBtn.IsEnabled = true;
        }
    }

    private void OnCancelUpdateClick(object? sender, RoutedEventArgs e)
    {
        try { _updateCts?.Cancel(); } catch { }
    }

    private void OnOpenReleaseClick(object? sender, RoutedEventArgs e)
    {
        string? url = _pendingUpdate?.ReleasePageUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            SetUpdateStatusMessage("Blocked unsafe release URL.");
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

    private void OnSendFeedbackClick(object? sender, RoutedEventArgs e)
    {
        string repo = !string.IsNullOrWhiteSpace(DefaultUpdateRepo)
            ? DefaultUpdateRepo.Trim().Trim('/')
            : (DownloadManager.Instance.Settings.UpdateRepo ?? string.Empty).Trim().Trim('/');
        if (repo.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            repo = repo["https://github.com/".Length..].Trim('/');

        if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
        {
            AboutFeedbackNoteText.Text = "Feedback link will be available in official GitHub builds once the repository slug is embedded.";
            return;
        }

        string target = $"https://github.com/{repo}/issues/new/choose";
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                RiftLogger.Warn("Feedback", "Failed to open feedback URL.", ex);
            }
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
        DownloadManager.Instance.SyncPendingConnectionSettings(s.DefaultConnections, s.AdaptiveConnections);
        s.MoveCompletedToCompletedTab = MoveCompletedCheck.IsChecked == true;
        s.ShowDownloadProgressDialog = ShowProgressDialogCheck.IsChecked == true;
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

        s.UpdateMode = AutoUpdateScheduler.NormalizeMode((UpdateModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString());
        s.UpdateCheckFrequency = AutoUpdateScheduler.NormalizeFrequency((UpdateFrequencyBox.SelectedItem as ComboBoxItem)?.Tag?.ToString());
        if (int.TryParse((UpdateCheckHourBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int checkHr))
            s.UpdateCheckHour = Math.Clamp(checkHr, 0, 23);
        if (int.TryParse((ActiveHoursStartBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int ahStart))
            s.UpdateActiveHoursStart = Math.Clamp(ahStart, 0, 23);
        if (int.TryParse((ActiveHoursEndBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int ahEnd))
            s.UpdateActiveHoursEnd = Math.Clamp(ahEnd, 0, 23);
        s.AutoUpdateYtDlp = AutoUpdateYtDlpCheck.IsChecked == true;

        s.InterceptFileTypes = AppSettings.FormatInterceptFileTypes(InterceptFileTypesBox.Text);
        s.MinInterceptSizeKB = Math.Clamp(MinInterceptSizeBox.Value, 0, 1_048_576);
        s.ExcludedSites = AppSettings.FormatExcludedSites(ExcludedSitesBox.Text);

        ProxyConfig.Apply(s);
        ThemeManager.ApplyToApplication(s);
        AutoUpdateScheduler.Instance.NotifySettingsChanged();
        DownloadManager.Instance.SetGlobalSpeedLimit(
            GlobalSpeedLimitCheck.IsChecked == true,
            GlobalSpeedLimitBox.Value);

        _saved = true;
        Close();
    }
}
