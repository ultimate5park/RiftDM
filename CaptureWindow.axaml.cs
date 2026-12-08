using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FluxDM.Engine;

namespace FluxDM;

public partial class CaptureWindow : Window
{
    private static readonly Regex HttpUrlRegex = new(@"^https?://\S+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly DispatcherTimer _clipTimer;
    private readonly Action<string>? _onStarted;
    private readonly Dictionary<string, string>? _extraCustomHeaders;
    private string _lastClipUrl = string.Empty;
    private bool _userManuallyToggledYtDlp;

    public CaptureWindow() : this(null, null, null) { }

    public CaptureWindow(IpcRequest? prefill, Action<string>? onStarted, string? defaultQueueId = null)
    {
        InitializeComponent();
        _onStarted = onStarted;
        _extraCustomHeaders = prefill?.CustomHeaders;

        var settings = DownloadManager.Instance.Settings;
        DirBox.Text = !string.IsNullOrWhiteSpace(prefill?.SaveDir)
            ? prefill.SaveDir
            : settings.DefaultSaveDir;
        ConnBox.Value = settings.DefaultConnections;
        AdaptiveCheck.IsChecked = settings.AdaptiveConnections;
        SelectQualityByTag(settings.DefaultYtDlpQuality);
        PopulateQueues(defaultQueueId);

        UrlBox.TextChanged += OnUrlTextChanged;
        UseYtDlpCheck.IsCheckedChanged += (_, _) =>
        {
            QualityPanel.IsVisible = UseYtDlpCheck.IsChecked == true;
        };
        UseYtDlpCheck.Click += (_, _) => _userManuallyToggledYtDlp = true;

        if (prefill != null)
        {
            if (!string.IsNullOrWhiteSpace(prefill.Url))
            {
                UrlBox.Text = prefill.Url.Trim();
                _lastClipUrl = prefill.Url.Trim();
            }
            if (!string.IsNullOrWhiteSpace(prefill.FileName))
                NameBox.Text = prefill.FileName.Trim();
            if (!string.IsNullOrWhiteSpace(prefill.Referer))
                RefererBox.Text = prefill.Referer.Trim();
            if (!string.IsNullOrWhiteSpace(prefill.Cookie))
                CookieBox.Text = prefill.Cookie.Trim();
            if (!string.IsNullOrWhiteSpace(prefill.UserAgent))
                UserAgentBox.Text = prefill.UserAgent.Trim();
        }

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        CloseBtn.Click += (_, _) => Close();

        BrowseBtn.Click += OnBrowseClick;
        StartBtn.Click += OnStartClick;
        LaterBtn.Click += OnLaterClick;
        CancelBtn.Click += (_, _) => Close();

        Opened += OnWindowOpened;
        Closed += (_, _) => _clipTimer.Stop();

        _clipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _clipTimer.Tick += async (_, _) => await TryAutoPasteClipboardAsync();
    }

    private void PopulateQueues(string? defaultQueueId)
    {
        QueueBox.Items.Clear();
        var queues = DownloadManager.Instance.GetQueues();
        int selIdx = 0;
        for (int i = 0; i < queues.Count; i++)
        {
            var q = queues[i];
            string label = q.ScheduleEnabled
                ? $"{q.Name} (Scheduled {q.StartHour:00}:{q.StartMinute:00})"
                : q.Name;
            QueueBox.Items.Add(new ComboBoxItem { Content = label, Tag = q.Id });
            if (!string.IsNullOrWhiteSpace(defaultQueueId) &&
                string.Equals(q.Id, defaultQueueId, StringComparison.OrdinalIgnoreCase))
            {
                selIdx = i;
            }
        }
        if (QueueBox.Items.Count > 0)
            QueueBox.SelectedIndex = selIdx;
    }

    private string GetSelectedQueueId()
    {
        if (QueueBox.SelectedItem is ComboBoxItem item && item.Tag is string id)
            return id;
        return DownloadQueue.MainQueueId;
    }

    private void SelectQualityByTag(string? tag)
    {
        for (int i = 0; i < QualityBox.Items.Count; i++)
        {
            if (QualityBox.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                QualityBox.SelectedIndex = i;
                return;
            }
        }
        QualityBox.SelectedIndex = 0;
    }

    private string GetSelectedQualityTag()
    {
        if (QualityBox.SelectedItem is ComboBoxItem item && item.Tag != null)
            return item.Tag.ToString() ?? "best";
        return "best";
    }

    private void OnUrlTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_userManuallyToggledYtDlp) return;
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        bool isStream = YtDlpDetector.IsStreamingUrl(url);
        UseYtDlpCheck.IsChecked = isStream;
        QualityPanel.IsVisible = isStream;
        if (isStream)
        {
            bool hasYtDlp = YtDlpDetector.FindExecutable("yt-dlp.exe") != null;
            NoticeText.Text = hasYtDlp
                ? "Streaming video detected — will download using yt-dlp."
                : "Streaming video detected — yt-dlp.exe will be downloaded automatically on first run.";
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(UrlBox.Text))
            await TryAutoPasteClipboardAsync();
        _clipTimer.Start();
    }

    private async Task TryAutoPasteClipboardAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) return;
            string? raw = await clipboard.GetTextAsync();
            if (string.IsNullOrWhiteSpace(raw)) return;

            string clip = raw.Trim();
            if (HttpUrlRegex.IsMatch(clip) && clip != _lastClipUrl)
            {
                _lastClipUrl = clip;
                if ((UrlBox.Text?.Trim() ?? string.Empty) != clip)
                {
                    _userManuallyToggledYtDlp = false;
                    UrlBox.Text = clip;
                    if (!YtDlpDetector.IsStreamingUrl(clip))
                        NoticeText.Text = "URL captured from clipboard.";
                }
            }
        }
        catch { }
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Download Folder",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            string? path = folders[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(path))
                DirBox.Text = path;
        }
    }

    private DownloadHeaders BuildHeaders()
    {
        return new DownloadHeaders
        {
            Referer = string.IsNullOrWhiteSpace(RefererBox.Text) ? null : RefererBox.Text.Trim(),
            Cookie = string.IsNullOrWhiteSpace(CookieBox.Text) ? null : CookieBox.Text.Trim(),
            UserAgent = string.IsNullOrWhiteSpace(UserAgentBox.Text) ? null : UserAgentBox.Text.Trim(),
            CustomHeaders = _extraCustomHeaders != null
                ? new Dictionary<string, string>(_extraCustomHeaders, StringComparer.OrdinalIgnoreCase)
                : null
        };
    }

    private void OnStartClick(object? sender, RoutedEventArgs e)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex.IsMatch(url))
        {
            NoticeText.Text = "Please enter a valid http:// or https:// URL.";
            return;
        }

        string saveDir = DirBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(saveDir))
            saveDir = DownloadManager.Instance.Settings.DefaultSaveDir;

        bool adaptive = AdaptiveCheck.IsChecked == true;
        bool useYtDlp = UseYtDlpCheck.IsChecked == true;
        string quality = GetSelectedQualityTag();
        string queueId = GetSelectedQueueId();

        DownloadManager.Instance.Settings.DefaultSaveDir = saveDir;
        DownloadManager.Instance.Settings.AdaptiveConnections = adaptive;
        DownloadManager.Instance.Settings.DefaultYtDlpQuality = quality;
        AppSettings.Save(DownloadManager.Instance.Settings);

        string customName = NameBox.Text?.Trim() ?? string.Empty;
        int conn = (int)(ConnBox.Value ?? 8);

        _clipTimer.Stop();

        var item = DownloadManager.Instance.AddDownload(
            url, saveDir, customName, conn, BuildHeaders(),
            startImmediately: true,
            adaptiveOverride: adaptive,
            useYtDlpOverride: useYtDlp,
            ytDlpQuality: quality,
            queueId: queueId);

        _onStarted?.Invoke(item.Record.Id);
        Close();
    }

    private void OnLaterClick(object? sender, RoutedEventArgs e)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex.IsMatch(url))
        {
            NoticeText.Text = "Enter a valid URL before adding to queue.";
            return;
        }

        string saveDir = DirBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(saveDir))
            saveDir = DownloadManager.Instance.Settings.DefaultSaveDir;

        string customName = NameBox.Text?.Trim() ?? string.Empty;
        int conn = (int)(ConnBox.Value ?? 8);
        bool adaptive = AdaptiveCheck.IsChecked == true;
        bool useYtDlp = UseYtDlpCheck.IsChecked == true;
        string quality = GetSelectedQualityTag();
        string queueId = GetSelectedQueueId();

        DownloadManager.Instance.AddDownload(
            url, saveDir, customName, conn, BuildHeaders(),
            startImmediately: false,
            adaptiveOverride: adaptive,
            useYtDlpOverride: useYtDlp,
            ytDlpQuality: quality,
            queueId: queueId);

        Close();
    }
}
