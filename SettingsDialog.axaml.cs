using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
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
            "Custom Background Color",
            _selectedBgHex,
            isBackground: true,
            onColorChanged: hex =>
            {
                _selectedBgHex = hex;
                SyncThemeModeFromBackground();
                HighlightSwatches();
                PreviewTheme();
            });

        BgGradStartBtn.Click += (_, _) => OpenCustomColorFlyout(
            BgGradStartBtn,
            "Gradient Start Color",
            _selectedBgHex,
            isBackground: true,
            onColorChanged: hex =>
            {
                _selectedBgHex = hex;
                SyncThemeModeFromBackground();
                HighlightSwatches();
                PreviewTheme();
            });

        BgGradEndBtn.Click += (_, _) => OpenCustomColorFlyout(
            BgGradEndBtn,
            "Gradient End Color",
            _selectedBgEndHex,
            isBackground: true,
            onColorChanged: hex =>
            {
                _selectedBgEndHex = hex;
                SyncThemeModeFromBackground();
                HighlightSwatches();
                PreviewTheme();
            });

        AccentCustomColorBtn.Click += (_, _) => OpenCustomColorFlyout(
            AccentCustomColorBtn,
            "Custom Accent Color",
            _selectedAccentHex,
            isBackground: false,
            onColorChanged: hex =>
            {
                _selectedAccentHex = hex;
                HighlightSwatches();
                PreviewTheme();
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
            try { _updateCts?.Cancel(); } catch { }
            _updateCts?.Dispose();
            _updateCts = null;

            if (!_saved)
            {
                ThemeManager.ApplyPalette(ThemeManager.BuildPalette(
                    _origThemeMode, _origBgHex, _origAccentHex, _origEffect,
                    _origBgStyle, _origBgEndHex, _origBgDir));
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
        _selectedMode = lum > 0.52 ? "Light" : "Dark";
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
        Action<string> onColorChanged)
    {
        string beforeHex = ThemeManager.NormalizeHex(initialHex, isBackground ? ThemeManager.DefaultDarkBg : ThemeManager.DefaultAccent);
        Color startColor = Color.TryParse(beforeHex, out var parsed) ? parsed : Color.Parse("#0D1119");

        bool updatingUi = false;
        string currentHex = beforeHex;

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold
        };

        var colorView = new ColorView
        {
            Color = startColor,
            ColorSpectrumShape = ColorSpectrumShape.Ring,
            IsColorSpectrumVisible = true,
            IsColorSpectrumSliderVisible = true,
            IsColorPaletteVisible = false,
            IsColorComponentsVisible = false,
            IsColorPreviewVisible = false,
            IsAccentColorsVisible = false,
            IsAlphaEnabled = false,
            IsAlphaVisible = false,
            IsHexInputVisible = false,
            SelectedIndex = 0,
            Width = 236,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var previewSwatch = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(startColor),
            BorderBrush = ThemeManager.StatusMutedBrush
        };

        var hexBox = new TextBox
        {
            Text = beforeHex,
            PlaceholderText = "#RRGGBB",
            Height = 26,
            MinHeight = 26,
            FontSize = 11.5,
            Padding = new Thickness(8, 3),
            CornerRadius = new CornerRadius(4),
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var flyoutContrastHint = new TextBlock
        {
            Text = "Low text contrast — try darker or lighter.",
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.Parse("#F59E0B")),
            TextWrapping = TextWrapping.Wrap,
            IsVisible = isBackground && ThemeManager.IsLowContrastBackground(_selectedBgHex, _selectedBgEndHex, _selectedBgStyle)
        };

        void ApplyPickedHex(string hex, bool updateColorView, bool updateHexBox)
        {
            currentHex = hex;
            if (Color.TryParse(hex, out var c))
            {
                previewSwatch.Background = new SolidColorBrush(c);
                if (updateColorView)
                {
                    updatingUi = true;
                    try { colorView.Color = Color.FromArgb(255, c.R, c.G, c.B); }
                    finally { updatingUi = false; }
                }
            }
            if (updateHexBox)
            {
                updatingUi = true;
                try { hexBox.Text = hex; }
                finally { updatingUi = false; }
            }

            onColorChanged(hex);
            if (isBackground)
            {
                flyoutContrastHint.IsVisible = ThemeManager.IsLowContrastBackground(_selectedBgHex, _selectedBgEndHex, _selectedBgStyle);
            }
        }

        colorView.ColorChanged += (_, args) =>
        {
            if (updatingUi) return;
            var nc = args.NewColor;
            string hex = $"#{nc.R:X2}{nc.G:X2}{nc.B:X2}";
            if (!string.Equals(hex, currentHex, StringComparison.OrdinalIgnoreCase))
                ApplyPickedHex(hex, updateColorView: false, updateHexBox: true);
        };

        hexBox.TextChanged += (_, _) =>
        {
            if (updatingUi) return;
            string rawText = (hexBox.Text ?? string.Empty).Trim();
            string candidate = rawText.StartsWith('#') ? rawText : "#" + rawText;
            if (candidate.Length == 7 && ThemeManager.TryParseRgb(candidate, out _, out _, out _))
            {
                string norm = candidate.ToUpperInvariant();
                if (!string.Equals(norm, currentHex, StringComparison.OrdinalIgnoreCase))
                    ApplyPickedHex(norm, updateColorView: true, updateHexBox: false);
            }
        };

        var applyBtn = new Button
        {
            Content = "Apply",
            Height = 26,
            Padding = new Thickness(12, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        applyBtn.Classes.Add("primaryBtn");

        var cancelBtn = new Button
        {
            Content = "Cancel",
            Height = 26,
            Padding = new Thickness(10, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        cancelBtn.Classes.Add("toolBtn");

        var hexRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        var hexLbl = new TextBlock { Text = "HEX", FontSize = 10.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeManager.StatusMutedBrush };
        Grid.SetColumn(hexLbl, 0);
        Grid.SetColumn(hexBox, 1);
        Grid.SetColumn(previewSwatch, 2);
        hexRow.Children.Add(hexLbl);
        hexRow.Children.Add(hexBox);
        hexRow.Children.Add(previewSwatch);

        var btnRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
        Grid.SetColumn(applyBtn, 0);
        Grid.SetColumn(cancelBtn, 1);
        btnRow.Children.Add(applyBtn);
        btnRow.Children.Add(cancelBtn);

        var root = new StackPanel
        {
            Width = 248,
            Spacing = 8
        };
        root.Children.Add(titleText);
        root.Children.Add(colorView);
        root.Children.Add(hexRow);
        if (isBackground) root.Children.Add(flyoutContrastHint);
        root.Children.Add(btnRow);

        var flyout = new Flyout
        {
            Content = root,
            Placement = PlacementMode.BottomEdgeAlignedRight
        };

        applyBtn.Click += (_, _) => flyout.Hide();
        cancelBtn.Click += (_, _) =>
        {
            onColorChanged(beforeHex);
            flyout.Hide();
        };
        hexBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                flyout.Hide();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                onColorChanged(beforeHex);
                flyout.Hide();
            }
        };

        flyout.ShowAt(anchor);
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

    private void PreviewTheme()
    {
        ThemeManager.ApplyPalette(ThemeManager.BuildPalette(
            _selectedMode, _selectedBgHex, _selectedAccentHex, _selectedEffect,
            _selectedBgStyle, _selectedBgEndHex, _selectedBgDir));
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
        s.BackgroundStyle = _selectedBgStyle;
        s.BackgroundColor = _selectedBgHex;
        s.BackgroundGradientEndColor = _selectedBgEndHex;
        s.BackgroundGradientDirection = _selectedBgDir;
        s.AccentColor = _selectedAccentHex;
        s.TransparencyEffect = _selectedEffect;
        s.SyncThemeToExtension = SyncThemeToExtCheck.IsChecked == true;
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
