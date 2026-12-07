# FluxDM v5 (Step 2 Engine + UI Refinements)

Ultra-lightweight, Native AOT download manager for Windows built with C# (.NET 8) and Avalonia UI.

## What's New in Step 2 (v5)
- **NTFS Sparse Direct-Write (`Engine/SparseFileHelper.cs` + `FastEngine.cs`):** Pre-sizes a single `.fdpart` file marked with Windows `FSCTL_SET_SPARSE` and writes blocks directly at offsets via `RandomAccess.WriteAsync`. Eliminates multi-GB chunk merging at the end of downloads while avoiding Windows NTFS zero-fill stalls and mid-download antivirus scans.
- **Fixed 8 MB Block Pool:** Workers pull sequential 8 MB blocks over reused keep-alive sockets instead of aborting and splitting segments mid-stream.
- **Adaptive Connection Scaling:** Automatically ramps active connections from your starting count up to 32 while aggregate speed improves, and backs off gracefully if a server returns `429`, `403`, or `503`.
- **Resizable Download List Columns:** Drag any column divider in the main download list header (`File Name`, `Size`, `Progress`, `Status`, `Speed`, `ETA`); widths sync live across all rows and persist across restarts.
- **Clear Completed Confirmation Dialog:** Prompts before clearing completed entries with checkboxes for **"Also delete downloaded files from disk"** and **"Don't ask me this again"**.
- **Local Benchmark Server (`Benchmark/`):** Standalone HTTP/1.1 Range server (`FluxBench`) to test FluxDM against IDM under controlled per-connection throttling, latency, and connection stalls.
