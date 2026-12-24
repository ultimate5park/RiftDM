# RiftDM — Microsoft Store (MSIX) Packaging & Resubmission Guide

This branch (`store`) packages **RiftDM** as a Microsoft Store `.msix` app without modifying your `main` branch installer/portable pipeline.

`unvirtualizedResources` has been **removed** from `MSIX/Package.appxmanifest` so certification only reviews `runFullTrust` (which already passed review).

---

## 1. What Changed for Resubmission (`1.0.13.1`)

- **Removed `unvirtualizedResources`** and removed `RegistryWriteVirtualization="disabled"` / `FileSystemWriteVirtualization="disabled"`.
- **Added native MSIX `windows.startupTask`** (`Enabled="false"` by default, managed in Windows Settings → Startup apps).
- **Non-virtualized browser bridge (`%USERPROFILE%\.riftdm\`):** Store builds stage `com.riftdm.host.json`, the mirrored `Extension\` folder, and `Connect-RiftDM-Browsers.reg` / `Disconnect-RiftDM-Browsers.reg` in `%USERPROFILE%\.riftdm\` (no popups on startup).
- **Explicit user-triggered Connect & Clean Up buttons (`Settings → Browser`):**
  - Clicking **Connect Browser** launches `Connect-RiftDM-Browsers.reg` directly so Windows asks the user for confirmation (falling back to highlighting the `.reg` file in Explorer if cancelled/blocked).
  - Clicking **Clean Up** deletes `%USERPROFILE%\.riftdm\` bridge files and opens `Disconnect-RiftDM-Browsers.reg` so users can remove browser registry entries cleanly before uninstalling.

---

## 2. Partner Center Resubmission Checklist

1. Push to `store` and download **`RiftDM-1.0.13.1-x64.msix`** from **Actions → Build RiftDM Microsoft Store MSIX**.
2. In Partner Center → **RiftDM** → open your submission:
   - **Packages:** Remove `1.0.13.0` and upload **`RiftDM-1.0.13.1-x64.msix`**. Confirm the only restricted capability listed is **`runFullTrust`**.
   - **Properties → Support info:** Fill in your **Website** (`https://github.com/ultimate5park/RiftDM`) and **Support contact info** (`https://github.com/ultimate5park/RiftDM/issues` or your support email).
   - **Submission options → Restricted capabilities:** Paste the short `runFullTrust` justification below.
   - **Submission options → Notes for certification:** Paste the reviewer test note below.
3. Click **Submit for certification**.

---

## 3. Ready-to-Paste Text for **Restricted capabilities** (`runFullTrust` only)

> RiftDM is a native Windows desktop download manager (.NET 10 Native AOT, Avalonia UI). `runFullTrust` is required to save user-initiated downloads to user-chosen folders (such as Downloads or external drives), apply Windows Mark-of-the-Web (`Zone.Identifier`) metadata, run bundled media helpers (`Tools\yt-dlp.exe`, `Tools\deno.exe`), and communicate with our browser extension via stdio Native Messaging and `CurrentUserOnly` Named Pipes. All app and helper updates ship exclusively via the Microsoft Store.

---

## 4. Ready-to-Paste Text for **Notes for certification**

> Per the previous certification report (Policy 10.6.3), we have completely removed the `unvirtualizedResources` capability and all virtualization-disable flags from `AppxManifest.xml`. Only `internetClient` and `runFullTrust` remain.
>
> Support & developer website: https://github.com/ultimate5park/RiftDM (Issues: https://github.com/ultimate5park/RiftDM/issues)
>
> Test steps:
> 1. Launch RiftDM (no UAC or elevated prompts on startup).
> 2. Click Add URL and enter a public HTTPS test file (e.g., https://ash-speed.hetzner.com/100MB.bin).
> 3. Click Start Download to verify segmented downloading, pause/resume, and completion.
> 4. Optional browser integration & uninstall cleanup are explicitly user-initiated in Settings -> Browser (Connect Browser / Clean Up).
