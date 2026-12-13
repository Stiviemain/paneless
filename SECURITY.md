# Security policy

## Supported platforms and versions

Only the newest release gets security fixes across supported platforms (**Windows 10/11 x64** and **Linux x86_64**). Paneless is in beta.

| Version | Supported |
|---|---|
| Newest release (1.0 beta) | ✅ |
| Older betas | ❌ |

## Reporting a vulnerability

**Please don't open a public issue for security problems.** Private Vulnerability Reporting is enabled on GitHub: on this repository, go to **Security › Report a vulnerability**.

Include what's affected, how to reproduce it, and what an attacker could do with it. You'll get an answer within a week. Once a fix is released, you're credited in the changelog (unless you'd rather not be).

## What Paneless protects, and what it doesn't

- **Unlock codes** are encrypted for your Windows account with DPAPI (on macOS the Keychain, on Linux the Secret Service via `secret-tool`). Anyone who can run programs as your user account can decrypt them, as with saved browser passwords. Unlock codes are never included in Settings backups.
- A code is only typed after Paneless confirms the device is locked with its lock screen in front. One failed try pauses auto-unlock for that device.
- **On-device helper daemon (`paneless-helper`):** runs ephemerally in `/data/local/tmp` over ADB loopback port forwarding and requires a per-session 256-bit authentication token delivered via `--auth-stdin`. All path operations verify canonical confinement and reject traversal/null bytes.
- **Browser tabs (`BrowserBridgeServer`):** listens strictly on `127.0.0.1`, sets strict security headers and script-nonce CSP, and requires per-session bearer/query tokens plus `Host` and `Origin` checks on WebSocket upgrades and API requests.
- **Logs & sensitive data:** logs reside in `%TEMP%\paneless` on Windows and `$XDG_STATE_HOME/paneless/logs` (`~/.local/state/paneless/logs`) on Linux (created with `0700`/`0600` permissions on Linux). Clipboard reads triggered by AI assistants and detected OTP alerts avoid logging secrets in plaintext.
- **Wireless debugging** (adb) gives full control of a device to every computer it's paired with. This is Android's design, not Paneless's. Pair only computers you trust, and remove old pairings in *Developer options › Wireless debugging › Paired devices*.
- Paneless talks to your devices locally over your own network. The only network traffic outside your LAN is:
  - automatic update checks against GitHub Releases (over HTTPS; can be turned off in *Settings › Updates*);
  - optional AI assistants connected through MCP: Paneless listens on a current-user-only local pipe, defaults to **Deny** when interactive confirmation times out, never grants blanket approval for destructive/filesystem actions, and never exposes unlock codes. Data an assistant reads becomes part of your conversation with that AI service.
- Scripts run adb commands with the device permissions adb has. Built-in scripts that change a lot ask before running. Imported scripts are previewed first and ask before running; review scripts from others before you run them.
