# RiftDM Privacy Policy

**Last Updated:** December 2026

RiftDM is designed to operate locally on your Windows device. **This program does not collect, store, or transmit personal data, analytics, crash reports, or usage telemetry to the developers or any third party.**

## Network Activity

RiftDM only connects to external networked systems in the following cases:

- **User-Initiated Downloads & Browser Handoffs:** Connects directly to the download URLs you add or capture from your browser extension, sending only the headers/cookies scoped to that specific target origin.
- **Software Updates:**
  - **Microsoft Store Edition:** In-app GitHub update checks and background helper self-updates are completely disabled; all app and bundled helper updates are delivered exclusively through the Microsoft Store.
  - **GitHub Installer & Portable Editions (Configurable):** By default, RiftDM checks GitHub Releases (`api.github.com` / `github.com`) **weekly** for newer versions and notifies you without downloading anything automatically. In **Settings → Updates**, you can switch to **Manual only** (zero automatic update checks), **Auto-download & notify**, or **Auto-download & install** (idle / outside Active Hours). All downloaded installers are verified against official SHA-256 checksums before launch.
- **Speed Test (User-Initiated):** When you click the speed test button in the status bar, RiftDM measures bandwidth on demand.
- **Media Helper Maintenance:** Official releases bundle version-pinned, SHA-256-verified `yt-dlp.exe` and `deno.exe`. In GitHub editions, if `yt-dlp.exe` is older than 14 days (and **Auto-update yt-dlp helper** is enabled in **Settings → Updates**), RiftDM runs `yt-dlp`'s built-in update check (`yt-dlp -U`) in the background so streaming downloads continue to work (disabled in the Microsoft Store edition). If disabled, sites that change their player format may fail until `yt-dlp.exe` is updated manually or via a newer RiftDM release. If a local solver component is missing on first YouTube probe, `yt-dlp` may fetch its official `ejs:github` challenge solver component into local cache.

## Local Data Storage

- Download history, settings, and queue schedules are stored locally in `%APPDATA%\RiftDM\` (or inside the MSIX per-app container in the Microsoft Store edition).
- Verified update installers and short-lived temporary helper files (deleted immediately after each transfer) are stored locally in `%LOCALAPPDATA%\RiftDM\`.
- In the **Microsoft Store edition**, browser extension bridge files (`com.riftdm.host.json`, mirrored `Extension\` folder, and user-triggered `Connect-RiftDM-Browsers.reg` / `Disconnect-RiftDM-Browsers.reg`) are stored in `%USERPROFILE%\.riftdm\` and can be removed cleanly anytime via **Settings → Browser → Clean Up**.
- Active session cookies and manual proxy passwords are encrypted at rest using per-user Windows DPAPI (`CryptProtectData`), and transfer cookies are cleared automatically when a download finishes or is cancelled.
- Uninstalling the GitHub edition includes an option to remove `%APPDATA%\RiftDM` completely.

## Contact

For privacy or security questions, please open an issue on the [RiftDM GitHub repository](https://github.com/ultimate5park/RiftDM/issues).
