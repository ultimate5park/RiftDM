# FluxDM v4

Ultra-lightweight, Native AOT download manager for Windows built with C# (.NET 8) and Avalonia UI.

## What's New in Step 1 (v4)
- **Full Main Manager Window:** Download list with inline progress bars, status filters (`All`, `Active`, `Queued / Paused`, `Completed`), auto-detected file categories (`Video`, `Compressed`, `Programs`, `Documents`, `Music`, `Other`), live search, and right-click context menu.
- **Persistent State & Reboot-Safe Resume:** All downloads and exact per-segment disk offsets are saved to `%APPDATA%\FluxDM\downloads.json`. Closing FluxDM pauses active downloads cleanly so you can resume from the exact byte after restarting or rebooting. Legacy `queue.json` entries from v2/v3 are automatically imported.
- **Custom HTTP Headers:** Full support for `Referer`, `Cookie`, `User-Agent`, and custom headers (available in the collapsible Options section of the Capture dialog and via CLI/IPC).
- **Single-Instance + Named Pipe IPC:** Re-launching `FluxDM.exe` focuses the existing window; passing `--url <link> --referer <ref> --cookie <cookie> [--start]` hands downloads directly to the running instance (ready for browser extension integration).
- **Hardening:** Free disk-space check before download/merge, Windows reserved filename protection (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`9`, `LPT1`–`9`), `.gitignore`, and preserved v3 UX (empty File Name box, locked server extension, and auto-close toggle).
