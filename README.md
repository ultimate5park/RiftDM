# FluxDM v10

Compact, Native AOT download manager for Windows built with C# (.NET 8) and Avalonia UI.

## What's New in v10
- **Updated Custom Logo:** Uses your tweaked segmented-arrow logo across the executable icon (`Assets/fluxdm.ico`), system tray, and every window title bar (`Assets/fluxdm.png`).
- **Duplicate Download Handling (`DuplicateDownloadDialog` + Settings):** Choose what happens when a duplicate URL or file is added: **Ask what to do**, **Add numbered file name**, **Overwrite existing file**, or **Show download complete dialog if finished / resume otherwise**.
- **IDM-Style File Properties (`FilePropertiesDialog`):** Right-click any download → **Properties...** to inspect size, status, resume capability, engine, timestamps, local path (with Open Folder), editable URL/Referer, Category, Queue, Description notes, and per-download speed limit.
- **Live Speed Limiter (`Engine/SpeedLimiter.cs`):** Real-time token-bucket bandwidth cap enforceable globally (Settings, footer quick-toggle pill, and System Tray) and per download (inline inside `DownloadWindow` and `FilePropertiesDialog`), plus `--limit-rate` support for `yt-dlp`.
- **Redownload Action:** Right-click any download → **Redownload** to cleanly restart it from 0% and overwrite/recreate the target file.
