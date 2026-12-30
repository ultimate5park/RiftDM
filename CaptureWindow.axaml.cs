using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RiftDM.Engine;
using RiftDM.Models;

namespace RiftDM;

public partial class CaptureWindow : Window
{
    [GeneratedRegex(@"^(?:https?|ftps?|ftpes)://\S+$", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrlRegex();

    private readonly DispatcherTimer _clipTimer;
    private readonly Action<string>? _onStarted;
    private readonly Action<string>? _onShowCompletedFile;
    private readonly DownloadHeaders _backendHeaders;
    private readonly string? _prefillQuality;
    private readonly bool? _prefillUseYtDlp;
    private readonly string? _prefillPageUrl;
    private readonly long _prefillExpectedSize;
    private readonly string? _handoffId;
    private bool _handoffResolved;

    private CancellationTokenSource? _probeCts;
    private string _lastClipUrl = string.Empty;
    private readonly string _rootSaveDir;
    private string _baseDir;
    private bool _updatingSaveAs;
    private bool _userEditedFileName;
    private bool _userPickedCustomFolder;

    private string _probedUrl = string.Empty;
    private FileProbeInfo? _probedInfo;
    private string? _probedStreamTitle;
    private bool _probedUseYtDlp;

    public CaptureWindow() : this(null, null, null) { }

    public CaptureWindow(IpcRequest? prefill, Action<string>? onStarted, Action<string>? onShowCompletedFile = null)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);
        _onStarted = onStarted;
        _onShowCompletedFile = onShowCompletedFile;
        _prefillQuality = string.IsNullOrWhiteSpace(prefill?.Quality) ? null : prefill.Quality.Trim();
        _prefillUseYtDlp = prefill?.UseYtDlp;
        _prefillPageUrl = string.IsNullOrWhiteSpace(prefill?.PageUrl) ? null : prefill.PageUrl.Trim();
        _prefillExpectedSize = prefill?.ExpectedSizeBytes > 0 ? prefill.ExpectedSizeBytes : -1;
        _handoffId = BrowserHandoffTracker.IsValidId(prefill?.HandoffId) ? prefill!.HandoffId!.Trim() : null;

        _backendHeaders = new DownloadHeaders
        {
            Referer = string.IsNullOrWhiteSpace(prefill?.Referer) ? null : prefill.Referer.Trim(),
            Cookie = string.IsNullOrWhiteSpace(prefill?.Cookie) ? null : prefill.Cookie.Trim(),
            UserAgent = string.IsNullOrWhiteSpace(prefill?.UserAgent) ? null : prefill.UserAgent.Trim(),
            CustomHeaders = prefill?.CustomHeaders != null
                ? new System.Collections.Generic.Dictionary<string, string>(prefill.CustomHeaders, StringComparer.OrdinalIgnoreCase)
                : null
        };

        var settings = DownloadManager.Instance.Settings;
        _rootSaveDir = string.IsNullOrWhiteSpace(settings.DefaultSaveDir)
            ? AppSettings.DefaultDownloadsFolder
            : settings.DefaultSaveDir.Trim();

        string normalizedPrefillDir = DownloadManager.NormalizeSafeLocalDirectory(prefill?.SaveDir, _rootSaveDir);
        if (!string.IsNullOrWhiteSpace(prefill?.SaveDir) && !AppSettings.PathsEqual(normalizedPrefillDir, _rootSaveDir))
        {
            _baseDir = normalizedPrefillDir;
            _userPickedCustomFolder = true;
        }
        else
        {
            _baseDir = _rootSaveDir;
        }

        SetSaveAsProgrammatically(EnsureTrailingSep(_baseDir));

        _clipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _clipTimer.Tick += async (_, _) => await TryAutoPasteClipboardAsync();

        UrlBox.TextChanged += OnUrlTextChanged;
        SaveAsBox.TextChanged += OnSaveAsTextChanged;

        if (prefill != null)
        {
            bool prefillStream = prefill.UseYtDlp == true || YtDlpDetector.IsStreamingUrl(prefill.Url);
            if (!string.IsNullOrWhiteSpace(prefill.FileName))
            {
                string safePrefill = FastEngine.SanitizeFileName(prefill.FileName);
                string targetDir = ResolveTargetFolderForName(safePrefill, prefillStream);
                _baseDir = targetDir;
                SetSaveAsProgrammatically(Path.Combine(targetDir, safePrefill));
                _userEditedFileName = true;
                if (prefillStream)
                {
                    _probedStreamTitle = safePrefill;
                    _probedUrl = prefill.Url?.Trim() ?? string.Empty;
                }
            }
            else if (prefillStream)
            {
                string targetDir = ResolveTargetFolderForName(string.Empty, isStreaming: true);
                _baseDir = targetDir;
                SetSaveAsProgrammatically(EnsureTrailingSep(targetDir));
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

        PasteBtn.Click += OnPasteClick;
        ReprobeBtn.Click += OnReprobeClick;
        FolderPresetsBtn.Click += OnFolderPresetsClick;
        BrowseBtn.Click += OnBrowseClick;
        StartBtn.Click += OnStartClick;
        LaterBtn.Click += OnLaterClick;
        CancelBtn.Click += (_, _) => Close();

        WindowForegroundHelper.TryRestoreWindowPosition(this, settings.CaptureWindowX, settings.CaptureWindowY);

        Closing += (_, _) =>
        {
            if (WindowForegroundHelper.TryCaptureWindowPosition(this, out int wx, out int wy))
            {
                var s = DownloadManager.Instance.Settings;
                if (s.CaptureWindowX != wx || s.CaptureWindowY != wy)
                {
                    s.CaptureWindowX = wx;
                    s.CaptureWindowY = wy;
                    AppSettings.Save(s);
                }
            }
        };

        Opened += OnWindowOpened;
        Closed += (_, _) =>
        {
            _clipTimer.Stop();
            CancelPendingProbe();
            if (!_handoffResolved && _handoffId != null)
            {
                _handoffResolved = true;
                BrowserHandoffTracker.SetStatus(_handoffId, BrowserHandoffTracker.StatusCancelled);
            }
        };
    }

    private void OnFolderPresetsClick(object? sender, RoutedEventArgs e)
    {
        var s = DownloadManager.Instance.Settings;
        var menu = new ContextMenu();

        void ApplyFolder(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return;
            var (_, currentName) = ParseSaveAsPath(SaveAsBox.Text);
            _baseDir = folderPath.Trim();
            _userPickedCustomFolder = true;
            SetSaveAsProgrammatically(string.IsNullOrWhiteSpace(currentName)
                ? EnsureTrailingSep(_baseDir)
                : Path.Combine(_baseDir, currentName));
        }

        // Default folder
        var defMi = new MenuItem { Header = $"Default ({Path.GetFileName(_rootSaveDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))})" };
        defMi.Click += (_, _) =>
        {
            _userPickedCustomFolder = false;
            ApplyFolder(_rootSaveDir);
            _userPickedCustomFolder = false;
        };
        menu.Items.Add(defMi);

        // Custom Sidebar Folders
        if (s.CustomFolders is { Count: > 0 })
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "CUSTOM FOLDERS", IsEnabled = false });
            foreach (var cf in s.CustomFolders)
            {
                if (string.IsNullOrWhiteSpace(cf.Path)) continue;
                string target = cf.Path;
                var mi = new MenuItem { Header = string.IsNullOrWhiteSpace(cf.Name) ? target : $"{cf.Name}  —  {target}" };
                mi.Click += (_, _) => ApplyFolder(target);
                menu.Items.Add(mi);
            }
        }

        // Recent Folders (last 10)
        if (s.RecentSaveFolders is { Count: > 0 })
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "RECENT FOLDERS", IsEnabled = false });
            foreach (string rf in s.RecentSaveFolders)
            {
                if (string.IsNullOrWhiteSpace(rf)) continue;
                string target = rf;
                var mi = new MenuItem { Header = target };
                mi.Click += (_, _) => ApplyFolder(target);
                menu.Items.Add(mi);
            }
        }

        menu.PlacementTarget = FolderPresetsBtn;
        menu.Open(FolderPresetsBtn);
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
        try { SaveAsBox.Text = text; }
        finally { _updatingSaveAs = false; }
    }

    private string ResolveTargetFolderForName(string? fileName, bool isStreaming)
    {
        if (_userPickedCustomFolder)
            return _baseDir;

        string category = isStreaming
            ? (string.Equals(_prefillQuality, "audio", StringComparison.OrdinalIgnoreCase) ? "Music" : "Video")
            : FastEngine.DetectCategory(fileName);

        return AppSettings.GetCategoryDirectory(_rootSaveDir, category);
    }

    private void OnSaveAsTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_updatingSaveAs) return;
        _userEditedFileName = true;

        string current = SaveAsBox.Text?.Trim() ?? string.Empty;
        string? typedDir = Directory.Exists(current)
            ? current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : Path.GetDirectoryName(current);

        if (!string.IsNullOrWhiteSpace(typedDir) && !AppSettings.PathsEqual(typedDir, _baseDir))
        {
            _baseDir = typedDir;
            _userPickedCustomFolder = true;
        }
    }

    private void OnUrlTextChanged(object? sender, TextChangedEventArgs e)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        if (!string.Equals(url, _probedUrl, StringComparison.Ordinal))
        {
            _probedInfo = null;
            _probedStreamTitle = null;
            _probedUseYtDlp = false;
            _probedUrl = string.Empty;
        }

        if (!HttpUrlRegex().IsMatch(url))
        {
            CancelPendingProbe();
            SetProbeStatus("Paste a link to inspect file size and resume support.", string.Empty, ProbeBadgeState.None);
            if (!_userEditedFileName)
            {
                if (!_userPickedCustomFolder) _baseDir = _rootSaveDir;
                SetSaveAsProgrammatically(EnsureTrailingSep(_baseDir));
            }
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
        var headers = _backendHeaders.Clone();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                if (_prefillUseYtDlp == true || YtDlpDetector.IsStreamingUrl(url))
                {
                    // If browser extension already supplied title & size (and populated disk cache), skip redundant yt-dlp probe!
                    if (!string.IsNullOrWhiteSpace(_probedStreamTitle) && string.Equals(_probedUrl, url, StringComparison.Ordinal))
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (token.IsCancellationRequested) return;
                            string qPart = !string.IsNullOrWhiteSpace(_prefillQuality) && !_prefillQuality.Equals("best", StringComparison.OrdinalIgnoreCase)
                                ? $"Streaming video ({_prefillQuality}) • Ready"
                                : "Streaming video • Ready";
                            string szPart = _prefillExpectedSize > 0
                                ? DownloadRowViewModel.FormatSize(_prefillExpectedSize)
                                : string.Empty;
                            SetProbeStatus(qPart, szPart, ProbeBadgeState.Resumable);
                        });
                        return;
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested)
                            SetProbeStatus("Streaming video — checking metadata...", string.Empty, ProbeBadgeState.Checking);
                    });

                    string? title = await YtDlpDetector.TryProbeTitleAsync(url, headers, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) return;

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        _probedUrl = url;
                        _probedStreamTitle = title;
                        string qSuffix = !string.IsNullOrWhiteSpace(_prefillQuality) && !_prefillQuality.Equals("best", StringComparison.OrdinalIgnoreCase)
                            ? $" [{_prefillQuality}]"
                            : string.Empty;
                        if (!string.IsNullOrWhiteSpace(title))
                        {
                            if (!_userEditedFileName)
                            {
                                _baseDir = ResolveTargetFolderForName(title, isStreaming: true);
                                SetSaveAsProgrammatically(Path.Combine(_baseDir, title));
                            }
                            SetProbeStatus($"Streaming video{qSuffix} • Ready", string.Empty, ProbeBadgeState.Resumable);
                        }
                        else
                        {
                            SetProbeStatus($"Streaming video{qSuffix} • Ready", string.Empty, ProbeBadgeState.Resumable);
                        }
                    });
                    return;
                }

                if (FtpDownloadEngine.IsFtpUrl(url))
                {
                    bool isSecure = FtpDownloadEngine.IsSecureFtpUrl(url);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested)
                            SetProbeStatus(isSecure ? "Checking FTPS link..." : "Checking FTP link...", string.Empty, ProbeBadgeState.Checking);
                    });

                    var ftpInfo = await FtpDownloadEngine.ProbeAsync(url, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) return;

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        _probedUrl = url;
                        _probedInfo = ftpInfo;
                        _probedUseYtDlp = false;

                        if (!_userEditedFileName)
                        {
                            _baseDir = ResolveTargetFolderForName(ftpInfo.Name, isStreaming: false);
                            SetSaveAsProgrammatically(Path.Combine(_baseDir, ftpInfo.Name));
                        }

                        string protoLabel = isSecure ? "FTPS" : "FTP";
                        string sizePart = ftpInfo.Total > 0 ? DownloadRowViewModel.FormatSize(ftpInfo.Total) : "Unknown size";
                        if (ftpInfo.Ranges)
                            SetProbeStatus($"{protoLabel} • Resumable", sizePart, ProbeBadgeState.Resumable);
                        else
                            SetProbeStatus($"{protoLabel} • Single stream (no resume)", sizePart, ProbeBadgeState.Warning);
                    });
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        SetProbeStatus("Checking link...", string.Empty, ProbeBadgeState.Checking);
                });

                var info = await FastEngine.ProbeAsync(url, headers, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                // Automatic fallback for all 1,700+ yt-dlp sites: when a pasted URL resolves to an HTML webpage
                // (not an explicit .html file), automatically check yt-dlp for playable video/audio streams.
                if (info.IsHtmlPage && !YtDlpDetector.IsExplicitHtmlUrl(url))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested)
                            SetProbeStatus("Webpage detected — checking for streaming media...", string.Empty, ProbeBadgeState.Checking);
                    });

                    var (probedTitle, probedFormats) = await YtDlpDetector.ProbeVideoFormatsAsync(url, headers, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) return;

                    if (probedFormats.Count > 0)
                    {
                        bool audioOnly = probedFormats.All(f => string.Equals(f.Quality, "audio", StringComparison.OrdinalIgnoreCase));
                        string defaultExt = audioOnly ? ".m4a" : ".mp4";
                        string? resolvedTitle = !string.IsNullOrWhiteSpace(probedTitle)
                            ? FastEngine.SanitizeFileName(probedTitle) + defaultExt
                            : null;
                        long bestSize = probedFormats[0].SizeBytes;

                        Dispatcher.UIThread.Post(() =>
                        {
                            if (token.IsCancellationRequested) return;
                            _probedUrl = url;
                            _probedInfo = null;
                            _probedStreamTitle = resolvedTitle;
                            _probedUseYtDlp = true;

                            if (!_userEditedFileName && !string.IsNullOrWhiteSpace(resolvedTitle))
                            {
                                _baseDir = ResolveTargetFolderForName(resolvedTitle, isStreaming: !audioOnly);
                                SetSaveAsProgrammatically(Path.Combine(_baseDir, resolvedTitle));
                            }

                            string kindLabel = audioOnly ? "Streaming audio" : "Streaming media";
                            string szText = bestSize > 0 ? DownloadRowViewModel.FormatSize(bestSize) : string.Empty;
                            SetProbeStatus($"{kindLabel} ({probedFormats.Count} formats) • Ready", szText, ProbeBadgeState.Resumable);
                        });
                        return;
                    }
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested) return;
                    _probedUrl = url;
                    _probedInfo = info;
                    _probedUseYtDlp = false;

                    if (!_userEditedFileName)
                    {
                        _baseDir = ResolveTargetFolderForName(info.Name, isStreaming: false);
                        SetSaveAsProgrammatically(Path.Combine(_baseDir, info.Name));
                    }

                    string sizePart = info.Total > 0 ? DownloadRowViewModel.FormatSize(info.Total) : "Unknown size";
                    if (info.Ranges)
                        SetProbeStatus("Resumable (multi-connection)", sizePart, ProbeBadgeState.Resumable);
                    else
                        SetProbeStatus("Single connection (no resume)", sizePart, ProbeBadgeState.Warning);
                });
            }
            catch (OperationCanceledException) { }
            catch
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        SetProbeStatus("Ready — metadata resolves on start", string.Empty, ProbeBadgeState.Warning);
                });
            }
        });
    }

    private enum ProbeBadgeState { None, Checking, Resumable, Warning }

    private void SetProbeStatus(string status, string sizeText, ProbeBadgeState state)
    {
        NoticeText.Text = status;
        ProbeSizeText.Text = sizeText;
        ProbeCheckIcon.IsVisible = state == ProbeBadgeState.Resumable;
        ProbeWarnDot.IsVisible = state == ProbeBadgeState.Warning;
        NoticeText.Foreground = state switch
        {
            ProbeBadgeState.Checking => ThemeManager.StatusActiveBrush,
            ProbeBadgeState.Resumable => ThemeManager.StatusCompletedBrush,
            ProbeBadgeState.Warning => ThemeManager.StatusWarningBrush,
            _ => ThemeManager.StatusMutedBrush
        };
    }

    private async void OnPasteClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) return;
            string? raw = await clipboard.TryGetTextAsync();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                _userEditedFileName = false;
                UrlBox.Text = raw.Trim();
            }
        }
        catch { }
    }

    private void OnReprobeClick(object? sender, RoutedEventArgs e)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex().IsMatch(url))
        {
            SetProbeStatus("Enter a valid http:// or https:// URL first.", string.Empty, ProbeBadgeState.Warning);
            return;
        }
        _probedInfo = null;
        _probedUrl = string.Empty;
        StartBackgroundProbe(url);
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
            string? raw = await clipboard.TryGetTextAsync();
            if (string.IsNullOrWhiteSpace(raw)) return;

            string clip = raw.Trim();
            if (HttpUrlRegex().IsMatch(clip) && clip != _lastClipUrl)
            {
                _lastClipUrl = clip;
                if ((UrlBox.Text?.Trim() ?? string.Empty) != clip)
                {
                    _userEditedFileName = false;
                    UrlBox.Text = clip;
                }
            }
        }
        catch { }
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        var (_, curFile) = ParseSaveAsPath(SaveAsBox.Text);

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
                    _userEditedFileName = true;
                    _userPickedCustomFolder = true;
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
                    _userPickedCustomFolder = true;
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

    private async Task CommitDownloadAsync(bool startImmediately)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex().IsMatch(url))
        {
            NoticeText.Text = "Please enter a valid http://, https://, ftp://, or ftps:// URL.";
            return;
        }

        var (saveDir, typedFileName) = ParseSaveAsPath(SaveAsBox.Text);
        if (string.IsNullOrWhiteSpace(saveDir))
            saveDir = DownloadManager.Instance.Settings.DefaultSaveDir;

        bool probeMatches = string.Equals(_probedUrl, url, StringComparison.Ordinal);
        FileProbeInfo? probeInfo = probeMatches ? _probedInfo : null;
        string? streamTitle = probeMatches ? _probedStreamTitle : null;

        string effectiveName = !string.IsNullOrWhiteSpace(typedFileName)
            ? typedFileName
            : (probeInfo?.Name ?? streamTitle ?? string.Empty);

        string customName = typedFileName;
        if (probeInfo.HasValue && string.Equals(typedFileName, probeInfo.Value.Name, StringComparison.OrdinalIgnoreCase))
            customName = string.Empty;
        else if (!string.IsNullOrWhiteSpace(streamTitle) && string.Equals(typedFileName, streamTitle, StringComparison.OrdinalIgnoreCase))
            customName = string.Empty;

        var settings = DownloadManager.Instance.Settings;
        bool overwriteExisting = false;

        // Route to the actual RiftDM category folder before duplicate checking so root Downloads files aren't misread
        bool detectedStreamFallback = probeMatches && _probedUseYtDlp;
        bool isStreamTarget = _prefillUseYtDlp == true || detectedStreamFallback || YtDlpDetector.IsStreamingUrl(url);
        string dupCheckDir = (!_userPickedCustomFolder && !string.IsNullOrWhiteSpace(effectiveName) && AppSettings.PathsEqual(saveDir, _rootSaveDir))
            ? ResolveTargetFolderForName(effectiveName, isStreamTarget)
            : saveDir;

        // Check for duplicate URL or existing target file in RiftDM's destination folder
        long expectedSize = probeInfo?.Total > 0 ? probeInfo.Value.Total : _prefillExpectedSize;
        var dup = DownloadManager.Instance.FindDuplicate(url, dupCheckDir, effectiveName, expectedSize, _prefillQuality);
        if (dup.IsDuplicate)
        {
            DuplicateAction action = settings.DuplicateDownloadAction;
            if (action == DuplicateAction.Ask)
            {
                var dlg = new DuplicateDownloadDialog(dup, string.IsNullOrWhiteSpace(effectiveName) ? url : effectiveName);
                var choice = await dlg.ShowDialog<DuplicateDialogChoice?>(this);
                if (choice == null || !choice.Confirmed)
                    return;

                action = choice.Action;
                if (choice.RememberChoice)
                {
                    settings.DuplicateDownloadAction = action;
                    AppSettings.Save(settings);
                }
            }

            if (action == DuplicateAction.ShowCompleteOrResume)
            {
                _clipTimer.Stop();
                CancelPendingProbe();
                ResolveHandoffConfirmed();

                if (dup.ExistingDownload != null)
                {
                    var existing = dup.ExistingDownload;
                    if (existing.Record.Status == DownloadStatus.Completed)
                    {
                        if (!string.IsNullOrWhiteSpace(existing.Record.FinalPath) && File.Exists(existing.Record.FinalPath))
                            _onShowCompletedFile?.Invoke(existing.Record.FinalPath);
                        else
                            _onStarted?.Invoke(existing.Record.Id);
                    }
                    else
                    {
                        if (existing.Record.Status is DownloadStatus.Paused or DownloadStatus.Queued or DownloadStatus.Failed or DownloadStatus.Cancelled)
                            DownloadManager.Instance.StartOrResume(existing.Record.Id);
                        _onStarted?.Invoke(existing.Record.Id);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(dup.ExistingFilePath))
                {
                    _onShowCompletedFile?.Invoke(dup.ExistingFilePath);
                }

                Close();
                return;
            }
            else if (action == DuplicateAction.Overwrite)
            {
                overwriteExisting = true;
            }
            else
            {
                overwriteExisting = false; // AddNumbered -> DownloadManager + FastEngine resolve unique (1), (2) filename
            }
        }



        _clipTimer.Stop();
        CancelPendingProbe();

        // If Start is clicked before the background probe finished validating the link, delegate
        // handoff confirmation to DownloadManager so a failed one-time token still resumes in the browser.
        bool delegateHandoffToManager = startImmediately && !probeInfo.HasValue && _handoffId != null;
        string? delegatedHandoffId = null;
        if (delegateHandoffToManager)
        {
            _handoffResolved = true;
            delegatedHandoffId = _handoffId;
        }
        else
        {
            ResolveHandoffConfirmed();
        }

        string finalSaveDirForRecent = (!_userPickedCustomFolder && !string.IsNullOrWhiteSpace(effectiveName) && AppSettings.PathsEqual(saveDir, _rootSaveDir))
            ? dupCheckDir
            : saveDir;
        AppSettings.AddRecentSaveFolder(settings, finalSaveDirForRecent);
        AppSettings.Save(settings);

        var item = DownloadManager.Instance.AddDownload(
            url, saveDir, customName, settings.DefaultConnections, _backendHeaders,
            startImmediately: startImmediately,
            adaptiveOverride: settings.AdaptiveConnections,
            pageUrl: _prefillPageUrl,
            prefetchedProbe: probeInfo,
            prefetchedStreamTitle: streamTitle,
            overwriteExisting: overwriteExisting,
            useYtDlpOverride: _prefillUseYtDlp ?? (detectedStreamFallback ? true : null),
            ytDlpQuality: _prefillQuality,
            handoffId: delegatedHandoffId);

        if (startImmediately)
            _onStarted?.Invoke(item.Record.Id);

        Close();
    }

    private void ResolveHandoffConfirmed()
    {
        if (_handoffResolved || _handoffId == null) return;
        _handoffResolved = true;
        BrowserHandoffTracker.SetStatus(_handoffId, BrowserHandoffTracker.StatusConfirmed);
    }

    private async void OnStartClick(object? sender, RoutedEventArgs e) => await CommitDownloadAsync(startImmediately: true);
    private async void OnLaterClick(object? sender, RoutedEventArgs e) => await CommitDownloadAsync(startImmediately: false);
}
