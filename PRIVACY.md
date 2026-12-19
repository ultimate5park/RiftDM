# RiftDM Privacy Policy

**Last Updated:** December 2026

RiftDM is designed to operate locally on your Windows device. **This program does not collect, store, or transmit personal data, analytics, crash reports, or usage telemetry to the developers or any third party.**

## Network Activity

RiftDM only connects to external networked systems in the following cases:

- **User-Initiated Downloads & Browser Handoffs:** Connects directly to the download URLs you add or capture from your browser extension, sending only the headers/cookies scoped to that specific target origin.
- **Software Updates (Configurable):** By default, RiftDM checks GitHub Releases (`api.github.com` / `github.com`) **weekly** for newer versions and notifies you without downloading anything automatically. In **Settings → Updates**, you can switch to **Manual only** (zero automatic update checks), **Auto-download & notify**, or **Auto-download & install when idle**. All downloaded installers are verified against official SHA-256 checksums.
- **Speed Test (User-Initiated):** When you click the speed test button in the status bar, RiftDM measures bandwidth on demand.
- **Media Helper Maintenance:** If the bundled `yt-dlp.exe` binary is older than 14 days, RiftDM runs `yt-dlp`'s built-in update check in the background so streaming downloads continue to work.

## Local Data Storage

- Download history, settings, and queue schedules are stored locally in `%APPDATA%\RiftDM\`.
- Active session cookies and manual proxy passwords are encrypted at rest using per-user Windows DPAPI (`CryptProtectData`), and transfer cookies are cleared automatically when a download finishes or is cancelled.
- Uninstalling RiftDM includes an option to remove `%APPDATA%\RiftDM` completely.

## Contact

For privacy or security questions, please open an issue on the [RiftDM GitHub repository](https://github.com/<your-username>/RiftDM/issues).
