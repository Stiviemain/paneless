# Privacy Policy for Paneless

**Last updated:** December 2026

Paneless is an open-source desktop application that connects your PC to your own Android devices over USB or your local network. Your data belongs to you.

## 1. Data Collection

Paneless collects **no** telemetry, analytics, usage tracking, advertising identifiers, or crash reports. Nothing is transmitted to the developer or to third parties.

## 2. Local Storage

All configuration and device data remain strictly on your local computer:

- Settings, device groups, remote app shortcuts, scripts, and automation rules are stored in your local user folder (`%LOCALAPPDATA%\Paneless` on Windows or `~/.config/paneless` on Linux).
- Optional device unlock PINs or passwords (if you choose to save them) are encrypted using your operating system's credential protection (Windows DPAPI `CurrentUser` encryption on Windows or Secret Service via `secret-tool` on Linux).
- Diagnostic logs are written only to your local temporary/state folder (`%TEMP%\paneless` on Windows or `~/.local/state/paneless/logs` on Linux) and never uploaded anywhere.

## 3. Network Access & Device Communication

Paneless only communicates over:

- **USB / Local Wi-Fi (ADB & scrcpy):** Direct connections to Android devices that you explicitly pair and authorize on your computer or local network.
- **Optional Localhost Bridges (`127.0.0.1`):** Local browser tab integration and optional local MCP AI assistant bridge bound strictly to loopback (`127.0.0.1`), disabled or opt-in according to your Settings.
- **Updates:** Copies distributed through the **Microsoft Store** receive updates exclusively through the Microsoft Store and do not perform background GitHub update checks. Standalone GitHub releases only contact GitHub Releases when automatic or manual update checks are enabled.

## 4. Bundled Third-Party Software

The Windows and Linux distributions bundle open-source **scrcpy** (Apache-2.0) and **Android SDK Platform Tools (`adb`)** (Apache-2.0) strictly to mirror and communicate with your local Android devices.

## 5. Contact

Questions or privacy concerns can be reported on GitHub:
<https://github.com/Stiviemain/paneless/issues>
