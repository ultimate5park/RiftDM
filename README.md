# RiftDM

**The next-generation Windows download manager.** Fast, lightweight, and built natively for Windows 11 with **.NET 10 Native AOT** and **Avalonia UI**. Designed for speed, crash-safe reliability, and a clean glass interface without bloated runtimes or FFmpeg dependencies.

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

## Privacy & Security

- **Local-Only Operation:** Zero telemetry, zero accounts, and zero background network activity unless you initiate a transfer, speed test, or update check.
- **Encrypted Credentials at Rest:** Active session cookies and manual proxy passwords are encrypted with per-user Windows DPAPI (`CryptProtectData`), and transfer cookies are wiped automatically upon completion or cancellation.
- **Windows SmartScreen Integration:** Applies sanitized NTFS `Zone.Identifier` (Mark-of-the-Web) metadata to completed downloads and includes built-in asynchronous SHA-256 verification in **Properties**.
- **Full Proxy Support:** Supports Windows System Proxy, Direct (No Proxy), and manual `HTTP`, `HTTPS`, and `SOCKS5` proxies across direct transfers, HLS streams, and `yt-dlp`.

---

## Installation

### Windows GUI Installer (Recommended)
1. Download **`RiftDM-Setup-1.0.12-x64.exe`** from GitHub Releases (or **Actions → latest green run → Artifacts → `RiftDM-Setup-x64`**).
2. Run the installer — it installs **RiftDM**, pre-bundles verified `yt-dlp` and `Deno` helpers in `Tools\`, registers browser Native Messaging integration automatically, and creates Start Menu / Desktop shortcuts.
3. To enable the browser extension in Chrome, Edge, or Brave: open `chrome://extensions` (or `edge://extensions`), enable **Developer mode**, click **Load unpacked**, and select the `Extension` folder inside your RiftDM install directory (accessible via **Start Menu → RiftDM → Browser Extension Folder**).

### Portable Package
1. Download **`RiftDM-win-x64-Portable.zip`** and extract it anywhere.
2. Launch **`RiftDM.exe`**.

---

## Building & Testing From Source

**Requirements:** Windows 10/11 (x64), [.NET 10 SDK (LTS)](https://dotnet.microsoft.com/), and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php) to compile the installer.

```powershell
# Run automated engine unit & loopback HTTP integration tests
dotnet test Tests/RiftDM.Tests.csproj -c Release

# Publish standalone Windows x64 Native AOT binary
dotnet publish RiftDM.csproj -c Release -r win-x64 -p:RiftRepoSlug=<owner>/RiftDM -o publish

# Build Windows GUI installer (requires Inno Setup 6)
iscc /DMyAppVersion=1.0.12 Installer\RiftDM.iss
```

> **Note:** Local builds leave `RiftRepoSlug` empty by default (disabling in-app update checks) unless `-p:RiftRepoSlug=<owner>/RiftDM` is passed to `dotnet publish`.

---

## Code Signing Policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- **Scope:** Only first-party Windows binaries compiled directly from this repository's source code (`RiftDM.exe` and `RiftDM-Setup-*-x64.exe`) are signed via GitHub Actions. Pre-bundled third-party open-source tools (`yt-dlp.exe`, `deno.exe`) and upstream runtime libraries keep their original upstream provenance and are never re-signed with RiftDM's certificate.
- **Team Roles:**
  - **Committers & Reviewers:** Repository maintainers (`RiftDM` project owners).
  - **Release Approvers:** Repository maintainers with interactive approval in SignPath (CI automation can only submit signing requests and cannot self-approve).
- **Privacy Policy:** RiftDM collects zero telemetry, zero analytics, and transmits no user data to SignPath or any third-party service.
- **Verification:** Official signed GitHub Releases include valid Authenticode signatures and SHA-256 checksums.

---

## Legal & User Responsibility Notice

RiftDM is a general-purpose Windows download manager intended solely for downloading publicly accessible files and content you are legally permitted to save.

- RiftDM **does not** circumvent DRM, paywalls, or access controls.
- Users are solely responsible for complying with all applicable copyright laws and the Terms of Service of any website they access.

---

## License

RiftDM is open-source software licensed under the **MIT License** — see [`LICENSE`](LICENSE) for details.

Third-party frameworks, fonts, and external command-line tools are documented in [`THIRD-PARTY-LICENSES.txt`](THIRD-PARTY-LICENSES.txt).
