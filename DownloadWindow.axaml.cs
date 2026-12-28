using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Collections;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Threading;
using RiftDM.Engine;

namespace RiftDM;

public partial class DownloadWindow : Window
{
    private const double StandardWindowWidth = 540;
    private const double RadialWindowWidth = 416;
    private const int SparklineCapacity = 24;

    private static readonly Geometry IconRadialMode = Geometry.Parse("M 6,1.5 A 4.5,4.5 0 1 0 10.5,6 A 4.5,4.5 0 0 0 6,1.5");
    private static readonly Geometry IconStandardMode = Geometry.Parse("M 1.5,3 H 10.5 M 1.5,6 H 10.5 M 1.5,9 H 7.5");

    private static readonly Geometry IconCatVideo = Geometry.Parse("M 1.5,4 A 1.5,1.5 0 0 1 3,2.5 H 9.5 A 1.5,1.5 0 0 1 11,4 V 12 A 1.5,1.5 0 0 1 9.5,13.5 H 3 A 1.5,1.5 0 0 1 1.5,12 Z M 11,6.5 L 14.5,4.2 V 11.8 L 11,9.5 Z");
    private static readonly Geometry IconCatCompressed = Geometry.Parse("M 3,2 H 13 A 1,1 0 0 1 14,3 V 13 A 1,1 0 0 1 13,14 H 3 A 1,1 0 0 1 2,13 V 3 A 1,1 0 0 1 3,2 Z M 8,2 V 14 M 6.5,4.5 H 9.5 M 6.5,7 H 9.5 M 6.5,9.5 H 9.5");
    private static readonly Geometry IconCatPrograms = Geometry.Parse("M 2,2 H 7 V 7 H 2 Z M 9,2 H 14 V 7 H 9 Z M 2,9 H 7 V 14 H 2 Z M 9,9 H 14 V 14 H 9 Z");
    private static readonly Geometry IconCatDocuments = Geometry.Parse("M 3.5,1.5 H 10 L 13,4.5 V 14.5 H 3.5 Z M 10,1.5 V 4.5 H 13 M 5.5,7.5 H 11 M 5.5,10 H 11 M 5.5,12.2 H 9");
    private static readonly Geometry IconCatMusic = Geometry.Parse("M 6,12.5 A 2,1.6 0 1 1 2,12.5 A 2,1.6 0 1 1 6,12.5 M 14,11 A 2,1.6 0 1 1 10,11 A 2,1.6 0 1 1 14,11 M 6,12.5 V 3.5 L 14,2 V 11");
    private static readonly Geometry IconCatOther = Geometry.Parse("M 3.5,1.5 H 10 L 13,4.5 V 14.5 H 3.5 Z M 10,1.5 V 4.5 H 13");

    private enum ProgressVisualState
    {
        Active,
        Paused,
        Completed,
        Error
    }

    private static IBrush AmberText => ThemeManager.StatusWarningBrush;
    private static IBrush CyanText => ThemeManager.StatusActiveBrush;
    private static IBrush GreenText => ThemeManager.StatusCompletedBrush;
    private static IBrush RedText => ThemeManager.StatusErrorBrush;

    private readonly string _downloadId;
    private readonly string? _standaloneCompletedPath;
    private readonly Action<string>? _onRefreshAddressRequested;
    private readonly DispatcherTimer _uiTimer;
    private CompositionLinearGradientBrush? _barShimmerBrush;
    private CompositionLinearGradientBrush? _trackShimmerBrush;
    private RelativePointKeyFrameAnimation? _barStartAnim;
    private RelativePointKeyFrameAnimation? _barEndAnim;
    private RelativePointKeyFrameAnimation? _trackStartAnim;
    private RelativePointKeyFrameAnimation? _trackEndAnim;
    private bool _barShimmerRunning;
    private bool _trackShimmerRunning;
    private readonly RotateTransform _tipDotRotate = new();
    private readonly double[] _speedHistory = new double[SparklineCapacity];
    private int _speedHistoryCount;
    private int _speedHistoryHead;
    private double _lastFraction;
    private ProgressVisualState _lastProgressState = ProgressVisualState.Active;
    private bool _shimmerEnabled;
    private bool _trackShimmerEnabled;
    private bool _isRadialMode;
    private int _activeTabIndex;
    private bool _wasActiveInWindow;
    private bool _handledCompletion;
    private bool _syncingLimitUi;

    public DownloadWindow() : this(string.Empty, null, null) { }

    public DownloadWindow(string downloadId, Action<string>? onRefreshAddressRequested = null, Action<string>? onHideToTrayRequested = null)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);
        _downloadId = downloadId;
        _standaloneCompletedPath = null;
        _onRefreshAddressRequested = onRefreshAddressRequested;

        var settings = DownloadManager.Instance.Settings;
        ShowCompleteDialogCheck.IsChecked = settings.ShowDownloadCompleteDialog;
        ShowCompleteDialogCheck.IsCheckedChanged += (_, _) =>
        {
            settings.ShowDownloadCompleteDialog = ShowCompleteDialogCheck.IsChecked == true;
            AppSettings.Save(settings);
        };

        TabStatusBtn.Click += (_, _) => SelectTab(0);
        TabOptionsBtn.Click += (_, _) => SelectTab(1);

        SwitchViewBtn.Click += (_, _) => SetViewMode(!_isRadialMode);

        DisconnectWifiCheck.IsCheckedChanged += (_, _) => UpdateCompletionBadge();
        PowerActionCheck.IsCheckedChanged += (_, _) => UpdateCompletionOptionStates();
        PowerActionBox.SelectionChanged += (_, _) => UpdateCompletionBadge();
        ForceProcessesCheck.IsCheckedChanged += (_, _) => UpdateCompletionBadge();
        ExitAppCheck.IsCheckedChanged += (_, _) => UpdateCompletionBadge();

        StandardLimitBtn.Click += (_, _) => SelectTab(1);
        RadialLimitBtn.Click += (_, _) => SelectTab(1);

        InitSpeedLimitControls();

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        HideToTrayBtn.Click += (_, _) =>
        {
            if (onHideToTrayRequested != null && !string.IsNullOrWhiteSpace(_downloadId))
                onHideToTrayRequested(_downloadId);
            else
                Close();
        };
        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        CloseBtn.Click += (_, _) => Close();

        RefreshAddressBtn.Click += OnRefreshAddressClick;
        OpenFileBtn.Click += OnOpenFileClick;
        PauseBtn.Click += OnPauseOrResumeOrFolderClick;
        CancelBtn.Click += OnCancelOrCloseClick;

        RadialRefreshAddressBtn.Click += OnRefreshAddressClick;
        RadialOpenFileBtn.Click += OnOpenFileClick;
        RadialPauseBtn.Click += OnPauseOrResumeOrFolderClick;
        RadialCancelBtn.Click += OnCancelOrCloseClick;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _uiTimer.Tick += (_, _) => RefreshView();

        InitProgressVisualEnhancements();

        bool startRadial = string.Equals(settings.ProgressDialogStyle, "Radial", StringComparison.OrdinalIgnoreCase);
        SetViewMode(startRadial);

        ThemeManager.ThemeChanged += OnThemeChanged;
        WindowForegroundHelper.TryRestoreWindowPosition(this, settings.DownloadWindowX, settings.DownloadWindowY);

        Closing += (_, _) =>
        {
            if (WindowForegroundHelper.TryCaptureWindowPosition(this, out int wx, out int wy))
            {
                var s = DownloadManager.Instance.Settings;
                if (s.DownloadWindowX != wx || s.DownloadWindowY != wy)
                {
                    s.DownloadWindowX = wx;
                    s.DownloadWindowY = wy;
                    AppSettings.Save(s);
                }
            }
        };

        Opened += (_, _) =>
        {
            EnsureCompositionShimmers();
            RefreshView();
            _uiTimer.Start();
            SyncShimmerAnimationState();
        };

        Closed += (_, _) =>
        {
            _uiTimer.Stop();
            _shimmerEnabled = false;
            _trackShimmerEnabled = false;
            SyncShimmerAnimationState();
            BarShimmer.Background = null;
            BarTrackShimmer.Background = null;
            _barShimmerBrush = null;
            _trackShimmerBrush = null;
            _barStartAnim = null;
            _barEndAnim = null;
            _trackStartAnim = null;
            _trackEndAnim = null;
            ThemeManager.ThemeChanged -= OnThemeChanged;
            MemoryTrimHelper.RequestTrim();
        };
    }

    private DownloadWindow(string standaloneFilePath, bool isDiskFile)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);
        _downloadId = string.Empty;
        _standaloneCompletedPath = standaloneFilePath;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        InitProgressVisualEnhancements();

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        HideToTrayBtn.Click += (_, _) => Close();
        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        CloseBtn.Click += (_, _) => Close();

        OpenFileBtn.Click += OnOpenFileClick;
        PauseBtn.Click += (_, _) => OpenStandaloneFolder();
        CancelBtn.Click += (_, _) => Close();

        SwitchViewBtn.IsVisible = false;
        HideToTrayBtn.IsVisible = false;
        TabStripBar.IsVisible = false;
        SetViewMode(radial: false);

        Opened += (_, _) => RenderStandaloneCompleted();
    }

    private void InitProgressVisualEnhancements()
    {
        RadialTipHost.RenderTransform = _tipDotRotate;
        RadialTickRing.StrokeDashArray = new AvaloniaList<double> { 0.55, 2.35 };

        BarFill.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Layoutable.WidthProperty,
                Duration = TimeSpan.FromMilliseconds(260),
                Easing = new CubicEaseOut()
            }
        };

        RadialProgressArc.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Avalonia.Controls.Shapes.Arc.SweepAngleProperty,
                Duration = TimeSpan.FromMilliseconds(260),
                Easing = new CubicEaseOut()
            }
        };

        // Keep orbiting tip dot glued to the exact interpolated leading edge of RadialProgressArc (zero extra timers)
        RadialProgressArc.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Controls.Shapes.Arc.SweepAngleProperty)
                _tipDotRotate.Angle = RadialProgressArc.SweepAngle;
        };

        BarTrack.SizeChanged += (_, _) => UpdateBarFillWidth(_lastFraction);
        RadialSparklineHost.SizeChanged += (_, _) => RenderSpeedSparkline();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty)
                SyncShimmerAnimationState();
        };
    }

    private void PushSpeedSample(double bytesPerSec)
    {
        _speedHistory[_speedHistoryHead] = Math.Max(0, bytesPerSec);
        _speedHistoryHead = (_speedHistoryHead + 1) % SparklineCapacity;
        if (_speedHistoryCount < SparklineCapacity)
            _speedHistoryCount++;
    }

    private void ClearSpeedSamples()
    {
        Array.Clear(_speedHistory, 0, _speedHistory.Length);
        _speedHistoryCount = 0;
        _speedHistoryHead = 0;
        if (RadialSparkline != null)
            RadialSparkline.Points = Array.Empty<Point>();
    }

    private void RenderSpeedSparkline()
    {
        if (!_isRadialMode || _activeTabIndex != 0 || !IsVisible || WindowState == WindowState.Minimized)
            return;

        if (_speedHistoryCount < 2)
        {
            RadialSparkline.Points = Array.Empty<Point>();
            return;
        }

        double w = RadialSparklineHost.Bounds.Width;
        double h = RadialSparklineHost.Bounds.Height;
        if (w <= 8) w = 88;
        if (h <= 4) h = 16;

        double maxVal = 1.0;
        int start = (_speedHistoryHead - _speedHistoryCount + SparklineCapacity) % SparklineCapacity;
        for (int i = 0; i < _speedHistoryCount; i++)
        {
            double v = _speedHistory[(start + i) % SparklineCapacity];
            if (v > maxVal) maxVal = v;
        }

        var pts = new List<Point>(_speedHistoryCount);
        double usableH = Math.Max(2, h - 3);
        double stepX = w / Math.Max(1, _speedHistoryCount - 1);

        for (int i = 0; i < _speedHistoryCount; i++)
        {
            double v = _speedHistory[(start + i) % SparklineCapacity];
            double norm = Math.Clamp(v / maxVal, 0.0, 1.0);
            double x = i * stepX;
            double y = (h - 1.5) - (norm * usableH);
            pts.Add(new Point(x, y));
        }

        RadialSparkline.Points = pts;
    }

    private static (Geometry Icon, string Label) GetCategoryVisual(string? category)
    {
        return (category ?? string.Empty) switch
        {
            "Video" => (IconCatVideo, "Videos"),
            "Compressed" => (IconCatCompressed, "Archives"),
            "Programs" => (IconCatPrograms, "Software"),
            "Documents" => (IconCatDocuments, "Documents"),
            "Music" => (IconCatMusic, "Audio"),
            _ => (IconCatOther, string.IsNullOrWhiteSpace(category) ? "Other" : category)
        };
    }

    private static string FormatCompactEta(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            return "Estimating...";
        if (seconds < 1)
            return "< 1s left";

        var ts = TimeSpan.FromSeconds(Math.Min(seconds, 99 * 3600));
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes}m left";
        if (ts.TotalMinutes >= 1)
            return $"{ts.Minutes}m {ts.Seconds}s left";
        return $"{ts.Seconds}s left";
    }

    private void OnThemeChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            ApplyProgressBrushes(_lastProgressState);
            if (!string.IsNullOrWhiteSpace(_downloadId))
                RefreshView();
        });
    }

    private void EnsureCompositionShimmers()
    {
        if (_barShimmerBrush != null && _trackShimmerBrush != null)
            return;

        var compositor = ElementComposition.GetElementVisual(this)?.Compositor;
        if (compositor == null)
            return;

        _barShimmerBrush = CreateShimmerBrush(
            compositor,
            centerColor: Color.FromArgb(0x4C, 0xFF, 0xFF, 0xFF),
            bandWidthRatio: 0.36,
            slopeY: 0.35,
            durationMs: 1850,
            out _barStartAnim,
            out _barEndAnim);
        BarShimmer.Background = _barShimmerBrush;

        _trackShimmerBrush = CreateShimmerBrush(
            compositor,
            centerColor: Color.FromArgb(0x38, 0x38, 0xBD, 0xF8),
            bandWidthRatio: 0.42,
            slopeY: 0.25,
            durationMs: 1850,
            out _trackStartAnim,
            out _trackEndAnim);
        BarTrackShimmer.Background = _trackShimmerBrush;
    }

    private static CompositionLinearGradientBrush CreateShimmerBrush(
        Compositor compositor,
        Color centerColor,
        double bandWidthRatio,
        double slopeY,
        int durationMs,
        out RelativePointKeyFrameAnimation startAnim,
        out RelativePointKeyFrameAnimation endAnim)
    {
        var brush = compositor.CreateLinearGradientBrush();
        brush.GradientStops.Add(compositor.CreateGradientStop(0.0, Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF)));
        brush.GradientStops.Add(compositor.CreateGradientStop(0.5, centerColor));
        brush.GradientStops.Add(compositor.CreateGradientStop(1.0, Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF)));

        var startFrom = new RelativePoint(-bandWidthRatio, 0.0, RelativeUnit.Relative);
        var startTo = new RelativePoint(1.0 + 0.15, 0.0, RelativeUnit.Relative);
        var endFrom = new RelativePoint(0.0, slopeY, RelativeUnit.Relative);
        var endTo = new RelativePoint(1.0 + bandWidthRatio + 0.15, slopeY, RelativeUnit.Relative);

        brush.StartPoint = startFrom;
        brush.EndPoint = endFrom;

        startAnim = compositor.CreateRelativePointKeyFrameAnimation();
        startAnim.InsertKeyFrame(0f, startFrom);
        startAnim.InsertKeyFrame(1f, startTo);
        startAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
        startAnim.IterationBehavior = AnimationIterationBehavior.Forever;

        endAnim = compositor.CreateRelativePointKeyFrameAnimation();
        endAnim.InsertKeyFrame(0f, endFrom);
        endAnim.InsertKeyFrame(1f, endTo);
        endAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
        endAnim.IterationBehavior = AnimationIterationBehavior.Forever;

        return brush;
    }

    private void SyncShimmerAnimationState()
    {
        bool canShow = !_isRadialMode &&
                       _activeTabIndex == 0 &&
                       IsVisible &&
                       WindowState != WindowState.Minimized;

        bool runTrack = canShow && _trackShimmerEnabled && BarTrack.Bounds.Width > 16;
        double currentFillW = !double.IsNaN(BarFill.Width) && BarFill.Width > 0 ? BarFill.Width : BarFill.Bounds.Width;
        bool runBar = canShow && !runTrack && _shimmerEnabled && currentFillW > 18;

        if (runTrack || runBar)
            EnsureCompositionShimmers();

        ToggleBrushAnimation(_trackShimmerBrush, _trackStartAnim, _trackEndAnim, BarTrackShimmer, runTrack, ref _trackShimmerRunning);
        ToggleBrushAnimation(_barShimmerBrush, _barStartAnim, _barEndAnim, BarShimmer, runBar, ref _barShimmerRunning);
    }

    private static void ToggleBrushAnimation(
        CompositionLinearGradientBrush? brush,
        RelativePointKeyFrameAnimation? startAnim,
        RelativePointKeyFrameAnimation? endAnim,
        Border target,
        bool shouldRun,
        ref bool isRunning)
    {
        target.IsVisible = shouldRun;
        if (brush == null || startAnim == null || endAnim == null)
            return;

        if (shouldRun && !isRunning)
        {
            brush.StartAnimation("StartPoint", startAnim);
            brush.StartAnimation("EndPoint", endAnim);
            isRunning = true;
        }
        else if (!shouldRun && isRunning)
        {
            brush.StopAnimation("StartPoint");
            brush.StopAnimation("EndPoint");
            isRunning = false;
        }
    }

    private void UpdateBarFillWidth(double fraction)
    {
        double clamped = Math.Clamp(fraction, 0.0, 1.0);
        if (BarFill.Parent is Control parent && parent.Bounds.Width > 0)
        {
            double targetW = parent.Bounds.Width * clamped;
            if (clamped > 0.001 && targetW < 8)
                targetW = Math.Min(parent.Bounds.Width, 8);
            BarFill.Width = targetW;
        }
        SyncShimmerAnimationState();
    }

    private void ApplyProgressBrushes(ProgressVisualState state)
    {
        IBrush fillBrush = state switch
        {
            ProgressVisualState.Paused => ThemeManager.ProgressPausedBrush,
            ProgressVisualState.Completed => ThemeManager.ProgressCompletedBrush,
            ProgressVisualState.Error => ThemeManager.ProgressErrorBrush,
            _ => ThemeManager.ProgressActiveBrush
        };

        IBrush glowBrush = state switch
        {
            ProgressVisualState.Paused => ThemeManager.ProgressPausedGlowBrush,
            ProgressVisualState.Completed => ThemeManager.ProgressCompletedGlowBrush,
            ProgressVisualState.Error => ThemeManager.ProgressErrorGlowBrush,
            _ => ThemeManager.ProgressActiveGlowBrush
        };

        BarFill.Background = fillBrush;
        RadialProgressArc.Stroke = fillBrush;
        RadialCompleteRing.Stroke = fillBrush;
        RadialGlowRing.Stroke = glowBrush;
        RadialTipDot.Stroke = glowBrush;
        RadialStatusDot.Fill = glowBrush;
        RadialSparkline.Stroke = glowBrush;
        RadialCategoryIcon.Stroke = glowBrush;
    }

    public static DownloadWindow ForCompletedDiskFile(string filePath)
    {
        return new DownloadWindow(filePath, isDiskFile: true);
    }

    private void SetViewMode(bool radial)
    {
        _isRadialMode = radial;
        Width = radial ? RadialWindowWidth : StandardWindowWidth;

        SwitchViewIcon.Data = radial ? IconStandardMode : IconRadialMode;
        ToolTip.SetTip(SwitchViewBtn, radial ? "Switch to Standard view" : "Switch to Radial view");

        UpdateTabAndModeVisibility();
    }

    private void SelectTab(int index)
    {
        _activeTabIndex = Math.Clamp(index, 0, 1);
        UpdateTabAndModeVisibility();
    }

    private void UpdateTabAndModeVisibility()
    {
        bool showRadialHud = _isRadialMode && _activeTabIndex == 0;

        RadialRootPanel.IsVisible = showRadialHud;
        StandardRootPanel.IsVisible = !showRadialHud;

        TabStatusPanel.IsVisible = !_isRadialMode && _activeTabIndex == 0;
        TabOptionsPanel.IsVisible = _activeTabIndex == 1;

        TabStatusBtn.Classes.Set("dlTabBtnActive", _activeTabIndex == 0);
        TabOptionsBtn.Classes.Set("dlTabBtnActive", _activeTabIndex == 1);

        if (!_isRadialMode && _activeTabIndex == 0)
            Dispatcher.UIThread.Post(() => UpdateBarFillWidth(_lastFraction));
        else if (showRadialHud)
            Dispatcher.UIThread.Post(RenderSpeedSparkline);

        SyncShimmerAnimationState();
    }

    private void UpdateCompletionOptionStates()
    {
        bool powerOn = PowerActionCheck.IsChecked == true;
        PowerActionBox.IsEnabled = powerOn;
        ForceProcessesCheck.IsEnabled = powerOn;
        UpdateCompletionBadge();
    }

    private CompletionPowerAction GetSelectedPowerAction()
    {
        if (PowerActionCheck.IsChecked != true) return CompletionPowerAction.None;
        string? tag = (PowerActionBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return tag switch
        {
            "Shutdown" => CompletionPowerAction.Shutdown,
            "Sleep" => CompletionPowerAction.Sleep,
            "Hibernate" => CompletionPowerAction.Hibernate,
            _ => CompletionPowerAction.Shutdown
        };
    }

    private void UpdateCompletionBadge()
    {
        var parts = new List<string>(3);
        if (DisconnectWifiCheck.IsChecked == true)
            parts.Add("Disconnect Wi-Fi");

        var power = GetSelectedPowerAction();
        if (power != CompletionPowerAction.None)
        {
            string label = power switch
            {
                CompletionPowerAction.Shutdown => "Shut down PC",
                CompletionPowerAction.Sleep => "Sleep PC",
                CompletionPowerAction.Hibernate => "Hibernate PC",
                _ => string.Empty
            };
            if (!string.IsNullOrEmpty(label))
                parts.Add(ForceProcessesCheck.IsChecked == true ? $"{label} (Force)" : label);
        }
        else if (ExitAppCheck.IsChecked == true)
        {
            parts.Add("Exit RiftDM");
        }

        string summary = parts.Count > 0 ? "On finish: " + string.Join(" • ", parts) : string.Empty;
        CompletionBadgeText.Text = summary;
        RadialBadgeText.Text = summary;
        RadialBadgeText.IsVisible = !string.IsNullOrEmpty(summary);
    }

    private void UpdateSpeedLimitIndicator(ManagedDownload? item)
    {
        int fileCap = item?.Record.SpeedLimitKBps ?? 0;
        var s = DownloadManager.Instance.Settings;
        int globalCap = s.SpeedLimitEnabled && s.SpeedLimitKBps > 0 ? s.SpeedLimitKBps : 0;

        bool hasFileCap = fileCap > 0;
        bool hasGlobalCap = globalCap > 0;
        bool anyLimit = hasFileCap || hasGlobalCap;

        StandardLimitRow.IsVisible = anyLimit;
        RadialLimitBtn.IsVisible = anyLimit;

        if (!anyLimit) return;

        int effectiveCap = (hasFileCap && hasGlobalCap)
            ? Math.Min(fileCap, globalCap)
            : (hasFileCap ? fileCap : globalCap);

        string scopeSuffix = hasGlobalCap ? " • Global" : string.Empty;

        string tip = (hasFileCap, hasGlobalCap) switch
        {
            (true, true) => $"File limit: {fileCap} KB/s • Global limit: {globalCap} KB/s (click to open Options)",
            (true, false) => $"Per-file speed limit: {fileCap} KB/s (click to open Options)",
            _ => $"Global speed limit: {globalCap} KB/s (set in Settings)"
        };

        StandardLimitText.Text = $"ON ({effectiveCap} KB/s{scopeSuffix})";
        StandardLimitDot.Fill = ThemeManager.StatusWarningBrush;
        ToolTip.SetTip(StandardLimitBtn, tip);

        RadialLimitText.Text = "Limit: ON";
        RadialLimitDot.Fill = ThemeManager.StatusWarningBrush;
        ToolTip.SetTip(RadialLimitBtn, tip);
    }

    private void ExecuteCompletionActionsIfNeeded(string? finalPath, long downloadedBytes)
    {
        bool disconnectWifi = DisconnectWifiCheck.IsChecked == true;
        var power = GetSelectedPowerAction();
        bool force = ForceProcessesCheck.IsChecked == true;
        bool exitApp = ExitAppCheck.IsChecked == true;

        if (disconnectWifi)
        {
            SystemPowerHelper.DisconnectWiFi();
        }

        if (power != CompletionPowerAction.None)
        {
            DownloadManager.Instance.SaveToDisk();
            SystemPowerHelper.Execute(power, force);
            if (power is CompletionPowerAction.Shutdown or CompletionPowerAction.Restart)
            {
                if (Application.Current is App app)
                    app.RequestFullExit();
                return;
            }
        }

        if (exitApp)
        {
            if (Application.Current is App app)
                app.RequestFullExit();
            return;
        }

        bool showCompleteDialog = ShowCompleteDialogCheck.IsChecked == true;
        _uiTimer.Stop();
        string pathToShow = finalPath ?? string.Empty;
        long bytesToShow = downloadedBytes;
        Close();

        if (showCompleteDialog)
        {
            var completeDlg = new DownloadCompleteDialog(pathToShow, bytesToShow);
            completeDlg.Show();
            WindowForegroundHelper.BringToFront(completeDlg);
        }
    }

    private void RenderStandaloneCompleted()
    {
        if (string.IsNullOrWhiteSpace(_standaloneCompletedPath)) return;
        string name = Path.GetFileName(_standaloneCompletedPath);
        long size = File.Exists(_standaloneCompletedPath) ? new FileInfo(_standaloneCompletedPath).Length : 0;

        Title = $"Download Complete - {name}";
        FileNameText.Text = name;
        StatusText.Text = "Completed (already on disk)";
        StatusText.Foreground = GreenText;
        SpeedText.Text = "Done";
        EtaText.Text = "ETA: 0s";
        SizeText.Text = $"{FormatSize(size)} / {FormatSize(size)}  (100.0%)";
        SetProgressVisuals(1.0, ProgressVisualState.Completed, "100%", $"{FormatSize(size)}");

        OpenFileBtn.IsVisible = File.Exists(_standaloneCompletedPath);
        PauseBtn.Content = "Open Folder";
        PauseBtn.IsEnabled = true;
        CancelBtn.Content = "Close";
        CancelBtn.IsEnabled = true;
    }

    private void InitSpeedLimitControls()
    {
        _syncingLimitUi = true;
        try
        {
            var item = DownloadManager.Instance.GetById(_downloadId);
            int cap = item?.Record.SpeedLimitKBps ?? 0;
            bool enabled = cap > 0;
            LimitSpeedCheck.IsChecked = enabled;
            LimitSpeedBox.Value = enabled ? cap : DownloadManager.Instance.Settings.SpeedLimitKBps;
            LimitSpeedBox.IsEnabled = enabled;
        }
        finally
        {
            _syncingLimitUi = false;
        }

        LimitSpeedCheck.IsCheckedChanged += (_, _) => ApplyInlineSpeedLimit();
        LimitSpeedBox.ValueChanged += _ => ApplyInlineSpeedLimit();
        UpdateSpeedLimitIndicator(DownloadManager.Instance.GetById(_downloadId));
    }

    private void ApplyInlineSpeedLimit()
    {
        if (_syncingLimitUi || string.IsNullOrWhiteSpace(_downloadId)) return;
        bool on = LimitSpeedCheck.IsChecked == true;
        LimitSpeedBox.IsEnabled = on;
        DownloadManager.Instance.SetDownloadSpeedLimit(_downloadId, on ? LimitSpeedBox.Value : 0);
        UpdateSpeedLimitIndicator(DownloadManager.Instance.GetById(_downloadId));
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnOpenFileClick(object? sender, RoutedEventArgs e)
    {
        string? path = !string.IsNullOrWhiteSpace(_standaloneCompletedPath)
            ? _standaloneCompletedPath
            : DownloadManager.Instance.GetById(_downloadId)?.Record.FinalPath;

        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch { }
        }
    }

    private void OpenStandaloneFolder()
    {
        if (string.IsNullOrWhiteSpace(_standaloneCompletedPath)) return;
        try
        {
            if (File.Exists(_standaloneCompletedPath))
                Process.Start(new ProcessStartInfo(SystemPowerHelper.ExplorerExePath, $"/select,\"{_standaloneCompletedPath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void OnPauseOrResumeOrFolderClick(object? sender, RoutedEventArgs e)
    {
        var item = DownloadManager.Instance.GetById(_downloadId);
        if (item == null) return;

        switch (item.Record.Status)
        {
            case DownloadStatus.Downloading:
                DownloadManager.Instance.Pause(_downloadId);
                break;

            case DownloadStatus.Paused:
            case DownloadStatus.Queued:
            case DownloadStatus.Failed:
            case DownloadStatus.Cancelled:
                _handledCompletion = false;
                _wasActiveInWindow = true;
                DownloadManager.Instance.StartOrResume(_downloadId);
                break;

            case DownloadStatus.Completed:
                OpenSavedFolder(item);
                break;
        }

        RefreshView();
    }

    private void OnRefreshAddressClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_downloadId)) return;

        if (_onRefreshAddressRequested != null)
        {
            _onRefreshAddressRequested(_downloadId);
            return;
        }

        // Standalone fallback if opened without MainWindow callback
        var item = DownloadManager.Instance.GetById(_downloadId);
        if (item == null) return;
        var rec = item.Record;
        var dlg = new RefreshAddressDialog(
            rec.Id,
            item.DisplayName,
            rec.Url,
            rec.PageUrl,
            rec.Headers?.Referer,
            onConfirmed: result =>
            {
                if (DownloadManager.Instance.UpdateDownloadAddress(
                    result.DownloadId,
                    result.NewUrl,
                    result.Referer,
                    result.Cookie,
                    result.PageUrl,
                    result.UserAgent,
                    result.CustomHeaders))
                {
                    _handledCompletion = false;
                    _wasActiveInWindow = true;
                    DownloadManager.Instance.StartOrResume(result.DownloadId);
                    RefreshView();
                }
            });
        dlg.Show();
    }

    private void OnCancelOrCloseClick(object? sender, RoutedEventArgs e)
    {
        var item = DownloadManager.Instance.GetById(_downloadId);
        if (item != null && item.Record.Status is not (DownloadStatus.Completed or DownloadStatus.Cancelled or DownloadStatus.Failed))
        {
            DownloadManager.Instance.Cancel(_downloadId);
        }

        Close();
    }

    private static void OpenSavedFolder(ManagedDownload item)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(item.Record.FinalPath) && File.Exists(item.Record.FinalPath))
            {
                Process.Start(new ProcessStartInfo(SystemPowerHelper.ExplorerExePath, $"/select,\"{item.Record.FinalPath}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(item.Record.SaveDir))
            {
                Process.Start(new ProcessStartInfo(SystemPowerHelper.ExplorerExePath, $"\"{item.Record.SaveDir}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void SetProgressVisuals(
        double fraction,
        ProgressVisualState state,
        string radialPercentLabel,
        string radialSizeLabel,
        bool animateShimmer = false,
        bool animateTrackPulse = false)
    {
        double clamped = Math.Clamp(fraction, 0.0, 1.0);
        _lastFraction = clamped;
        _lastProgressState = state;
        _shimmerEnabled = animateShimmer && clamped > 0.001 && clamped < 0.9999;
        _trackShimmerEnabled = animateTrackPulse && clamped <= 0.001;

        ApplyProgressBrushes(state);
        UpdateBarFillWidth(clamped);

        BarEdgeGlow.IsVisible = animateShimmer && clamped > 0.01 && clamped < 0.995;
        SyncShimmerAnimationState();

        // Radial circular ring (uses full Ellipse at 100% and hides Arc at 0% for crisp rendering)
        if (clamped >= 0.9999)
        {
            RadialProgressArc.IsVisible = false;
            RadialTipHost.IsVisible = false;
            RadialCompleteRing.IsVisible = true;
            RadialGlowRing.IsVisible = true;
        }
        else if (clamped <= 0.001)
        {
            RadialCompleteRing.IsVisible = false;
            RadialProgressArc.IsVisible = false;
            RadialTipHost.IsVisible = false;
            RadialGlowRing.IsVisible = false;
        }
        else
        {
            RadialCompleteRing.IsVisible = false;
            RadialProgressArc.SweepAngle = clamped * 360.0;
            RadialProgressArc.IsVisible = true;
            RadialGlowRing.IsVisible = true;
            RadialTipHost.IsVisible = animateShimmer && clamped > 0.005 && clamped < 0.995;
        }

        RadialPercentText.Text = radialPercentLabel;
        RadialSizeText.Text = radialSizeLabel;
    }

    private void SyncButtons(bool showOpenFile, string pauseLabel, bool pauseEnabled, string cancelLabel, bool cancelEnabled, bool showRefreshAddress = false)
    {
        RefreshAddressBtn.IsVisible = showRefreshAddress;
        OpenFileBtn.IsVisible = showOpenFile;
        PauseBtn.Content = pauseLabel;
        PauseBtn.IsEnabled = pauseEnabled;
        CancelBtn.Content = cancelLabel;
        CancelBtn.IsEnabled = cancelEnabled;

        RadialRefreshAddressBtn.IsVisible = showRefreshAddress;
        RadialOpenFileBtn.IsVisible = showOpenFile;
        RadialPauseBtn.Content = pauseLabel == "Open Folder" ? "Folder" : pauseLabel;
        RadialPauseBtn.IsEnabled = pauseEnabled;
        RadialCancelBtn.Content = cancelLabel;
        RadialCancelBtn.IsEnabled = cancelEnabled;
    }

    private void RefreshView()
    {
        var item = DownloadManager.Instance.GetById(_downloadId);
        if (item == null)
        {
            Close();
            return;
        }

        var rec = item.Record;
        string displayFileName = string.IsNullOrWhiteSpace(rec.ResolvedFileName) && rec.Status == DownloadStatus.Probing
            ? (rec.UseYtDlp ? "Extracting video info..." : "Fetching file info...")
            : item.DisplayName;

        FileNameText.Text = displayFileName;
        ToolTip.SetTip(FileNameText, displayFileName);
        RadialFileNameText.Text = displayFileName;
        ToolTip.SetTip(RadialFileNameText, displayFileName);
        UpdateSpeedLimitIndicator(item);

        long total = rec.TotalBytes;
        long done = rec.DownloadedBytes;
        if (rec.Status is DownloadStatus.Downloading or DownloadStatus.Merging)
        {
            if (item.Engine != null && !rec.UseYtDlp)
            {
                long liveDone = item.Engine.Done;
                if (liveDone > done) done = liveDone;
                if (total <= 0 && item.Engine.Total > 0) total = item.Engine.Total;
            }
            else if (item.YtDlp != null)
            {
                long liveYtDone = item.YtDlp.DownloadedBytes;
                if (liveYtDone > done) done = liveYtDone;
                if (total <= 0 && item.YtDlp.TotalBytes > 0) total = item.YtDlp.TotalBytes;
            }
        }

        var (catIcon, catLabel) = GetCategoryVisual(rec.Category);
        RadialCategoryIcon.Data = catIcon;
        string metaSize = total > 0 ? FormatSizeCompact(total) : (done > 0 ? FormatSizeCompact(done) : "--");
        RadialMetaText.Text = $"{catLabel}  •  {metaSize}";

        if (rec.Status is DownloadStatus.Probing or DownloadStatus.Downloading or DownloadStatus.Merging)
            _wasActiveInWindow = true;

        bool isCompleted = rec.Status == DownloadStatus.Completed;
        bool canOpenFile = isCompleted && !string.IsNullOrWhiteSpace(rec.FinalPath) && File.Exists(rec.FinalPath);
        if (isCompleted && _activeTabIndex != 0)
            SelectTab(0);

        switch (rec.Status)
        {
            case DownloadStatus.Probing:
            {
                string st = !string.IsNullOrWhiteSpace(item.LiveStatusOverride)
                    ? item.LiveStatusOverride
                    : "Contacting server...";
                StatusText.Text = st;
                StatusText.Foreground = CyanText;
                RadialStatusText.Text = st;
                RadialStatusText.Foreground = CyanText;
                SpeedText.Text = "Speed: 0 B/s";
                EtaText.Text = "ETA: --";
                SizeText.Text = "0 B / --  (0.0%)";
                RadialSpeedText.Text = "0 B/s";
                RadialEtaText.Text = "--";
                RadialEtaSubText.Text = "Connecting...";
                RadialEtaSubText.IsVisible = true;
                ClearSpeedSamples();
                SyncButtons(false, "Pause", false, "Cancel", true);
                SetProgressVisuals(0, ProgressVisualState.Active, "0%", "Connecting...", animateTrackPulse: true);
                break;
            }

            case DownloadStatus.Downloading:
            {
                string st = !string.IsNullOrWhiteSpace(item.LiveStatusOverride)
                    ? item.LiveStatusOverride
                    : (rec.UseYtDlp ? "Downloading" : (item.Engine != null ? $"Downloading ({item.Engine.Active} conns)" : "Downloading"));

                StatusText.Text = st;
                StatusText.Foreground = CyanText;
                RadialStatusText.Text = st;
                RadialStatusText.Foreground = CyanText;
                Avalonia.Controls.ToolTip.SetTip(StatusText, item.Engine?.ConnectionCapReason);
                Avalonia.Controls.ToolTip.SetTip(RadialStatusText, item.Engine?.ConnectionCapReason);

                string speedStr = $"{FormatSize(item.SpeedBytesPerSec)}/s";
                SpeedText.Text = $"Speed: {speedStr}";
                bool canPauseNow = rec.RangesSupported || rec.UseYtDlp;
                SyncButtons(false, "Pause", canPauseNow, "Cancel", true);
                string? pauseTip = canPauseNow
                    ? null
                    : "Pause isn't supported because this server does not support resumable (range) downloads.";
                Avalonia.Controls.ToolTip.SetTip(PauseBtn, pauseTip);
                Avalonia.Controls.ToolTip.SetTip(RadialPauseBtn, pauseTip);

                PushSpeedSample(item.SpeedBytesPerSec);
                RadialSpeedText.Text = speedStr;
                RenderSpeedSparkline();

                if (total > 0)
                {
                    double frac = Math.Clamp((double)done / total, 0.0, 1.0);
                    double etaSec = rec.UseYtDlp && item.YtDlpEtaSeconds >= 0
                        ? item.YtDlpEtaSeconds
                        : (item.SpeedBytesPerSec > 0 ? Math.Max(0, (total - done) / item.SpeedBytesPerSec) : -1);
                    string eta = etaSec >= 0 ? Models.DownloadRowViewModel.FormatEta(etaSec) : "--";
                    EtaText.Text = $"ETA: {eta}";
                    SizeText.Text = $"{FormatSize(done)} / {FormatSize(total)}  ({frac * 100.0:F1}%)";
                    RadialEtaText.Text = eta;
                    RadialEtaSubText.Text = etaSec >= 0
                        ? $"Est. {DateTime.Now.AddSeconds(Math.Min(etaSec, 99 * 3600)):HH:mm}"
                        : "Estimating...";
                    RadialEtaSubText.IsVisible = true;
                    SetProgressVisuals(frac, ProgressVisualState.Active, $"{frac * 100.0:F0}%", $"{FormatSizeCompact(done)} / {FormatSizeCompact(total)}", animateShimmer: true);
                    Title = $"{frac * 100.0:F0}% - {displayFileName}";
                }
                else if (rec.UseYtDlp && item.YtDlpPercent > 0)
                {
                    double frac = Math.Clamp(item.YtDlpPercent / 100.0, 0.0, 1.0);
                    double etaSec = item.YtDlpEtaSeconds >= 0 ? item.YtDlpEtaSeconds : -1;
                    string eta = etaSec >= 0 ? Models.DownloadRowViewModel.FormatEta(etaSec) : "--";
                    EtaText.Text = $"ETA: {eta}";
                    SizeText.Text = $"{FormatSize(done)}  ({item.YtDlpPercent:F1}%)";
                    RadialEtaText.Text = eta;
                    RadialEtaSubText.Text = etaSec >= 0
                        ? $"Est. {DateTime.Now.AddSeconds(Math.Min(etaSec, 99 * 3600)):HH:mm}"
                        : "Streaming...";
                    RadialEtaSubText.IsVisible = true;
                    SetProgressVisuals(frac, ProgressVisualState.Active, $"{item.YtDlpPercent:F0}%", FormatSizeCompact(done), animateShimmer: true);
                    Title = $"{item.YtDlpPercent:F0}% - {displayFileName}";
                }
                else
                {
                    EtaText.Text = "ETA: --";
                    SizeText.Text = FormatSize(done);
                    RadialEtaText.Text = "--";
                    RadialEtaSubText.Text = "Unknown size";
                    RadialEtaSubText.IsVisible = true;
                    SetProgressVisuals(0, ProgressVisualState.Active, "...", FormatSizeCompact(done), animateTrackPulse: true);
                }
                break;
            }

            case DownloadStatus.Pausing:
                StatusText.Text = "Pausing...";
                StatusText.Foreground = AmberText;
                RadialStatusText.Text = "Pausing...";
                RadialStatusText.Foreground = AmberText;
                SpeedText.Text = "Speed: 0 B/s";
                RadialSpeedText.Text = "0 B/s";
                RadialEtaText.Text = "--";
                RadialEtaSubText.Text = "Pausing...";
                RadialEtaSubText.IsVisible = true;
                SyncButtons(false, "Pausing...", false, "Cancel", true);
                if (total > 0)
                {
                    double frac = Math.Clamp((double)done / total, 0.0, 1.0);
                    SetProgressVisuals(frac, ProgressVisualState.Paused, $"{frac * 100.0:F0}%", $"{FormatSizeCompact(done)} / {FormatSizeCompact(total)}");
                }
                else
                {
                    SetProgressVisuals(_lastFraction, ProgressVisualState.Paused, RadialPercentText.Text ?? "0%", RadialSizeText.Text ?? string.Empty);
                }
                break;

            case DownloadStatus.Paused:
                StatusText.Text = "Paused";
                StatusText.Foreground = AmberText;
                RadialStatusText.Text = "Paused";
                RadialStatusText.Foreground = AmberText;
                SpeedText.Text = "Speed: 0 B/s";
                EtaText.Text = "ETA: --";
                RadialSpeedText.Text = "0 B/s";
                RadialEtaText.Text = "--";
                RadialEtaSubText.Text = "Paused";
                RadialEtaSubText.IsVisible = true;
                SyncButtons(false, "Resume", true, "Cancel", true);
                if (total > 0)
                {
                    double frac = Math.Clamp((double)done / total, 0.0, 1.0);
                    SizeText.Text = $"{FormatSize(done)} / {FormatSize(total)}  ({frac * 100.0:F1}%)";
                    SetProgressVisuals(frac, ProgressVisualState.Paused, $"{frac * 100.0:F0}%", $"{FormatSizeCompact(done)} / {FormatSizeCompact(total)}");
                }
                else
                {
                    SetProgressVisuals(0, ProgressVisualState.Paused, "Paused", FormatSizeCompact(done));
                }
                break;

            case DownloadStatus.Merging:
                StatusText.Text = "Finalizing file...";
                StatusText.Foreground = GreenText;
                RadialStatusText.Text = "Finalizing file...";
                RadialStatusText.Foreground = GreenText;
                SpeedText.Text = "Finalizing";
                EtaText.Text = string.Empty;
                RadialSpeedText.Text = "Finalizing";
                RadialEtaText.Text = "0s";
                RadialEtaSubText.Text = "Saving file...";
                RadialEtaSubText.IsVisible = true;
                SyncButtons(false, "Pause", false, "Cancel", true);
                SetProgressVisuals(1.0, ProgressVisualState.Completed, "100%", "Finalizing", animateShimmer: true);
                break;

            case DownloadStatus.Completed:
            {
                Title = $"Download Complete - {displayFileName}";
                StatusText.Text = "Completed";
                StatusText.Foreground = GreenText;
                RadialStatusText.Text = "Completed";
                RadialStatusText.Foreground = GreenText;
                double avg = item.ActiveSeconds > 0 ? rec.DownloadedBytes / item.ActiveSeconds : 0;
                SpeedText.Text = avg > 0 ? $"Avg: {FormatSize(avg)}/s" : "Done";
                EtaText.Text = "ETA: 0s";
                SizeText.Text = $"{FormatSize(rec.DownloadedBytes)} / {FormatSize(rec.DownloadedBytes)}  (100.0%)";
                RadialSpeedText.Text = avg > 0 ? $"{FormatSize(avg)}/s" : "Done";
                RadialEtaText.Text = "0s";
                RadialEtaSubText.Text = avg > 0 ? "Average speed" : "Complete";
                RadialEtaSubText.IsVisible = true;
                bool hasFolder = !string.IsNullOrWhiteSpace(rec.FinalPath) && File.Exists(rec.FinalPath);
                SyncButtons(canOpenFile, "Open Folder", hasFolder, "Close", true);
                SetProgressVisuals(1.0, ProgressVisualState.Completed, "100%", FormatSizeCompact(rec.DownloadedBytes));

                if (!_handledCompletion)
                {
                    _handledCompletion = true;
                    if (_wasActiveInWindow)
                    {
                        string path = !string.IsNullOrWhiteSpace(rec.FinalPath)
                            ? rec.FinalPath
                            : Path.Combine(rec.SaveDir, rec.ResolvedFileName);
                        ExecuteCompletionActionsIfNeeded(path, rec.DownloadedBytes);
                    }
                }
                break;
            }

            case DownloadStatus.Cancelled:
                StatusText.Text = "Cancelled";
                StatusText.Foreground = AmberText;
                RadialStatusText.Text = "Cancelled";
                RadialStatusText.Foreground = AmberText;
                SpeedText.Text = "Speed: 0 B/s";
                EtaText.Text = "ETA: --";
                RadialSpeedText.Text = "0 B/s";
                RadialEtaText.Text = "--";
                RadialEtaSubText.Text = "Cancelled";
                RadialEtaSubText.IsVisible = true;
                SyncButtons(false, "Restart", true, "Close", true);
                SetProgressVisuals(0, ProgressVisualState.Paused, "0%", "Cancelled");
                break;

            case DownloadStatus.Failed:
            {
                string err = "Failed: " + (rec.Error ?? "Download incomplete.");
                StatusText.Text = err;
                StatusText.Foreground = RedText;
                RadialStatusText.Text = err;
                RadialStatusText.Foreground = RedText;
                SpeedText.Text = "Speed: 0 B/s";
                EtaText.Text = "ETA: --";
                RadialSpeedText.Text = "0 B/s";
                RadialEtaText.Text = "--";
                RadialEtaSubText.Text = "Transfer failed";
                RadialEtaSubText.IsVisible = true;
                SyncButtons(false, "Retry", true, "Close", true, showRefreshAddress: true);
                if (total > 0)
                {
                    double frac = Math.Clamp((double)done / total, 0.0, 1.0);
                    SizeText.Text = $"{FormatSize(done)} / {FormatSize(total)}  ({frac * 100.0:F1}%)";
                    SetProgressVisuals(frac, ProgressVisualState.Error, $"{frac * 100.0:F0}%", $"{FormatSizeCompact(done)} / {FormatSizeCompact(total)}");
                }
                else
                {
                    SetProgressVisuals(_lastFraction > 0 ? _lastFraction : 0, ProgressVisualState.Error, "Error", FormatSizeCompact(done));
                }
                break;
            }

            default:
                StatusText.Text = "Queued";
                StatusText.Foreground = CyanText;
                RadialStatusText.Text = "Queued";
                RadialStatusText.Foreground = CyanText;
                RadialSpeedText.Text = "0 B/s";
                RadialEtaText.Text = "--";
                RadialEtaSubText.Text = "Waiting in queue";
                RadialEtaSubText.IsVisible = true;
                SyncButtons(false, "Start", true, "Cancel", true);
                SetProgressVisuals(0, ProgressVisualState.Active, "0%", "Queued");
                break;
        }
    }

    private static string FormatSize(double b)
    {
        if (b >= 1024d * 1024 * 1024) return $"{b / (1024d * 1024 * 1024):N3} GB";
        if (b >= 1024d * 1024) return $"{b / (1024d * 1024):N2} MB";
        if (b >= 1024d) return $"{b / 1024d:N1} KB";
        return $"{(int)b} B";
    }

    private static string FormatSizeCompact(double b)
    {
        if (b >= 1024d * 1024 * 1024) return $"{b / (1024d * 1024 * 1024):N2} GB";
        if (b >= 1024d * 1024) return $"{b / (1024d * 1024):N1} MB";
        if (b >= 1024d) return $"{b / 1024d:N0} KB";
        return $"{(int)b} B";
    }
}
