using System;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluxDM.Engine;

namespace FluxDM;

public sealed record RefreshAddressResult(bool Updated, string NewUrl, string? Referer, string? Cookie, string? PageUrl);

public partial class RefreshAddressDialog : Window
{
    private static readonly Regex HttpUrlRegex = new(@"^https?://\S+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _oldUrl;
    private readonly DispatcherTimer _clipTimer;
    private string _lastSeenClip = string.Empty;

    public RefreshAddressDialog() : this("Download", string.Empty, string.Empty, string.Empty, string.Empty) { }

    public RefreshAddressDialog(string fileName, string oldUrl, string pageUrl, string? referer, string? cookie)
    {
        InitializeComponent();

        _oldUrl = oldUrl ?? string.Empty;
        _lastSeenClip = _oldUrl;

        FileInfoText.Text = $"File: {fileName}";

        string targetPage = !string.IsNullOrWhiteSpace(pageUrl)
            ? pageUrl
            : (!string.IsNullOrWhiteSpace(referer) ? referer! : oldUrl);

        PageUrlBox.Text = targetPage;
        RefererBox.Text = referer ?? string.Empty;
        CookieBox.Text = cookie ?? string.Empty;

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        CloseBtn.Click += (_, _) => Close(null);
        CancelBtn.Click += (_, _) => Close(null);
        OpenPageBtn.Click += (_, _) => LaunchPageInBrowser();
        ApplyResumeBtn.Click += OnApplyClick;

        _clipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _clipTimer.Tick += async (_, _) => await PollClipboardAsync();

        Opened += (_, _) =>
        {
            LaunchPageInBrowser();
            _clipTimer.Start();
        };
        Closed += (_, _) => _clipTimer.Stop();
    }

    private void LaunchPageInBrowser()
    {
        string url = PageUrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex.IsMatch(url))
        {
            StatusNotice.Text = "No valid webpage URL available to open.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            StatusNotice.Text = "Opened page in browser — waiting for new download link...";
        }
        catch (Exception ex)
        {
            StatusNotice.Text = "Could not open browser: " + ex.Message;
        }
    }

    private async Task PollClipboardAsync()
    {
        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip == null) return;
            string? raw = await clip.GetTextAsync();
            if (string.IsNullOrWhiteSpace(raw)) return;

            string text = raw.Trim();
            if (HttpUrlRegex.IsMatch(text) &&
                !string.Equals(text, _oldUrl, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(text, _lastSeenClip, StringComparison.Ordinal))
            {
                _lastSeenClip = text;
                NewUrlBox.Text = text;
                StatusNotice.Text = "Captured new link from clipboard! Click Update & Resume.";
            }
        }
        catch { }
    }

    private void OnApplyClick(object? sender, RoutedEventArgs e)
    {
        string newUrl = NewUrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex.IsMatch(newUrl))
        {
            StatusNotice.Text = "Please paste a valid http:// or https:// download URL.";
            return;
        }

        Close(new RefreshAddressResult(
            Updated: true,
            NewUrl: newUrl,
            Referer: string.IsNullOrWhiteSpace(RefererBox.Text) ? null : RefererBox.Text.Trim(),
            Cookie: string.IsNullOrWhiteSpace(CookieBox.Text) ? null : CookieBox.Text.Trim(),
            PageUrl: string.IsNullOrWhiteSpace(PageUrlBox.Text) ? null : PageUrlBox.Text.Trim()));
    }
}
