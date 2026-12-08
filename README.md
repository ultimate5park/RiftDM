# FluxDM v15

Compact, Native AOT download manager for Windows with built-in pure C# MP4/HLS muxing and Chrome/Edge Manifest V3 integration.

## What's New in v15
- **YouTube EJS JavaScript Runtime Fix (`Engine/YtDlpRunner.cs`):** Automatically detects installed `deno.exe`/`qjs.exe`/`node.exe` or fetches the tiny (~1.8 MB) QuickJS-NG Windows binary (`qjs.exe`) into `%APPDATA%\FluxDM\Tools\` and passes `--js-runtimes` + `--remote-components ejs:github`, fixing YouTube's `Requested format is not available` error across all resolutions (4K down to 144p).
- **Site-Accurate Real Quality Lists Only (`Extension/background.js` + `content.js` + `popup.js`):** Removed all hardcoded default quality presets. The floating panel now probes and displays only the exact resolutions and download sizes actually available on that specific video/site (e.g., `2160p` down to `144p` on YouTube, or `720p` / `480p` / `360p` on sites with fewer options), including proper resolution bucketing for vertical videos (Shorts/Reels/TikTok).
- **Zero Build Warnings (`Engine/Media/NativeHlsEngine.cs`):** Fixed CS0414 unused `_pauseRequested` field warning.
