using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FluxDM.Engine;
using FluxDM.Models;

namespace FluxDM;

public partial class CaptureWindow : Window
{
    private static readonly Regex HttpUrlRegex = new(@"^https?://\S+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly DispatcherTimer _clipTimer;
    private readonly Action<string>? _onStarted;
    private readonly Dictionary<string, string>? _extraCustomHeaders;

    private CancellationTokenSource? _probeCts;
    private string _lastClipUrl = string.Empty;
    private string _baseDir;
    private bool _updatingSaveAs;
    private bool _userEditedSaveAs;

    private string _probedUrl = string.Empty;
    private FileProbeInfo? _probedInfo;
    private string? _probedStreamTitle;

    public CaptureWindow() : this(null, null) { }

    public CaptureWindow(IpcRequest? prefill, Action<string>? onStarted)
    {
        InitializeComponent();
        _onStarted = onStarted;
        _extraCustomHeaders = prefill?.CustomHeaders;

        var settings = DownloadManager.Instance.Settings;
        _baseDir = !string.IsNullOrWhiteSpace(prefill?.SaveDir)
            ? prefill.SaveDir!.Trim()
            : settings.DefaultSaveDir;

        SetSaveAsProgrammatically(EnsureTrailingSep(_baseDir));
        ConnBox.Value = settings.DefaultConnections;
        AdaptiveCheck.IsChecked = settings.AdaptiveConnections;

        // Initialize timer BEFORE subscribing to Closed (prevents CS8602 warning)
        _clipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _clipTimer.Tick += async (_, _) => await TryAutoPasteClipboardAsync();

        UrlBox.TextChanged += OnUrlTextChanged;
        SaveAsBox.TextChanged += OnSaveAsTextChanged;

        if (prefill != null)
        {
            if (!string.IsNullOrWhiteSpace(prefill.Referer))
                RefererBox.Text = prefill.Referer.Trim();
            if (!string.IsNullOrWhiteSpace(prefill.Cookie))
                CookieBox.Text = prefill.Cookie.Trim();
            if (!string.IsNullOrWhiteSpace(prefill.UserAgent))
                UserAgentBox.Text = prefill.UserAgent.Trim();
            if (!string.IsNullOrWhiteSpace(prefill.FileName))
            {
                string safePrefill = FastEngine.SanitizeFileName(prefill.FileName);
                SetSaveAsProgrammatically(Path.Combine(_baseDir, safePrefill));
                _userEditedSaveAs = true;
            }
            if (!string.IsNullOrWhiteSpace(prefill.Url))
            {
                string u = prefill.Url.Trim();
                _lastClipUrl = u;
                UrlBox.Text = u;
            }
        }

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        CloseBtn.Click += (_, _) => Close();

        BrowseBtn.Click += OnBrowseClick;
        StartBtn.Click += OnStartClick;
        LaterBtn.Click += OnLaterClick;
        CancelBtn.Click += (_, _) => Close();

        Opened += OnWindowOpened;
        Closed += (_, _) =>
        {
            _clipTimer.Stop();
            CancelPendingProbe();
        };
    }

    private static string EnsureTrailingSep(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return string.Empty;
        return dir.EndsWith(Path.DirectorySeparatorChar) || dir.EndsWith(Path.AltDirectorySeparatorChar)
            ? dir
            : dir + Path.DirectorySeparatorChar;
    }

    private void SetSaveAsProgrammatically(string text)
    {
        _updatingSaveAs = true;
        try
        {
            SaveAsBox.Text = text;
        }
        finally
        {
            _updatingSaveAs = false;
        }
    }

    private void OnSaveAsTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_updatingSaveAs) return;
        _userEditedSaveAs = true;

        string current = SaveAsBox.Text?.Trim() ?? string.Empty;
        if (Directory.Exists(current))
        {
            _baseDir = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        else
        {
            string? dir = Path.GetDirectoryName(current);
            if (!string.IsNullOrWhiteSpace(dir))
                _baseDir = dir;
        }
    }

    private void OnUrlTextChanged(object? sender, TextChangedEventArgs e)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        _probedInfo = null;
        _probedStreamTitle = null;
        _probedUrl = string.Empty;

        if (!HttpUrlRegex.IsMatch(url))
        {
            CancelPendingProbe();
            NoticeText.Text = string.Empty;
            if (!_userEditedSaveAs)
                SetSaveAsProgrammatically(EnsureTrailingSep(_baseDir));
            return;
        }

        StartBackgroundProbe(url);
    }

    private void CancelPendingProbe()
    {
        try { _probeCts?.Cancel(); } catch { }
        _probeCts?.Dispose();
        _probeCts = null;
    }

    private void StartBackgroundProbe(string url)
    {
        CancelPendingProbe();
        var cts = new CancellationTokenSource();
        _probeCts = cts;
        var token = cts.Token;
        var headers = BuildHeaders();

        _ = Task.Run(async () =>
        {
            try
            {
                // Short debounce while user finishes typing/pasting
                await Task.Delay(250, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                if (YtDlpDetector.IsStreamingUrl(url))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested)
                            NoticeText.Text = "Streaming video detected — fetching title...";
                    });

                    string? title = await YtDlpDetector.TryProbeTitleAsync(url, headers, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) return;

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        _probedUrl = url;
                        _probedStreamTitle = title;
                        if (!string.IsNullOrWhiteSpace(title))
                        {
                            if (!_userEditedSaveAs)
                                SetSaveAsProgrammatically(Path.Combine(_baseDir, title));
                            NoticeText.Text = $"Video detected: {title}";
                        }
                        else
                        {
                            NoticeText.Text = "Streaming video detected — title will be resolved when download starts.";
                        }
                    });
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        NoticeText.Text = "Fetching file info...";
                });

                var info = await FastEngine.ProbeAsync(url, headers, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested) return;
                    _probedUrl = url;
                    _probedInfo = info;

                    if (!_userEditedSaveAs)
                        SetSaveAsProgrammatically(Path.Combine(_baseDir, info.Name));

                    string sizePart = info.Total > 0 ? $" ({DownloadRowViewModel.FormatSize(info.Total)})" : string.Empty;
                    NoticeText.Text = $"Detected: {info.Name}{sizePart}";
                });
            }
            catch (OperationCanceledException) { }
            catch
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        NoticeText.Text = "Ready — file name will be resolved when download starts.";
                });
            }
        });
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
                    _userEditedSaveAs = false;
                    UrlBox.Text = clip;
                }
            }
        }
        catch { }
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        var (curDir, curFile) = ParseSaveAsPath(SaveAsBox.Text);

        if (!string.IsNullOrWhiteSpace(curFile))
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save File As",
                SuggestedFileName = curFile
            });

            if (file != null)
            {
                string? chosenPath = file.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(chosenPath))
                {
                    string? chosenDir = Path.GetDirectoryName(chosenPath);
                    if (!string.IsNullOrWhiteSpace(chosenDir)) _baseDir = chosenDir;
                    SetSaveAsProgrammatically(chosenPath);
                    _userEditedSaveAs = true;
                }
            }
        }
        else
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Download Folder",
                AllowMultiple = false
            });

            if (folders.Count > 0)
            {
                string? path = folders[0].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    _baseDir = path;
                    string knownName = _probedInfo?.Name ?? _probedStreamTitle ?? string.Empty;
                    SetSaveAsProgrammatically(string.IsNullOrWhiteSpace(knownName)
                        ? EnsureTrailingSep(path)
                        : Path.Combine(path, knownName));
                }
            }
        }
    }

    private (string SaveDir, string TypedFileName) ParseSaveAsPath(string? rawInput)
    {
        string input = rawInput?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input))
            return (_baseDir, string.Empty);

        if (input.EndsWith(Path.DirectorySeparatorChar) ||
            input.EndsWith(Path.AltDirectorySeparatorChar) ||
            Directory.Exists(input))
        {
            string dir = input.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return (string.IsNullOrWhiteSpace(dir) ? _baseDir : dir, string.Empty);
        }

        string? parentDir = Path.GetDirectoryName(input);
        string filePart = Path.GetFileName(input);

        if (string.IsNullOrWhiteSpace(parentDir))
            return (_baseDir, filePart);

        return (parentDir, filePart);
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

    private void CommitDownload(bool startImmediately)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex.IsMatch(url))
        {
            NoticeText.Text = "Please enter a valid http:// or https:// URL.";
            return;
        }

        var (saveDir, typedFileName) = ParseSaveAsPath(SaveAsBox.Text);
        if (string.IsNullOrWhiteSpace(saveDir))
            saveDir = DownloadManager.Instance.Settings.DefaultSaveDir;

        bool probeMatches = string.Equals(_probedUrl, url, StringComparison.Ordinal);
        FileProbeInfo? probeInfo = probeMatches ? _probedInfo : null;
        string? streamTitle = probeMatches ? _probedStreamTitle : null;

        // Only treat typedFileName as a manual rename if it differs from the auto-probed name
        string customName = typedFileName;
        if (probeInfo.HasValue && string.Equals(typedFileName, probeInfo.Value.Name, StringComparison.OrdinalIgnoreCase))
            customName = string.Empty;
        else if (!string.IsNullOrWhiteSpace(streamTitle) && string.Equals(typedFileName, streamTitle, StringComparison.OrdinalIgnoreCase))
            customName = string.Empty;

        bool adaptive = AdaptiveCheck.IsChecked == true;
        int conn = (int)(ConnBox.Value ?? 8);

        DownloadManager.Instance.Settings.DefaultSaveDir = saveDir;
        DownloadManager.Instance.Settings.AdaptiveConnections = adaptive;
        AppSettings.Save(DownloadManager.Instance.Settings);

        _clipTimer.Stop();
        CancelPendingProbe();

        var item = DownloadManager.Instance.AddDownload(
            url, saveDir, customName, conn, BuildHeaders(),
            startImmediately: startImmediately,
            adaptiveOverride: adaptive,
            prefetchedProbe: probeInfo,
            prefetchedStreamTitle: streamTitle);

        if (startImmediately)
            _onStarted?.Invoke(item.Record.Id);

        Close();
    }

    private void OnStartClick(object? sender, RoutedEventArgs e) => CommitDownload(startImmediately: true);
    private void OnLaterClick(object? sender, RoutedEventArgs e) => CommitDownload(startImmediately: false);
}
