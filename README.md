# FluxDM v23.3 (.NET 10 LTS • True Streaming & Direct Resume • Persistent Speed Test • Clean About)

High-performance, Native AOT Windows download manager with dynamic work-stealing segmentation, pure C# MP4/HLS muxing, Mica/Acrylic/Frosted Glass theming, Standard & Radial progress dialogs, and Chrome/Edge Manifest V3 integration.

## What's New in v23.3
- **True Pause & Resume Across Both Direct & Streaming Video Downloads (`YtDlpRunner` + `FastEngine` + `DownloadManager`):**
  - Fixed `YtDlpRunner.Pause()` calling `Stop()` (which deleted `.fdpart` tracks) and added persisted `fast_video.blocks.json` / `fast_audio.blocks.json` resume via `StartFromPersisted`.
  - Fixed pausing during `Probing` or early startup so partial progress is preserved cleanly without resetting to 0%, verified by a new automated 10 MB Pause→Resume integration test (15 CI tests total).
- **Aligned Collapsed Sidebar Rail (`MainWindow`):** Reordered collapsed rail icons to match the expanded sidebar (`All Downloads` → `Unfinished` → `Finished`) and upgraded `All Downloads` to a clean layered folder icon.
- **Unified Delete Preferences (`Settings → General`):** Merged the duplicate remove/clear checkboxes into a single **`Confirm before removing or clearing downloads`** + **`Also delete files from the disk`** pair controlling both Remove and Clear Done.
- **Streamlined About Tab (`Settings → About`):** Removed the repository input box and Feedback heading, placing **`Check for Updates`**, **`Report a Bug`**, and **`Suggest a Feature`** cleanly side-by-side on one row.
- **Persistent Speed Test Results (`SpeedTestRunner` + `MainWindow`):** Fixed Cloudflare `/__up` upload headers (`Origin`, `Referer`, `Content-Type`) with graceful fallback and added a dedicated **`↓ XX.X Mbps   ↑ XX.X Mbps`** readout right beside the `Speed Test` button in the status bar.
- **Cleaner Right-Click Menu for Completed Transfers:** Hidden **Progress Dialog** for completed downloads (automatically re-enabled if you click **Redownload**).
