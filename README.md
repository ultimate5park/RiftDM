# FluxDM v2

Ultra-lightweight, two-window IDM-style download manager compiled with C# (.NET 8 Native AOT) and Avalonia UI.

## Two-Window Workflow
1. **Capture Window:** Auto-captures clipboard URLs, lets you pick the destination folder and filename, and choose **Start Download**, **Download Later** (saved to `%APPDATA%\FluxDM\queue.json`), or **Cancel**.
2. **Download Visualizer:** Opens automatically when a download starts, showing filename, live status, speed, ETA, transferred size, percentage, a clean progress bar, and **Pause/Resume**, **Cancel**, and **Open Folder** controls.
