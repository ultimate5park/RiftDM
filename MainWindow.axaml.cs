using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
    private readonly List<Button> _navButtons = new();

    private readonly DispatcherTimer _uiTimer;
    private readonly SingleInstanceIpc _ipc = new();
    private readonly IpcRequest? _startupRequest;

    private string _activeFilter = "All";

    public MainWindow() : this(null) { }

    public MainWindow(IpcRequest? startupRequest)
    {
        InitializeComponent();
        _startupRequest = startupRequest;

        _colLayout.LoadFrom(DownloadManager.Instance.Settings);
        HeaderBar.DataContext = _colLayout;

        WireColumnResizeThumbs();
        WireColumnContextMenu();

        DownloadsList.ItemsSource = _rows;
        DownloadsList.SelectionChanged += (_, _) => UpdateActionButtonStates();
        RowContextMenu.Opening += (_, _) => UpdateActionButtonStates();

        _navButtons.AddRange(new[]
        {
            NavAll, NavActive, NavQueued, NavCompleted,
            NavVideo, NavCompressed, NavPrograms, NavDocuments, NavMusic, NavOther
        });

        foreach (var btn in _navButtons)
            btn.Click += OnNavClick;

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        MaxBtn.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        CloseBtn.Click += (_, _) => Close();

        AddUrlBtn.Click += (_, _) => OpenCaptureDialog(null);
        ResumeBtn.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.StartOrResume(id));
        PauseBtn.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Pause(id));
        CancelBtn.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Cancel(id));
        DeleteBtn.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Delete(id, deleteFileFromDisk: false));
        StartQueueBtn.Click += (_, _) => DownloadManager.Instance.StartQueue();
        OpenFolderBtn.Click += (_, _) => OpenSelectedFolder();
        ClearDoneBtn.Click += OnClearCompletedClick;

        SearchBox.TextChanged += (_, _) => RebuildFilteredRows();
        DownloadsList.DoubleTapped += OnListDoubleTapped;

        CtxOpenDialog.Click += (_, _) => RunOnSelected(OpenDownloadVisualizer);
        CtxResume.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.StartOrResume(id));
        CtxPause.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Pause(id));
        CtxCancel.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Cancel(id));
        CtxOpenFolder.Click += (_, _) => OpenSelectedFolder();
        CtxCopyUrl.Click += OnCopyUrlClick;
        CtxDelete.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Delete(id, deleteFileFromDisk: false));
        CtxDeleteWithFile.Click += (_, _) => RunOnSelected(id => DownloadManager.Instance.Delete(id, deleteFileFromDisk: true));

        DownloadManager.Instance.ListChanged += () => Dispatcher.UIThread.Post(RebuildFilteredRows);

        _ipc.RequestReceived += req => Dispatcher.UIThread.Post(() => HandleIpcRequest(req));
        _ipc.StartServer();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _uiTimer.Tick += OnUiTick;

        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
    }

    private void WireColumnResizeThumbs()
    {
        Thumb[] thumbs =
        {
            ThumbName, ThumbSize, ThumbProgress, ThumbStatus, ThumbSpeed, ThumbEta,
            ThumbCategory, ThumbSource, ThumbDateAdded, ThumbSaveDir, ThumbUrl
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
            ColMenuCategory, ColMenuSource, ColMenuDateAdded, ColMenuSaveDir, ColMenuUrl
        };

        foreach (var mi in toggleItems)
        {
            mi.Click += OnColumnToggleClick;
        }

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
        bool canDelete = hasSel;
        bool canDeleteWithFile = hasSel && !string.IsNullOrWhiteSpace(item!.Record.FinalPath) && File.Exists(item.Record.FinalPath);
        bool canOpenFolder = hasSel && (
            (!string.IsNullOrWhiteSpace(item!.Record.FinalPath) && File.Exists(item.Record.FinalPath)) ||
            (!string.IsNullOrWhiteSpace(item.Record.SaveDir) && Directory.Exists(item.Record.SaveDir)));

        bool hasQueued = DownloadManager.Instance.CountQueued() > 0;
        bool hasCompleted = DownloadManager.Instance.CountCompleted() > 0;

        ResumeBtn.IsEnabled = canResume;
        PauseBtn.IsEnabled = canPause;
        CancelBtn.IsEnabled = canCancel;
        DeleteBtn.IsEnabled = canDelete;
        OpenFolderBtn.IsEnabled = canOpenFolder;
        StartQueueBtn.IsEnabled = hasQueued;
        ClearDoneBtn.IsEnabled = hasCompleted;

        CtxOpenDialog.IsEnabled = hasSel;
        CtxResume.IsEnabled = canResume;
        CtxPause.IsEnabled = canPause;
        CtxCancel.IsEnabled = canCancel;
        CtxOpenFolder.IsEnabled = canOpenFolder;
        CtxCopyUrl.IsEnabled = hasSel;
        CtxDelete.IsEnabled = canDelete;
        CtxDeleteWithFile.IsEnabled = canDeleteWithFile;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        RebuildFilteredRows();
        UpdateActionButtonStates();
        _uiTimer.Start();

        if (_startupRequest != null)
        {
            HandleIpcRequest(_startupRequest);
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        _uiTimer.Stop();
        _ipc.Dispose();
        SaveColumnLayout();

        foreach (var dlg in _openDialogs.Values.ToArray())
        {
            try { dlg.Close(); } catch { }
        }
        _openDialogs.Clear();

        DownloadManager.Instance.PauseAllAndSaveForShutdown();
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
        if (choice == null || !choice.Confirmed)
            return;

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
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();

        if (string.Equals(req.Action, "add", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(req.Url))
        {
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
                    startImmediately: true);

                OpenDownloadVisualizer(item.Record.Id);
            }
            else
            {
                OpenCaptureDialog(req);
            }
        }
    }

    public void OpenCaptureDialog(IpcRequest? prefill)
    {
        var win = new CaptureWindow(prefill, onStarted: id => OpenDownloadVisualizer(id));
        win.Show(this);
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

        foreach (var btn in _navButtons)
        {
            if (btn == clicked)
                btn.Classes.Add("navBtnActive");
            else
                btn.Classes.Remove("navBtnActive");
        }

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

    private bool MatchesFilter(ManagedDownload item, string query)
    {
        var rec = item.Record;
        bool filterMatch = _activeFilter switch
        {
            "All" => true,
            "Active" => rec.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging or DownloadStatus.Pausing,
            "Queued" => rec.Status is DownloadStatus.Queued or DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Cancelled,
            "Completed" => rec.Status == DownloadStatus.Completed,
            _ => string.Equals(rec.Category, _activeFilter, StringComparison.OrdinalIgnoreCase)
        };

        if (!filterMatch) return false;
        if (string.IsNullOrWhiteSpace(query)) return true;

        return item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               rec.Url.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildFilteredRows()
    {
        string? selectedId = (DownloadsList.SelectedItem as DownloadRowViewModel)?.Id;
        string query = SearchBox.Text?.Trim() ?? string.Empty;
        var all = DownloadManager.Instance.GetSnapshot();
        var filtered = all.Where(i => MatchesFilter(i, query)).ToList();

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

        FooterLeftText.Text = $"{all.Count} total   |   {active} active   |   {queued} queued/paused   |   {completed} completed";
        FooterRightText.Text = $"Total Speed: {DownloadRowViewModel.FormatSize(totalSpeed)}/s";
    }
}
