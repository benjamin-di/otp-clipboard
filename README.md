# OTP Clipboard

Lightweight, privacy-first Windows utility that watches incoming Windows notifications (supported phone bridges by default), extracts one-time verification codes (OTPs), copies them privately to the clipboard, and offers a hover-pausing floating paste card.

Built with pure **.NET 8** (`net8.0-windows10.0.26100.0`) + WinRT + native Win32 — **zero WinUI 3 / Windows App Runtime dependency**.

## Features

- **Dual Notification Capture + Local Outlook**:
  - **Windows Toast Listener (`UserNotificationListener`)**: Captures incoming toast notifications directly in memory from supported phone bridges (**Phone Link**, **Sefirah**, and **KDE Connect**), local **Outlook**, or all Windows apps.
  - **Local Outlook (Direct Copy)**: Captures OTPs from Outlook running on the same PC (Classic Outlook `OUTLOOK.EXE` toasts + full-body COM Inbox inspection for long emails, and New Outlook for Windows toasts). Because Outlook is already accessible on the unlocked PC, local Outlook OTPs copy directly to the clipboard even when **Require Unlock (Windows Hello)** is enabled for phone-forwarded codes.
  - **Low-Latency Cached Phone Link UIA**: Automatically captures badge-only iPhone SMS from Phone Link's notification feed (even when minimized) using cached UI Automation elements triggered on notification database updates, without opening conversations or scrolling.
- **Multilingual OTP Extraction** (`OtpClipboard.Core`):
  - Supports English, German/Swiss TAN (`TAN`, `mTAN`, `photoTAN`, `Bestätigungscode`, `Sicherheitscode`, `Einmalpasswort`, `Prüfcode`, `Freigabecode`), Simplified & Traditional Chinese (`验证码`/`驗證碼`, `一次性密码`/`一次性密碼`, `安全码`/`安全碼`, `短訊碼`, etc.), and French/Spanish/Portuguese (`code de vérification`, `código`).
  - Handles standard 4–8 digit codes, Google `G-123456`, and hyphenated/spaced formats (`123-456`, `123 456`, `1234-5678`) normalized to digits.
  - Contextual fallback for short SMS (<= 220 chars) with OTP phrasing (`use ... to`, `enter ...`, `don't share`, `expires in`, `valid for`, `is your`).
  - Strict false-positive guards against currency amounts (`$`, `€`, `£`, `HKD`, `EUR`, `CHF`, `USD`, etc.), phone numbers, dates/times, >8-digit numbers, order IDs, card last-4 digits, and bare years (`1990`–`2099`).
  - ReDoS-protected (250ms regex timeout, 16 KB input cap).
- **Privacy-First Clipboard**:
  - Copies with `IsAllowedInHistory = false` and `IsRoamable = false` (never enters Windows Clipboard History or cloud sync).
  - Retries on transient `CLIPBRD_E_CANT_OPEN` locks.
  - **Auto-Clear Clipboard (60s)** enabled by default — only clears if the clipboard still holds the exact OTP copied.
  - **Zero-disk-secret policy**: notification text and OTPs are never written to disk; only boolean preferences are stored in `LocalFolder`.
- **Native Win32 Tray & Floating Paste Card**:
  - A non-activating floating paste card sits 16 logical pixels above the active monitor's work-area corner, showing the source and grouped digits for 20 seconds. Hovering pauses the countdown; switching windows or focusing an input keeps the card visible.
  - Click the card to type the original digits into the currently focused window (modifier keys suppress typing). Use `×` or right-click to dismiss. **Test Popup Preview** shows a synthetic example without changing the clipboard.
  - The tray status reports in-memory latency (milliseconds from notification event or manual scan to Windows accepting the clipboard write).
  - Tray menu: status header, `Recopy <masked>`, `Grant Notification Access...`, `Scan Current Notifications`, `Phone Bridges Only`, `Allow Local Bridge Pipe`, `Floating Paste Card`, `Auto-Clear Clipboard (60s)`, `Start with Windows`, `Pause / Resume`, `Exit`.
- **Optional Local Bridge Pipe & CLI (`otp-clipboard-send.exe`)**:
  - Off by default (**Allow Local Bridge Pipe**). When enabled, listens on `\\.\pipe\OtpClipboard.Ingest.v1` with an explicit `PipeSecurity` ACL (current user `ReadWrite` Allow + `NetworkSid` Deny), 1 s read timeout, 16 KiB cap, and 60 s bridge deduplication window.
  - See [docs/bridges.md](docs/bridges.md) for iPhone (iOS Shortcuts + `ntfy` / webhook) and Android (`SmsForwarder` / `MacroDroid`) recipes.

## Supported Phone Bridges

When **Phone Bridges Only** is enabled (default), OTP Clipboard accepts notifications from:

- **Microsoft Phone Link** (`Microsoft.YourPhone_8wekyb3d8bbwe` and Windows Cross Device Experience Host `MicrosoftWindows.CrossDevice_cw5n1h2txyewy`), plus cached UIA feed capture for badge-only iPhone SMS.
- **Sefirah** (`shrimqy.Seki-PhoneLink_*`).
- **KDE Connect** (Microsoft Store `KDEeV.KDEConnect_*` and desktop/SnoreToast `org.kde.kdeconnect*`).

> **Android 15+ note:** Android 15 restricts `NotificationListenerService`-based bridges (such as Sefirah and KDE Connect) from reading OTP/sensitive notifications by default. Grant the one-time permission over ADB for your Android bridge package:
>
> ```bash
> adb shell appops set <package> RECEIVE_SENSITIVE_NOTIFICATIONS allow
> ```

## Build, Test, and Install

Requires Windows 10/11 with **Developer Mode** enabled (`Settings → System → For developers → Developer Mode`) and the **.NET 8 SDK**.

```powershell
# Run unit tests
dotnet test -c Release -p:TreatWarningsAsErrors=true

# Build, register packaged app (zero certificates, zero Admin), and launch
.\scripts\install.ps1

# Uninstall
.\scripts\uninstall.ps1
```

On first launch, click **Allow** on the Windows Notification Access prompt so OTP Clipboard can read incoming phone bridge notifications.

On startup and resume, the first accessible Phone Link feed establishes a baseline so older cards are not copied unexpectedly. Subsequent notification updates trigger a debounced in-memory scan for new codes. Choose **Scan Current Notifications** to copy the newest available code on demand.

## Phone-Link-Free Relay (iPhone & Android)

For forwarding SMS codes over HTTPS without Microsoft Phone Link or Bluetooth:

- **Server:** Self-hosted ephemeral OIDC-backed SSE relay in [`relay/`](relay/README.md) (zero disk persistence for OTPs).
- **Windows / macOS Listener:** `otp-relay-listen` (`src/OtpClipboard.RelayClient`) or [`scripts/otp-relay-listen.sh`](scripts/otp-relay-listen.sh), feeding `OtpClipboard` over the opt-in local named pipe (`Allow Local Bridge Pipe`).
- **iPhone:** 1-tap signed Shortcut [`relay/ios/Forward-OTP.shortcut`](relay/ios/Forward-OTP.shortcut) — see [`relay/ios/README.md`](relay/ios/README.md).
- **WhatsApp codes (iPhone):** WhatsApp shows business codes only on the primary phone, so use Phone Link notifications at the desk or the 2-tap [`relay/ios/Forward-Copied-OTP.shortcut`](relay/ios/Forward-Copied-OTP.shortcut) (Copy code → Back Tap) — see [`relay/ios/README.md`](relay/ios/README.md#whatsapp--other-copy-code-apps-forward-copied-otpshortcut).
- **Android:** SmsForwarder webhook to `POST <relay>/api/otp`.

## Attribution & License

Licensed under the [MIT License](LICENSE).

The Win32 tray host, floating paste card, `UserNotificationListener` integration, clipboard retry logic, and `StartupTask` patterns are adapted from [wzp100/OtpClipboard](https://github.com/wzp100/OtpClipboard) (MIT License).
