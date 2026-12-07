# FluxDM v6 (yt-dlp + Resizable/Customizable Columns + Smart Action States)

Ultra-lightweight, Native AOT download manager for Windows built with C# (.NET 8) and Avalonia UI.

## What's New in v6
- **yt-dlp Streaming Video Integration (`Engine/YtDlpRunner.cs`):** Automatically detects streaming URLs (YouTube, Twitch, Vimeo, TikTok, Instagram, X/Twitter, Reddit, Facebook, SoundCloud, HLS `.m3u8`, DASH `.mpd`, and more) with a Quality picker (`Best Quality`, `1080p`, `720p`, `480p`, `Audio Only`). Auto-downloads the official `yt-dlp.exe` into `%APPDATA%\FluxDM\Tools\` on first use if not already installed, supports pause/resume (`--continue`), live speed/ETA/progress, and respects custom filenames and extensions.
- **Working Resizable Columns + Column Chooser (`Models/ColumnLayoutState.cs`):** Dragging any column header edge resizes both the header and every download row live in pixel-lockstep. Right-click the column header bar to toggle optional columns (`Size`, `Progress`, `Status`, `Speed`, `ETA`, `Category`, `Source`, `Date Added`, `Save Folder`, `URL`) or reset defaults.
- **Clean Completed Rows:** Progress bars display only while a download is active or paused; completed rows display clean tabular values (`Size`, `100%`, `Completed`, blank `Speed` and `ETA`).
- **Context-Sensitive Toolbar & Context Menu:** `Resume`, `Pause`, `Cancel`, `Delete`, `Start Queue`, `Open Folder`, and `Clear Completed` automatically enable or grey out based on your selected row and current download states.
