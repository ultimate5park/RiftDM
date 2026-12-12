# FluxDM v23.7 (.NET 10 LTS • MIT License & Attributions • Extension Subtitle Capture)

High-performance, Native AOT Windows download manager with dynamic work-stealing segmentation, automatic category folder sorting, HTTP/HTTPS/SOCKS5 proxy support, smart queue controls, pure C# MP4/HLS muxing, Mica/Acrylic/Frosted Glass theming, Standard & Radial progress dialogs, and Chrome/Edge Manifest V3 video + subtitle capture.

## What's New in v23.7
- **Open-Source Licensing & Third-Party Notices (`LICENSE` + `THIRD-PARTY-LICENSES.txt`):** Added a root MIT `LICENSE`, complete `THIRD-PARTY-LICENSES.txt` attributions (Avalonia UI, Inter Font, .NET 10, yt-dlp, Deno, and CI test frameworks), and automatic bundling into GitHub Actions `publish/` artifacts.
- **Browser Extension Subtitle Capture (`Extension/` v1.6.0):**
  - **YouTube Captions (< 30 ms):** Automatically extracts real YouTube caption tracks from `page_probe.js` into standard WebVTT (`.vtt`) URLs, preferring manual subtitles over auto-generated ASR tracks.
  - **HTML5 `<track>` & Iframe Subtitles:** Scans `<video><track kind="subtitles|captions">` elements across both top frames and embedded iframes.
  - **Network & HLS Subtitle Sniffing:** Captures `.vtt`, `.srt`, `.ass`, `.ssa`, `.ttml`, `.dfxp`, and `.sbv` network responses as well as `#EXT-X-MEDIA:TYPE=SUBTITLES` entries in HLS playlists.
  - **Clean Presentation & Smart Folder Placement:** Groups subtitles neatly under a **`SUBTITLES`** divider in both the floating video panel and toolbar popup, and saves subtitle files directly into `Downloads\Videos\` alongside the video so desktop players auto-load them.
- **19 Automated CI Tests (`Tests/EngineTests.cs`):** Added subtitle category routing verification.
