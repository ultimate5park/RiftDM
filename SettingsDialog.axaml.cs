using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RiftDM.Engine;

namespace RiftDM;

public partial class SettingsDialog : Window
{
    public const string CurrentVersion = AppVersionInfo.Current;
    private static string DefaultUpdateRepo => RiftBuildInfo.RepoSlug;

    private readonly List<(Button Btn, Control Panel)> _tabs = new();
    private string _origThemeMode = "Dark";
    private string _origBgStyle = ThemeManager.DefaultBackgroundStyle;
    private string _origBgHex = ThemeManager.DefaultDarkBg;
    private string _origBgEndHex = ThemeManager.DefaultDarkBgEnd;
    private string _origBgDir = ThemeManager.DefaultGradientDirection;
    private string _origAccentHex = ThemeManager.DefaultAccent;
    private string _origEffect = ThemeManager.DefaultEffect;

    private string _selectedMode = "Dark";
    private string _selectedBgStyle = ThemeManager.DefaultBackgroundStyle;
    private string _selectedBgHex = ThemeManager.DefaultDarkBg;
    private string _selectedBgEndHex = ThemeManager.DefaultDarkBgEnd;
    private string _selectedBgDir = ThemeManager.DefaultGradientDirection;
    private string _selectedAccentHex = ThemeManager.DefaultAccent;
    private string _selectedEffect = ThemeManager.DefaultEffect;
    private string _selectedProgressStyle = "Standard";
    private string _selectedProxyMode = "System";
    private bool _saved;
    private bool _isClosed;
    private DispatcherTimer? _activeColorPreviewTimer;
    private Action? _cancelActiveEyedropper;
    private UpdateCheckResult? _pendingUpdate;
    private CancellationTokenSource? _updateCts;
    private CancellationTokenSource? _ffmpegCts;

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
        InstallFfmpegBtn.Click += OnInstallFfmpegClick;
        RemoveFfmpegBtn.Click += OnRemoveFfmpegClick;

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

        BgStyleSingleBtn.Click += (_, _) => SelectBackgroundStyle("Single");
        BgStyleGradientBtn.Click += (_, _) => SelectBackgroundStyle("Gradient");
        BgGradDirBtn.Click += (_, _) => CycleGradientDirection();

        foreach (var child in BgSwatchesPanel.Children)
        {
            if (child is Button sw && sw != BgCustomColorBtn)
                sw.Click += OnBgSwatchClick;
        }
        foreach (var child in BgGradientPanel.Children)
        {
            if (child is Button sw && sw.Tag is string tag && tag.Contains('|'))
                sw.Click += OnBgGradientSwatchClick;
        }
        foreach (var child in AccentSwatchesPanel.Children)
        {
            if (child is Button sw && sw != AccentCustomColorBtn)
                sw.Click += OnAccentSwatchClick;
        }

        BgCustomColorBtn.Click += (_, _) => OpenCustomColorFlyout(
            BgCustomColorBtn,
            "Pick a color",
            _selectedBgHex,
            isBackground: true,
            onColorChanged: (hex, isLive) =>
            {
                _selectedBgHex = hex;
                SyncThemeModeFromBackground();
                if (isLive) UpdateLiveSwatchIndicators();
                else HighlightSwatches();
                PreviewTheme(isLivePreview: isLive);
            });

        BgGradStartBtn.Click += (_, _) => OpenCustomColorFlyout(
            BgGradStartBtn,
            "Pick a color",
            _selectedBgHex,
            isBackground: true,
            onColorChanged: (hex, isLive) =>
            {
                _selectedBgHex = hex;
                SyncThemeModeFromBackground();
                if (isLive) UpdateLiveSwatchIndicators();
                else HighlightSwatches();
                PreviewTheme(isLivePreview: isLive);
            });

        BgGradEndBtn.Click += (_, _) => OpenCustomColorFlyout(
            BgGradEndBtn,
            "Pick a color",
            _selectedBgEndHex,
            isBackground: true,
            onColorChanged: (hex, isLive) =>
            {
                _selectedBgEndHex = hex;
                SyncThemeModeFromBackground();
                if (isLive) UpdateLiveSwatchIndicators();
                else HighlightSwatches();
                PreviewTheme(isLivePreview: isLive);
            });

        AccentCustomColorBtn.Click += (_, _) => OpenCustomColorFlyout(
            AccentCustomColorBtn,
            "Pick a color",
            _selectedAccentHex,
            isBackground: false,
            onColorChanged: (hex, isLive) =>
            {
                _selectedAccentHex = hex;
                if (isLive) UpdateLiveSwatchIndicators();
                else HighlightSwatches();
                PreviewTheme(isLivePreview: isLive);
            });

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
            _isClosed = true;
            try { _activeColorPreviewTimer?.Stop(); } catch { }
            _activeColorPreviewTimer = null;
            try { _cancelActiveEyedropper?.Invoke(); } catch { }
            _cancelActiveEyedropper = null;

            try { _updateCts?.Cancel(); } catch { }
            _updateCts?.Dispose();
            _updateCts = null;
            try { _ffmpegCts?.Cancel(); } catch { }
            _ffmpegCts?.Dispose();
            _ffmpegCts = null;

            if (!_saved)
            {
                ThemeManager.ApplyPalette(ThemeManager.BuildPalette(
                    _origThemeMode, _origBgHex, _origAccentHex, _origEffect,
                    _origBgStyle, _origBgEndHex, _origBgDir));
            }

            MemoryTrimHelper.RequestTrim();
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
        ShowProgressDialogCheck.IsChecked = s.ShowDownloadProgressDialog;
        ShowCompleteDialogCheck.IsChecked = s.ShowDownloadCompleteDialog;

        GlobalSpeedLimitCheck.IsChecked = s.SpeedLimitEnabled;
        GlobalSpeedLimitBox.Value = s.SpeedLimitKBps;
        GlobalSpeedLimitBox.IsEnabled = s.SpeedLimitEnabled;
        UseOptionalFfmpegCheck.IsChecked = s.UseOptionalFfmpeg;
        RefreshFfmpegStatusUi();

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
        _origBgStyle = AppSettings.NormalizeBackgroundStyle(s.BackgroundStyle);
        _origBgHex = ThemeManager.NormalizeHex(s.BackgroundColor, _origThemeMode == "Light" ? ThemeManager.DefaultLightBg : ThemeManager.DefaultDarkBg);
        _origBgEndHex = ThemeManager.NormalizeHex(s.BackgroundGradientEndColor, _origThemeMode == "Light" ? ThemeManager.DefaultLightBgEnd : ThemeManager.DefaultDarkBgEnd);
        _origBgDir = AppSettings.NormalizeGradientDirection(s.BackgroundGradientDirection);
        _origAccentHex = ThemeManager.NormalizeHex(s.AccentColor, ThemeManager.DefaultAccent);
        _origEffect = ThemeManager.NormalizeEffect(s.TransparencyEffect);

        _selectedMode = _origThemeMode;
        _selectedBgStyle = _origBgStyle;
        _selectedBgHex = _origBgHex;
        _selectedBgEndHex = _origBgEndHex;
        _selectedBgDir = _origBgDir;
        _selectedAccentHex = _origAccentHex;
        _selectedEffect = _origEffect;
        SyncThemeToExtCheck.IsChecked = s.SyncThemeToExtension;
        ShowFloatingBarCheck.IsChecked = s.ShowFloatingSelectionBar;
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

    private void SyncThemeModeFromBackground()
    {
        double lum = ThemeManager.GetEffectiveBackgroundLuminance(_selectedBgHex, _selectedBgEndHex, _selectedBgStyle);
        // Small hysteresis band around 0.52 prevents Dark <-> Light chatter while dragging along the boundary
        if (_selectedMode == "Light")
        {
            if (lum < 0.49) _selectedMode = "Dark";
        }
        else
        {
            if (lum > 0.54) _selectedMode = "Light";
        }
    }

    private void SelectThemeMode(string mode)
    {
        _selectedMode = mode;
        double lum = ThemeManager.GetEffectiveBackgroundLuminance(_selectedBgHex, _selectedBgEndHex, _selectedBgStyle);
        if (mode == "Light" && lum <= 0.52)
        {
            _selectedBgHex = ThemeManager.DefaultLightBg;
            _selectedBgEndHex = ThemeManager.DefaultLightBgEnd;
        }
        else if (mode == "Dark" && lum > 0.52)
        {
            _selectedBgHex = ThemeManager.DefaultDarkBg;
            _selectedBgEndHex = ThemeManager.DefaultDarkBgEnd;
        }

        HighlightSwatches();
        PreviewTheme();
    }

    private void SelectBackgroundStyle(string style)
    {
        _selectedBgStyle = AppSettings.NormalizeBackgroundStyle(style);
        SyncThemeModeFromBackground();
        HighlightSwatches();
        PreviewTheme();
    }

    private void CycleGradientDirection()
    {
        _selectedBgDir = _selectedBgDir switch
        {
            "Diagonal" => "Vertical",
            "Vertical" => "Horizontal",
            _ => "Diagonal"
        };
        HighlightSwatches();
        PreviewTheme();
    }

    private void OnBgSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        _selectedBgStyle = "Single";
        _selectedBgHex = ThemeManager.NormalizeHex(hex, ThemeManager.DefaultDarkBg);
        SyncThemeModeFromBackground();
        HighlightSwatches();
        PreviewTheme();
    }

    private void OnBgGradientSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string pair) return;
        string[] parts = pair.Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return;
        _selectedBgStyle = "Gradient";
        _selectedBgHex = ThemeManager.NormalizeHex(parts[0], ThemeManager.DefaultDarkBg);
        _selectedBgEndHex = ThemeManager.NormalizeHex(parts[1], ThemeManager.DefaultDarkBgEnd);
        SyncThemeModeFromBackground();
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

    private void OpenCustomColorFlyout(
        Control anchor,
        string title,
        string initialHex,
        bool isBackground,
        Action<string, bool> onColorChanged,
        string? cancelRevertHex = null)
    {
        string fallback = isBackground ? ThemeManager.DefaultDarkBg : ThemeManager.DefaultAccent;
        string startHex = ThemeManager.NormalizeHex(initialHex, fallback);
        string revertHex = ThemeManager.NormalizeHex(cancelRevertHex ?? startHex, fallback);
        Color startColor = Color.TryParse(startHex, out var parsed) ? parsed : Color.Parse("#0D1119");
        HsvColor currentHsv = startColor.ToHsv();

        bool updatingUi = false;
        bool isCancelled = false;
        bool isDraggingBrightness = false;
        bool dirtySinceCommit = false;
        string currentHex = startHex;
        string? pendingThemeHex = null;

        // Coalesce live theme updates (~25 fps) while keeping local wheel/slider/HEX feedback instant at 60-144 Hz.
        try { _activeColorPreviewTimer?.Stop(); } catch { }
        var previewThrottle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _activeColorPreviewTimer = previewThrottle;

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var brightnessPctText = new TextBlock
        {
            Text = $"{Math.Round(currentHsv.V * 100):0}%",
            FontSize = 10,
            Foreground = ThemeManager.StatusMutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(titleText, 0);
        Grid.SetColumn(brightnessPctText, 1);
        headerRow.Children.Add(titleText);
        headerRow.Children.Add(brightnessPctText);

        // Keep ColorSpectrum permanently at V = 1.0 so its WriteableBitmap is generated ONCE on open
        // and never reallocated/re-uploaded to Skia GPU memory during brightness drags!
        var spectrum = new ColorSpectrum
        {
            Shape = ColorSpectrumShape.Ring,
            Components = ColorSpectrumComponents.HueSaturation,
            HsvColor = new HsvColor(1.0, currentHsv.H, currentHsv.S, 1.0),
            Width = 130,
            Height = 130,
            MinWidth = 130,
            MinHeight = 130,
            MaxWidth = 130,
            MaxHeight = 130,
            ClipToBounds = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var wheelBackdropDisc = new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 130,
            Height = 130,
            Fill = Brushes.Black,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var wheelFallbackScrim = new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 130,
            Height = 130,
            Fill = Brushes.Black,
            Opacity = 0.0,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        Visual? spectrumDiscVisual = null;

        void ApplyWheelBrightnessVisual(double v)
        {
            double clamped = Math.Clamp(v, 0.0, 1.0);
            if (spectrumDiscVisual != null)
            {
                spectrumDiscVisual.Opacity = 0.10 + (clamped * 0.90);
                wheelFallbackScrim.Opacity = 0.0;
            }
            else
            {
                wheelFallbackScrim.Opacity = (1.0 - clamped) * 0.65;
            }
        }

        var wheelHost = new Grid
        {
            Width = 130,
            Height = 130,
            ClipToBounds = false,
            Children = { wheelBackdropDisc, spectrum, wheelFallbackScrim }
        };

        // Sculpted embossed circular dial bezel without expensive per-frame IsInset Skia blur passes
        var wheelGroove = new Border
        {
            Width = 148,
            Height = 148,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8),
            ClipToBounds = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(120, 0, 0, 0), 0.0),
                    new GradientStop(Color.FromArgb(40, 0, 0, 0), 0.55),
                    new GradientStop(Color.FromArgb(28, 255, 255, 255), 1.0)
                }
            },
            BorderThickness = new Thickness(1),
            BorderBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(125, 0, 0, 0), 0.0),
                    new GradientStop(Color.FromArgb(60, 255, 255, 255), 1.0)
                }
            },
            Child = wheelHost
        };

        var wheelBezel = new Border
        {
            Width = 152,
            Height = 152,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(1),
            ClipToBounds = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            BorderThickness = new Thickness(1.25),
            BorderBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(90, 255, 255, 255), 0.0),
                    new GradientStop(Color.FromArgb(24, 255, 255, 255), 0.5),
                    new GradientStop(Color.FromArgb(120, 0, 0, 0), 1.0)
                }
            },
            BoxShadow = new BoxShadows(
                new BoxShadow { OffsetX = 0, OffsetY = 2, Blur = 8, Spread = 0, Color = Color.FromArgb(85, 0, 0, 0) }),
            Child = wheelGroove
        };

        // Unclip ColorSpectrum's internal template containers so PART_SelectionEllipsePanel renders full-circle at 100% saturation,
        // and grab PART_SpectrumEllipse for zero-bitmap GPU brightness dimming.
        void UnclipSpectrumSelection(INameScope? ns)
        {
            spectrum.ClipToBounds = false;
            wheelHost.ClipToBounds = false;
            wheelGroove.ClipToBounds = false;
            wheelBezel.ClipToBounds = false;
            if (ns != null)
            {
                if (ns.Find<Visual>("PART_SpectrumEllipse") is { } disc)
                    spectrumDiscVisual = disc;
                else if (ns.Find<Visual>("PART_SpectrumRectangle") is { } rectDisc)
                    spectrumDiscVisual = rectDisc;

                if (ns.Find<Visual>("PART_LayoutRoot") is { } lr) lr.ClipToBounds = false;
                if (ns.Find<Visual>("PART_SizingPanel") is { } sp) sp.ClipToBounds = false;
                if (ns.Find<Visual>("PART_InputTarget") is { } it) it.ClipToBounds = false;
                if (ns.Find<Visual>("PART_SelectionEllipsePanel") is { } sel)
                {
                    sel.ClipToBounds = false;
                    for (Visual? cur = sel.GetVisualParent(); cur != null && cur != wheelBezel; cur = cur.GetVisualParent())
                        cur.ClipToBounds = false;
                }
            }
            foreach (var v in spectrum.GetVisualDescendants())
            {
                if (v is Panel or Canvas or Grid)
                    v.ClipToBounds = false;
            }
            ApplyWheelBrightnessVisual(currentHsv.V);
        }

        spectrum.TemplateApplied += (_, e) => UnclipSpectrumSelection(e.NameScope);
        spectrum.Loaded += (_, _) => UnclipSpectrumSelection(null);

        // Slim custom 7px embossed pill brightness slider (zero-allocation brush mutations)
        const double sliderTrackWidth = 192;
        const double thumbSize = 13;
        var brightnessStopFull = new GradientStop(new HsvColor(1, currentHsv.H, currentHsv.S, 1).ToRgb(), 1.0);
        var brightnessTrackBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Colors.Black, 0.0),
                brightnessStopFull
            }
        };
        var brightnessTrack = new Border
        {
            Height = 7,
            CornerRadius = new CornerRadius(3.5),
            VerticalAlignment = VerticalAlignment.Center,
            Background = brightnessTrackBrush,
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255)),
            IsHitTestVisible = false
        };
        var thumbFillBrush = new SolidColorBrush(startColor);
        var brightnessThumb = new Border
        {
            Width = thumbSize,
            Height = thumbSize,
            CornerRadius = new CornerRadius(999),
            Background = thumbFillBrush,
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(2),
            BoxShadow = new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 1, Blur = 3, Color = Color.FromArgb(140, 0, 0, 0) }),
            IsHitTestVisible = false
        };
        var brightnessThumbCanvas = new Canvas
        {
            Height = 16,
            IsHitTestVisible = false,
            Children = { brightnessThumb }
        };
        var brightnessHost = new Grid
        {
            Width = sliderTrackWidth,
            Height = 16,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Children = { brightnessTrack, brightnessThumbCanvas }
        };
        ToolTip.SetTip(brightnessHost, "Brightness (lightness / darkness)");

        void PositionBrightnessThumb(HsvColor hsv, Color rgb)
        {
            double w = brightnessHost.Bounds.Width > 0 ? brightnessHost.Bounds.Width : sliderTrackWidth;
            double usable = Math.Max(1, w - thumbSize);
            double x = Math.Clamp(hsv.V, 0.0, 1.0) * usable;
            Canvas.SetLeft(brightnessThumb, x);
            Canvas.SetTop(brightnessThumb, (16.0 - thumbSize) * 0.5);
            var opaqueRgb = Color.FromArgb(255, rgb.R, rgb.G, rgb.B);
            if (thumbFillBrush.Color != opaqueRgb) thumbFillBrush.Color = opaqueRgb;
            var fullColor = new HsvColor(1.0, hsv.H, hsv.S, 1.0).ToRgb();
            if (brightnessStopFull.Color != fullColor) brightnessStopFull.Color = fullColor;
            brightnessPctText.Text = $"{Math.Round(hsv.V * 100):0}%";
            ApplyWheelBrightnessVisual(hsv.V);
        }
        PositionBrightnessThumb(currentHsv, startColor);

        // Eyedropper button next to HEX input box (matches compact sketch)
        var eyedropperIcon = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M 11.4,1.6 A 1.7,1.7 0 0 1 13.8,4 L 11.8,6 L 12.6,6.8 L 11.6,7.8 L 10.6,6.8 L 5.6,11.8 L 2.2,12.8 L 3.2,9.4 L 8.2,4.4 L 7.2,3.4 L 8.2,2.4 L 9,3.2 Z"),
            Stroke = ThemeManager.StatusMutedBrush,
            StrokeThickness = 1.25,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Width = 13,
            Height = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var eyedropperBtn = new Button
        {
            Content = eyedropperIcon,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsVisible = OperatingSystem.IsWindows()
        };
        eyedropperBtn.Classes.Add("toolBtn");
        ToolTip.SetTip(eyedropperBtn, "Pick color from anywhere on screen");

        var hexBox = new TextBox
        {
            Text = startHex,
            PlaceholderText = "#RRGGBB",
            Height = 24,
            MinHeight = 24,
            FontSize = 11,
            Padding = new Thickness(6, 2),
            CornerRadius = new CornerRadius(4),
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var previewSwatchBrush = new SolidColorBrush(startColor);
        var previewSwatch = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Background = previewSwatchBrush,
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255))
        };

        // Keep flyout height strictly constant (toggle Opacity on the Cancel footer row, never IsVisible)
        // so upward drags near low-contrast boundaries never resize/shift the wheel under the cursor.
        var flyoutContrastHint = new TextBlock
        {
            Text = "Low contrast",
            FontSize = 10,
            FontWeight = FontWeight.Medium,
            Foreground = new SolidColorBrush(Color.Parse("#F59E0B")),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = (isBackground && ThemeManager.IsLowContrastBackground(_selectedBgHex, _selectedBgEndHex, _selectedBgStyle)) ? 1.0 : 0.0,
            IsHitTestVisible = false
        };
        ToolTip.SetTip(flyoutContrastHint, "Low text contrast — try darker or lighter.");

        void UpdateFlyoutContrastOpacity()
        {
            if (!isBackground) return;
            double target = ThemeManager.IsLowContrastBackground(_selectedBgHex, _selectedBgEndHex, _selectedBgStyle) ? 1.0 : 0.0;
            if (Math.Abs(flyoutContrastHint.Opacity - target) > 0.01)
                flyoutContrastHint.Opacity = target;
        }

        void FlushPendingThemeUpdate(bool commitFullRefresh)
        {
            previewThrottle.Stop();
            if (_isClosed) return;

            if (pendingThemeHex is string hex)
            {
                pendingThemeHex = null;
                dirtySinceCommit = !commitFullRefresh;
                onColorChanged(hex, !commitFullRefresh);
                UpdateFlyoutContrastOpacity();
            }
            else if (commitFullRefresh && dirtySinceCommit)
            {
                dirtySinceCommit = false;
                onColorChanged(currentHex, false);
                UpdateFlyoutContrastOpacity();
            }
        }

        previewThrottle.Tick += (_, _) => FlushPendingThemeUpdate(commitFullRefresh: false);

        void SyncPickedHsv(HsvColor hsv, bool updateSpectrumHueSat, bool updateHexBox, bool commitNow)
        {
            currentHsv = hsv;
            Color rgb = hsv.ToRgb();
            string hex = ScreenColorPickerHelper.FormatRgbHex(rgb.R, rgb.G, rgb.B);
            currentHex = hex;
            var opaqueRgb = Color.FromArgb(255, rgb.R, rgb.G, rgb.B);
            if (previewSwatchBrush.Color != opaqueRgb) previewSwatchBrush.Color = opaqueRgb;
            PositionBrightnessThumb(hsv, rgb);

            updatingUi = true;
            try
            {
                if (updateSpectrumHueSat)
                    spectrum.HsvColor = new HsvColor(1.0, hsv.H, hsv.S, 1.0);
                if (updateHexBox)
                    hexBox.Text = hex;
            }
            finally
            {
                updatingUi = false;
            }

            if (commitNow)
            {
                pendingThemeHex = null;
                dirtySinceCommit = false;
                previewThrottle.Stop();
                onColorChanged(hex, false);
                UpdateFlyoutContrastOpacity();
            }
            else
            {
                pendingThemeHex = hex;
                dirtySinceCommit = true;
                if (!previewThrottle.IsEnabled)
                    previewThrottle.Start();
            }
        }

        spectrum.PropertyChanged += (_, args) =>
        {
            if (updatingUi || args.Property != ColorSpectrum.HsvColorProperty) return;
            var sh = spectrum.HsvColor;
            // Preserve the user's current brightness V while taking Hue + Saturation from the wheel
            var combined = new HsvColor(1.0, sh.H, sh.S, currentHsv.V);
            SyncPickedHsv(combined, updateSpectrumHueSat: false, updateHexBox: true, commitNow: false);
        };
        spectrum.PointerReleased += (_, _) => FlushPendingThemeUpdate(commitFullRefresh: true);

        void UpdateBrightnessFromPointer(PointerEventArgs pe, bool commitNow)
        {
            double w = brightnessHost.Bounds.Width > 0 ? brightnessHost.Bounds.Width : sliderTrackWidth;
            double usable = Math.Max(1, w - thumbSize);
            double x = pe.GetPosition(brightnessHost).X - (thumbSize * 0.5);
            double v = Math.Clamp(x / usable, 0.0, 1.0);
            var next = new HsvColor(1.0, currentHsv.H, currentHsv.S, v);
            SyncPickedHsv(next, updateSpectrumHueSat: false, updateHexBox: true, commitNow: commitNow);
        }

        brightnessHost.PointerPressed += (_, pe) =>
        {
            if (!pe.GetCurrentPoint(brightnessHost).Properties.IsLeftButtonPressed) return;
            isDraggingBrightness = true;
            pe.Pointer.Capture(brightnessHost);
            UpdateBrightnessFromPointer(pe, commitNow: false);
            pe.Handled = true;
        };
        brightnessHost.PointerMoved += (_, pe) =>
        {
            if (!isDraggingBrightness) return;
            UpdateBrightnessFromPointer(pe, commitNow: false);
            pe.Handled = true;
        };
        brightnessHost.PointerReleased += (_, pe) =>
        {
            if (!isDraggingBrightness) return;
            isDraggingBrightness = false;
            pe.Pointer.Capture(null);
            UpdateBrightnessFromPointer(pe, commitNow: true);
            pe.Handled = true;
        };

        hexBox.TextChanged += (_, _) =>
        {
            if (updatingUi) return;
            string rawText = (hexBox.Text ?? string.Empty).Trim();
            string candidate = rawText.StartsWith('#') ? rawText : "#" + rawText;
            if (candidate.Length == 7 && ThemeManager.TryParseRgb(candidate, out _, out _, out _))
            {
                string norm = candidate.ToUpperInvariant();
                if (!string.Equals(norm, currentHex, StringComparison.OrdinalIgnoreCase) && Color.TryParse(norm, out var c))
                {
                    SyncPickedHsv(c.ToHsv(), updateSpectrumHueSat: true, updateHexBox: false, commitNow: true);
                }
            }
        };

        var cancelBtn = new Button
        {
            Content = "Cancel",
            Height = 23,
            FontSize = 11,
            Padding = new Thickness(11, 0),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        cancelBtn.Classes.Add("toolBtn");

        var hexRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 5 };
        Grid.SetColumn(eyedropperBtn, 0);
        Grid.SetColumn(hexBox, 1);
        Grid.SetColumn(previewSwatch, 2);
        hexRow.Children.Add(eyedropperBtn);
        hexRow.Children.Add(hexBox);
        hexRow.Children.Add(previewSwatch);

        var footerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        if (isBackground)
        {
            Grid.SetColumn(flyoutContrastHint, 0);
            footerRow.Children.Add(flyoutContrastHint);
        }
        Grid.SetColumn(cancelBtn, 1);
        footerRow.Children.Add(cancelBtn);

        var root = new StackPanel
        {
            Width = 192,
            Spacing = 7
        };
        root.Children.Add(headerRow);
        root.Children.Add(wheelBezel);
        root.Children.Add(brightnessHost);
        root.Children.Add(hexRow);
        root.Children.Add(footerRow);

        var flyout = new Flyout
        {
            Content = root,
            Placement = PlacementMode.BottomEdgeAlignedRight
        };
        flyout.FlyoutPresenterClasses.Add("compactColorFlyout");

        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeColorPreviewTimer, previewThrottle))
                _activeColorPreviewTimer = null;

            if (isCancelled || _isClosed)
            {
                previewThrottle.Stop();
                pendingThemeHex = null;
                dirtySinceCommit = false;
            }
            else
            {
                FlushPendingThemeUpdate(commitFullRefresh: true);
            }
        };

        eyedropperBtn.Click += async (_, _) =>
        {
            FlushPendingThemeUpdate(commitFullRefresh: true);
            flyout.Hide();
            string? picked = await PickColorFromScreenAsync(currentHex, h => onColorChanged(h, true));
            if (_isClosed) return;
            string targetHex = !string.IsNullOrWhiteSpace(picked) ? picked! : currentHex;
            onColorChanged(targetHex, false);
            WindowForegroundHelper.BringToFront(this);
            OpenCustomColorFlyout(anchor, title, targetHex, isBackground, onColorChanged, cancelRevertHex: revertHex);
        };

        cancelBtn.Click += (_, _) =>
        {
            isCancelled = true;
            previewThrottle.Stop();
            onColorChanged(revertHex, false);
            flyout.Hide();
        };

        hexBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                FlushPendingThemeUpdate(commitFullRefresh: true);
                flyout.Hide();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                isCancelled = true;
                previewThrottle.Stop();
                onColorChanged(revertHex, false);
                flyout.Hide();
            }
        };

        flyout.ShowAt(anchor);
    }

    private async Task<string?> PickColorFromScreenAsync(string initialHex, Action<string> onLiveHover)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        // Allow the flyout to dismiss cleanly before capturing the desktop snapshot
        await Task.Delay(70);
        if (_isClosed) return null;

        using var snapshot = ScreenColorPickerHelper.ScreenSnapshot.Capture();
        if (snapshot == null)
            return null;

        using var pickerCts = new CancellationTokenSource();
        string lastHex = initialHex;
        string lastReportedHoverHex = initialHex;
        long lastHoverTick = 0;

        var swatchBrush = new SolidColorBrush(Color.TryParse(initialHex, out var ic) ? ic : Colors.Black);
        var swatch = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
            Background = swatchBrush
        };
        var hexLabel = new TextBlock
        {
            Text = initialHex,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        };
        var hintLabel = new TextBlock
        {
            Text = "Click · Esc",
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.Parse("#CBD5E1")),
            VerticalAlignment = VerticalAlignment.Center
        };
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(236, 15, 23, 42)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 5),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { swatch, hexLabel, hintLabel }
            }
        };

        // Tiny 164x34 non-activating floating badge (uses <1 MB instead of ~50 MB fullscreen D3D11 overlays)
        var badgeWin = new Window
        {
            WindowDecorations = WindowDecorations.None,
            CanResize = false,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            IsHitTestVisible = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            Background = Brushes.Transparent,
            Content = badge
        };

        var screens = Screens?.All;
        bool badgeShown = false;

        void SampleAndMoveBadge()
        {
            if (pickerCts.IsCancellationRequested || _isClosed) return;
            if (!snapshot.TrySampleAtCursor(out byte r, out byte g, out byte b, out int sx, out int sy))
                return;

            string hex = ScreenColorPickerHelper.FormatRgbHex(r, g, b);
            lastHex = hex;
            var liveColor = Color.FromRgb(r, g, b);
            if (swatchBrush.Color != liveColor)
                swatchBrush.Color = liveColor;
            if (!string.Equals(hexLabel.Text, hex, StringComparison.Ordinal))
                hexLabel.Text = hex;

            int bx = sx + 20;
            int by = sy + 20;
            if (screens != null)
            {
                foreach (var scr in screens)
                {
                    if (scr.Bounds.Contains(new PixelPoint(sx, sy)))
                    {
                        double sc = scr.Scaling > 0 ? scr.Scaling : 1.0;
                        int bw = (int)Math.Ceiling(170 * sc);
                        int bh = (int)Math.Ceiling(38 * sc);
                        if (bx + bw > scr.Bounds.Right) bx = Math.Max(scr.Bounds.X + 6, sx - bw - 14);
                        if (by + bh > scr.Bounds.Bottom) by = Math.Max(scr.Bounds.Y + 6, sy - bh - 14);
                        break;
                    }
                }
            }
            badgeWin.Position = new PixelPoint(bx, by);
            if (!badgeShown)
            {
                badgeShown = true;
                badgeWin.Show();
            }

            long nowTick = Environment.TickCount64;
            if (!string.Equals(hex, lastReportedHoverHex, StringComparison.Ordinal) && (nowTick - lastHoverTick) >= 45)
            {
                lastHoverTick = nowTick;
                lastReportedHoverHex = hex;
                onLiveHover(hex);
            }
        }

        var pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        pollTimer.Tick += (_, _) => SampleAndMoveBadge();

        void CancelPicker()
        {
            try { pickerCts.Cancel(); } catch { }
        }
        _cancelActiveEyedropper = CancelPicker;
        badgeWin.Closed += (_, _) => CancelPicker();

        SampleAndMoveBadge();
        pollTimer.Start();
        try
        {
            bool picked = await ScreenColorPickerHelper.RunNativeClickCatcherAsync(pickerCts.Token);
            if (picked && snapshot.TrySampleAtCursor(out byte r, out byte g, out byte b, out int _, out int _))
                lastHex = ScreenColorPickerHelper.FormatRgbHex(r, g, b);
            return picked ? lastHex : null;
        }
        finally
        {
            pollTimer.Stop();
            _cancelActiveEyedropper = null;
            try { badgeWin.Close(); } catch { }
            MemoryTrimHelper.RequestTrim(delayMs: 250, trimWorkingSet: false);
        }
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
        _selectedBgStyle = ThemeManager.DefaultBackgroundStyle;
        _selectedBgHex = ThemeManager.DefaultDarkBg;
        _selectedBgEndHex = ThemeManager.DefaultDarkBgEnd;
        _selectedBgDir = ThemeManager.DefaultGradientDirection;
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

        bool isGradient = _selectedBgStyle == "Gradient";
        SetEffectBtnState(BgStyleSingleBtn, !isGradient);
        SetEffectBtnState(BgStyleGradientBtn, isGradient);
        BgSwatchesPanel.IsVisible = !isGradient;
        BgGradientPanel.IsVisible = isGradient;

        bool matchedBgPreset = false;
        foreach (var child in BgSwatchesPanel.Children)
        {
            if (child is Button sw && sw != BgCustomColorBtn)
            {
                bool match = !isGradient && string.Equals(sw.Tag?.ToString(), _selectedBgHex, StringComparison.OrdinalIgnoreCase);
                if (match) matchedBgPreset = true;
                sw.Classes.Set("swatchBtnSelected", match);
            }
        }
        bool customBgActive = !isGradient && !matchedBgPreset;
        BgCustomColorBtn.Classes.Set("swatchBtnSelected", customBgActive);
        if (Color.TryParse(_selectedBgHex, out var bgCol))
        {
            BgCustomCoreDot.Fill = customBgActive ? new SolidColorBrush(bgCol) : Brushes.Transparent;
            BgGradStartBtn.Background = new SolidColorBrush(bgCol);
        }
        ToolTip.SetTip(BgCustomColorBtn, customBgActive
            ? $"Custom background ({_selectedBgHex}) — click to edit"
            : "Custom background color (color wheel & hex)");

        string gradKey = $"{_selectedBgHex}|{_selectedBgEndHex}";
        bool matchedGradPreset = false;
        foreach (var child in BgGradientPanel.Children)
        {
            if (child is Button sw && sw.Tag is string tag && tag.Contains('|'))
            {
                bool match = isGradient && string.Equals(tag, gradKey, StringComparison.OrdinalIgnoreCase);
                if (match) matchedGradPreset = true;
                sw.Classes.Set("swatchBtnSelected", match);
            }
        }
        if (Color.TryParse(_selectedBgEndHex, out var bgEndCol))
            BgGradEndBtn.Background = new SolidColorBrush(bgEndCol);
        BgGradStartBtn.Classes.Set("swatchBtnSelected", isGradient && !matchedGradPreset);
        BgGradEndBtn.Classes.Set("swatchBtnSelected", isGradient && !matchedGradPreset);
        ToolTip.SetTip(BgGradStartBtn, $"Gradient start ({_selectedBgHex}) — click to pick");
        ToolTip.SetTip(BgGradEndBtn, $"Gradient end ({_selectedBgEndHex}) — click to pick");

        BgGradDirBtn.Content = _selectedBgDir switch
        {
            "Vertical" => "↓",
            "Horizontal" => "→",
            _ => "↘"
        };
        ToolTip.SetTip(BgGradDirBtn, $"Gradient direction: {_selectedBgDir} (click to cycle)");

        BgContrastHintText.IsVisible = ThemeManager.IsLowContrastBackground(_selectedBgHex, _selectedBgEndHex, _selectedBgStyle);

        bool matchedAccentPreset = false;
        foreach (var child in AccentSwatchesPanel.Children)
        {
            if (child is Button sw && sw != AccentCustomColorBtn)
            {
                bool match = string.Equals(sw.Tag?.ToString(), _selectedAccentHex, StringComparison.OrdinalIgnoreCase);
                if (match) matchedAccentPreset = true;
                sw.Classes.Set("swatchBtnSelected", match);
            }
        }
        bool customAccentActive = !matchedAccentPreset;
        AccentCustomColorBtn.Classes.Set("swatchBtnSelected", customAccentActive);
        if (Color.TryParse(_selectedAccentHex, out var accCol))
            AccentCustomCoreDot.Fill = customAccentActive ? new SolidColorBrush(accCol) : Brushes.Transparent;
        ToolTip.SetTip(AccentCustomColorBtn, customAccentActive
            ? $"Custom accent ({_selectedAccentHex}) — click to edit"
            : "Custom accent color (color wheel & hex)");
    }

    private static void SetEffectBtnState(Button btn, bool active)
    {
        btn.Classes.Set("primaryBtn", active);
        btn.Classes.Set("toolBtn", !active);
    }

    private void UpdateLiveSwatchIndicators()
    {
        bool isLight = _selectedMode == "Light";
        ModeDarkBtn.Classes.Set("primaryBtn", !isLight);
        ModeDarkBtn.Classes.Set("toolBtn", isLight);
        ModeLightBtn.Classes.Set("primaryBtn", isLight);
        ModeLightBtn.Classes.Set("toolBtn", !isLight);

        BgContrastHintText.IsVisible = ThemeManager.IsLowContrastBackground(_selectedBgHex, _selectedBgEndHex, _selectedBgStyle);

        if (Color.TryParse(_selectedBgHex, out var bgCol))
        {
            if (_selectedBgStyle == "Single")
            {
                if (BgCustomCoreDot.Fill is SolidColorBrush b1) b1.Color = bgCol;
                else BgCustomCoreDot.Fill = new SolidColorBrush(bgCol);
            }
            if (BgGradStartBtn.Background is SolidColorBrush b2) b2.Color = bgCol;
            else BgGradStartBtn.Background = new SolidColorBrush(bgCol);
        }
        if (Color.TryParse(_selectedBgEndHex, out var bgEndCol))
        {
            if (BgGradEndBtn.Background is SolidColorBrush b3) b3.Color = bgEndCol;
            else BgGradEndBtn.Background = new SolidColorBrush(bgEndCol);
        }
        if (Color.TryParse(_selectedAccentHex, out var accCol))
        {
            if (AccentCustomCoreDot.Fill is SolidColorBrush b4) b4.Color = accCol;
            else AccentCustomCoreDot.Fill = new SolidColorBrush(accCol);
        }
    }

    private void PreviewTheme(bool isLivePreview = false)
    {
        ThemeManager.ApplyPalette(
            ThemeManager.BuildPalette(
                _selectedMode, _selectedBgHex, _selectedAccentHex, _selectedEffect,
                _selectedBgStyle, _selectedBgEndHex, _selectedBgDir),
            isLivePreview: isLivePreview);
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

    private void OnInstallExtensionClick(object? sender, RoutedEventArgs e)
    {
        var res = BrowserExtensionHelper.InstallExtension("default", DownloadManager.Instance.Settings.ExtraExtensionId);
        ExtStatusText.Text = res.Summary;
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

    private void RefreshFfmpegStatusUi()
    {
        bool managed = YtDlpDetector.IsManagedFfmpegInstalled();
        string? found = YtDlpDetector.FindFfmpegExecutable();
        if (managed)
        {
            FfmpegStatusText.Text = "Installed (managed LGPL build in RiftDM Tools) — 8K/HDR WebM & MKV muxing ready.";
            InstallFfmpegBtn.Content = "Reinstall FFmpeg (LGPL)";
            RemoveFfmpegBtn.IsVisible = true;
        }
        else if (!string.IsNullOrEmpty(found))
        {
            FfmpegStatusText.Text = $"Detected on system ({found}) — 8K/HDR WebM & MKV muxing ready.";
            InstallFfmpegBtn.Content = "Download Managed Copy";
            RemoveFfmpegBtn.IsVisible = false;
        }
        else
        {
            FfmpegStatusText.Text = "Not installed — native zero-FFmpeg MP4/HLS/DASH muxer active. Optional download (~45 MB) unlocks WebM 8K/HDR & MKV muxing.";
            InstallFfmpegBtn.Content = "Download FFmpeg (LGPL)";
            RemoveFfmpegBtn.IsVisible = false;
        }
    }

    private async void OnInstallFfmpegClick(object? sender, RoutedEventArgs e)
    {
        InstallFfmpegBtn.IsEnabled = false;
        RemoveFfmpegBtn.IsEnabled = false;
        FfmpegProgressBar.IsVisible = true;
        FfmpegProgressBar.Value = 0;

        _ffmpegCts?.Dispose();
        _ffmpegCts = new CancellationTokenSource();
        var ct = _ffmpegCts.Token;

        var progress = new Progress<(double Percent, string Stage)>(p =>
        {
            if (_isClosed) return;
            FfmpegProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            FfmpegStatusText.Text = p.Stage;
        });

        try
        {
            await YtDlpDetector.InstallFfmpegAsync(progress, ct);
            if (_isClosed) return;
            UseOptionalFfmpegCheck.IsChecked = true;
            FfmpegProgressBar.IsVisible = false;
            RefreshFfmpegStatusUi();
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
            {
                FfmpegProgressBar.IsVisible = false;
                FfmpegStatusText.Text = "FFmpeg download cancelled.";
            }
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("FFmpeg", "Optional FFmpeg download failed.", ex);
            if (!_isClosed)
            {
                FfmpegProgressBar.IsVisible = false;
                FfmpegStatusText.Text = $"Download failed: {ex.Message}";
            }
        }
        finally
        {
            if (!_isClosed)
            {
                InstallFfmpegBtn.IsEnabled = true;
                RemoveFfmpegBtn.IsEnabled = true;
            }
        }
    }

    private void OnRemoveFfmpegClick(object? sender, RoutedEventArgs e)
    {
        YtDlpDetector.RemoveManagedFfmpeg();
        RefreshFfmpegStatusUi();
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
        s.BackgroundStyle = _selectedBgStyle;
        s.BackgroundColor = _selectedBgHex;
        s.BackgroundGradientEndColor = _selectedBgEndHex;
        s.BackgroundGradientDirection = _selectedBgDir;
        s.AccentColor = _selectedAccentHex;
        s.TransparencyEffect = _selectedEffect;
        s.SyncThemeToExtension = SyncThemeToExtCheck.IsChecked == true;
        s.ShowFloatingSelectionBar = ShowFloatingBarCheck.IsChecked == true;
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
        s.UseOptionalFfmpeg = UseOptionalFfmpegCheck.IsChecked == true;

        s.InterceptFileTypes = AppSettings.FormatInterceptFileTypes(InterceptFileTypesBox.Text);
        s.MinInterceptSizeKB = Math.Clamp(MinInterceptSizeBox.Value, 0, 1_048_576);
        s.ExcludedSites = AppSettings.FormatExcludedSites(ExcludedSitesBox.Text);

        AppSettings.Save(s);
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
