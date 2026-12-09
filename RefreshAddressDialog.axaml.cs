using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluxDM.Engine;

namespace FluxDM;

public sealed record RefreshAddressResult(
    string DownloadId,
    string NewUrl,
    string? Referer,
    string? Cookie,
    string? PageUrl,
    string? UserAgent,
    Dictionary<string, string>? CustomHeaders);

public partial class RefreshAddressDialog : Window
{
    private static readonly Regex HttpUrlRegex = new(@"^https?://\S+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _downloadId;
    private readonly string _oldUrl;
    private readonly string _sourcePageUrl;
    private readonly Action<RefreshAddressResult>? _onConfirmed;
    private readonly DispatcherTimer _clipTimer;
    private readonly HashSet<string> _ignoredUrls = new(StringComparer.OrdinalIgnoreCase);

    private string _lastSeenClip = string.Empty;
    private IpcRequest? _pendingCandidate;
    private bool _hasPendingCandidate;

    public string DownloadId => _downloadId;

    public RefreshAddressDialog() : this(string.Empty, "file.bin", string.Empty, string.Empty, string.Empty, null) { }

    public RefreshAddressDialog(
        string downloadId,
        string fileName,
        string? oldUrl,
        string? pageUrl,
        string? referer,
        Action<RefreshAddressResult>? onConfirmed)
    {
        InitializeComponent();

        _downloadId = downloadId;
        _oldUrl = oldUrl?.Trim() ?? string.Empty;
        _onConfirmed = onConfirmed;

        _sourcePageUrl = !string.IsNullOrWhiteSpace(pageUrl)
            ? pageUrl!.Trim()
            : (!string.IsNullOrWhiteSpace(referer) ? referer!.Trim() : _oldUrl);

        if (!string.IsNullOrWhiteSpace(_oldUrl))
            _ignoredUrls.Add(_oldUrl);
        if (!string.IsNullOrWhiteSpace(_sourcePageUrl))
            _ignoredUrls.Add(_sourcePageUrl);

        WaitingHeaderText.Text = $"Waiting for download link: {fileName}";
        ToolTip.SetTip(WaitingHeaderText, fileName);
        PageUrlBox.Text = _sourcePageUrl;

        _clipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _clipTimer.Tick += async (_, _) => await PollClipboardAsync();

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        CloseBtn.Click += (_, _) => Close();
        StopWaitingBtn.Click += (_, _) => Close();
        OpenPageBtn.Click += (_, _) => LaunchPageInBrowser();
        ConfirmYesBtn.Click += OnConfirmYesClick;
        ConfirmNoBtn.Click += OnConfirmNoClick;

        Opened += OnDialogOpened;
        Closed += (_, _) => _clipTimer.Stop();
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        // Snapshot current clipboard before polling so an old URL already in clipboard does not false-trigger
        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip != null)
            {
                string? existing = await clip.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(existing))
                    _lastSeenClip = existing.Trim();
            }
        }
        catch { }

        LaunchPageInBrowser();
        _clipTimer.Start();
    }

    private void LaunchPageInBrowser()
    {
        string url = PageUrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex.IsMatch(url))
        {
            StatusText.Text = "No webpage URL available — enter a Source Page URL above.";
            return;
        }

        _ignoredUrls.Add(url);
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            StatusText.Text = "Browser opened — waiting for new download link...";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not open browser: " + ex.Message;
        }
    }

    /// <summary>
    /// Called by MainWindow when the browser extension or CLI captures a download while waiting.
    /// </summary>
    public void OfferCapturedRequest(IpcRequest req, string sourceLabel)
    {
        string url = req.Url?.Trim() ?? string.Empty;
        if (!HttpUrlRegex.IsMatch(url)) return;

        PresentCandidate(req, sourceLabel);
    }

    private async Task PollClipboardAsync()
    {
        if (_hasPendingCandidate) return;

        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip == null) return;
            string? raw = await clip.GetTextAsync();
            if (string.IsNullOrWhiteSpace(raw)) return;

            string text = raw.Trim();
            if (string.Equals(text, _lastSeenClip, StringComparison.Ordinal))
                return;

            _lastSeenClip = text;

            if (!HttpUrlRegex.IsMatch(text) || _ignoredUrls.Contains(text))
                return;

            var req = new IpcRequest
            {
                Action = "add",
                Url = text,
                PageUrl = PageUrlBox.Text?.Trim(),
                Referer = PageUrlBox.Text?.Trim()
            };
            PresentCandidate(req, "Clipboard");
        }
        catch { }
    }

    private void PresentCandidate(IpcRequest req, string sourceLabel)
    {
        _pendingCandidate = req;
        _hasPendingCandidate = true;

        CaptureSourceText.Text = sourceLabel;

        string displayName = !string.IsNullOrWhiteSpace(req.FileName)
            ? req.FileName.Trim()
            : FastEngine.GetCleanFallbackDisplayName(req.Url, isProbing: false);

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            CapturedNameText.Text = displayName;
            ToolTip.SetTip(CapturedNameText, displayName);
            CapturedNameText.IsVisible = true;
        }
        else
        {
            CapturedNameText.IsVisible = false;
        }

        CapturedUrlText.Text = req.Url ?? string.Empty;
        ToolTip.SetTip(CapturedUrlText, req.Url ?? string.Empty);

        ConfirmCard.IsVisible = true;
        StatusText.Text = "New download link captured — confirm to resume.";

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void OnConfirmYesClick(object? sender, RoutedEventArgs e)
    {
        if (_pendingCandidate == null || string.IsNullOrWhiteSpace(_pendingCandidate.Url))
            return;

        string? page = !string.IsNullOrWhiteSpace(_pendingCandidate.PageUrl)
            ? _pendingCandidate.PageUrl
            : PageUrlBox.Text?.Trim();

        var result = new RefreshAddressResult(
            DownloadId: _downloadId,
            NewUrl: _pendingCandidate.Url.Trim(),
            Referer: string.IsNullOrWhiteSpace(_pendingCandidate.Referer) ? page : _pendingCandidate.Referer,
            Cookie: _pendingCandidate.Cookie,
            PageUrl: page,
            UserAgent: _pendingCandidate.UserAgent,
            CustomHeaders: _pendingCandidate.CustomHeaders);

        _clipTimer.Stop();
        _onConfirmed?.Invoke(result);
        Close();
    }

    private void OnConfirmNoClick(object? sender, RoutedEventArgs e)
    {
        if (_pendingCandidate != null && !string.IsNullOrWhiteSpace(_pendingCandidate.Url))
        {
            _ignoredUrls.Add(_pendingCandidate.Url.Trim());
        }

        _pendingCandidate = null;
        _hasPendingCandidate = false;
        ConfirmCard.IsVisible = false;
        StatusText.Text = "Ignored — still waiting for the right download link...";
    }
}
