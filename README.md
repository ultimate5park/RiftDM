# FluxDM v13

Compact, Native AOT download manager for Windows built with C# (.NET 8) and Avalonia UI, paired with a Chrome & Edge Manifest V3 extension.

## What's New in v13
- **Video Name + Actual Qualities + Download Sizes in Extension:** Added live `probe_video` Native Messaging support (`YtDlpDetector.ProbeVideoFormatsAsync`) so the floating video panel and extension popup display the exact streaming video name, real available resolutions for that video, and accurate download sizes (`MB`/`GB`) including video+audio merge sizes.
- **Fixed `youtube.com download` Filename Bug:** The extension now sends the clean video title + file extension directly on handoff, and `CaptureWindow` / `DownloadManager` populate `ResolvedFileName` immediately so the main download list displays the real video filename from the very first millisecond.
- **Smaller, Unobtrusive Floating Panel:** Reduced the floating download pill to a slim 24px bar (`Download` + count + `×`) with subtle resting opacity (0.78 → 1.0 on hover) so it never gets in the way while browsing.
- **Setup Progress Indicator:** Shows live percentage progress during one-time background FFmpeg setup (ready to be moved into a Windows GUI Inno Setup installer for final release).
