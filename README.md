# FluxDM v20.1 (.NET 10 LTS • Dynamic Segmentation • Verified Resume • Mark-of-the-Web)

High-performance, Native AOT Windows download manager with dynamic work-stealing segmentation, NTFS sparse direct-write, pure C# MP4/HLS muxing, Mica/Acrylic/Frosted Glass theming, and Chrome/Edge Manifest V3 integration.

## What's New in v20.1
- **Dynamic Block Splitting (`Engine/FastEngine.cs`):** Idle workers automatically steal half of the largest remaining active block (down to a 512 KB half / 1 MB threshold), and files under 8 MB split across multiple workers immediately—eliminating tail-end slowdowns.
- **Anti-Corruption Resume & Refresh Verification (`FastEngine` + `DownloadManager`):** Stores `ETag` and `Last-Modified`, sends `If-Range` on ranged requests to detect modified server files, and performs a 64 KB bit-for-bit overlap check against existing `.fdpart` data whenever resuming from a refreshed URL.
- **Windows Mark-of-the-Web & SHA-256 Verification (`Engine/MarkOfTheWebHelper.cs` + `FilePropertiesDialog`):** Writes sanitized NTFS `Zone.Identifier` metadata on completed downloads for SmartScreen protection, and adds an asynchronous **SHA-256 Verify** tool inside **Transfer Properties**.
- **Embedded `iframe` Video Detection (`Extension/` v1.4.1):** Enabled `all_frames: true` so embedded YouTube/Vimeo/Dailymotion and HTML5 `<video>` players inside iframes feed cleanly into the tab's single floating download panel without duplicating pills.
- **Synced Multi-File Concurrency:** Changing **Concurrent Transfers** in **Settings → Transfers** now immediately updates **Main Queue**, and HTTP connection pool ceiling raised to 128 per server.
- **14 Automated CI Tests (`Tests/EngineTests.cs`):** Added tests for dynamic block splitting, `If-Range` changed-file rejection, 64 KB refresh overlap verification, and Mark-of-the-Web NTFS ADS writing.
