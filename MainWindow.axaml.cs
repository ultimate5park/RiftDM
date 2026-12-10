using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluxDM.Engine;
using FluxDM.Models;

namespace FluxDM;

public partial class MainWindow : Window
{
    private readonly ColumnLayoutState _colLayout = new();
    private readonly ObservableCollection<DownloadRowViewModel> _rows = new();
    private readonly Dictionary<string, DownloadRowViewModel> _rowById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DownloadWindow> _openDialogs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Button> _staticNavButtons = new();
    private readonly List<Button> _railFilterButtons = new();
    private readonly List<Button> _queueNavButtons = new();
    private readonly Dictionary<string, (Button Btn, string BaseLabel)> _sortHeaders = new(StringComparer.OrdinalIgnoreCase);

    private readonly DispatcherTimer _uiTimer;
    private readonly SingleInstanceIpc _ipc = new();
    private readonly IpcRequest? _startupRequest;
    private readonly Action? _requestFullExit;

    private string _activeFilter = "All";
    private string _sortColumn = "DateAdded";
    private bool _sortAscending = false;
    private bool _sidebarExpanded = false;
    private RefreshAddressDialog? _activeRefreshDialog;
    private bool _allowTrueClose;
    private bool _shutdownCompleted;

    public MainWindow() : this(null, null) { }

    public MainWindow(IpcRequest? startupRequest, Action? requestFullExit)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);
        _startupRequest = startupRequest;
        _requestFullExit = requestFullExit;

        _colLayout.LoadFrom(DownloadManager.Instance.Settings);
        HeaderBar.DataContext = _colLayout;

        WireColumnResizeThumbs();
        WireColumnContextMenu();
        WireSortHeaders();
        WireSidebarControls();

        DownloadsList.ItemsSource = _rows;
        DownloadsList.SelectionChanged += (_, _) => UpdateActionButtonStates();
        RowContextMenu.Opening += OnRowContextMenuOpening;

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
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
        ResumeBtn.Click += (_, _) => RunOnSelected(ResumeAndShowDialog);
        PauseBtn.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Pause(id));
        PauseAllBtn.Click += (_, _) => DownloadManager.Instance.PauseAll();
        CancelBtn.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Cancel(id));
        DeleteBtn.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Delete(id, deleteFileFromDisk: false));
        StartQueueBtn.Click += OnStartQueueClick;
        SchedulerBtn.Click += (_, _) => OpenSchedulerDialog();
        SidebarAddQueueBtn.Click += (_, _) => OpenSchedulerDialog();
        OpenFolderBtn.Click += (_, _) => OpenSelectedFolder();
        ClearDoneBtn.Click += OnClearCompletedClick;

        DownloadsList.DoubleTapped += OnListDoubleTapped;

        CtxOpenDialog.Click += (_, _) => RunOnSelected(OpenDownloadVisualizer);
        CtxResume.Click += (_, _) => RunOnSelected(ResumeAndShowDialog);
        CtxPause.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Pause(id));
        CtxCancel.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Cancel(id));
        CtxRedownload.Click += (_, _) => RunOnSelected(RedownloadAndShowDialog);
        CtxRefreshAddress.Click += OnRefreshAddressClick;
        CtxOpenFolder.Click += (_, _) => OpenSelectedFolder();
        CtxCopyUrl.Click += OnCopyUrlClick;
        CtxProperties.Click += (_, _) => RunOnSelected(OpenFilePropertiesDialog);
        FooterLimitBtn.Click += OnFooterLimitClick;
        CtxDelete.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Delete(id, deleteFileFromDisk: false));
        CtxDeleteWithFile.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Delete(id, deleteFileFromDisk: true));

        DownloadManager.Instance.ListChanged += () => Dispatcher.UIThread.Post(RebuildFilteredRows);
        DownloadManager.Instance.QueuesChanged += () => Dispatcher.UIThread.Post(RebuildQueuesSidebar);
        ThemeManager.ThemeChanged += () => Dispatcher.UIThread.Post(() => { RebuildFilteredRows(); UpdateFooter(DownloadManager.Instance.GetSnapshot()); });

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
            NavAll, NavActive, NavQueued, NavCompleted,
            NavVideo, NavCompressed, NavPrograms, NavDocuments, NavMusic, NavOther
        });

        _railFilterButtons.AddRange(new[]
        {
            RailAll, RailActive, RailQueued, RailCompleted
        });

        foreach (var btn in _staticNavButtons)
            btn.Click += OnNavClick;

        foreach (var btn in _railFilterButtons)
            btn.Click += OnNavClick;

        SidebarToggleBtn.Click += (_, _) => ToggleSidebar();
        RailSchedulerBtn.Click += (_, _) => OpenSchedulerDialog();
        RailSettingsBtn.Click += (_, _) => OpenSettingsDialog();
        ExpandedSettingsBtn.Click += (_, _) => OpenSettingsDialog();

        SecDownloadsToggle.Click += (_, _) => ToggleSection(SecDownloadsPanel, SecDownloadsChevron);
        SecCategoriesToggle.Click += (_, _) => ToggleSection(SecCategoriesPanel, SecCategoriesChevron);
        SecQueuesToggle.Click += (_, _) => ToggleSection(SecQueuesPanel, SecQueuesChevron);

        ApplySidebarState();
    }

    private void ToggleSidebar()
    {
        _sidebarExpanded = !_sidebarExpanded;
        ApplySidebarState();
    }

    private void ApplySidebarState()
    {
        SidebarHost.Width = _sidebarExpanded ? 186 : 44;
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
        foreach (var btn in _staticNavButtons.Concat(_queueNavButtons))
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

    public void HideToTray()
    {
        ShowInTaskbar = false;
        Hide();
    }

    public void RestoreFromTray()
    {
        if (Application.Current is App app)
            app.EnsureMainWindowAttached();
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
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

        _uiTimer.Stop();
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

    public async void OpenSettingsDialog()
    {
        var dlg = new SettingsDialog();
        await dlg.ShowDialog(this);
        RebuildFilteredRows();
    }

    private void WireSortHeaders()
    {
        (string Key, Button Btn, string Label)[] defs =
        {
            ("Name",      SortNameBtn,      "File Name"),
            ("Size",      SortSizeBtn,      "Size"),
            ("Progress",  SortProgressBtn,  "Progress"),
            ("Status",    SortStatusBtn,    "Status"),
            ("Speed",     SortSpeedBtn,     "Transfer Rate"),
            ("Eta",       SortEtaBtn,       "Time Left"),
            ("Queue",     SortQueueBtn,     "Queue"),
            ("Category",  SortCategoryBtn,  "Category"),
            ("Source",    SortSourceBtn,    "Engine"),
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
        foreach (var kv in _sortHeaders)
        {
            if (string.Equals(kv.Key, _sortColumn, StringComparison.OrdinalIgnoreCase))
            {
                string arrow = _sortAscending ? " ▲" : " ▼";
                kv.Value.Btn.Content = kv.Value.BaseLabel + arrow;
            }
            else
            {
                kv.Value.Btn.Content = kv.Value.BaseLabel;
            }
        }
    }

    private void WireColumnResizeThumbs()
    {
        Thumb[] thumbs =
        {
            ThumbName, ThumbSize, ThumbProgress, ThumbStatus, ThumbSpeed, ThumbEta,
            ThumbQueue, ThumbCategory, ThumbSource, ThumbDateAdded, ThumbSaveDir, ThumbUrl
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
            case "Source":    _colLayout.SourceWidth += dx; break;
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
            ColMenuQueue, ColMenuCategory, ColMenuSource, ColMenuDateAdded, ColMenuSaveDir, ColMenuUrl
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
        ColMenuSource.IsChecked = _colLayout.ShowSource;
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
            case "Source":    _colLayout.ShowSource = !_colLayout.ShowSource; break;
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

    private void RebuildQueuesSidebar()
    {
        QueuesNavPanel.Children.Clear();
        _queueNavButtons.Clear();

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

            var btn = new Button
            {
                Content = label,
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

    private void OnRowContextMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        UpdateActionButtonStates();
        PopulateRowQueueSubmenu();
    }

    private void PopulateRowQueueSubmenu()
    {
        CtxQueueMenu.Items.Clear();

        var selectedRow = DownloadsList.SelectedItem as DownloadRowViewModel;
        var item = selectedRow != null ? DownloadManager.Instance.GetById(selectedRow.Id) : null;
        CtxQueueMenu.IsEnabled = item != null;
        if (item == null) return;

        string currentQid = item.Record.QueueId ?? string.Empty;
        var queues = DownloadManager.Instance.GetQueues();

        foreach (var q in queues)
        {
            string targetQid = q.Id;
            string dlId = item.Record.Id;
            var mi = new MenuItem
            {
                Header = q.ScheduleEnabled ? $"{q.Name}  ({q.StartHour:00}:{q.StartMinute:00})" : q.Name,
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = string.Equals(currentQid, q.Id, StringComparison.OrdinalIgnoreCase)
            };
            mi.Click += (_, _) => DownloadManager.Instance.AssignToQueue(dlId, targetQid);
            CtxQueueMenu.Items.Add(mi);
        }

        CtxQueueMenu.Items.Add(new Separator());

        var manageItem = new MenuItem { Header = "Manage Queues..." };
        manageItem.Click += (_, _) => OpenSchedulerDialog();
        CtxQueueMenu.Items.Add(manageItem);
    }

    private void UpdateActionButtonStates()
    {
        var selectedRow = DownloadsList.SelectedItem as DownloadRowViewModel;
        var item = selectedRow != null ? DownloadManager.Instance.GetById(selectedRow.Id) : null;

        bool hasSel = item != null;
        DownloadStatus st = item?.Record.Status ?? DownloadStatus.Queued;

        bool canResume = hasSel && st is DownloadStatus.Paused or DownloadStatus.Queued or DownloadStatus.Failed or DownloadStatus.Cancelled;
        bool canPause = hasSel && (
            (st == DownloadStatus.Downloading && (item!.Record.RangesSupported || item.Record.UseYtDlp)) ||
            st == DownloadStatus.Probing);
        bool canCancel = hasSel && st is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Pausing or DownloadStatus.Paused or DownloadStatus.Queued or DownloadStatus.Merging;
        bool canRefresh = hasSel && st is DownloadStatus.Failed or DownloadStatus.Paused or DownloadStatus.Cancelled or DownloadStatus.Queued;
        bool canDelete = hasSel;
        bool canDeleteWithFile = hasSel && !string.IsNullOrWhiteSpace(item!.Record.FinalPath) && File.Exists(item.Record.FinalPath);
        bool canOpenFolder = hasSel && (
            (!string.IsNullOrWhiteSpace(item!.Record.FinalPath) && File.Exists(item.Record.FinalPath)) ||
            (!string.IsNullOrWhiteSpace(item.Record.SaveDir) && Directory.Exists(item.Record.SaveDir)));

        string? selectedQueueFilter = GetSelectedSidebarQueueId();
        bool hasQueued = DownloadManager.Instance.CountQueued(selectedQueueFilter) > 0;
        bool hasCompleted = DownloadManager.Instance.CountCompleted() > 0;
        bool hasActive = DownloadManager.Instance.CountActive() > 0;

        ResumeBtn.IsEnabled = canResume;
        PauseBtn.IsEnabled = canPause;
        PauseAllBtn.IsEnabled = hasActive;
        CancelBtn.IsEnabled = canCancel;
        DeleteBtn.IsEnabled = canDelete;
        OpenFolderBtn.IsEnabled = canOpenFolder;
        StartQueueBtn.IsEnabled = hasQueued;
        ClearDoneBtn.IsEnabled = hasCompleted;

        CtxOpenDialog.IsEnabled = hasSel;
        CtxResume.IsEnabled = canResume;
        CtxPause.IsEnabled = canPause;
        CtxCancel.IsEnabled = canCancel;
        CtxRedownload.IsEnabled = hasSel && st is not (DownloadStatus.Probing or DownloadStatus.Merging);
        CtxRefreshAddress.IsEnabled = canRefresh;
        CtxProperties.IsEnabled = hasSel;
        CtxQueueMenu.IsEnabled = hasSel;
        CtxOpenFolder.IsEnabled = canOpenFolder;
        CtxCopyUrl.IsEnabled = hasSel;
        CtxDelete.IsEnabled = canDelete;
        CtxDeleteWithFile.IsEnabled = canDeleteWithFile;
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
        OpenDownloadVisualizer(id);
    }

    private void RedownloadAndShowDialog(string id)
    {
        DownloadManager.Instance.Redownload(id);
        OpenDownloadVisualizer(id);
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
        if (DownloadsList.SelectedItem is not DownloadRowViewModel row) return;
        var item = DownloadManager.Instance.GetById(row.Id);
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

    private void OnStartQueueClick(object? sender, RoutedEventArgs e)
    {
        string? qid = GetSelectedSidebarQueueId();
        DownloadManager.Instance.StartQueue(qid);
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
        _uiTimer.Start();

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
            settings.SkipClearCompletedConfirm = true;
            settings.ClearCompletedAlsoDeleteFiles = choice.DeleteFiles;
            AppSettings.Save(settings);
        }

        DownloadManager.Instance.ClearCompleted(choice.DeleteFiles);
    }

    private void HandleIpcRequest(IpcRequest req)
    {
        if (string.Equals(req.Action, "add", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(req.Url))
        {
            // If FluxDM is waiting to refresh a failed/paused download address, capture this link there instead
            if (_activeRefreshDialog != null)
            {
                _activeRefreshDialog.OfferCapturedRequest(req, "Browser");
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
                string saveDir = string.IsNullOrWhiteSpace(req.SaveDir)
                    ? DownloadManager.Instance.Settings.DefaultSaveDir
                    : req.SaveDir!;

                var item = DownloadManager.Instance.AddDownload(
                    req.Url!,
                    saveDir,
                    req.FileName ?? string.Empty,
                    DownloadManager.Instance.Settings.DefaultConnections,
                    headers,
                    startImmediately: true,
                    pageUrl: req.PageUrl ?? req.Referer,
                    useYtDlpOverride: req.UseYtDlp,
                    ytDlpQuality: req.Quality);

                OpenDownloadVisualizer(item.Record.Id);
            }
            else
            {
                OpenCaptureDialog(req);
            }
            return;
        }

        RestoreFromTray();
    }

    public void OpenCaptureDialog(IpcRequest? prefill)
    {
        var win = new CaptureWindow(
            prefill,
            onStarted: id => OpenDownloadVisualizer(id),
            onShowCompletedFile: path =>
            {
                var dlg = DownloadWindow.ForCompletedDiskFile(path);
                dlg.Show();
            });
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            win.Show(this);
        }
        else
        {
            win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            win.Show();
            win.Activate();
        }
    }

    public void OpenDownloadVisualizer(string id)
    {
        if (_openDialogs.TryGetValue(id, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var item = DownloadManager.Instance.GetById(id);
        if (item == null) return;

        var win = new DownloadWindow(id);
        _openDialogs[id] = win;
        win.Closed += (_, _) => _openDialogs.Remove(id);
        win.Show();
    }

    private void OnNavClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked) return;
        _activeFilter = clicked.Tag?.ToString() ?? "All";
        SyncActiveNavHighlights();
        RebuildFilteredRows();
    }

    private void OnListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DownloadsList.SelectedItem is not DownloadRowViewModel row) return;
        var item = DownloadManager.Instance.GetById(row.Id);
        if (item == null) return;

        if (item.Record.Status == DownloadStatus.Completed)
            OpenFolderForItem(item);
        else
            OpenDownloadVisualizer(item.Record.Id);
    }

    private async void OnCopyUrlClick(object? sender, RoutedEventArgs e)
    {
        if (DownloadsList.SelectedItem is not DownloadRowViewModel row) return;
        var item = DownloadManager.Instance.GetById(row.Id);
        if (item == null) return;

        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip != null)
                await clip.SetTextAsync(item.Record.Url);
        }
        catch { }
    }

    private void RunOnSelected(Action<string> action)
    {
        if (DownloadsList.SelectedItem is DownloadRowViewModel row)
            action(row.Id);
    }

    private void OpenSelectedFolder()
    {
        if (DownloadsList.SelectedItem is not DownloadRowViewModel row) return;
        var item = DownloadManager.Instance.GetById(row.Id);
        if (item != null) OpenFolderForItem(item);
    }

    private static void OpenFolderForItem(ManagedDownload item)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(item.Record.FinalPath) && File.Exists(item.Record.FinalPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Record.FinalPath}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(item.Record.SaveDir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.Record.SaveDir}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private bool MatchesFilter(ManagedDownload item)
    {
        var rec = item.Record;

        if (_activeFilter.StartsWith("Queue:", StringComparison.Ordinal))
        {
            string targetQid = _activeFilter["Queue:".Length..];
            return string.Equals(rec.QueueId, targetQid, StringComparison.OrdinalIgnoreCase);
        }

        return _activeFilter switch
        {
            "All" => true,
            "Active" => rec.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging or DownloadStatus.Pausing,
            "Queued" => rec.Status is DownloadStatus.Queued or DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Cancelled,
            "Completed" => rec.Status == DownloadStatus.Completed,
            _ => string.Equals(rec.Category, _activeFilter, StringComparison.OrdinalIgnoreCase)
        };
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
            "Source" => (a, b) => a.Record.UseYtDlp.CompareTo(b.Record.UseYtDlp),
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
        var all = DownloadManager.Instance.GetSnapshot();
        var filtered = ApplySort(all.Where(MatchesFilter).ToList());

        var desiredIds = new HashSet<string>(filtered.Select(i => i.Record.Id), StringComparer.OrdinalIgnoreCase);

        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(_rows[i].Id))
            {
                _rowById.Remove(_rows[i].Id);
                _rows.RemoveAt(i);
            }
        }

        for (int targetIdx = 0; targetIdx < filtered.Count; targetIdx++)
        {
            var item = filtered[targetIdx];
            if (_rowById.TryGetValue(item.Record.Id, out var existing))
            {
                existing.UpdateFrom(item);
                int curIdx = _rows.IndexOf(existing);
                if (curIdx != targetIdx && curIdx >= 0)
                    _rows.Move(curIdx, targetIdx);
            }
            else
            {
                var vm = new DownloadRowViewModel(item, _colLayout);
                _rowById[vm.Id] = vm;
                _rows.Insert(targetIdx, vm);
            }
        }

        if (selectedId != null && _rowById.TryGetValue(selectedId, out var selRow))
            DownloadsList.SelectedItem = selRow;

        EmptyState.IsVisible = _rows.Count == 0;
        UpdateFooter(all);
        UpdateActionButtonStates();
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        DownloadManager.Instance.RefreshLiveMetrics();
        var all = DownloadManager.Instance.GetSnapshot();

        foreach (var item in all)
        {
            if (_rowById.TryGetValue(item.Record.Id, out var vm))
                vm.UpdateFrom(item);
        }

        UpdateFooter(all);
        UpdateActionButtonStates();
    }

    private void UpdateFooter(List<ManagedDownload> all)
    {
        int active = 0;
        int queued = 0;
        int completed = 0;
        double totalSpeed = 0;

        foreach (var item in all)
        {
            var st = item.Record.Status;
            if (st is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging)
            {
                active++;
                totalSpeed += item.SpeedBytesPerSec;
            }
            else if (st is DownloadStatus.Queued or DownloadStatus.Paused)
            {
                queued++;
            }
            else if (st == DownloadStatus.Completed)
            {
                completed++;
            }
        }

        FooterLeftText.Text = $"{all.Count} items   •   {active} active   •   {queued} queued   •   {completed} completed";
        FooterRightText.Text = $"{DownloadRowViewModel.FormatSize(totalSpeed)}/s";

        var s = DownloadManager.Instance.Settings;
        FooterLimitBtn.Content = s.SpeedLimitEnabled ? $"Limit: {s.SpeedLimitKBps} KB/s" : "Limit: Off";
        FooterLimitBtn.Foreground = s.SpeedLimitEnabled
            ? ThemeManager.StatusWarningBrush
            : ThemeManager.StatusMutedBrush;

        if (Application.Current is App app)
        {
            string tip = active > 0
                ? $"FluxDM — {active} active ({DownloadRowViewModel.FormatSize(totalSpeed)}/s)"
                : "FluxDM";
            app.UpdateTrayTooltip(tip);
        }
    }
}
