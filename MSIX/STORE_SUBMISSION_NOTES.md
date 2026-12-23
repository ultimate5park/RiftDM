# RiftDM — Microsoft Store (MSIX) Packaging & Submission Guide

This branch (`store`) packages **RiftDM** as a Microsoft Store `.msix` app without modifying your `main` branch installer/portable pipeline.

---

## 1. Create Your Free Individual Microsoft Store Account

1. Go to **https://storedeveloper.microsoft.com** and choose **Individual developer (free)** (do not start inside legacy Partner Center billing flows).
2. Complete the quick government ID + phone selfie verification.
3. In **Partner Center → Apps and games → New product → MSIX or PWA app**, reserve the name **RiftDM**.
4. Open **Product management → Product Identity** and copy these three exact values:
   - **Package/Identity/Name** (e.g., `12345Ultimate5park.RiftDM`)
   - **Package/Identity/Publisher** (e.g., `CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX`)
   - **Package/Properties/PublisherDisplayName** (your verified Partner Center publisher name)

---

## 2. Configure GitHub Repository Variables (One-Time Setup)

In your GitHub repo, open **Settings → Secrets and variables → Actions → Variables** and add:

| Variable Name | Value from Partner Center → Product Identity |
|---|---|
| `MSIX_IDENTITY_NAME` | Your exact `Package/Identity/Name` |
| `MSIX_PUBLISHER` | Your exact `Package/Identity/Publisher` (`CN=...`) |
| `MSIX_PUBLISHER_DISPLAY_NAME` | Your exact `PublisherDisplayName` |

> If those variables are not set yet, `.github/workflows/build-msix.yml` falls back to safe test placeholders so you can verify CI builds green immediately. You **must** set all three real Partner Center values before uploading the `.msix` to Microsoft Store.

---

## 3. Upload the Unsigned `.msix` to Partner Center

1. Push to the `store` branch (or click **Actions → Build RiftDM Microsoft Store MSIX → Run workflow**).
2. Download the **`RiftDM-MSIX-Store-x64`** artifact and extract **`RiftDM-1.0.13.0-x64.msix`**.
3. Upload **`RiftDM-1.0.13.0-x64.msix`** directly in Partner Center → **Packages** (Microsoft automatically signs certified MSIX packages with Microsoft's Store certificate for free — no third-party certificate is needed).
4. Upload **`MSIX/Assets/StoreTile300x300.png`** as your 1:1 App tile icon in **Store listings**, along with your `docs/screenshots/*.png` images.

---

## 4. Restricted Capabilities Justification (Paste Into Partner Center)

In Partner Center → **Submission options → Notes for certification**, paste the following explanation for `runFullTrust` and `unvirtualizedResources`:

> **RiftDM** is a native Windows desktop download manager (built with .NET 10 Native AOT and Avalonia UI).
>
> 1. **`runFullTrust`:** Required to save user-selected downloads to arbitrary local folders (e.g., `Downloads` or user-chosen drives), spawn bundled CLI media helpers (`Tools\yt-dlp.exe`, `Tools\deno.exe`), apply Windows Mark-of-the-Web (`Zone.Identifier`) metadata, and communicate with our Chromium browser extension via standard Native Messaging (`stdio`) and `CurrentUserOnly` Named Pipes.
> 2. **`unvirtualizedResources` (`RegistryWriteVirtualization="disabled"`, `FileSystemWriteVirtualization="disabled"`):** Required strictly so external Chromium browsers (Chrome, Microsoft Edge, Brave) can discover RiftDM's standard Native Messaging Host registration (`HKCU\Software\Google\Chrome\NativeMessagingHosts\com.riftdm.host` and `HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.riftdm.host`) and read `%APPDATA%\RiftDM\com.riftdm.host.json` pointing to our stable AppExecutionAlias (`%LOCALAPPDATA%\Microsoft\WindowsApps\RiftDM.exe`). Without disabling HKCU/AppData write virtualization, external browser processes cannot see the virtualized host manifest and browser download capture cannot function.
> 3. **Store Compliance:** In Store builds (`RiftStoreBuild=true`), RiftDM disables its in-app GitHub self-updater and disables background `yt-dlp -U` self-updating so all app and bundled helper updates are delivered exclusively through Microsoft Store packages (Policy 10.2.4).
> 4. **Test Steps:** Launch RiftDM -> click **Add URL** -> enter any public HTTPS file URL (e.g., `https://ash-speed.hetzner.com/100MB.bin`) -> click **Start Download** to verify segmented downloading, pause/resume, and completion.
