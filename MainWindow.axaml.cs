using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RiftDM.Engine;
using RiftDM.Models;

namespace RiftDM;

public partial class MainWindow : Window
{
    private readonly ColumnLayoutState _colLayout = new();
    private readonly ObservableCollection<DownloadRowViewModel> _rows = new();
    private readonly Dictionary<string, DownloadRowViewModel> _rowById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DownloadWindow> _openDialogs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _hiddenDialogIds = new();
    private readonly Dictionary<string, PixelPoint> _hiddenDialogPositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Button> _staticNavButtons = new();
    private readonly List<Button> _railFilterButtons = new();
    private readonly List<Button> _queueNavButtons = new();
    private readonly Dictionary<string, TextBlock> _queueCountLabels = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Button> _customFolderNavButtons = new();
    private readonly Dictionary<string, (TextBlock Label, string Path)> _customFolderCountLabels = new(StringComparer.OrdinalIgnoreCase);
    private double _expandedSidebarWidth = 188;
    private static readonly Avalonia.Media.Geometry SortUpTriangleGeom = Avalonia.Media.Geometry.Parse("M 0,4 L 3.5,0 L 7,4 Z");
    private static readonly Avalonia.Media.Geometry SortDownTriangleGeom = Avalonia.Media.Geometry.Parse("M 0,0 L 3.5,4 L 7,0 Z");
    private static readonly Avalonia.Media.Geometry ChevronUpGeom = Avalonia.Media.Geometry.Parse("M 2,7 L 5.5,3.5 L 9,7");
    private static readonly Avalonia.Media.Geometry ChevronDownGeom = Avalonia.Media.Geometry.Parse("M 2,3.5 L 5.5,7 L 9,3.5");
    private static readonly Avalonia.Media.Geometry ToolbarHideGeom = Avalonia.Media.Geometry.Parse("M 1.5,2 H 9.5 M 2.5,8 L 5.5,5 L 8.5,8");
    private static readonly Avalonia.Media.Geometry ToolbarShowGeom = Avalonia.Media.Geometry.Parse("M 1.5,2 H 9.5 M 2.5,5 L 5.5,8 L 8.5,5");
    private static readonly Avalonia.Media.Geometry QueueStartGeom = Avalonia.Media.Geometry.Parse("M 2,3.5 H 12 M 2,7 H 8.5 M 2,10.5 H 7 M 10,8.2 L 14,10.8 L 10,13.4 Z");
    private static readonly Avalonia.Media.Geometry QueueStopGeom = Avalonia.Media.Geometry.Parse("M 2,3.5 H 12 M 2,7 H 8.5 M 2,10.5 H 7 M 9.5,8.5 H 14 V 13 H 9.5 Z");
    private static readonly Avalonia.Media.BlurEffect FloatingBarBlur = new() { Radius = 22 };
    private readonly Dictionary<string, (Button Btn, string BaseLabel)> _sortHeaders = new(StringComparer.OrdinalIgnoreCase);

    private readonly DispatcherTimer _uiTimer;
    private readonly SingleInstanceIpc _ipc = new();
    private readonly IpcRequest? _startupRequest;
    private readonly Action? _requestFullExit;

    private string _activeFilter = "Unfinished";
    private string _sortColumn = "DateAdded";
    private bool _sortAscending = false;
    private bool _sidebarExpanded = false;
    private bool _showTopToolbar = true;
    private int _lastSelectionAnchorIndex = -1;
    private bool _syncingSelectAll;
    private RefreshAddressDialog? _activeRefreshDialog;
    private CancellationTokenSource? _speedTestCts;
    private bool _allowTrueClose;
    private volatile bool _shutdownCompleted;
    private volatile bool _isHiddenToTray;

    public MainWindow() : this(null, null) { }

    public MainWindow(IpcRequest? startupRequest, Action? requestFullExit)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);
        if (AppVersionInfo.IsPreRelease)
        {
            Title = $"RiftDM {AppVersionInfo.DisplayVersionWithV}";
            ChannelBadgeText.Text = AppVersionInfo.DisplayVersionWithV;
            ChannelBadge.IsVisible = true;
        }
        _startupRequest = startupRequest;
        _requestFullExit = requestFullExit;

        var settings = DownloadManager.Instance.Settings;
        _activeFilter = "All";

        _colLayout.LoadFrom(settings);
        HeaderBar.DataContext = _colLayout;
        _expandedSidebarWidth = Math.Clamp(settings.SidebarWidth <= 0 ? 188 : settings.SidebarWidth, 140, 320);

        WireColumnResizeThumbs();
        WireColumnContextMenu();
        WireSortHeaders();
        WireSidebarControls();

        DownloadsList.ItemsSource = _rows;
        DownloadsList.Loaded += (_, _) => HookDownloadsListHorizontalSync();
        DownloadsList.SelectionChanged += (_, _) =>
        {
            UpdateActionButtonStates();
            UpdateFooter(DownloadManager.Instance.GetSnapshot());
        };
        DownloadsList.AddHandler(InputElement.PointerPressedEvent, OnDownloadsPointerPressed, RoutingStrategies.Tunnel);
        DownloadsList.AddHandler(InputElement.PointerMovedEvent, OnDownloadsPointerMoved, RoutingStrategies.Tunnel);
        DownloadsList.AddHandler(InputElement.PointerReleasedEvent, OnDownloadsPointerReleased, RoutingStrategies.Tunnel);
        SelectAllCheck.Click += OnSelectAllClick;
        RowContextMenu.Opening += OnRowContextMenuOpening;

        _showTopToolbar = settings.ShowTopToolbar;
        ApplyTopToolbarVisibility();

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        ToggleToolbarBtn.Click += (_, _) => ToggleTopToolbar();
        KeyDown += OnWindowKeyDown;
        MinBtn.Click += (_, _) =>
        {
            if (DownloadManager.Instance.Settings.MinimizeToTray)
                HideToTray();
            else
                WindowState = WindowState.Minimized;
        };
        MaxBtn.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        CloseBtn.Click += (_, _) => Close();

        AddUrlBtn.Click += (_, _) => OpenCaptureDialog(null);
        BatchAddBtn.Click += (_, _) => OpenBatchCaptureDialog(null);
        ResumeBtn.Click += (_, _) => RunBatchOnTargets(ResumeBatch);
        PauseBtn.Click += (_, _) => RunBatchOnTargets(ids => { foreach (var id in ids) DownloadManager.Instance.Pause(id); });
        PauseAllBtn.Click += (_, _) => DownloadManager.Instance.PauseAll();
        CancelBtn.Click += (_, _) => RunBatchOnTargets(ids => { foreach (var id in ids) DownloadManager.Instance.Cancel(id); });
        DeleteBtn.Click += OnRemoveSelectedClick;
        FloatResumeBtn.Click += (_, _) => RunBatchOnTargets(ResumeBatch);
        FloatPauseBtn.Click += (_, _) => RunBatchOnTargets(ids => { foreach (var id in ids) DownloadManager.Instance.Pause(id); });
        FloatCancelBtn.Click += (_, _) => RunBatchOnTargets(ids => { foreach (var id in ids) DownloadManager.Instance.Cancel(id); });
        FloatDeleteBtn.Click += OnRemoveSelectedClick;
        FloatClearSelBtn.Click += (_, _) => ClearAllSelections();
        StartQueueBtn.Click += OnStartQueueClick;
        SchedulerBtn.Click += (_, _) => OpenSchedulerDialog();
        SidebarAddQueueBtn.Click += (_, _) => OpenSchedulerDialog();
        OpenFolderBtn.Click += (_, _) => OpenSelectedFolder();
        ClearDoneBtn.Click += OnClearCompletedClick;

        SearchBox.TextChanged += (_, _) =>
        {
            ClearSearchBtn.IsVisible = !string.IsNullOrEmpty(SearchBox.Text);
            RebuildFilteredRows();
        };
        ClearSearchBtn.Click += (_, _) => SearchBox.Text = string.Empty;

        DownloadsList.DoubleTapped += OnListDoubleTapped;

        CtxOpenFile.Click += (_, _) => OpenSelectedFile();
        CtxOpenWith.Click += (_, _) => OpenSelectedFileWith();
        CtxOpenDialog.Click += (_, _) => RunOnPrimarySelected(id => OpenDownloadVisualizer(id));
        CtxResume.Click += (_, _) => RunBatchOnTargets(ResumeBatch);
        CtxPause.Click += (_, _) => RunBatchOnTargets(ids => { foreach (var id in ids) DownloadManager.Instance.Pause(id); });
        CtxCancel.Click += (_, _) => RunBatchOnTargets(ids => { foreach (var id in ids) DownloadManager.Instance.Cancel(id); });
        CtxRedownload.Click += (_, _) => RunOnPrimarySelected(RedownloadAndShowDialog);
        CtxRefreshAddress.Click += OnRefreshAddressClick;
        CtxOpenFolder.Click += (_, _) => OpenSelectedFolder();
        CtxCopyUrl.Click += OnCopyUrlClick;
        CtxProperties.Click += (_, _) => RunOnPrimarySelected(OpenFilePropertiesDialog);
        FooterLimitBtn.Click += OnFooterLimitClick;
        SpeedTestBtn.Click += OnSpeedTestClick;
        CtxDelete.Click += OnRemoveSelectedClick;

        DownloadManager.Instance.ListChanged += () => Dispatcher.UIThread.Post(RebuildFilteredRows);
        DownloadManager.Instance.QueuesChanged += () => Dispatcher.UIThread.Post(RebuildQueuesSidebar);
        DownloadManager.Instance.DownloadCompleted += item => Dispatcher.UIThread.Post(() => OnBackgroundDownloadCompleted(item));
        AutoUpdateScheduler.Instance.NotificationChanged += OnAutoUpdateNotificationChanged;
        UpdateBannerActionBtn.Click += OnUpdateBannerActionClick;
        UpdateBannerSettingsBtn.Click += (_, _) => OpenSettingsDialog("Updates");
        UpdateBannerDismissBtn.Click += (_, _) => AutoUpdateScheduler.Instance.DismissCurrentNotification();
        ThemeManager.ThemeChanged += () => Dispatcher.UIThread.Post(() =>
        {
            RebuildFilteredRows();
            UpdateFooter(DownloadManager.Instance.GetSnapshot());
        });

        _ipc.RequestReceived += req => Dispatcher.UIThread.Post(() => HandleIpcRequest(req));
        _ipc.StartServer();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _uiTimer.Tick += OnUiTick;

        PropertyChanged += OnWindowPropertyChanged;
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
    }

    private void WireSidebarControls()
    {
        _staticNavButtons.AddRange(new[]
        {
            NavUnfinished, NavCompleted, NavCancelled, NavAll,
            NavVideo, NavCompressed, NavPrograms, NavDocuments, NavMusic, NavOther
        });

        _railFilterButtons.AddRange(new[]
        {
            RailAll, RailUnfinished, RailCompleted, RailCancelled
        });

        CtxEmptyCancelled.Click += (_, _) => DownloadManager.Instance.ClearCancelled();
        RailCtxEmptyCancelled.Click += (_, _) => DownloadManager.Instance.ClearCancelled();

        foreach (var btn in _staticNavButtons)
            btn.Click += OnNavClick;

        foreach (var btn in _railFilterButtons)
            btn.Click += OnNavClick;

        SidebarToggleBtn.Click += (_, _) => ToggleSidebar();
        RailSchedulerBtn.Click += (_, _) => OpenSchedulerDialog();
        RailSettingsBtn.Click += (_, _) => OpenSettingsDialog();
        ExpandedSettingsBtn.Click += (_, _) => OpenSettingsDialog();

        SecAllExpandBtn.Click += (_, _) =>
        {
            SecCategoriesPanel.IsVisible = !SecCategoriesPanel.IsVisible;
            SecAllChevronPath.Data = SecCategoriesPanel.IsVisible ? ChevronUpGeom : ChevronDownGeom;
        };
        AddCustomFolderBtn.Click += async (_, _) => await PromptAddOrRenameCustomFolderAsync(null);
        SecQueuesToggle.Click += (_, _) => ToggleSection(SecQueuesPanel, SecQueuesChevron);
        SidebarSplitter.DragCompleted += (_, _) =>
        {
            if (_sidebarExpanded)
            {
                _expandedSidebarWidth = Math.Clamp(MainBodyGrid.ColumnDefinitions[0].ActualWidth, 140, 320);
                MainBodyGrid.ColumnDefinitions[0].Width = new GridLength(_expandedSidebarWidth);
                var s = DownloadManager.Instance.Settings;
                s.SidebarWidth = _expandedSidebarWidth;
                AppSettings.Save(s);
            }
        };

        RebuildCustomFoldersSidebar();
        ApplySidebarState();
        SyncActiveNavHighlights();
    }

    private void ToggleTopToolbar()
    {
        _showTopToolbar = !_showTopToolbar;
        ApplyTopToolbarVisibility();
        var s = DownloadManager.Instance.Settings;
        s.ShowTopToolbar = _showTopToolbar;
        AppSettings.Save(s);
    }

    private void ApplyTopToolbarVisibility()
    {
        TopToolbar.IsVisible = _showTopToolbar;
        ToggleToolbarIcon.Data = _showTopToolbar ? ToolbarHideGeom : ToolbarShowGeom;
        ToolTip.SetTip(ToggleToolbarBtn, _showTopToolbar ? "Hide toolbar" : "Show toolbar");
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (_rows.Any(r => r.IsSelected) || DownloadsList.SelectedItem != null))
        {
            ClearAllSelections();
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Key == Key.N)
            {
                OpenCaptureDialog(null);
                e.Handled = true;
            }
            else if (e.Key == Key.F)
            {
                if (!_showTopToolbar)
                {
                    _showTopToolbar = true;
                    ApplyTopToolbarVisibility();
                    var s = DownloadManager.Instance.Settings;
                    s.ShowTopToolbar = true;
                    AppSettings.Save(s);
                }
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.A && !SearchBox.IsFocused && _rows.Count > 0)
            {
                _syncingSelectAll = true;
                try
                {
                    foreach (var row in _rows)
                        row.SetSelectedSilently(true);
                    SelectAllCheck.IsChecked = true;
                }
                finally
                {
                    _syncingSelectAll = false;
                }
                UpdateActionButtonStates();
                UpdateFooter(DownloadManager.Instance.GetSnapshot());
                e.Handled = true;
            }
        }
    }

    private void ToggleSidebar()
    {
        _sidebarExpanded = !_sidebarExpanded;
        ApplySidebarState();
    }

    private void ApplySidebarState()
    {
        var col = MainBodyGrid.ColumnDefinitions[0];
        col.MinWidth = _sidebarExpanded ? 140 : 44;
        col.MaxWidth = _sidebarExpanded ? 320 : 44;
        col.Width = new GridLength(_sidebarExpanded ? _expandedSidebarWidth : 44);
        SidebarSplitter.IsVisible = _sidebarExpanded;
        CollapsedRailPanel.IsVisible = !_sidebarExpanded;
        ExpandedNavScroll.IsVisible = _sidebarExpanded;
        RailSettingsBtn.IsVisible = !_sidebarExpanded;
        ExpandedSettingsBtn.IsVisible = _sidebarExpanded;
        ToolTip.SetTip(SidebarToggleBtn, _sidebarExpanded ? "Collapse" : "Expand");
    }

    private static void ToggleSection(StackPanel panel, TextBlock chevron)
    {
        panel.IsVisible = !panel.IsVisible;
        chevron.Text = panel.IsVisible ? "▾" : "▸";
    }

    private void SyncActiveNavHighlights()
    {
        foreach (var btn in _staticNavButtons.Concat(_queueNavButtons).Concat(_customFolderNavButtons))
        {
            if (string.Equals(btn.Tag?.ToString(), _activeFilter, StringComparison.OrdinalIgnoreCase))
                btn.Classes.Add("navBtnActive");
            else
                btn.Classes.Remove("navBtnActive");
        }

        foreach (var btn in _railFilterButtons)
        {
            if (string.Equals(btn.Tag?.ToString(), _activeFilter, StringComparison.OrdinalIgnoreCase))
                btn.Classes.Add("railBtnActive");
            else
                btn.Classes.Remove("railBtnActive");
        }
    }

    // ---------- Multi-Select Checkbox Logic ----------

    private void OnSelectAllClick(object? sender, RoutedEventArgs e)
    {
        if (_syncingSelectAll) return;
        bool allCurrentlyChecked = _rows.Count > 0 && _rows.All(r => r.IsSelected);
        bool checkAll = _rows.Count > 0 && !allCurrentlyChecked;
        _syncingSelectAll = true;
        try
        {
            foreach (var row in _rows)
                row.SetSelectedSilently(checkAll);
            SelectAllCheck.IsChecked = checkAll;
        }
        finally
        {
            _syncingSelectAll = false;
        }
        UpdateActionButtonStates();
        UpdateFooter(DownloadManager.Instance.GetSnapshot());
    }

    private void ClearAllSelections()
    {
        if (_syncingSelectAll) return;
        _syncingSelectAll = true;
        try
        {
            foreach (var row in _rows)
                row.SetSelectedSilently(false);
            SelectAllCheck.IsChecked = false;
            _lastSelectionAnchorIndex = -1;
            DownloadsList.SelectedItem = null;
        }
        finally
        {
            _syncingSelectAll = false;
        }
        UpdateMultiSelectVisualState(0);
        UpdateActionButtonStates();
        UpdateFooter(DownloadManager.Instance.GetSnapshot());
    }

    private void OnRowSelectionToggled(DownloadRowViewModel row)
    {
        int idx = _rows.IndexOf(row);
        if (idx >= 0) _lastSelectionAnchorIndex = idx;
        SyncSelectAllCheckbox();
        UpdateActionButtonStates();
        UpdateFooter(DownloadManager.Instance.GetSnapshot());
    }

    private void UpdateMultiSelectVisualState(int checkedCount)
    {
        bool hasChecked = checkedCount > 0;
        DownloadsList.Classes.Set("multiSelectActive", hasChecked);
        HeaderBar.Classes.Set("multiSelectActive", hasChecked);
    }

    private void SyncSelectAllCheckbox()
    {
        if (_syncingSelectAll) return;
        _syncingSelectAll = true;
        try
        {
            if (_rows.Count == 0)
            {
                SelectAllCheck.IsChecked = false;
                UpdateMultiSelectVisualState(0);
                return;
            }
            int checkedCount = _rows.Count(r => r.IsSelected);
            if (checkedCount == 0) SelectAllCheck.IsChecked = false;
            else if (checkedCount == _rows.Count) SelectAllCheck.IsChecked = true;
            else SelectAllCheck.IsChecked = null; // indeterminate
            UpdateMultiSelectVisualState(checkedCount);
        }
        finally
        {
            _syncingSelectAll = false;
        }
    }

    private List<string> GetTargetDownloadIds()
    {
        var checkedIds = _rows.Where(r => r.IsSelected).Select(r => r.Id).ToList();
        if (checkedIds.Count > 0) return checkedIds;

        if (DownloadsList.SelectedItem is DownloadRowViewModel focused)
            return new List<string> { focused.Id };

        return new List<string>();
    }

    private string? GetPrimaryTargetId()
    {
        if (DownloadsList.SelectedItem is DownloadRowViewModel focused)
            return focused.Id;
        var firstChecked = _rows.FirstOrDefault(r => r.IsSelected);
        return firstChecked?.Id;
    }

    private void RunBatchOnTargets(Action<List<string>> action)
    {
        var ids = GetTargetDownloadIds();
        if (ids.Count > 0) action(ids);
    }

    private void RunOnPrimarySelected(Action<string> action)
    {
        string? id = GetPrimaryTargetId();
        if (!string.IsNullOrEmpty(id)) action(id);
    }

    private void ResumeBatch(List<string> ids)
    {
        if (ids.Count == 1)
        {
            ResumeAndShowDialog(ids[0]);
            return;
        }
        foreach (string id in ids)
            DownloadManager.Instance.StartOrResume(id);
    }

    // ---------- Window Lifecycle & System Tray ----------

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty &&
            WindowState == WindowState.Minimized &&
            DownloadManager.Instance.Settings.MinimizeToTray &&
            IsVisible)
        {
            HideToTray();
        }
    }

    private bool IsHiddenAndIdle() =>
        !_shutdownCompleted && _isHiddenToTray && !DownloadManager.Instance.HasActiveTransfers();

    public void HideToTray()
    {
        _isHiddenToTray = true;
        ShowInTaskbar = false;
        Hide();
        bool idle = !DownloadManager.Instance.HasActiveTransfers();
        if (idle)
        {
            MemoryTrimHelper.RequestTrim(delayMs: 350, trimWorkingSet: idle);
            MemoryTrimHelper.ScheduleDeferredIdleTrim(TimeSpan.FromSeconds(35), IsHiddenAndIdle);
        }
        else
        {
            MemoryTrimHelper.CancelDeferredIdleTrim();
        }
    }

    public void RestoreFromTray()
    {
        _isHiddenToTray = false;
        MemoryTrimHelper.CancelDeferredIdleTrim();
        if (Application.Current is App app)
            app.EnsureMainWindowAttached();
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        WindowForegroundHelper.BringToFront(this);
    }

    public void PerformTrueShutdownAndClose()
    {
        _allowTrueClose = true;
        ShutdownResourcesOnce();
        try { Close(); } catch { }
    }

    private void ShutdownResourcesOnce()
    {
        if (_shutdownCompleted) return;
        _shutdownCompleted = true;
        _isHiddenToTray = false;
        MemoryTrimHelper.CancelDeferredIdleTrim();

        AutoUpdateScheduler.Instance.NotificationChanged -= OnAutoUpdateNotificationChanged;
        _uiTimer.Stop();
        try { _speedTestCts?.Cancel(); } catch { }
        _speedTestCts?.Dispose();
        _ipc.Dispose();
        SaveColumnLayout();

        if (_activeRefreshDialog != null)
        {
            try { _activeRefreshDialog.Close(); } catch { }
            _activeRefreshDialog = null;
        }

        foreach (var dlg in _openDialogs.Values.ToArray())
        {
            try { dlg.Close(); } catch { }
        }
        _openDialogs.Clear();

        DownloadManager.Instance.PauseAllAndSaveForShutdown();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_allowTrueClose && DownloadManager.Instance.Settings.CloseToTray)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        ShutdownResourcesOnce();
        if (!_allowTrueClose)
        {
            _allowTrueClose = true;
            _requestFullExit?.Invoke();
        }
    }

    private void OnAutoUpdateNotificationChanged(AutoUpdateNotification notification)
    {
        Dispatcher.UIThread.Post(() => ApplyAutoUpdateNotification(notification));
    }

    private void ApplyAutoUpdateNotification(AutoUpdateNotification notification)
    {
        if (notification.Kind == AutoUpdateBannerKind.None || notification.UpdateInfo == null)
        {
            UpdateBanner.IsVisible = false;
            return;
        }

        UpdateBannerText.Text = notification.Message;
        bool readyOnDisk = !string.IsNullOrWhiteSpace(notification.VerifiedInstallerPath) &&
                           File.Exists(notification.VerifiedInstallerPath);
        UpdateBannerActionBtn.Content = readyOnDisk
            ? $"Install v{notification.UpdateInfo.LatestVersion} Now"
            : $"Download v{notification.UpdateInfo.LatestVersion}";
        UpdateBanner.IsVisible = true;
    }

    private void OnUpdateBannerActionClick(object? sender, RoutedEventArgs e)
    {
        var notif = AutoUpdateScheduler.Instance.CurrentNotification;
        if (!string.IsNullOrWhiteSpace(notif.VerifiedInstallerPath) && File.Exists(notif.VerifiedInstallerPath))
        {
            try
            {
                AppUpdater.LaunchInstaller(notif.VerifiedInstallerPath, notif.VerifiedSha256);
                return;
            }
            catch (Exception ex)
            {
                RiftLogger.Warn("AutoUpdate", "Launching verified update installer from banner failed.", ex);
            }
        }
        OpenSettingsDialog("Updates");
    }

    public void OpenSettingsDialog() => OpenSettingsDialog(null);

    public async void OpenSettingsDialog(string? initialTabTag)
    {
        var dlg = new SettingsDialog(initialTabTag);
        await dlg.ShowDialog(this);

        RebuildFilteredRows();
    }

    // ---------- Column Sorting & Resizing ----------

    private void WireSortHeaders()
    {
        (string Key, Button Btn, string Label)[] defs =
        {
            ("Name",      SortNameBtn,      "File Name"),
            ("Size",      SortSizeBtn,      "Size"),
            ("Progress",  SortProgressBtn,  "Progress"),
            ("Status",    SortStatusBtn,    "Status"),
            ("Speed",     SortSpeedBtn,     "Speed"),
            ("Eta",       SortEtaBtn,       "ETA"),
            ("Queue",     SortQueueBtn,     "Queue"),
            ("Category",  SortCategoryBtn,  "Category"),
            ("DateAdded", SortDateAddedBtn, "Date Added"),
            ("SaveDir",   SortSaveDirBtn,   "Destination"),
            ("Url",       SortUrlBtn,       "URL")
        };

        foreach (var (key, btn, label) in defs)
        {
            _sortHeaders[key] = (btn, label);
            btn.Click += OnSortHeaderClick;
        }

        UpdateSortHeaderLabels();
    }

    private void OnSortHeaderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string colKey) return;

        if (string.Equals(_sortColumn, colKey, StringComparison.OrdinalIgnoreCase))
            _sortAscending = !_sortAscending;
        else
        {
            _sortColumn = colKey;
            _sortAscending = true;
        }

        UpdateSortHeaderLabels();
        RebuildFilteredRows();
    }

    private void UpdateSortHeaderLabels()
    {
        var accentBrush = Application.Current?.TryGetResource("BrushAccentText", null, out var av) == true && av is Avalonia.Media.IBrush ab
            ? ab
            : ThemeManager.StatusActiveBrush;
        var mutedBrush = Application.Current?.TryGetResource("BrushTextMuted", null, out var mv) == true && mv is Avalonia.Media.IBrush mb
            ? mb
            : ThemeManager.StatusMutedBrush;

        foreach (var kv in _sortHeaders)
        {
            bool isActive = string.Equals(kv.Key, _sortColumn, StringComparison.OrdinalIgnoreCase);
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var label = new TextBlock
            {
                Text = kv.Value.BaseLabel,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
            };
            var arrows = new StackPanel
            {
                Spacing = 1.5,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var upTri = new Avalonia.Controls.Shapes.Path
            {
                Data = SortUpTriangleGeom,
                Width = 7,
                Height = 4,
                Fill = (isActive && _sortAscending) ? accentBrush : mutedBrush,
                Opacity = (isActive && _sortAscending) ? 1.0 : 0.35
            };
            var downTri = new Avalonia.Controls.Shapes.Path
            {
                Data = SortDownTriangleGeom,
                Width = 7,
                Height = 4,
                Fill = (isActive && !_sortAscending) ? accentBrush : mutedBrush,
                Opacity = (isActive && !_sortAscending) ? 1.0 : 0.35
            };
            arrows.Children.Add(upTri);
            arrows.Children.Add(downTri);
            Grid.SetColumn(label, 0);
            Grid.SetColumn(arrows, 1);
            row.Children.Add(label);
            row.Children.Add(arrows);

            kv.Value.Btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            kv.Value.Btn.Content = row;
        }
    }

    private void WireColumnResizeThumbs()
    {
        Thumb[] thumbs =
        {
            ThumbName, ThumbSize, ThumbProgress, ThumbStatus, ThumbSpeed, ThumbEta,
            ThumbQueue, ThumbCategory, ThumbDateAdded, ThumbSaveDir, ThumbUrl
        };

        foreach (var thumb in thumbs)
        {
            thumb.DragDelta += OnColumnThumbDragDelta;
            thumb.DragCompleted += (_, _) => SaveColumnLayout();
        }
    }

    private void OnColumnThumbDragDelta(object? sender, VectorEventArgs e)
    {
        if (sender is not Thumb t) return;
        double dx = e.Vector.X;
        switch (t.Tag?.ToString())
        {
            case "Name":      _colLayout.NameWidth += dx; break;
            case "Size":      _colLayout.SizeWidth += dx; break;
            case "Progress":  _colLayout.ProgressWidth += dx; break;
            case "Status":    _colLayout.StatusWidth += dx; break;
            case "Speed":     _colLayout.SpeedWidth += dx; break;
            case "Eta":       _colLayout.EtaWidth += dx; break;
            case "Queue":     _colLayout.QueueWidth += dx; break;
            case "Category":  _colLayout.CategoryWidth += dx; break;
            case "DateAdded": _colLayout.DateAddedWidth += dx; break;
            case "SaveDir":   _colLayout.SaveDirWidth += dx; break;
            case "Url":       _colLayout.UrlWidth += dx; break;
        }
    }

    private void WireColumnContextMenu()
    {
        SyncColumnMenuCheckmarks();
        HeaderContextMenu.Opening += (_, _) => SyncColumnMenuCheckmarks();

        MenuItem[] toggleItems =
        {
            ColMenuSize, ColMenuProgress, ColMenuStatus, ColMenuSpeed, ColMenuEta,
            ColMenuQueue, ColMenuCategory, ColMenuDateAdded, ColMenuSaveDir, ColMenuUrl
        };

        foreach (var mi in toggleItems)
            mi.Click += OnColumnToggleClick;

        ColMenuReset.Click += (_, _) =>
        {
            _colLayout.ResetDefaults();
            SyncColumnMenuCheckmarks();
            SaveColumnLayout();
        };
    }

    private void SyncColumnMenuCheckmarks()
    {
        ColMenuSize.IsChecked = _colLayout.ShowSize;
        ColMenuProgress.IsChecked = _colLayout.ShowProgress;
        ColMenuStatus.IsChecked = _colLayout.ShowStatus;
        ColMenuSpeed.IsChecked = _colLayout.ShowSpeed;
        ColMenuEta.IsChecked = _colLayout.ShowEta;
        ColMenuQueue.IsChecked = _colLayout.ShowQueue;
        ColMenuCategory.IsChecked = _colLayout.ShowCategory;
        ColMenuDateAdded.IsChecked = _colLayout.ShowDateAdded;
        ColMenuSaveDir.IsChecked = _colLayout.ShowSaveDir;
        ColMenuUrl.IsChecked = _colLayout.ShowUrl;
    }

    private void OnColumnToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi) return;
        switch (mi.Tag?.ToString())
        {
            case "Size":      _colLayout.ShowSize = !_colLayout.ShowSize; break;
            case "Progress":  _colLayout.ShowProgress = !_colLayout.ShowProgress; break;
            case "Status":    _colLayout.ShowStatus = !_colLayout.ShowStatus; break;
            case "Speed":     _colLayout.ShowSpeed = !_colLayout.ShowSpeed; break;
            case "Eta":       _colLayout.ShowEta = !_colLayout.ShowEta; break;
            case "Queue":     _colLayout.ShowQueue = !_colLayout.ShowQueue; break;
            case "Category":  _colLayout.ShowCategory = !_colLayout.ShowCategory; break;
            case "DateAdded": _colLayout.ShowDateAdded = !_colLayout.ShowDateAdded; break;
            case "SaveDir":   _colLayout.ShowSaveDir = !_colLayout.ShowSaveDir; break;
            case "Url":       _colLayout.ShowUrl = !_colLayout.ShowUrl; break;
        }
        SyncColumnMenuCheckmarks();
        SaveColumnLayout();
    }

    private void SaveColumnLayout()
    {
        var s = DownloadManager.Instance.Settings;
        _colLayout.SaveTo(s);
        AppSettings.Save(s);
    }

    // ---------- Queues Sidebar with Live Item Counts ----------

    private static readonly DataFormat<string> DragIdsFormat = DataFormat.CreateStringApplicationFormat("com.riftdm.download-ids");
    private Point _dragStartPoint;
    private bool _dragCandidateActive;
    private PointerPressedEventArgs? _dragPressedArgs;
    private DownloadRowViewModel? _pendingExitMultiSelectRow;
    private bool _downloadsScrollHooked;

    private void HookDownloadsListHorizontalSync()
    {
        if (_downloadsScrollHooked) return;
        if (DownloadsList.Scroll is ScrollViewer sv)
        {
            _downloadsScrollHooked = true;
            sv.ScrollChanged += (_, _) =>
            {
                if (Math.Abs(HeaderScroll.Offset.X - sv.Offset.X) > 0.5)
                    HeaderScroll.Offset = new Vector(sv.Offset.X, 0);
            };
        }
    }

    private void OnDownloadsPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Never treat scrollbar / thumb / repeat-button dragging as a download-row drag operation
        if (e.Source is Visual src && (src is ScrollBar or Thumb or RepeatButton || src.FindAncestorOfType<ScrollBar>() != null))
        {
            _dragCandidateActive = false;
            _dragPressedArgs = null;
            return;
        }

        if (!e.GetCurrentPoint(DownloadsList).Properties.IsLeftButtonPressed)
            return;

        Visual? srcVis = e.Source as Visual;
        bool clickedCheckBox = srcVis != null && (srcVis is CheckBox || srcVis.FindAncestorOfType<CheckBox>() != null);
        ListBoxItem? rowContainer = srcVis as ListBoxItem ?? srcVis?.FindAncestorOfType<ListBoxItem>();
        DownloadRowViewModel? clickedRow = rowContainer?.DataContext as DownloadRowViewModel;

        if (clickedRow != null)
        {
            int clickedIdx = _rows.IndexOf(clickedRow);
            if (clickedIdx >= 0)
            {
                KeyModifiers mods = e.KeyModifiers;
                if (mods.HasFlag(KeyModifiers.Shift))
                {
                    int anchor = _lastSelectionAnchorIndex;
                    if (anchor < 0 || anchor >= _rows.Count)
                    {
                        anchor = DownloadsList.SelectedItem is DownloadRowViewModel cur && _rows.IndexOf(cur) is int ci && ci >= 0
                            ? ci
                            : clickedIdx;
                    }

                    int lo = Math.Min(anchor, clickedIdx);
                    int hi = Math.Max(anchor, clickedIdx);
                    bool keepExisting = mods.HasFlag(KeyModifiers.Control);

                    _syncingSelectAll = true;
                    try
                    {
                        for (int i = 0; i < _rows.Count; i++)
                        {
                            if (i >= lo && i <= hi)
                                _rows[i].SetSelectedSilently(true);
                            else if (!keepExisting)
                                _rows[i].SetSelectedSilently(false);
                        }
                    }
                    finally
                    {
                        _syncingSelectAll = false;
                    }

                    _lastSelectionAnchorIndex = anchor;
                    DownloadsList.SelectedItem = clickedRow;
                    SyncSelectAllCheckbox();
                    UpdateActionButtonStates();
                    UpdateFooter(DownloadManager.Instance.GetSnapshot());
                    _dragCandidateActive = false;
                    _dragPressedArgs = null;
                    e.Handled = true;
                    return;
                }

                if (mods.HasFlag(KeyModifiers.Control) && !clickedCheckBox)
                {
                    bool hadChecked = _rows.Any(r => r.IsSelected);
                    if (!hadChecked)
                    {
                        if (DownloadsList.SelectedItem is DownloadRowViewModel prevSel && !ReferenceEquals(prevSel, clickedRow))
                            prevSel.SetSelectedSilently(true);
                        clickedRow.SetSelectedSilently(true);
                    }
                    else
                    {
                        clickedRow.SetSelectedSilently(!clickedRow.IsSelected);
                    }
                    _lastSelectionAnchorIndex = clickedIdx;
                    DownloadsList.SelectedItem = clickedRow;
                    SyncSelectAllCheckbox();
                    UpdateActionButtonStates();
                    UpdateFooter(DownloadManager.Instance.GetSnapshot());
                    _dragCandidateActive = false;
                    _dragPressedArgs = null;
                    _pendingExitMultiSelectRow = null;
                    e.Handled = true;
                    return;
                }

                if (!clickedCheckBox)
                {
                    _lastSelectionAnchorIndex = clickedIdx;
                    if (_rows.Any(r => r.IsSelected))
                    {
                        if (!clickedRow.IsSelected)
                        {
                            // Normal click on an unchecked row exits checkbox multi-select cleanly
                            _syncingSelectAll = true;
                            try
                            {
                                foreach (var r in _rows) r.SetSelectedSilently(false);
                                SelectAllCheck.IsChecked = false;
                            }
                            finally
                            {
                                _syncingSelectAll = false;
                            }
                            UpdateMultiSelectVisualState(0);
                            _pendingExitMultiSelectRow = null;
                        }
                        else
                        {
                            // Defer exiting multi-select until release so dragging all checked rows still works
                            _pendingExitMultiSelectRow = clickedRow;
                        }
                    }
                    else
                    {
                        _pendingExitMultiSelectRow = null;
                    }
                }
            }
        }
        else if (!clickedCheckBox)
        {
            // Normal click on empty space below rows clears selection & hides Quick action panel
            _pendingExitMultiSelectRow = null;
            _dragCandidateActive = false;
            _dragPressedArgs = null;
            if (_rows.Any(r => r.IsSelected) || DownloadsList.SelectedItem != null)
                ClearAllSelections();
            return;
        }

        if (clickedCheckBox)
        {
            _dragCandidateActive = false;
            _dragPressedArgs = null;
            _pendingExitMultiSelectRow = null;
            return;
        }

        _dragStartPoint = e.GetPosition(DownloadsList);
        _dragPressedArgs = e;
        _dragCandidateActive = true;
    }

    private void OnDownloadsPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var pendingRow = _pendingExitMultiSelectRow;
        _pendingExitMultiSelectRow = null;
        _dragCandidateActive = false;
        _dragPressedArgs = null;

        if (pendingRow != null && _rows.Any(r => r.IsSelected))
        {
            _syncingSelectAll = true;
            try
            {
                foreach (var r in _rows) r.SetSelectedSilently(false);
                SelectAllCheck.IsChecked = false;
            }
            finally
            {
                _syncingSelectAll = false;
            }
            DownloadsList.SelectedItem = pendingRow;
            UpdateMultiSelectVisualState(0);
            UpdateActionButtonStates();
            UpdateFooter(DownloadManager.Instance.GetSnapshot());
        }
    }

    private async void OnDownloadsPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragCandidateActive || _dragPressedArgs == null || !e.GetCurrentPoint(DownloadsList).Properties.IsLeftButtonPressed)
            return;

        Point cur = e.GetPosition(DownloadsList);
        if (Math.Abs(cur.X - _dragStartPoint.X) < 6 && Math.Abs(cur.Y - _dragStartPoint.Y) < 6)
            return;

        var triggerArgs = _dragPressedArgs;
        _dragCandidateActive = false;
        _dragPressedArgs = null;
        _pendingExitMultiSelectRow = null;
        var ids = GetTargetDownloadIds();
        if (ids.Count == 0) return;

        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(DragIdsFormat, string.Join("|", ids)));
        await DragDrop.DoDragDropAsync(triggerArgs, data, DragDropEffects.Move);
    }

    private void RebuildCustomFoldersSidebar()
    {
        CustomFoldersNavPanel.Children.Clear();
        _customFolderNavButtons.Clear();
        _customFolderCountLabels.Clear();

        var folders = DownloadManager.Instance.Settings.CustomFolders ?? new List<CustomFolderItem>();
        CustomFoldersDivider.IsVisible = folders.Count > 0;

        foreach (var cf in folders)
        {
            if (string.IsNullOrWhiteSpace(cf.Id) || string.IsNullOrWhiteSpace(cf.Path)) continue;
            string folderId = cf.Id;
            string folderName = string.IsNullOrWhiteSpace(cf.Name) ? Path.GetFileName(cf.Path) : cf.Name;
            string folderPath = cf.Path;

            var ctx = new ContextMenu();
            var openMi = new MenuItem { Header = "Open Folder" };
            openMi.Click += (_, _) =>
            {
                try
                {
                    if (Directory.Exists(folderPath))
                        Process.Start(new ProcessStartInfo(SystemPowerHelper.ExplorerExePath, $"\"{folderPath}\"") { UseShellExecute = true });
                }
                catch { }
            };
            var renameMi = new MenuItem { Header = "Rename..." };
            renameMi.Click += async (_, _) => await PromptAddOrRenameCustomFolderAsync(cf);
            var removeMi = new MenuItem { Header = "Remove from RiftDM" };
            removeMi.Click += async (_, _) => await PromptRemoveCustomFolderAsync(cf);
            ctx.Items.Add(openMi);
            ctx.Items.Add(renameMi);
            ctx.Items.Add(new Separator());
            ctx.Items.Add(removeMi);

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("15,*,Auto") };
            var icon = new Avalonia.Controls.Shapes.Path
            {
                Data = Avalonia.Media.Geometry.Parse("M 1,3 A 1,1 0 0 1 2,2 H 5 L 6,3.4 H 10.5 A 1,1 0 0 1 11.5,4.4 V 9.8 A 1,1 0 0 1 10.5,10.8 H 2 A 1,1 0 0 1 1,9.8 Z"),
                StrokeThickness = 1.15,
                Width = 12,
                Height = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            var nameBlock = new TextBlock
            {
                Text = folderName,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
            };
            var countBlock = new TextBlock
            {
                Text = "0",
                FontSize = 10,
                Foreground = ThemeManager.StatusMutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 2, 0)
            };
            Grid.SetColumn(icon, 0);
            Grid.SetColumn(nameBlock, 1);
            Grid.SetColumn(countBlock, 2);
            grid.Children.Add(icon);
            grid.Children.Add(nameBlock);
            grid.Children.Add(countBlock);

            _customFolderCountLabels[folderId] = (countBlock, folderPath);

            var btn = new Button
            {
                Content = grid,
                Tag = "Folder:" + folderId,
                ContextMenu = ctx
            };
            btn.Classes.Add("navBtn");
            btn.Click += OnNavClick;
            ToolTip.SetTip(btn, folderPath);

            DragDrop.SetAllowDrop(btn, true);
            btn.AddHandler(DragDrop.DragOverEvent, (_, de) =>
            {
                if (de.DataTransfer.Contains(DragIdsFormat))
                {
                    de.DragEffects = DragDropEffects.Move;
                    btn.BorderThickness = new Thickness(1);
                    btn.BorderBrush = ThemeManager.StatusActiveBrush;
                }
                else
                {
                    de.DragEffects = DragDropEffects.None;
                }
            });
            btn.AddHandler(DragDrop.DragLeaveEvent, (_, _) =>
            {
                btn.BorderThickness = new Thickness(0);
            });
            btn.AddHandler(DragDrop.DropEvent, (_, de) =>
            {
                btn.BorderThickness = new Thickness(0);
                if (de.DataTransfer.TryGetValue(DragIdsFormat) is not string rawIds || string.IsNullOrWhiteSpace(rawIds))
                    return;
                foreach (string id in rawIds.Split('|', StringSplitOptions.RemoveEmptyEntries))
                    DownloadManager.Instance.MoveToFolder(id, folderPath);
            });

            _customFolderNavButtons.Add(btn);
            CustomFoldersNavPanel.Children.Add(btn);
        }

        SyncActiveNavHighlights();
    }

    private async System.Threading.Tasks.Task PromptRemoveCustomFolderAsync(CustomFolderItem cf)
    {
        var s = DownloadManager.Instance.Settings;
        var inside = DownloadManager.Instance.GetSnapshot()
            .Where(i => AppSettings.PathsEqual(i.Record.SaveDir, cf.Path))
            .ToList();

        string defaultRoot = string.IsNullOrWhiteSpace(s.DefaultSaveDir)
            ? AppSettings.DefaultDownloadsFolder
            : s.DefaultSaveDir;

        bool dirExistsOnDisk = !string.IsNullOrWhiteSpace(cf.Path) && Directory.Exists(cf.Path);
        bool isProtectedDir = ShellFileHelper.IsProtectedSystemOrProfileDirectory(cf.Path, defaultRoot);
        bool canDeleteFromDisk = dirExistsOnDisk && !isProtectedDir;

        var dlg = new Window
        {
            Title = "Remove Custom Folder",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Application.Current?.TryGetResource("BrushWindowBg", null, out var wb) == true && wb is Avalonia.Media.IBrush bg ? bg : ThemeManager.StatusMutedBrush
        };
        ThemeManager.AttachWindow(dlg);

        // "remove" | "delete" | "keep" | "cancel"
        string choice = "cancel";
        var deleteFromDiskCheck = new CheckBox
        {
            Content = canDeleteFromDisk
                ? "Also move folder on disk to Recycle Bin"
                : (isProtectedDir
                    ? "System/profile folder cannot be deleted from disk"
                    : "Folder does not exist on disk"),
            IsChecked = false,
            IsEnabled = canDeleteFromDisk,
            FontSize = 11.5
        };

        var buttonsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };

        if (inside.Count == 0)
        {
            var removeBtn = new Button { Content = "Remove Folder", Classes = { "primaryBtn" }, Height = 28, Padding = new Thickness(12, 0) };
            var cancelBtn = new Button { Content = "Cancel", Classes = { "toolBtn" }, Height = 28, Padding = new Thickness(12, 0) };
            deleteFromDiskCheck.IsCheckedChanged += (_, _) =>
            {
                bool delDisk = deleteFromDiskCheck.IsChecked == true;
                removeBtn.Classes.Set("dangerBtn", delDisk);
                removeBtn.Classes.Set("primaryBtn", !delDisk);
            };
            removeBtn.Click += (_, _) => { choice = "remove"; dlg.Close(); };
            cancelBtn.Click += (_, _) => { choice = "cancel"; dlg.Close(); };
            buttonsPanel.Children.Add(removeBtn);
            buttonsPanel.Children.Add(cancelBtn);
        }
        else
        {
            var keepBtn = new Button { Content = "Keep Downloads", Classes = { "primaryBtn" }, Height = 28, Padding = new Thickness(12, 0) };
            var delBtn = new Button { Content = "Delete Downloads", Classes = { "dangerBtn" }, Height = 28, Padding = new Thickness(12, 0) };
            var cancelBtn = new Button { Content = "Cancel", Classes = { "toolBtn" }, Height = 28, Padding = new Thickness(12, 0) };
            keepBtn.Click += (_, _) => { choice = "keep"; dlg.Close(); };
            delBtn.Click += (_, _) => { choice = "delete"; dlg.Close(); };
            cancelBtn.Click += (_, _) => { choice = "cancel"; dlg.Close(); };
            buttonsPanel.Children.Add(delBtn);
            buttonsPanel.Children.Add(keepBtn);
            buttonsPanel.Children.Add(cancelBtn);
        }

        string noun = inside.Count == 1 ? "download" : "downloads";
        string headerMsg = inside.Count == 0
            ? $"Remove custom folder \"{cf.Name}\"?"
            : $"The folder \"{cf.Name}\" contains {inside.Count} {noun}.";
        string detailMsg = inside.Count == 0
            ? $"Location: {cf.Path}\nRemoving unlinks it from RiftDM. Check below if you also want to move the folder on disk to the Recycle Bin."
            : $"Location: {cf.Path}\nChoose \"Delete Downloads\" to remove those downloads to the Recycle Bin, or \"Keep Downloads\" to move them to their default category folders.";

        dlg.Content = new Border
        {
            BorderBrush = Application.Current?.TryGetResource("BrushBorder", null, out var bb) == true && bb is Avalonia.Media.IBrush bbr ? bbr : ThemeManager.StatusMutedBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = headerMsg,
                        FontSize = 13,
                        FontWeight = Avalonia.Media.FontWeight.SemiBold,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = detailMsg,
                        FontSize = 11.5,
                        Foreground = ThemeManager.StatusMutedBrush,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    deleteFromDiskCheck,
                    buttonsPanel
                }
            }
        };

        await dlg.ShowDialog(this);
        if (choice == "cancel") return;

        bool alsoDeleteDirFromDisk = canDeleteFromDisk && deleteFromDiskCheck.IsChecked == true;

        if (choice == "delete")
        {
            foreach (var item in inside)
                DownloadManager.Instance.Delete(item.Record.Id, deleteFileFromDisk: true, permanentDelete: false);
        }
        else if (choice == "keep")
        {
            foreach (var item in inside)
            {
                string dest = AppSettings.GetCategoryDirectory(defaultRoot, item.Record.Category);
                DownloadManager.Instance.MoveToFolder(item.Record.Id, dest);
            }
        }

        s.CustomFolders?.RemoveAll(x => string.Equals(x.Id, cf.Id, StringComparison.OrdinalIgnoreCase));
        AppSettings.Save(s);
        if (string.Equals(_activeFilter, "Folder:" + cf.Id, StringComparison.OrdinalIgnoreCase))
            _activeFilter = "All";
        RebuildCustomFoldersSidebar();
        RebuildFilteredRows();

        if (alsoDeleteDirFromDisk)
        {
            string targetPath = cf.Path;
            string configuredRoot = defaultRoot;
            int waitMs = choice == "delete" ? 650 : 0;
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                if (waitMs > 0)
                    await System.Threading.Tasks.Task.Delay(waitMs).ConfigureAwait(false);
                ShellFileHelper.TryDeleteDirectory(targetPath, permanent: false, defaultSaveDir: configuredRoot);
            });
        }
    }

    private async System.Threading.Tasks.Task PromptAddOrRenameCustomFolderAsync(CustomFolderItem? existing)
    {
        bool isRename = existing != null;
        string defaultRoot = string.IsNullOrWhiteSpace(DownloadManager.Instance.Settings.DefaultSaveDir)
            ? AppSettings.DefaultDownloadsFolder
            : DownloadManager.Instance.Settings.DefaultSaveDir;

        var dlg = new Window
        {
            Title = isRename ? "Rename Custom Folder" : "Add Custom Folder",
            Width = 390,
            Height = isRename ? 155 : 205,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Application.Current?.TryGetResource("BrushWindowBg", null, out var wb) == true && wb is Avalonia.Media.IBrush bg ? bg : ThemeManager.StatusMutedBrush
        };
        ThemeManager.AttachWindow(dlg);

        var nameBox = new TextBox { Text = existing?.Name ?? string.Empty, PlaceholderText = "e.g., Work, Courses, Mods" };
        var pathBox = new TextBox { Text = existing?.Path ?? string.Empty, PlaceholderText = "Auto-filled from Folder Name" };
        bool userEditedPath = isRename;
        pathBox.TextChanged += (_, _) =>
        {
            if (pathBox.IsFocused) userEditedPath = true;
        };
        nameBox.TextChanged += (_, _) =>
        {
            if (!isRename && !userEditedPath)
            {
                string safe = FastEngine.SanitizeFileName((nameBox.Text ?? string.Empty).Trim());
                pathBox.Text = string.IsNullOrWhiteSpace(nameBox.Text) ? string.Empty : Path.Combine(defaultRoot, safe);
            }
        };

        var browseBtn = new Button { Content = "Browse", Classes = { "toolBtn" }, Height = 28 };
        browseBtn.Click += async (_, _) =>
        {
            var picked = await dlg.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
            {
                Title = "Select Custom Folder Location",
                AllowMultiple = false
            });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is string p && !string.IsNullOrWhiteSpace(p))
            {
                userEditedPath = true;
                pathBox.Text = p;
            }
        };

        var saveBtn = new Button { Content = isRename ? "Save" : "Add Folder", Classes = { "primaryBtn" }, Height = 28, Padding = new Thickness(12, 0) };
        var cancelBtn = new Button { Content = "Cancel", Classes = { "toolBtn" }, Height = 28, Padding = new Thickness(12, 0) };
        cancelBtn.Click += (_, _) => dlg.Close();
        saveBtn.Click += (_, _) =>
        {
            string name = (nameBox.Text ?? string.Empty).Trim();
            string loc = (pathBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name)) return;
            if (!isRename && string.IsNullOrWhiteSpace(loc))
                loc = Path.Combine(defaultRoot, FastEngine.SanitizeFileName(name));

            var s = DownloadManager.Instance.Settings;
            s.CustomFolders ??= new List<CustomFolderItem>();
            if (isRename && existing != null)
            {
                existing.Name = name;
            }
            else
            {
                s.CustomFolders.Add(new CustomFolderItem
                {
                    Id = "f_" + Guid.NewGuid().ToString("N")[..8],
                    Name = name,
                    Path = loc
                });
            }
            AppSettings.Save(s);
            RebuildCustomFoldersSidebar();
            RebuildFilteredRows();
            dlg.Close();
        };

        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
        stack.Children.Add(new TextBlock { Text = "Folder Name", FontSize = 11.5 });
        stack.Children.Add(nameBox);
        if (!isRename)
        {
            stack.Children.Add(new TextBlock { Text = "Location", FontSize = 11.5 });
            var locRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            pathBox.Margin = new Thickness(0, 0, 6, 0);
            Grid.SetColumn(pathBox, 0);
            Grid.SetColumn(browseBtn, 1);
            locRow.Children.Add(pathBox);
            locRow.Children.Add(browseBtn);
            stack.Children.Add(locRow);
        }
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        btnRow.Children.Add(saveBtn);
        btnRow.Children.Add(cancelBtn);
        stack.Children.Add(btnRow);

        dlg.Content = stack;
        await dlg.ShowDialog(this);
    }

    private void RebuildQueuesSidebar()
    {
        QueuesNavPanel.Children.Clear();
        _queueNavButtons.Clear();
        _queueCountLabels.Clear();

        var queues = DownloadManager.Instance.GetQueues();
        foreach (var q in queues)
        {
            string queueId = q.Id;
            string queueName = q.Name;
            bool isMain = string.Equals(queueId, DownloadQueue.MainQueueId, StringComparison.OrdinalIgnoreCase);

            string tag = "Queue:" + queueId;
            string label = q.ScheduleEnabled
                ? $"{queueName} ({q.StartHour:00}:{q.StartMinute:00})"
                : queueName;

            var qMenu = new ContextMenu();
            var startMi = new MenuItem { Header = "Start Queue" };
            startMi.Click += (_, _) => DownloadManager.Instance.StartQueue(queueId);
            qMenu.Items.Add(startMi);

            var stopMi = new MenuItem { Header = "Stop Queue" };
            stopMi.Click += (_, _) => DownloadManager.Instance.StopQueue(queueId);
            qMenu.Items.Add(stopMi);

            var schedMi = new MenuItem { Header = "Edit & Schedule..." };
            schedMi.Click += (_, _) => OpenSchedulerDialog(queueId);
            qMenu.Items.Add(schedMi);

            qMenu.Items.Add(new Separator());

            var delMi = new MenuItem
            {
                Header = isMain ? "Delete Queue (Protected)" : "Delete Queue...",
                IsEnabled = !isMain
            };
            if (!isMain)
                delMi.Click += (_, _) => PromptDeleteQueue(queueId);
            qMenu.Items.Add(delMi);

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto")
            };
            var nameBlock = new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
            };
            var countBlock = new TextBlock
            {
                Text = DownloadManager.Instance.CountUnfinishedInQueue(queueId).ToString(),
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
                Foreground = ThemeManager.StatusMutedBrush
            };
            Grid.SetColumn(nameBlock, 0);
            Grid.SetColumn(countBlock, 1);
            grid.Children.Add(nameBlock);
            grid.Children.Add(countBlock);

            _queueCountLabels[queueId] = countBlock;

            var btn = new Button
            {
                Content = grid,
                Tag = tag,
                ContextMenu = qMenu
            };
            btn.Classes.Add("navBtn");
            btn.Click += OnNavClick;

            _queueNavButtons.Add(btn);
            QueuesNavPanel.Children.Add(btn);
        }

        if (_activeFilter.StartsWith("Queue:", StringComparison.Ordinal) &&
            !_queueNavButtons.Any(b => string.Equals(b.Tag?.ToString(), _activeFilter, StringComparison.OrdinalIgnoreCase)))
        {
            _activeFilter = "All";
            RebuildFilteredRows();
        }

        SyncActiveNavHighlights();
    }

    private void UpdateSidebarCounts(List<ManagedDownload> all)
    {
        int total = all.Count;
        int completed = 0;
        int cancelled = 0;
        int catMusic = 0, catCompressed = 0, catVideo = 0, catPrograms = 0, catDocuments = 0, catOther = 0;
        var queueUnfinished = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in all)
        {
            switch (item.Record.Category)
            {
                case "Music":      catMusic++; break;
                case "Compressed": catCompressed++; break;
                case "Video":      catVideo++; break;
                case "Programs":   catPrograms++; break;
                case "Documents":  catDocuments++; break;
                default:           catOther++; break;
            }

            if (item.Record.Status == DownloadStatus.Completed)
            {
                completed++;
            }
            else if (item.Record.Status == DownloadStatus.Cancelled)
            {
                cancelled++;
            }
            else if (!string.IsNullOrWhiteSpace(item.Record.QueueId))
            {
                queueUnfinished.TryGetValue(item.Record.QueueId, out int c);
                queueUnfinished[item.Record.QueueId] = c + 1;
            }
        }

        CountUnfinishedText.Text = (total - completed - cancelled).ToString();
        CountCompletedText.Text = completed.ToString();
        CountCancelledText.Text = cancelled.ToString();
        CountAllText.Text = total.ToString();

        CountMusicText.Text = catMusic.ToString();
        CountCompressedText.Text = catCompressed.ToString();
        CountVideoText.Text = catVideo.ToString();
        CountProgramsText.Text = catPrograms.ToString();
        CountDocumentsText.Text = catDocuments.ToString();
        CountOtherText.Text = catOther.ToString();

        foreach (var kv in _queueCountLabels)
        {
            kv.Value.Text = queueUnfinished.TryGetValue(kv.Key, out int c) ? c.ToString() : "0";
            kv.Value.Foreground = ThemeManager.StatusMutedBrush;
        }
    }

    private async void PromptDeleteQueue(string queueId)
    {
        if (string.Equals(queueId, DownloadQueue.MainQueueId, StringComparison.OrdinalIgnoreCase)) return;
        var q = DownloadManager.Instance.GetQueueById(queueId);
        if (q == null) return;

        int itemCount = DownloadManager.Instance.CountInQueue(q.Id);
        var dlg = new DeleteQueueDialog(q.Name, itemCount);
        var choice = await dlg.ShowDialog<DeleteQueueChoice?>(this);
        if (choice == null || !choice.Confirmed) return;

        DownloadManager.Instance.DeleteQueue(q.Id, choice.PermanentlyDeleteDownloads);
    }

    // ---------- Context Menus & Action States ----------

    private void OnRowContextMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        UpdateActionButtonStates();
        PopulateRowQueueSubmenu();
        PopulateRowMoveFolderSubmenu();
    }

    private void PopulateRowMoveFolderSubmenu()
    {
        CtxMoveFolderMenu.Items.Clear();

        var targetIds = GetTargetDownloadIds();
        var movable = targetIds
            .Select(id => DownloadManager.Instance.GetById(id))
            .Where(m => m != null && m.Record.Status is not (DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging or DownloadStatus.Pausing))
            .Cast<ManagedDownload>()
            .ToList();

        CtxMoveFolderMenu.IsEnabled = movable.Count > 0;
        if (movable.Count == 0) return;

        var s = DownloadManager.Instance.Settings;
        string defaultRoot = string.IsNullOrWhiteSpace(s.DefaultSaveDir)
            ? AppSettings.DefaultDownloadsFolder
            : s.DefaultSaveDir;
        string currentDir = movable.Count == 1 ? movable[0].Record.SaveDir : string.Empty;

        // Default category folder
        string catDir = movable.Count == 1
            ? AppSettings.GetCategoryDirectory(defaultRoot, movable[0].Record.Category)
            : defaultRoot;
        var defMi = new MenuItem
        {
            Header = movable.Count == 1 ? $"Default ({AppSettings.GetCategoryFolderName(movable[0].Record.Category)})" : "Default Downloads",
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = movable.Count == 1 && AppSettings.PathsEqual(currentDir, catDir)
        };
        defMi.Click += (_, _) =>
        {
            foreach (var m in movable)
            {
                string dest = AppSettings.GetCategoryDirectory(defaultRoot, m.Record.Category);
                DownloadManager.Instance.MoveToFolder(m.Record.Id, dest);
            }
        };
        CtxMoveFolderMenu.Items.Add(defMi);

        var folders = s.CustomFolders ?? new List<CustomFolderItem>();
        if (folders.Count > 0)
        {
            CtxMoveFolderMenu.Items.Add(new Separator());
            foreach (var cf in folders)
            {
                if (string.IsNullOrWhiteSpace(cf.Path)) continue;
                string targetPath = cf.Path;
                var mi = new MenuItem
                {
                    Header = string.IsNullOrWhiteSpace(cf.Name) ? Path.GetFileName(targetPath) : cf.Name,
                    ToggleType = MenuItemToggleType.CheckBox,
                    IsChecked = movable.Count == 1 && AppSettings.PathsEqual(currentDir, targetPath)
                };
                mi.Click += (_, _) =>
                {
                    foreach (var m in movable)
                        DownloadManager.Instance.MoveToFolder(m.Record.Id, targetPath);
                };
                CtxMoveFolderMenu.Items.Add(mi);
            }
        }

        CtxMoveFolderMenu.Items.Add(new Separator());
        var addNewMi = new MenuItem { Header = "Add Custom Folder..." };
        addNewMi.Click += async (_, _) => await PromptAddOrRenameCustomFolderAsync(null);
        CtxMoveFolderMenu.Items.Add(addNewMi);
    }

    private void PopulateRowQueueSubmenu()
    {
        CtxQueueMenu.Items.Clear();

        var targetIds = GetTargetDownloadIds();
        CtxQueueMenu.IsEnabled = targetIds.Count > 0;
        if (targetIds.Count == 0) return;

        var firstItem = DownloadManager.Instance.GetById(targetIds[0]);
        string currentQid = targetIds.Count == 1 ? (firstItem?.Record.QueueId ?? string.Empty) : string.Empty;
        var queues = DownloadManager.Instance.GetQueues();

        foreach (var q in queues)
        {
            string targetQid = q.Id;
            var mi = new MenuItem
            {
                Header = q.ScheduleEnabled ? $"{q.Name}  ({q.StartHour:00}:{q.StartMinute:00})" : q.Name,
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = targetIds.Count == 1 && string.Equals(currentQid, q.Id, StringComparison.OrdinalIgnoreCase)
            };
            mi.Click += (_, _) =>
            {
                foreach (string id in targetIds)
                    DownloadManager.Instance.AssignToQueue(id, targetQid);
            };
            CtxQueueMenu.Items.Add(mi);
        }

        CtxQueueMenu.Items.Add(new Separator());

        var manageItem = new MenuItem { Header = "Manage Queues..." };
        manageItem.Click += (_, _) => OpenSchedulerDialog();
        CtxQueueMenu.Items.Add(manageItem);
    }

    private void UpdateActionButtonStates()
    {
        var targetIds = GetTargetDownloadIds();
        var targets = targetIds
            .Select(id => DownloadManager.Instance.GetById(id))
            .Where(m => m != null)
            .Cast<ManagedDownload>()
            .ToList();

        bool hasAny = targets.Count > 0;
        var primary = GetPrimaryTargetId() is string pid ? DownloadManager.Instance.GetById(pid) : targets.FirstOrDefault();
        bool hasPrimary = primary != null;
        DownloadStatus pst = primary?.Record.Status ?? DownloadStatus.Queued;

        bool canResume = targets.Any(m => m.Record.Status is DownloadStatus.Paused or DownloadStatus.Queued or DownloadStatus.Failed or DownloadStatus.Cancelled);
        bool canPause = targets.Any(m =>
            (m.Record.Status == DownloadStatus.Downloading && (m.Record.RangesSupported || m.Record.UseYtDlp)) ||
            m.Record.Status == DownloadStatus.Probing);
        bool canCancel = targets.Any(m => m.Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Pausing or DownloadStatus.Paused or DownloadStatus.Queued or DownloadStatus.Merging);
        bool canDelete = hasAny;
        bool canOpenFile = hasPrimary && !string.IsNullOrWhiteSpace(primary!.Record.FinalPath) && File.Exists(primary.Record.FinalPath);
        bool canRefresh = hasPrimary && pst is DownloadStatus.Failed or DownloadStatus.Paused or DownloadStatus.Cancelled or DownloadStatus.Queued;
        bool canOpenFolder = hasPrimary && (
            canOpenFile ||
            (!string.IsNullOrWhiteSpace(primary!.Record.SaveDir) && Directory.Exists(primary.Record.SaveDir)));

        var (smartQueueId, smartIsRunning, smartCanExecute, smartTooltip) = ResolveSmartQueueAction(targets, primary);
        bool hasCompleted = DownloadManager.Instance.CountCompleted() > 0;
        bool hasActive = DownloadManager.Instance.CountActive() > 0;

        ResumeBtn.IsEnabled = canResume;
        PauseBtn.IsEnabled = canPause;
        bool selectedNonRangeActive = !canPause && targets.Any(m =>
            m.Record.Status == DownloadStatus.Downloading && !m.Record.RangesSupported && !m.Record.UseYtDlp);
        ToolTip.SetTip(PauseBtn, selectedNonRangeActive
            ? "Pause isn't supported because this server does not support resumable (range) downloads."
            : "Pause selected downloads");
        PauseAllBtn.IsEnabled = hasActive;
        CancelBtn.IsEnabled = canCancel;
        DeleteBtn.IsEnabled = canDelete;
        OpenFolderBtn.IsEnabled = canOpenFolder;

        StartQueueBtn.IsEnabled = smartCanExecute;
        StartQueueIcon.Data = smartIsRunning ? QueueStopGeom : QueueStartGeom;
        StartQueueText.Text = smartIsRunning ? "Stop Queue" : "Start Queue";
        if (smartIsRunning)
        {
            StartQueueIcon.Stroke = ThemeManager.StatusWarningBrush;
            StartQueueText.Foreground = ThemeManager.StatusWarningBrush;
        }
        else
        {
            StartQueueIcon.ClearValue(Avalonia.Controls.Shapes.Shape.StrokeProperty);
            StartQueueText.ClearValue(TextBlock.ForegroundProperty);
        }
        ToolTip.SetTip(StartQueueBtn, smartTooltip);

        ClearDoneBtn.IsEnabled = hasCompleted;

        CtxOpenFile.IsEnabled = canOpenFile;
        CtxOpenWith.IsEnabled = canOpenFile;
        bool canOpenProgress = hasPrimary && pst != DownloadStatus.Completed;
        CtxOpenDialog.IsVisible = canOpenProgress;
        CtxOpenDialog.IsEnabled = canOpenProgress;
        CtxResume.IsEnabled = canResume;
        CtxPause.IsEnabled = canPause;
        CtxCancel.IsEnabled = canCancel;
        CtxRedownload.IsEnabled = hasPrimary && pst is not (DownloadStatus.Probing or DownloadStatus.Merging);
        CtxRefreshAddress.IsEnabled = canRefresh;
        CtxQueueMenu.IsEnabled = hasAny;
        CtxMoveFolderMenu.IsEnabled = targets.Any(m => m.Record.Status is not (DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging or DownloadStatus.Pausing));
        CtxOpenFolder.IsEnabled = canOpenFolder;
        CtxCopyUrl.IsEnabled = hasPrimary;
        CtxProperties.IsEnabled = hasPrimary;
        CtxDelete.IsEnabled = canDelete;

        int checkedCount = _rows.Count(r => r.IsSelected);
        UpdateMultiSelectVisualState(checkedCount);
        bool showFloatBar = hasAny && DownloadManager.Instance.Settings.ShowFloatingSelectionBar;
        FloatingSelectionBar.BackdropEffect = showFloatBar ? FloatingBarBlur : null;
        FloatingSelectionBar.IsVisible = showFloatBar;
        if (showFloatBar)
        {
            FloatResumeBtn.IsEnabled = canResume;
            FloatPauseBtn.IsEnabled = canPause;
            FloatCancelBtn.IsEnabled = canCancel;
            FloatDeleteBtn.IsEnabled = canDelete;
            ToolTip.SetTip(FloatPauseBtn, selectedNonRangeActive
                ? "Pause isn't supported because this server does not support resumable (range) downloads."
                : "Pause selected downloads");
        }
        double targetBottomPad = showFloatBar ? 58 : 0;
        if (Math.Abs(DownloadsList.Padding.Bottom - targetBottomPad) > 0.5)
            DownloadsList.Padding = new Thickness(0, 0, 0, targetBottomPad);
    }

    private string? GetSelectedSidebarQueueId()
    {
        if (_activeFilter.StartsWith("Queue:", StringComparison.Ordinal))
            return _activeFilter["Queue:".Length..];
        return null;
    }

    private void ResumeAndShowDialog(string id)
    {
        DownloadManager.Instance.StartOrResume(id);
        OpenDownloadVisualizerIfEnabled(id);
    }

    private void RedownloadAndShowDialog(string id)
    {
        DownloadManager.Instance.Redownload(id);
        OpenDownloadVisualizerIfEnabled(id);
    }

    private async void OpenFilePropertiesDialog(string id)
    {
        var dlg = new FilePropertiesDialog(id);
        await dlg.ShowDialog(this);
        RebuildFilteredRows();
    }

    private void OnFooterLimitClick(object? sender, RoutedEventArgs e)
    {
        var s = DownloadManager.Instance.Settings;
        DownloadManager.Instance.SetGlobalSpeedLimit(!s.SpeedLimitEnabled, s.SpeedLimitKBps);
        UpdateFooter(DownloadManager.Instance.GetSnapshot());
    }

    private void OnRefreshAddressClick(object? sender, RoutedEventArgs e)
    {
        string? id = GetPrimaryTargetId();
        if (string.IsNullOrEmpty(id)) return;
        OpenRefreshAddressDialog(id);
    }

    public void OpenRefreshAddressDialog(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        var item = DownloadManager.Instance.GetById(id);
        if (item == null) return;

        if (_activeRefreshDialog != null)
        {
            try { _activeRefreshDialog.Close(); } catch { }
            _activeRefreshDialog = null;
        }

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
                    ResumeAndShowDialog(result.DownloadId);
                }
            });

        _activeRefreshDialog = dlg;
        dlg.Closed += (_, _) =>
        {
            if (_activeRefreshDialog == dlg)
                _activeRefreshDialog = null;
        };

        dlg.Show();
    }

    private (string? QueueId, bool IsRunning, bool CanExecute, string Tooltip) ResolveSmartQueueAction(
        List<ManagedDownload> selectedTargets,
        ManagedDownload? primary)
    {
        // 1. If viewing a specific Queue in the sidebar, always target that queue
        string? targetQid = GetSelectedSidebarQueueId();

        // 2. Otherwise, if download(s) are selected/checked, target the selected download's queue
        if (string.IsNullOrWhiteSpace(targetQid))
        {
            var runningSelected = selectedTargets.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m.Record.QueueId) &&
                DownloadManager.Instance.IsQueueRunning(m.Record.QueueId));

            if (runningSelected != null)
                targetQid = runningSelected.Record.QueueId;
            else if (primary != null && !string.IsNullOrWhiteSpace(primary.Record.QueueId))
                targetQid = primary.Record.QueueId;
            else
                targetQid = selectedTargets.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Record.QueueId))?.Record.QueueId;
        }

        if (!string.IsNullOrWhiteSpace(targetQid))
        {
            string qName = DownloadManager.Instance.GetQueueName(targetQid);
            bool running = DownloadManager.Instance.IsQueueRunning(targetQid);
            if (running)
                return (targetQid, true, true, $"Stop {qName}");

            bool hasPending = DownloadManager.Instance.CountQueued(targetQid) > 0;
            return (targetQid, false, hasPending, hasPending ? $"Start {qName}" : $"{qName} has no pending downloads");
        }

        // 3. Global fallback when no sidebar queue or download row is selected
        bool anyRunning = DownloadManager.Instance.IsQueueRunning(null);
        if (anyRunning)
            return (null, true, true, "Stop all running queues");

        bool anyPending = DownloadManager.Instance.CountQueued(null) > 0;
        return (null, false, anyPending, anyPending ? "Start queues" : "No pending downloads in queues");
    }

    private void OnStartQueueClick(object? sender, RoutedEventArgs e)
    {
        var targetIds = GetTargetDownloadIds();
        var targets = targetIds
            .Select(id => DownloadManager.Instance.GetById(id))
            .Where(m => m != null)
            .Cast<ManagedDownload>()
            .ToList();
        var primary = GetPrimaryTargetId() is string pid ? DownloadManager.Instance.GetById(pid) : targets.FirstOrDefault();

        var (qid, isRunning, canExecute, _) = ResolveSmartQueueAction(targets, primary);
        if (!canExecute) return;

        if (isRunning)
            DownloadManager.Instance.StopQueue(qid);
        else
            DownloadManager.Instance.StartQueue(qid);

        UpdateActionButtonStates();
    }

    private async void OpenSchedulerDialog(string? focusQueueId = null)
    {
        var dlg = new SchedulerDialog(focusQueueId ?? GetSelectedSidebarQueueId());
        await dlg.ShowDialog(this);
        RebuildQueuesSidebar();
        RebuildFilteredRows();
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        RebuildQueuesSidebar();
        RebuildFilteredRows();
        UpdateActionButtonStates();
        SyncUiTimerState();

        ApplyAutoUpdateNotification(AutoUpdateScheduler.Instance.CurrentNotification);

        if (_startupRequest != null)
            HandleIpcRequest(_startupRequest);
    }

    private async void OnClearCompletedClick(object? sender, RoutedEventArgs e)
    {
        int count = DownloadManager.Instance.CountCompleted();
        if (count == 0) return;

        var settings = DownloadManager.Instance.Settings;
        if (settings.SkipClearCompletedConfirm)
        {
            DownloadManager.Instance.ClearCompleted(settings.ClearCompletedAlsoDeleteFiles);
            return;
        }

        var dlg = new ClearCompletedDialog(count, settings.ClearCompletedAlsoDeleteFiles);
        var choice = await dlg.ShowDialog<ClearCompletedChoice?>(this);
        if (choice == null || !choice.Confirmed) return;

        if (choice.DontAskAgain)
        {
            settings.SkipRemoveConfirm = true;
            settings.RemoveAlsoDeleteFiles = choice.DeleteFiles;
            settings.SkipClearCompletedConfirm = true;
            settings.ClearCompletedAlsoDeleteFiles = choice.DeleteFiles;
            AppSettings.Save(settings);
        }

        DownloadManager.Instance.ClearCompleted(choice.DeleteFiles, choice.PermanentDelete);
    }

    private void HandleIpcRequest(IpcRequest req)
    {
        if (string.Equals(req.Action, "quit", StringComparison.OrdinalIgnoreCase))
        {
            if (Application.Current is App app)
                app.RequestFullExit();
            else
                PerformTrueShutdownAndClose();
            return;
        }

        if (string.Equals(req.Action, "batch_add", StringComparison.OrdinalIgnoreCase) &&
            req.Urls is { Count: > 0 })
        {
            OpenBatchCaptureDialog(req);
            return;
        }

        if (string.Equals(req.Action, "add", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(req.Url))
        {
            if (_activeRefreshDialog != null)
            {
                _activeRefreshDialog.OfferCapturedRequest(req);
                return;
            }

            if (req.AutoStart)
            {
                var headers = new DownloadHeaders
                {
                    Referer = req.Referer,
                    Cookie = req.Cookie,
                    UserAgent = req.UserAgent,
                    CustomHeaders = req.CustomHeaders
                };
                string saveDir = DownloadManager.NormalizeSafeLocalDirectory(
                    req.SaveDir,
                    DownloadManager.Instance.Settings.DefaultSaveDir);

                var item = DownloadManager.Instance.AddDownload(
                    req.Url!,
                    saveDir,
                    req.FileName ?? string.Empty,
                    DownloadManager.Instance.Settings.DefaultConnections,
                    headers,
                    startImmediately: true,
                    pageUrl: req.PageUrl ?? req.Referer,
                    useYtDlpOverride: req.UseYtDlp,
                    ytDlpQuality: req.Quality,
                    handoffId: req.HandoffId);

                OpenDownloadVisualizerIfEnabled(item.Record.Id, bringToFront: true);
            }
            else
            {
                OpenCaptureDialog(req);
            }
            return;
        }

        RestoreFromTray();
    }

    public void OpenBatchCaptureDialog(IpcRequest? prefill)
    {
        bool fromExternal = prefill != null;
        var win = new BatchCaptureDialog(prefill);
        if (!fromExternal && IsVisible && IsActive && WindowState != WindowState.Minimized)
        {
            win.Show(this);
        }
        else
        {
            win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            win.ShowInTaskbar = true;
            win.Show();
            WindowForegroundHelper.BringToFront(win);
        }
    }

    public void OpenCaptureDialog(IpcRequest? prefill)
    {
        bool fromExternal = prefill != null;
        var win = new CaptureWindow(
            prefill,
            onStarted: id => OpenDownloadVisualizerIfEnabled(id, bringToFront: true),
            onShowCompletedFile: path =>
            {
                long sz = File.Exists(path) ? new FileInfo(path).Length : 0;
                var dlg = new DownloadCompleteDialog(path, sz);
                dlg.Show();
                WindowForegroundHelper.BringToFront(dlg);
            });

        // Only parent to MainWindow when the user manually clicked "Add URL" inside an already-focused MainWindow.
        // When triggered from Chrome/Edge extension (or while MainWindow is behind the browser), show independently
        // and lift cleanly to the foreground above the browser.
        if (!fromExternal && IsVisible && IsActive && WindowState != WindowState.Minimized)
        {
            win.Show(this);
        }
        else
        {
            if (win.WindowStartupLocation != WindowStartupLocation.Manual)
                win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            win.ShowInTaskbar = true;
            win.Show();
            WindowForegroundHelper.BringToFront(win);
        }
    }

    public void OpenDownloadVisualizerIfEnabled(string id, bool bringToFront = false)
    {
        if (!DownloadManager.Instance.Settings.ShowDownloadProgressDialog)
            return;

        OpenDownloadVisualizer(id, bringToFront);
    }

    private void OnBackgroundDownloadCompleted(ManagedDownload item)
    {
        _hiddenDialogPositions.Remove(item.Record.Id);
        if (_hiddenDialogIds.RemoveAll(x => string.Equals(x, item.Record.Id, StringComparison.OrdinalIgnoreCase)) > 0)
            (Application.Current as App)?.RefreshTrayMenu();

        // When a DownloadWindow is open for this item, it owns showing DownloadCompleteDialog & power actions.
        if (_openDialogs.ContainsKey(item.Record.Id))
            return;

        if (!DownloadManager.Instance.Settings.ShowDownloadCompleteDialog)
            return;

        string path = !string.IsNullOrWhiteSpace(item.Record.FinalPath)
            ? item.Record.FinalPath
            : Path.Combine(item.Record.SaveDir, item.Record.ResolvedFileName);
        var dlg = new DownloadCompleteDialog(path, item.Record.DownloadedBytes);
        dlg.Show();
        WindowForegroundHelper.BringToFront(dlg);
    }

    public void HideDownloadDialogToTray(string id)
    {
        if (_openDialogs.TryGetValue(id, out var win))
        {
            if (win.WindowState == WindowState.Normal)
                _hiddenDialogPositions[id] = win.Position;
            win.Close();
        }
        if (!_hiddenDialogIds.Contains(id, StringComparer.OrdinalIgnoreCase))
        {
            _hiddenDialogIds.Add(id);
        }
        (Application.Current as App)?.RefreshTrayMenu();
    }

    public IReadOnlyList<(string Id, string Label)> GetHiddenDownloadDialogs()
    {
        var result = new List<(string Id, string Label)>();

        for (int i = _hiddenDialogIds.Count - 1; i >= 0; i--)
        {
            string id = _hiddenDialogIds[i];
            var item = DownloadManager.Instance.GetById(id);
            if (item == null || item.Record.Status is DownloadStatus.Completed or DownloadStatus.Cancelled)
            {
                _hiddenDialogIds.RemoveAt(i);
                _hiddenDialogPositions.Remove(id);
            }
        }

        foreach (string id in _hiddenDialogIds)
        {
            var item = DownloadManager.Instance.GetById(id);
            if (item == null) continue;
            string name = item.DisplayName;
            if (name.Length > 14) name = name[..12].TrimEnd() + "...";
            string label = item.Record.TotalBytes > 0
                ? $"{name} · {(int)Math.Clamp(item.EffectiveProgressPercent, 0, 100)}%"
                : name;
            result.Add((id, label));
        }

        return result;
    }

    public void RestoreHiddenDownloadDialog(string id)
    {
        _hiddenDialogIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        (Application.Current as App)?.RefreshTrayMenu();
        OpenDownloadVisualizer(id, bringToFront: true, restoreSavedPosition: true);
    }

    public void RestoreAllHiddenDownloadDialogs()
    {
        var ids = _hiddenDialogIds.ToList();
        _hiddenDialogIds.Clear();
        (Application.Current as App)?.RefreshTrayMenu();
        foreach (string id in ids)
        {
            if (DownloadManager.Instance.GetById(id) != null)
                OpenDownloadVisualizer(id, bringToFront: true, restoreSavedPosition: true);
        }
    }

    public void OpenDownloadVisualizer(string id) => OpenDownloadVisualizer(id, bringToFront: false, restoreSavedPosition: false);

    public void OpenDownloadVisualizer(string id, bool bringToFront, bool restoreSavedPosition = false)
    {
        if (_hiddenDialogIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)) > 0)
            (Application.Current as App)?.RefreshTrayMenu();

        if (_openDialogs.TryGetValue(id, out var existing))
        {
            _hiddenDialogPositions.Remove(id);
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            if (bringToFront)
                WindowForegroundHelper.BringToFront(existing);
            else
                existing.Activate();
            return;
        }

        var item = DownloadManager.Instance.GetById(id);
        if (item == null)
        {
            _hiddenDialogPositions.Remove(id);
            return;
        }

        var win = new DownloadWindow(id, OpenRefreshAddressDialog, HideDownloadDialogToTray);
        if (restoreSavedPosition && _hiddenDialogPositions.TryGetValue(id, out var savedPos))
        {
            _hiddenDialogPositions.Remove(id);
            WindowForegroundHelper.TryRestoreWindowPosition(win, savedPos.X, savedPos.Y);
        }
        else
        {
            _hiddenDialogPositions.Remove(id);
            var sPos = DownloadManager.Instance.Settings;
            if (sPos.DownloadWindowX.HasValue && sPos.DownloadWindowY.HasValue)
            {
                int cascade = (_openDialogs.Count % 6) * 26;
                WindowForegroundHelper.TryRestoreWindowPosition(win, sPos.DownloadWindowX, sPos.DownloadWindowY, cascade);
            }
            else if (win.WindowStartupLocation != WindowStartupLocation.Manual)
            {
                win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
        }
        _openDialogs[id] = win;
        win.Closed += (_, _) => _openDialogs.Remove(id);
        win.Show();
        if (bringToFront)
            WindowForegroundHelper.BringToFront(win);
    }

    private void OnNavClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked) return;
        _activeFilter = clicked.Tag?.ToString() ?? "Unfinished";
        SyncActiveNavHighlights();
        RebuildFilteredRows();
    }

    private void OnListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DownloadsList.SelectedItem is not DownloadRowViewModel row) return;
        var item = DownloadManager.Instance.GetById(row.Id);
        if (item == null) return;

        if (item.Record.Status == DownloadStatus.Completed)
            OpenFileForItem(item);
        else
            OpenDownloadVisualizer(item.Record.Id);
    }

    private async void OnCopyUrlClick(object? sender, RoutedEventArgs e)
    {
        string? id = GetPrimaryTargetId();
        if (string.IsNullOrEmpty(id)) return;
        var item = DownloadManager.Instance.GetById(id);
        if (item == null) return;

        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip != null)
                await clip.SetTextAsync(item.Record.Url);
        }
        catch { }
    }

    private async void OnRemoveSelectedClick(object? sender, RoutedEventArgs e)
    {
        var ids = GetTargetDownloadIds();
        if (ids.Count == 0) return;

        var items = ids
            .Select(id => DownloadManager.Instance.GetById(id))
            .Where(m => m != null)
            .Cast<ManagedDownload>()
            .ToList();
        if (items.Count == 0) return;

        bool anyFileOnDisk = items.Any(m => !string.IsNullOrWhiteSpace(m.Record.FinalPath) && File.Exists(m.Record.FinalPath));
        var settings = DownloadManager.Instance.Settings;

        bool deleteFiles = settings.RemoveAlsoDeleteFiles;
        bool permanentDelete = false;
        if (!settings.SkipRemoveConfirm)
        {
            var dlg = new DeleteDownloadDialog(items[0].DisplayName, items.Count, anyFileOnDisk, settings.RemoveAlsoDeleteFiles);
            var choice = await dlg.ShowDialog<DeleteDownloadChoice?>(this);
            if (choice == null || !choice.Confirmed) return;

            deleteFiles = choice.DeleteFiles;
            permanentDelete = choice.PermanentDelete;
            if (choice.DontAskAgain)
            {
                settings.SkipRemoveConfirm = true;
                settings.RemoveAlsoDeleteFiles = choice.DeleteFiles;
                settings.SkipClearCompletedConfirm = true;
                settings.ClearCompletedAlsoDeleteFiles = choice.DeleteFiles;
                AppSettings.Save(settings);
            }
        }

        foreach (var item in items)
            DownloadManager.Instance.Delete(item.Record.Id, deleteFileFromDisk: deleteFiles, permanentDelete: permanentDelete);
    }

    private async void OnSpeedTestClick(object? sender, RoutedEventArgs e)
    {
        if (_speedTestCts != null)
        {
            try { _speedTestCts.Cancel(); } catch { }
            return;
        }

        var cts = new CancellationTokenSource();
        _speedTestCts = cts;
        SpeedTestText.Text = "Stop Test";
        SpeedTestResultText.IsVisible = true;
        SpeedTestResultText.Foreground = ThemeManager.StatusActiveBrush;
        SpeedTestResultText.Text = "Testing download...";

        try
        {
            var res = await SpeedTestRunner.RunAsync(
                status => Dispatcher.UIThread.Post(() =>
                {
                    SpeedTestResultText.IsVisible = true;
                    SpeedTestResultText.Text = status;
                }),
                cts.Token);

            if (res.Success)
            {
                string upPart = res.UploadMbps.HasValue ? $"↑ {res.UploadMbps.Value:F1} Mbps" : "↑ N/A";
                SpeedTestResultText.Foreground = ThemeManager.StatusCompletedBrush;
                SpeedTestResultText.Text = $"↓ {res.DownloadMbps:F1} Mbps   {upPart}";
                SpeedTestResultText.IsVisible = true;
            }
            else if (string.Equals(res.Error, "Cancelled", StringComparison.Ordinal))
            {
                SpeedTestResultText.Text = string.Empty;
                SpeedTestResultText.IsVisible = false;
            }
            else
            {
                SpeedTestResultText.Foreground = ThemeManager.StatusErrorBrush;
                SpeedTestResultText.Text = "Test failed";
                SpeedTestResultText.IsVisible = true;
            }
        }
        finally
        {
            SpeedTestText.Text = "Speed Test";
            if (_speedTestCts == cts) _speedTestCts = null;
            cts.Dispose();
        }
    }

    private void OpenSelectedFile()
    {
        string? id = GetPrimaryTargetId();
        if (string.IsNullOrEmpty(id)) return;
        var item = DownloadManager.Instance.GetById(id);
        if (item != null) OpenFileForItem(item);
    }

    private void OpenSelectedFileWith()
    {
        string? id = GetPrimaryTargetId();
        if (string.IsNullOrEmpty(id)) return;
        var item = DownloadManager.Instance.GetById(id);
        string? path = item?.Record.FinalPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        ShellFileHelper.TryShowOpenWithDialog(path);
    }

    private static void OpenFileForItem(ManagedDownload item)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(item.Record.FinalPath) && File.Exists(item.Record.FinalPath))
            {
                Process.Start(new ProcessStartInfo(item.Record.FinalPath) { UseShellExecute = true });
            }
            else
            {
                OpenFolderForItem(item);
            }
        }
        catch
        {
            OpenFolderForItem(item);
        }
    }

    private void OpenSelectedFolder()
    {
        string? id = GetPrimaryTargetId();
        if (string.IsNullOrEmpty(id)) return;
        var item = DownloadManager.Instance.GetById(id);
        if (item != null) OpenFolderForItem(item);
    }

    private static void OpenFolderForItem(ManagedDownload item)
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

    // ---------- Filtering, Sorting & Live Refresh ----------

    private bool MatchesFilter(ManagedDownload item, string query)
    {
        var rec = item.Record;
        bool tabMatch;

        // Queues only show unfinished items — finished downloads move automatically to Completed
        if (_activeFilter.StartsWith("Folder:", StringComparison.Ordinal))
        {
            string fId = _activeFilter["Folder:".Length..];
            var folder = DownloadManager.Instance.Settings.CustomFolders?
                .FirstOrDefault(f => string.Equals(f.Id, fId, StringComparison.OrdinalIgnoreCase));
            tabMatch = folder != null && AppSettings.PathsEqual(rec.SaveDir, folder.Path);
        }
        else if (_activeFilter.StartsWith("Queue:", StringComparison.Ordinal))
        {
            string targetQid = _activeFilter["Queue:".Length..];
            tabMatch = rec.Status is not (DownloadStatus.Completed or DownloadStatus.Cancelled) &&
                       string.Equals(rec.QueueId, targetQid, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            tabMatch = _activeFilter switch
            {
                "Unfinished" => rec.Status is not (DownloadStatus.Completed or DownloadStatus.Cancelled),
                "Completed" => rec.Status == DownloadStatus.Completed,
                "Cancelled" => rec.Status == DownloadStatus.Cancelled,
                "All" => true,
                _ => string.Equals(rec.Category, _activeFilter, StringComparison.OrdinalIgnoreCase)
            };
        }

        if (!tabMatch) return false;
        if (string.IsNullOrWhiteSpace(query)) return true;

        return item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               rec.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               DownloadManager.Instance.GetQueueName(rec.QueueId).Contains(query, StringComparison.OrdinalIgnoreCase) ||
               rec.Url.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private List<ManagedDownload> ApplySort(List<ManagedDownload> items)
    {
        Comparison<ManagedDownload> cmp = _sortColumn switch
        {
            "Name" => (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName),
            "Size" => (a, b) =>
            {
                long sa = a.Record.TotalBytes > 0 ? a.Record.TotalBytes : a.Record.DownloadedBytes;
                long sb = b.Record.TotalBytes > 0 ? b.Record.TotalBytes : b.Record.DownloadedBytes;
                return sa.CompareTo(sb);
            },
            "Progress" => (a, b) => a.EffectiveProgressPercent.CompareTo(b.EffectiveProgressPercent),
            "Status" => (a, b) => a.Record.Status.CompareTo(b.Record.Status),
            "Speed" => (a, b) => a.SpeedBytesPerSec.CompareTo(b.SpeedBytesPerSec),
            "Eta" => (a, b) => a.EffectiveEtaSeconds.CompareTo(b.EffectiveEtaSeconds),
            "Queue" => (a, b) => StringComparer.OrdinalIgnoreCase.Compare(
                DownloadManager.Instance.GetQueueName(a.Record.QueueId),
                DownloadManager.Instance.GetQueueName(b.Record.QueueId)),
            "Category" => (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Record.Category, b.Record.Category),
            "SaveDir" => (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Record.SaveDir, b.Record.SaveDir),
            "Url" => (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Record.Url, b.Record.Url),
            _ => (a, b) => a.Record.AddedUtc.CompareTo(b.Record.AddedUtc)
        };

        items.Sort((a, b) =>
        {
            int res = cmp(a, b);
            if (res == 0) res = a.Record.AddedUtc.CompareTo(b.Record.AddedUtc);
            return _sortAscending ? res : -res;
        });

        return items;
    }

    private void RebuildFilteredRows()
    {
        string? selectedId = (DownloadsList.SelectedItem as DownloadRowViewModel)?.Id;
        string query = SearchBox.Text?.Trim() ?? string.Empty;
        var all = DownloadManager.Instance.GetSnapshot();
        var filtered = ApplySort(all.Where(i => MatchesFilter(i, query)).ToList());

        var desiredIds = new HashSet<string>(filtered.Select(i => i.Record.Id), StringComparer.OrdinalIgnoreCase);

        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(_rows[i].Id))
            {
                _rows[i].SelectionToggled -= OnRowSelectionToggled;
                _rowById.Remove(_rows[i].Id);
                _rows.RemoveAt(i);
            }
        }

        // O(n) index-tracked reconciliation (eliminates quadratic _rows.IndexOf scans on large histories)
        var indexById = new Dictionary<string, int>(_rows.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _rows.Count; i++)
            indexById[_rows[i].Id] = i;

        for (int targetIdx = 0; targetIdx < filtered.Count; targetIdx++)
        {
            var item = filtered[targetIdx];
            string itemId = item.Record.Id;
            if (_rowById.TryGetValue(itemId, out var existing))
            {
                existing.UpdateFrom(item);
                if (indexById.TryGetValue(itemId, out int curIdx) && curIdx != targetIdx)
                {
                    _rows.Move(curIdx, targetIdx);
                    int lo = Math.Min(curIdx, targetIdx);
                    int hi = Math.Max(curIdx, targetIdx);
                    for (int k = lo; k <= hi; k++)
                        indexById[_rows[k].Id] = k;
                }
            }
            else
            {
                var vm = new DownloadRowViewModel(item, _colLayout);
                vm.SelectionToggled += OnRowSelectionToggled;
                _rowById[vm.Id] = vm;
                _rows.Insert(targetIdx, vm);
                for (int k = targetIdx; k < _rows.Count; k++)
                    indexById[_rows[k].Id] = k;
            }
        }

        if (selectedId != null && _rowById.TryGetValue(selectedId, out var selRow))
            DownloadsList.SelectedItem = selRow;

        EmptyState.IsVisible = _rows.Count == 0;
        if (EmptyState.IsVisible)
        {
            if (_activeFilter == "Completed")
            {
                EmptyTitleText.Text = "No finished transfers";
                EmptySubText.Text = "Finished downloads will appear here automatically.";
            }
            else if (_activeFilter == "Cancelled")
            {
                EmptyTitleText.Text = "No cancelled downloads";
                EmptySubText.Text = "Cancelled links are kept here without using disk space so you can refresh and resume later.";
            }
            else if (_activeFilter == "Unfinished" || _activeFilter.StartsWith("Queue:", StringComparison.Ordinal))
            {
                EmptyTitleText.Text = "No unfinished transfers";
                EmptySubText.Text = "Click Add URL or check the Finished tab for completed files.";
            }
            else
            {
                EmptyTitleText.Text = "No transfers";
                EmptySubText.Text = "Click Add URL or capture a link from your browser to begin.";
            }
        }

        SyncSelectAllCheckbox();
        UpdateSidebarCounts(all);
        UpdateFooter(all);
        UpdateActionButtonStates();
        SyncUiTimerState();
    }

    private void SyncUiTimerState()
    {
        if (_shutdownCompleted)
        {
            if (_uiTimer.IsEnabled) _uiTimer.Stop();
            return;
        }

        bool hasActive = DownloadManager.Instance.HasActiveTransfers();
        if (hasActive)
        {
            MemoryTrimHelper.CancelDeferredIdleTrim();
            if (!_uiTimer.IsEnabled) _uiTimer.Start();
        }
        else
        {
            if (_uiTimer.IsEnabled) _uiTimer.Stop();
        }
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        // Presentation-only tick: DownloadManager._metricsTimer is the single owner of RefreshLiveMetrics().
        var all = DownloadManager.Instance.GetSnapshot();

        if (IsVisible && WindowState != WindowState.Minimized)
        {
            foreach (var item in all)
            {
                if (_rowById.TryGetValue(item.Record.Id, out var vm))
                    vm.UpdateFrom(item);
            }
            UpdateSidebarCounts(all);
            UpdateActionButtonStates();
        }

        UpdateFooter(all);

        if (!DownloadManager.Instance.HasActiveTransfers())
        {
            _uiTimer.Stop();
            if (_isHiddenToTray)
            {
                MemoryTrimHelper.RequestTrim(delayMs: 500, trimWorkingSet: true, shouldTrimWorkingSet: IsHiddenAndIdle);
                MemoryTrimHelper.ScheduleDeferredIdleTrim(TimeSpan.FromSeconds(35), IsHiddenAndIdle);
            }
            else
            {
                MemoryTrimHelper.RequestTrim(delayMs: 500, trimWorkingSet: false);
            }
        }
    }

    private void UpdateFooter(List<ManagedDownload> all)
    {
        int active = 0;
        int queued = 0;
        int paused = 0;
        int completed = 0;
        double totalSpeed = 0;
        long activeDoneBytes = 0;
        long activeTotalBytes = 0;
        ManagedDownload? singleActive = null;

        foreach (var item in all)
        {
            var st = item.Record.Status;
            if (st is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging)
            {
                active++;
                singleActive = item;
                totalSpeed += item.SpeedBytesPerSec;
                if (item.Record.TotalBytes > 0)
                {
                    activeDoneBytes += Math.Clamp(item.Record.DownloadedBytes, 0, item.Record.TotalBytes);
                    activeTotalBytes += item.Record.TotalBytes;
                }
            }
            else if (st == DownloadStatus.Queued)
            {
                queued++;
            }
            else if (st is DownloadStatus.Paused or DownloadStatus.Pausing)
            {
                paused++;
            }
            else if (st == DownloadStatus.Completed)
            {
                completed++;
            }
        }

        foreach (var kv in _customFolderCountLabels)
        {
            int c = all.Count(i => AppSettings.PathsEqual(i.Record.SaveDir, kv.Value.Path));
            kv.Value.Label.Text = c.ToString();
        }

        int selectedCount = GetTargetDownloadIds().Count;
        string selPrefix = selectedCount > 0 ? $"{selectedCount} selected   •   " : string.Empty;
        string pausedPart = paused > 0 ? $"   •   {paused} paused" : string.Empty;
        FooterLeftText.Text = $"{selPrefix}{all.Count} items   •   {active} active   •   {queued} queued{pausedPart}   •   {completed} completed";
        FooterRightText.Text = $"{DownloadRowViewModel.FormatSize(totalSpeed)}/s";

        var s = DownloadManager.Instance.Settings;
        FooterLimitBtn.Content = s.SpeedLimitEnabled ? $"Limit: {s.SpeedLimitKBps} KB/s" : "Limit: Off";
        FooterLimitBtn.Foreground = s.SpeedLimitEnabled
            ? ThemeManager.StatusWarningBrush
            : ThemeManager.StatusMutedBrush;

        IntPtr hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (active > 0 && activeTotalBytes > 0)
        {
            TaskbarProgressHelper.SetProgress(hwnd, (ulong)activeDoneBytes, (ulong)activeTotalBytes, TaskbarProgressHelper.TBPF_NORMAL);
        }
        else if (active > 0)
        {
            TaskbarProgressHelper.SetProgress(hwnd, 0, 0, TaskbarProgressHelper.TBPF_INDETERMINATE);
        }
        else
        {
            TaskbarProgressHelper.Clear(hwnd);
        }

        if (Application.Current is App app)
        {
            string appTitle = AppVersionInfo.IsPreRelease ? $"RiftDM {AppVersionInfo.DisplayVersionWithV}" : "RiftDM";
            int singlePct = (active == 1 && singleActive != null && singleActive.Record.TotalBytes > 0)
                ? (int)Math.Clamp(singleActive.EffectiveProgressPercent, 0, 100)
                : -1;
            int aggPct = (active > 0 && activeTotalBytes > 0)
                ? (int)Math.Clamp((double)activeDoneBytes / activeTotalBytes * 100.0, 0, 100)
                : 0;
            string tip = BrowserHandoffTracker.BuildSafeTrayTooltip(
                appTitle,
                active,
                singleActive?.DisplayName,
                singlePct,
                aggPct,
                activeTotalBytes > 0,
                $"{DownloadRowViewModel.FormatSize(totalSpeed)}/s");
            app.UpdateTrayTooltip(tip);
        }
    }
}
