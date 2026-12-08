# FluxDM v7

Ultra-lightweight, Native AOT download manager for Windows built with C# (.NET 8) and Avalonia UI.

## What's New in v7
- **Refresh Download Address:** Right-click any failed, paused, or queued download and pick **Refresh Download Address...** to open its source page in your browser, auto-capture the refreshed link from your clipboard, and resume from the exact byte already downloaded without losing progress.
- **Resume Opens Download Dialog:** Resuming a download from the main toolbar or right-click menu now automatically opens the compact `DownloadWindow` visualizer.
- **Multi-Queue & Scheduler (`SchedulerDialog`):** Create multiple custom queues (e.g., `Main Queue`, `Night Downloads`), assign downloads via **Add to Queue** (in `CaptureWindow` or right-click menu), filter queues from the sidebar, set per-queue concurrency, and schedule automatic daily/weekday start and stop times.
- **Clickable Column Sorting:** Click any column header (`File Name`, `Size`, `Progress`, `Status`, `Speed`, `ETA`, `Queue`, `Category`, `Source`, `Date Added`, `Save Folder`, `URL`) to sort ascending (`▲`) or descending (`▼`).
- **Pause All:** One-click toolbar button that pauses every running download and stops active queues at once (greyed out when nothing is running).
- **Clearer Live Search Box:** Filters your current view in real time by file name or URL, with a quick `×` clear button.
