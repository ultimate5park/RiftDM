# RiftDM

**The next-generation Windows download manager.** Fast, lightweight, and built natively for Windows 11 with **.NET 10 Native AOT** and **Avalonia UI**. Designed for speed, crash-safe reliability, and a clean glass interface without bloated runtimes or FFmpeg dependencies.

![RiftDM Main Window](docs/screenshots/main_window.png)

---

## Key Features

### High-Performance Transfer Engine
- **Dynamic Work-Stealing Segmentation:** Splits downloads across parallel connections and dynamically reassigns idle workers to halve remaining blocks, eliminating tail-end slowdowns on both small and multi-GB files.
- **NTFS Sparse Direct-Write:** Writes blocks directly to their final file offsets with zero post-download file merging step.
- **Crash-Safe Resume & Anti-Corruption Verification:** Flushes and checkpoints block progress to disk every 8 seconds, enforces strict `Content-Range` and `ETag` / `If-Range` validation, and performs a 64 KB bit-for-bit overlap check when resuming from a refreshed URL.
- **Pure C# Media Pipeline (Zero FFmpeg):** Built-in C# remuxing for unencrypted MP4, fragmented MP4, MPEG-TS, and HLS streams paired with version-pinned, SHA-256-verified `yt-dlp` and `Deno` helpers. *(DRM-protected and encrypted DASH/HLS streams are not supported.)*

### Modern Windows 11 Interface
- **Native Translucency & Live Theming:** Dark and Light modes with **Solid**, **Mica**, **Acrylic**, and **Frosted Glass** window materials and live accent-color synchronization across the desktop app and browser extension.
- **Standard & Radial Progress Dialogs:** Switch between a tabbed horizontal progress dialog and a compact circular progress ring anytime, plus a clean dedicated **Download Complete** dialog.
- **Smart Organization:** Automatically creates and routes files into category subfolders (`Archives`, `Audio`, `Documents`, `Software`, `Videos`, `Other`), keeps finished transfers neatly separated in the **Finished** tab, and supports multi-select batch actions.
- **Queues, Scheduler & Power Actions:** Run multiple queues with configurable concurrency, smart context-aware Start/Stop Queue controls, scheduled start/stop windows, global or per-file bandwidth limits, and unattended completion actions (Disconnect Wi-Fi, Exit, Shut down, Sleep, Hibernate).
- **On-Demand Speed Test:** Measure live download and upload bandwidth directly from the status bar with zero background traffic.

### Browser Integration (Chrome, Edge, Brave)
- **Manifest V3 Extension:** Intercepts downloads cleanly with a safe pause/resume fallback if the desktop app is unreachable.
- **Floating Media & Subtitle Panel:** Detects video resolutions, audio tracks, embedded iframe players, and subtitles (`.vtt`, `.srt`, `.ass`, `.ttml`) with theme-matched glass styling.
- **Zero Open Network Ports:** Communicates strictly via Chromium Native Messaging (`stdio`) and `CurrentUserOnly` Windows Named Pipes.

---

## Screenshots

### Standard & Radial Progress Dialogs
| Standard View | Radial View |
|---|---|
| ![Standard Progress Dialog](docs/screenshots/progress_window_standard.png) | ![Radial Progress Dialog](docs/screenshots/progress_window_radial.png) |

### Browser Extension & Floating Media Panel
| Extension Popup | Floating Media Panel |
|---|---|
| ![Browser Extension Popup](docs/screenshots/extension_1.jpg) | ![Floating Media Panel](docs/screenshots/extension_2.jpg) |

*(Optional: once you crop `mainwindow_acrylic.jpg` to remove desktop icons, you can swap it in as the Hero image or add a `### Acrylic Translucency` image right below the tables above.)*

---

## Privacy & Security

- **Local-Only Operation:** Zero telemetry, zero analytics, and zero accounts. See [`PRIVACY.md`](PRIVACY.md) for the full Privacy Policy and complete list of network requests.
- **Encrypted Credentials at Rest:** Active session cookies and manual proxy passwords are encrypted with per-user Windows DPAPI (`CryptProtectData`), and transfer cookies are wiped automatically upon completion or cancellation.
- **Windows SmartScreen Integration:** Applies sanitized NTFS `Zone.Identifier` (Mark-of-the-Web) metadata to completed downloads and includes built-in asynchronous SHA-256 verification in **Properties**.
- **Full Proxy Support:** Supports Windows System Proxy, Direct (No Proxy), and manual `HTTP`, `HTTPS`, and `SOCKS5` proxies across direct transfers, HLS streams, and `yt-dlp`.

---

## Installation

### Windows GUI Installer (Recommended)
1. Download **`RiftDM-Setup-1.0.11-x64.exe`** from GitHub Releases (or **Actions → latest green run → Artifacts → `RiftDM-Setup-x64`**).
2. Run the installer — it installs **RiftDM**, pre-bundles verified `yt-dlp` and `Deno` helpers in `Tools\`, registers browser Native Messaging integration automatically, and creates Start Menu / Desktop shortcuts.
3. To enable the browser extension in Chrome, Edge, or Brave: open `chrome://extensions` (or `edge://extensions`), enable **Developer mode**, click **Load unpacked**, and select the `Extension` folder inside your RiftDM install directory (accessible via **Start Menu → RiftDM → Browser Extension Folder**).

### Portable Package
1. Download **`RiftDM-win-x64-Portable.zip`** and extract it anywhere.
2. Launch **`RiftDM.exe`**.

---

## Build Verification & Releases

- **Transparent CI Builds:** All official release installers and portable packages are compiled directly from this public repository on GitHub-hosted Actions runners after all automated engine tests pass.
- **SHA-256 Checksums:** Every release includes `SHA256SUMS.txt` so you can verify installer integrity before running it (`Get-FileHash RiftDM-Setup-1.0.11-x64.exe -Algorithm SHA256`), and RiftDM's built-in 1-click updater enforces SHA-256 verification automatically.
- **Code Signing Status:** Official builds are currently **unsigned**, so Windows SmartScreen may show an "Unknown publisher" prompt on first launch. You can verify the SHA-256 hash against `SHA256SUMS.txt` or build directly from source below.
- **Third-Party Provenance:** Pre-bundled open-source helpers (`yt-dlp.exe`, `deno.exe`) are pinned to explicit upstream versions and verified against their official upstream SHA-256 manifests during CI.

---

## Building & Testing From Source

**Requirements:** Windows 10/11 (x64), [.NET 10 SDK (LTS)](https://dotnet.microsoft.com/), and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php) to compile the installer.

```powershell
# Run automated engine unit & loopback HTTP integration tests
dotnet test Tests/RiftDM.Tests.csproj -c Release

# Publish standalone Windows x64 Native AOT binary
dotnet publish RiftDM.csproj -c Release -r win-x64 -p:RiftRepoSlug=<owner>/RiftDM -o publish

# Build Windows GUI installer (requires Inno Setup 6)
iscc /DMyAppVersion=1.0.11 Installer\RiftDM.iss