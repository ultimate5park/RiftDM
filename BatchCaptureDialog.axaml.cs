using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using RiftDM.Engine;

namespace RiftDM;

public sealed class BatchLinkRow : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public string Url { get; }
    public string FileName { get; }
    public string Extension { get; }
    public string ExtBadge => string.IsNullOrEmpty(Extension) ? "LINK" : Extension.ToUpperInvariant();

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public BatchLinkRow(BatchLinkEntry entry)
    {
        Url = entry.Url;
        FileName = entry.FileName;
        Extension = entry.Extension;
    }
}

public partial class BatchCaptureDialog : Window
{
    private readonly ObservableCollection<BatchLinkRow> _rows = new();
    private readonly List<BatchLinkEntry> _parsed = new();
    private readonly DownloadHeaders? _sharedHeaders;
    private readonly string? _pageUrl;
    private string? _customBrowseFolder;
    private int _duplicatesRemoved;
    private bool _truncated;

    public BatchCaptureDialog() : this(null, null) { }

    public BatchCaptureDialog(IpcRequest? prefill, DownloadHeaders? sharedHeaders = null)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);
        _pageUrl = prefill?.PageUrl;
        _sharedHeaders = sharedHeaders ?? (prefill != null
            ? new DownloadHeaders
            {
                Referer = string.IsNullOrWhiteSpace(prefill.Referer) ? null : prefill.Referer.Trim(),
                Cookie = string.IsNullOrWhiteSpace(prefill.Cookie) ? null : prefill.Cookie.Trim(),
                UserAgent = string.IsNullOrWhiteSpace(prefill.UserAgent) ? null : prefill.UserAgent.Trim()
            }
            : null);

        PreviewList.ItemsSource = _rows;
        PopulateFolders();
        PopulateQueues();

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        CloseBtn.Click += (_, _) => Close();
        CancelBtn.Click += (_, _) => Close();
        UrlsBox.TextChanged += (_, _) => ReparseUrls();
        ExtFilterBox.TextChanged += (_, _) => ApplyFilter();
        SelectAllBtn.Click += (_, _) => SetAllSelected(true);
        SelectNoneBtn.Click += (_, _) => SetAllSelected(false);
        FolderBox.SelectionChanged += OnFolderSelectionChanged;
        NewQueueBtn.Click += (_, _) => ToggleNewQueueBar();
        CreateQueueConfirmBtn.Click += (_, _) => CreateQueueInline();
        CreateQueueCancelBtn.Click += (_, _) => HideNewQueueBar();
        NewQueueNameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CreateQueueInline();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                HideNewQueueBar();
            }
        };
        AddQueuedBtn.Click += (_, _) => CommitBatch(startImmediately: false);
        StartBatchBtn.Click += (_, _) => CommitBatch(startImmediately: true);

        if (prefill?.Urls is { Count: > 0 } urls)
        {
            UrlsBox.Text = string.Join(Environment.NewLine, urls);
        }
        else
        {
            ReparseUrls();
        }
    }

    private void PopulateFolders()
    {
        FolderBox.Items.Clear();
        FolderBox.Items.Add(new ComboBoxItem { Content = "Default (by file type)", Tag = "__default__" });

        var s = DownloadManager.Instance.Settings;
        foreach (var cf in s.CustomFolders ?? new List<CustomFolderItem>())
        {
            if (string.IsNullOrWhiteSpace(cf.Path)) continue;
            FolderBox.Items.Add(new ComboBoxItem
            {
                Content = string.IsNullOrWhiteSpace(cf.Name) ? cf.Path : $"{cf.Name} — {cf.Path}",
                Tag = cf.Path
            });
        }

        FolderBox.Items.Add(new ComboBoxItem { Content = "Browse...", Tag = "__browse__" });
        FolderBox.SelectedIndex = 0;
    }

    private async void OnFolderSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (FolderBox.SelectedItem is ComboBoxItem item && Equals(item.Tag, "__browse__"))
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Batch Save Folder",
                AllowMultiple = false
            });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is string path && !string.IsNullOrWhiteSpace(path))
            {
                _customBrowseFolder = path;
                var customItem = new ComboBoxItem { Content = path, Tag = path };
                FolderBox.Items.Insert(Math.Max(1, FolderBox.Items.Count - 1), customItem);
                FolderBox.SelectedItem = customItem;
            }
            else
            {
                FolderBox.SelectedIndex = 0;
            }
        }
    }

    private void PopulateQueues(string? selectQueueId = null)
    {
        string? desiredId = selectQueueId ?? (QueueBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        QueueBox.Items.Clear();
        int selectedIdx = 0;
        int i = 0;
        foreach (var q in DownloadManager.Instance.GetQueues())
        {
            QueueBox.Items.Add(new ComboBoxItem { Content = q.Name, Tag = q.Id });
            if (!string.IsNullOrWhiteSpace(desiredId) &&
                string.Equals(q.Id, desiredId, StringComparison.OrdinalIgnoreCase))
            {
                selectedIdx = i;
            }
            i++;
        }
        if (QueueBox.Items.Count > 0)
            QueueBox.SelectedIndex = selectedIdx;
    }

    private void ToggleNewQueueBar()
    {
        if (NewQueueInlinePanel.IsVisible)
        {
            HideNewQueueBar();
            return;
        }
        NewQueueNameBox.Text = string.Empty;
        NewQueueInlinePanel.IsVisible = true;
        NewQueueNameBox.Focus();
    }

    private void HideNewQueueBar()
    {
        NewQueueInlinePanel.IsVisible = false;
        NewQueueNameBox.Text = string.Empty;
    }

    private void CreateQueueInline()
    {
        string rawName = (NewQueueNameBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(rawName))
        {
            NewQueueNameBox.Focus();
            return;
        }

        int maxConcurrent = Math.Clamp(DownloadManager.Instance.Settings.MaxConcurrentDownloads, 1, 10);
        var created = DownloadManager.Instance.CreateQueue(rawName, maxConcurrent);
        PopulateQueues(selectQueueId: created.Id);
        HideNewQueueBar();
    }

    private void ReparseUrls()
    {
        var result = BatchLinkParser.ParseAndExpand(UrlsBox.Text);
        _parsed.Clear();
        _parsed.AddRange(result.Items);
        _duplicatesRemoved = result.DuplicatesRemoved;
        _truncated = result.Truncated;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var extFilter = BatchLinkParser.ParseExtensionFilter(ExtFilterBox.Text);

        foreach (var r in _rows)
            r.PropertyChanged -= OnRowPropertyChanged;
        _rows.Clear();

        foreach (var entry in _parsed)
        {
            if (extFilter.Count > 0 && !extFilter.Contains(entry.Extension))
                continue;
            var row = new BatchLinkRow(entry);
            row.PropertyChanged += OnRowPropertyChanged;
            _rows.Add(row);
        }

        UpdateCounters();
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BatchLinkRow.IsSelected))
            UpdateCounters();
    }

    private void SetAllSelected(bool selected)
    {
        foreach (var r in _rows)
            r.IsSelected = selected;
        UpdateCounters();
    }

    private void UpdateCounters()
    {
        int selected = _rows.Count(r => r.IsSelected);
        var parts = new List<string> { $"{_rows.Count} shown" };
        if (_duplicatesRemoved > 0) parts.Add($"{_duplicatesRemoved} duplicate{(_duplicatesRemoved == 1 ? "" : "s")} skipped");
        if (_truncated) parts.Add($"capped at {BatchLinkParser.DefaultMaxUrls}");
        SummaryText.Text = string.Join(" · ", parts);
        FooterStatusText.Text = $"{selected} selected";
        AddQueuedBtn.IsEnabled = selected > 0;
        StartBatchBtn.IsEnabled = selected > 0;
    }

    private void CommitBatch(bool startImmediately)
    {
        var selected = _rows.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0) return;

        var s = DownloadManager.Instance.Settings;
        string defaultRoot = string.IsNullOrWhiteSpace(s.DefaultSaveDir)
            ? AppSettings.DefaultDownloadsFolder
            : s.DefaultSaveDir;

        string? chosenFolderTag = (FolderBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        bool useDefaultCategory = string.IsNullOrWhiteSpace(chosenFolderTag) || chosenFolderTag is "__default__" or "__browse__";
        string fixedFolder = useDefaultCategory ? defaultRoot : (chosenFolderTag ?? _customBrowseFolder ?? defaultRoot);

        string queueId = (QueueBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? DownloadQueue.MainQueueId;

        foreach (var row in selected)
        {
            string cat = FastEngine.DetectCategory(row.FileName);
            string targetDir = useDefaultCategory
                ? AppSettings.GetCategoryDirectory(defaultRoot, cat)
                : fixedFolder;

            DownloadManager.Instance.AddDownload(
                row.Url,
                targetDir,
                string.Empty,
                s.DefaultConnections,
                _sharedHeaders?.Clone(),
                startImmediately: startImmediately,
                adaptiveOverride: s.AdaptiveConnections,
                queueId: queueId,
                pageUrl: _pageUrl);
        }

        if (!useDefaultCategory)
        {
            AppSettings.AddRecentSaveFolder(s, fixedFolder);
            AppSettings.Save(s);
        }

        Close();
    }
}
