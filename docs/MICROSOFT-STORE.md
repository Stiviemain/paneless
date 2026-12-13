# Microsoft Store Submission Guide (MSIX)

This guide covers registering for Microsoft Partner Center as an individual developer (free), building a Store-ready `.msix` package, validating it locally, and submitting Paneless.

---

## 1. Register as an Individual Developer (Free)

Microsoft waived the one-time individual registration fee in 2025.

1. Sign in with your Microsoft account at <https://storedeveloper.microsoft.com>.
2. Choose **Individual** developer registration and complete identity verification (government photo ID + live selfie via mobile).
3. Wait for Partner Center account approval.

---

## 2. Reserve the App & Copy Product Identity

1. In Partner Center (**Apps and games -> New product -> MSIX or PWA app**), reserve the name **`Paneless`** (or choose the exact public display name you want to ship).
2. Open **Product management -> Product identity** and copy these three values exactly:
   - **`Package/Identity/Name`** (e.g. `12345YourName.Paneless`)
   - **`Package/Identity/Publisher`** (e.g. `CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX`)
   - **`Package/Properties/PublisherDisplayName`**

---

## 3. Build the Store MSIX Package

Prerequisites:
- **.NET 10 SDK**
- **Windows 10/11 SDK** (`makeappx.exe`, `makepri.exe`, `signtool.exe` under `C:\Program Files (x86)\Windows Kits\10\bin\10.*\x64`)

1. Refresh MSIX visual assets if the logo changed:
   ```powershell
   .\tools\make-msix-assets.ps1
   ```
2. Build an unsigned Store `.msix` (Microsoft signs Store submissions automatically after upload — no paid Authenticode certificate is required):
   ```powershell
   .\build-msix.ps1 `
     -PackageName "<Identity Name>" `
     -Publisher "<CN=Publisher GUID>" `
     -PublisherDisplayName "<Your Publisher Display Name>" `
     -MsixVersion "1.0.0.0"
   ```
   Or export them once in your shell as `MSIX_PACKAGE_NAME`, `MSIX_PUBLISHER`, and `MSIX_PUBLISHER_DISPLAY_NAME` and run `.\build-msix.ps1`.
3. Note on versioning:
   - MSIX `<Identity Version>` must always be **4 numeric parts ending in `.0`** (`Major.Minor.Patch.0`), because the Microsoft Store reserves the 4th segment.
   - The script writes the output package to `releases\Paneless-<version>-win-x64.msix`.

---

## 4. Optional Local Sideload & WACK Verification

Before uploading to Partner Center, you can test installation and Microsoft Store certification rules locally:

1. Build a locally self-signed test `.msix`:
   ```powershell
   .\build-msix.ps1 -SelfSign
   ```
2. Trust the generated `releases\Paneless-<version>-win-x64.cer` certificate in **`LocalMachine\TrustedPeople`** (Administrator PowerShell):
   ```powershell
   Import-Certificate -FilePath .\releases\Paneless-<version>-win-x64.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
   ```
3. Double-click the `.msix` (or run `Add-AppxPackage`) to verify:
   - **Settings -> Updates & backup** shows that updates are managed by the Microsoft Store (no self-update toggles).
   - **Settings -> General -> Start-up and notification area** opens Windows Startup Apps settings (`ms-settings:startupapps`) instead of touching `HKCU\...\Run`.
   - **`paneless.exe --help` / `--demo`** works from the WindowsApps execution alias (`%LOCALAPPDATA%\Microsoft\WindowsApps\paneless.exe`).
4. Run **Windows App Certification Kit (`appcertui.exe`)** from the Start menu on the installed package (Desktop App tests).
   - Do **not** depend on self-signing for Partner Center — build without `-SelfSign` (using your real Partner Center identity) for Store submission.

---

## 5. Store Listing Checklist

- **Package:** Upload `releases\Paneless-<version>-win-x64.msix` (built with your Partner Center identity and a `.0` revision).
- **Privacy policy URL:**
  `https://github.com/Stiviemain/paneless/blob/main/PRIVACY.md`
  *(Be sure `PRIVACY.md` is pushed to `main` before submitting!)*
- **Store Logo (300x300 PNG):** `packaging\store\StoreIcon-300x300.png`
- **Screenshots:** Upload screenshots from `docs\images\` (`1366x768` or higher PNG).
- **Age rating (IARC):** Complete the short questionnaire (General / Utilities, all "No" -> typically rated 3+ / Everyone).
- **Support / Website URLs:**
  - Website: `https://github.com/Stiviemain/paneless`
  - Support contact: `https://github.com/Stiviemain/paneless/issues`
- **Ko-fi link compliance:** Paneless's Settings link to Ko-fi is a voluntary open-source donation link that unlocks no features or digital goods; Win32 desktop apps with `runFullTrust` are permitted to include non-feature donation/external links without Store commerce APIs (Store Policy 10.8.7).
- **Capabilities note:** Because `AppxManifest.xml` declares `<rescap:Capability Name="runFullTrust" />`, Partner Center asks for justification during submission. Paste the notes below into **Notes for certification**.

---

## 6. Copy-Paste Notes for Certification

> **Why `runFullTrust` is required:**
> Paneless is a Win32 desktop companion application built with .NET 10 and Avalonia that bundles and executes open-source `adb.exe` (Android SDK Platform Tools) and `scrcpy.exe` as child processes over USB and local Wi-Fi to mirror Android device screens, host individual Android app windows on the desktop, transfer user-selected files, and run user-initiated automation. AppContainer sandboxing prevents spawning and communicating with desktop `adb`/`scrcpy` binaries and USB/LAN device sockets.
>
> **How reviewers can evaluate without an Android device:**
> Launch Paneless normally and run with `--demo` from Windows Terminal (`paneless.exe --demo`), or click **"Open setup guide…"** under **Settings -> About & support** to inspect all views cleanly with sample devices.
>
> **Microsoft Store compliance:**
> When packaged with Microsoft Store identity (`GetCurrentPackageFullName`), Velopack self-updating and background GitHub release polling are completely disabled (`AppPaths.IsWindowsPackaged`), Settings hides all external self-update controls, and autostart uses the declarative `windows.startupTask` manifest extension rather than Registry Run keys.

---

## 7. Publishing Subsequent Releases

1. Bump `<Version>` in `src\Paneless.App\Paneless.App.csproj` (keep an increasing 3-part base `X.Y.Z` so `-MsixVersion` produces strictly greater `X.Y.Z.0`).
2. Rebuild:
   ```powershell
   .\build-msix.ps1 -PackageName "<Identity Name>" -Publisher "<CN=Publisher GUID>" -PublisherDisplayName "<Your Publisher Display Name>" -MsixVersion "X.Y.Z.0"
   ```
3. Create a new submission in Partner Center, upload the new `.msix`, and submit.
