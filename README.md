# FluxDM v16

Compact, Native AOT download manager for Windows with pure C# MP4/HLS muxing, multi-connection FastEngine streaming transfers, and Chrome/Edge Manifest V3 integration.

## What's New in v16
- **Original / English Audio Track Priority (`Engine/YtDlpRunner.cs`):** Scores multi-language audio tracks strictly by `original` / `language_preference` / `default` / English (`en`) while penalizing auto-dubbed, descriptive, and DRC tracks so YouTube videos never download in German/Russian dubs when the original is English.
- **Exact Size Consistency (`AnalyzeFormatsFromJson`):** Both the browser extension floating panel and the downloader now use the exact same format analyzer and select the exact same video + audio stream URLs, matching displayed and downloaded file sizes cleanly (marking bitrate estimates with `~`).
- **Instant Video Startup & Butter-Smooth Speed:**
  - Switches default JS challenge solver from non-JIT QuickJS (~30–45s per launch) to V8 JIT **Deno** (or installed Node/Bun, ~0.5–1s).
  - Caches probed direct stream URLs + exact sizes to `%APPDATA%\FluxDM\Cache\` so clicking Download skips redundant `yt-dlp` launches completely (start time drops from 3–4 minutes to < 1 second).
  - Downloads resolved direct video & audio streams using our own **multi-connection C# `FastEngine`** instead of slow single-connection Python downloads, eliminating staggering and stalls.
- **Size- & Quality-Aware Duplicate Detection (`DownloadManager.FindDuplicate`):** Comparing both file size (4% / 128 KB tolerance) and video quality lets you download `144p` and `360p` (or `1080p`) of the same video side by side without false duplicate warnings.
