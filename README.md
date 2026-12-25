# RiftDM

**The next-generation Windows download manager.** Fast, lightweight, and built natively for Windows 11 with **.NET 10 Native AOT** and **Avalonia UI**. Designed for speed, crash-safe reliability, and a clean glass interface without bloated runtimes or FFmpeg dependencies.

<a href="https://apps.microsoft.com/detail/9N8MJHLVW50D">
  <img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200" alt="Download from Microsoft Store" />
</a>

> **Now available on the [Microsoft Store](https://apps.microsoft.com/detail/9N8MJHLVW50D)!** Signed by Microsoft (zero SmartScreen warnings) with automatic Store updates. Also available below as a standalone Windows Installer and Portable `.zip` on [GitHub Releases](https://github.com/ultimate5park/RiftDM/releases).

![RiftDM Main Window](docs/screenshots/main_window.png)

---

## Key Features

### High-Performance Transfer Engine
- **Dynamic Work-Stealing Segmentation:** Splits downloads across parallel connections and dynamically reassigns idle workers to halve remaining blocks, eliminating tail-end slowdowns on both small and multi-GB files.
- **NTFS Sparse Direct-Write:** Writes blocks directly to their final file offsets with zero post-download file merging step.
- **Crash-Safe Resume & Anti-Corruption Verification:** Flushes and checkpoints block progress to disk every 8 seconds, enforces strict `Content-Range` and `ETag` / `If-Range` validation, validates partial files on resume, and performs a 64 KB bit-for-bit overlap check when resuming from a refreshed URL.
- **Pure C# Media Pipeline (Zero FFmpeg):** Built-in C# remuxing for MP4, fragmented MP4, MPEG-TS, and HLS streams (including clear-key AES-128 HLS) paired with version-pinned, SHA-256-verified `yt-dlp` and `Deno` helpers. *(DRM-protected streams and encrypted DASH are not supported.)*

### Modern Windows 11 Interface
- **Native Translucency & Live Theming:** Dark and Light modes with **Solid**, **Mica**, **Acrylic**, and **Frosted Glass** window materials, crisp opaque right-click menus, and live accent-color synchronization across the desktop app and browser extension.
- **Standard & Compact Horizontal Radial HUD:** State-aware glass-gradient progress bars and a redesigned Horizontal Radial HUD with live speed sparkline, unified **Status**, **Speed Limit**, and **On Completion** tabs, and an optional setting to run downloads quietly without popping up the progress dialog.
- **Smart Organization:** Automatically creates and routes files into category subfolders (`Archives`, `Audio`, `Documents`, `Software`, `Videos`, `Other`), keeps finished transfers neatly separated in the **Finished** tab, handles numbered duplicates cleanly (`filename(1).ext`), and supports multi-select batch actions.
- **Queues, Scheduler & Power Actions:** Run multiple queues with configurable concurrency, smart context-aware Start/Stop Queue controls, scheduled start/stop windows, global or per-file bandwidth limits, and unattended completion actions (Disconnect Wi-Fi, Exit, Shut down, Sleep, Hibernate).
- **Flexible Software Updates:** Automatic updates via the **Microsoft Store**, or a dedicated **Settings → Updates** tab in GitHub builds with four modes (**Manual only**, **Auto-check & notify**, **Auto-download & notify**, and **Auto-download & install** outside Active Hours) plus an optional toggle to disable background `yt-dlp -U` helper updates (if disabled, streaming sites that change their player format may fail until `yt-dlp.exe` is updated manually or via a newer RiftDM release).
- **On-Demand Speed Test:** Measure live download and upload bandwidth directly from the status bar with zero background traffic.

### Browser Integration (Chrome, Edge, Brave)
- **Manifest V3 Extension & Customizable Capture Rules:** Intercepts downloads with a safe pause/resume fallback and automatically syncs your **Auto-Capture File Types** and **Minimum File Size** rules from **Settings → Browser**.
- **Draggable Floating Media & Subtitle Panel:** Anchors cleanly to video players (including embedded iframes and Shadow DOM players), drags smoothly anywhere in the browser window, and detects video qualities, audio tracks, and subtitles (`.vtt`, `.srt`, `.ass`, `.ttml`).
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
| ![Browser Extension Popup](docs/screenshots/extension_1.png) | ![Floating Media Panel](docs/screenshots/extension_2.png) |

---

## Installation

### Which Edition Should I Choose?

| Feature | Microsoft Store *(Recommended)* | GitHub Installer (`.exe`) | Portable (`.zip`) |
|---|---|---|---|
| **Code Signing / SmartScreen** | **Signed by Microsoft** (no SmartScreen warnings) | Unsigned (verify via `SHA256SUMS.txt`) | Unsigned (extract & run) |
| **Updates** | Automatic via Microsoft Store | Built-in updater (**Settings → Updates**) | Manual / check-and-notify |
| **Start With Windows** | Native **Windows Settings → Apps → Startup** | In-app toggle (**Settings → General**) | In-app toggle (**Settings → General**) |
| **Browser Extension Bridge** | One-time **Connect Browser** click in **Settings → Browser** *(details below)* | Registered automatically on install | Registered automatically on launch |

### 1. Microsoft Store (Recommended — Zero SmartScreen Warnings)
1. Install directly from the **[Microsoft Store](https://apps.microsoft.com/detail/9N8MJHLVW50D)**.
2. Launch **RiftDM** — direct downloads, queues, and pasted video links work immediately with no prompts.
3. To enable browser capture in Chrome, Edge, or Brave: open **Settings → Browser**, click **Install Extension** to load the extension folder (`%USERPROFILE%\.riftdm\Extension`), and click **Connect Browser** once to link your browser *(see explanation below)*.

### 2. Windows GUI Installer (GitHub Releases)
1. Download **`RiftDM-Setup-1.0.140.0-x64.exe`** from [GitHub Releases](https://github.com/ultimate5park/RiftDM/releases) (or **Actions → latest green run → Artifacts → `RiftDM-Setup-x64`**).
2. Run the installer — it installs **RiftDM**, pre-bundles verified `yt-dlp` and `Deno` helpers in `Tools\`, registers browser Native Messaging integration automatically, and creates Start Menu / Desktop shortcuts.
3. To enable the browser extension in Chrome, Edge, or Brave: open `chrome://extensions` (or `edge://extensions`), enable **Developer mode**, click **Load unpacked**, and select the `Extension` folder inside your RiftDM install directory (accessible via **Start Menu → RiftDM → Browser Extension Folder**).

### 3. Portable Package
1. Download **`RiftDM-win-x64-Portable.zip`** from [GitHub Releases](https://github.com/ultimate5park/RiftDM/releases) and extract it anywhere.
2. Launch **`RiftDM.exe`**.

---

## Microsoft Store Edition: Differences & Why You See a Registry Prompt

To keep the Microsoft Store build compliant with Windows MSIX sandboxing and Microsoft Store policies (without opening any localhost network ports), the Store edition includes a few intentional adjustments compared to the GitHub `.exe` installer:

### Why Does "Connect Browser" Trigger a Windows Registry / UAC Prompt?
- **How Chromium browsers connect to desktop apps:** Chrome, Edge, Brave, Vivaldi, and Opera discover Native Messaging extensions by reading a per-user registry key (`HKEY_CURRENT_USER\Software\<Browser>\NativeMessagingHosts\com.riftdm.host`) that points to a local JSON manifest file.
- **Why MSIX can't register it silently:** Microsoft Store MSIX apps run with registry and `%APPDATA%` write virtualization enabled by default (Microsoft Store Policy 10.6.3 restricts disabling virtualization). Any registry key RiftDM writes directly from inside the Store container is hidden from external browsers.
- **How the safe, user-controlled workaround works:**
  - RiftDM **never** triggers a Registry or UAC prompt automatically on startup.
  - Only when you explicitly open **Settings → Browser** and click **Connect Browser**, RiftDM creates a small plain-text file at **`%USERPROFILE%\.riftdm\Connect-RiftDM-Browsers.reg`** and opens it in Windows Registry Editor so you can approve it.
  - **100% transparent & inspectable:** If you cancel the prompt, RiftDM highlights `Connect-RiftDM-Browsers.reg` in File Explorer so you can open it in **Notepad** first and verify every line. It only adds `HKEY_CURRENT_USER\Software\<Browser>\NativeMessagingHosts\com.riftdm.host` entries pointing to `%USERPROFILE%\.riftdm\com.riftdm.host.json` — nothing else in Windows is modified, and no localhost network ports are opened.

### Clean Uninstall (`Clean Up` Button)
Before uninstalling the Microsoft Store version, open **Settings → Browser** and click **Clean Up**. This removes `%USERPROFILE%\.riftdm\` and opens **`Disconnect-RiftDM-Browsers.reg`** to delete those exact `NativeMessagingHosts\com.riftdm.host` registry entries so nothing is left behind.

### Other Store-Edition Adjustments
- **Store-Managed Updates (Policy 10.2.4):** The in-app GitHub updater (**Settings → Updates**) and background `yt-dlp -U` self-updater are disabled in Store builds. All app and bundled helper (`yt-dlp.exe`, `deno.exe`) updates are delivered strictly through Microsoft Store updates.
- **Native Windows Startup:** Auto-start uses MSIX's native `StartupTask` — toggle it anytime in **Windows Settings → Apps → Startup**.
- **Accessible Extension Folder:** Because Windows restricts browsing inside `C:\Program Files\WindowsApps`, RiftDM mirrors its bundled `Extension` folder into `%USERPROFILE%\.riftdm\Extension` so you can easily load it into your browser.

---

## Privacy & Security

- **Local-Only Operation & Configurable Updates:** Zero telemetry, zero analytics, and zero accounts. The Microsoft Store edition updates exclusively via the Microsoft Store; GitHub builds check GitHub Releases **weekly** by default (switchable to **Manual only** anytime in **Settings → Updates**). See [`PRIVACY.md`](PRIVACY.md) for the full Privacy Policy and complete list of network requests.
- **Encrypted Credentials at Rest:** Active session cookies and manual proxy passwords are encrypted with per-user Windows DPAPI (`CryptProtectData`), transfer cookies are wiped automatically upon completion or cancellation, and sensitive credentials are kept off helper process command lines.
- **Windows SmartScreen Integration:** Applies sanitized NTFS `Zone.Identifier` (Mark-of-the-Web) metadata to completed downloads and includes built-in asynchronous SHA-256 verification in **Properties**.
- **Full Proxy Support:** Supports Windows System Proxy, Direct (No Proxy), and manual `HTTP`, `HTTPS`, and `SOCKS5` proxies across direct transfers, HLS streams, and `yt-dlp`.

---

## Build Verification & Releases

- **Transparent CI Builds:** All official release installers, portable packages, and Store MSIX packages are compiled directly from this public repository on GitHub-hosted Actions runners after all automated engine tests pass.
- **Code Signing Status:**
  - **Microsoft Store Edition:** Certified and **signed by Microsoft**, delivering zero SmartScreen warnings on Windows 10 and 11.
  - **GitHub Releases (`.exe` / Portable `.zip`):** Currently **unsigned**, so Windows SmartScreen may show an "Unknown publisher" prompt on first launch. You can install from the [Microsoft Store](https://apps.microsoft.com/detail/9N8MJHLVW50D), verify the SHA-256 hash against `SHA256SUMS.txt`, or build directly from source below.
- **SHA-256 Checksums:** Every GitHub Release includes `SHA256SUMS.txt` (`Get-FileHash RiftDM-Setup-1.0.140.0-x64.exe -Algorithm SHA256`), and RiftDM's built-in updater re-verifies SHA-256 checksums automatically before launching any update.
- **Third-Party Provenance:** Pre-bundled open-source helpers (`yt-dlp.exe`, `deno.exe`) are pinned to explicit upstream versions and verified against their official upstream SHA-256 manifests during CI.

---

## Building & Testing From Source

**Requirements:** Windows 10/11 (x64), [.NET 10 SDK (LTS)](https://dotnet.microsoft.com/), and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php) (6.6+) to compile the installer.

```powershell
# Run automated engine unit & loopback HTTP integration tests
dotnet test Tests/RiftDM.Tests.csproj -c Release

# Publish standalone Windows x64 Native AOT binary
dotnet publish RiftDM.csproj -c Release -r win-x64 -p:RiftRepoSlug=ultimate5park/RiftDM -o publish

# Build Windows GUI installer (requires Inno Setup 6.6+)
iscc /DMyAppVersion=1.0.140.0 Installer\RiftDM.iss
```

> **Note:** Local builds leave `RiftRepoSlug` empty by default (disabling in-app update checks) unless `-p:RiftRepoSlug=ultimate5park/RiftDM` is passed to `dotnet publish`.

---

## Legal & User Responsibility Notice

RiftDM is a general-purpose Windows download manager intended solely for downloading publicly accessible files and content you are legally permitted to save.

- RiftDM **does not** circumvent DRM, paywalls, or access controls.
- Users are solely responsible for complying with all applicable copyright laws and the Terms of Service of any website they access.

---

## License

RiftDM is open-source software licensed under the **MIT License** — see [`LICENSE`](LICENSE) for details.

Third-party frameworks, fonts, and external command-line tools are documented in [`THIRD-PARTY-LICENSES.txt`](THIRD-PARTY-LICENSES.txt).
