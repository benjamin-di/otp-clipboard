# Local Bridge Recipes

OTP Clipboard includes an optional, **off-by-default** local named pipe (`\\.\pipe\OtpClipboard.Ingest.v1`) and a one-shot helper CLI (`otp-clipboard-send.exe`) so you can ingest verification codes from phones or scripts without Microsoft Phone Link.

In **Settings → Advanced**, select **Local bridge pipe**, confirm the choice and save. You can leave the other sources off. Build the sender separately if needed.

## Security Model

- **Local-only ACL**: the named pipe grants `ReadWrite` only to your current Windows user SID and explicitly denies `NetworkSid` (blocking remote SMB named-pipe access even under the same account).
- **Bounded & in-memory**: 1 s read timeout, 16 KiB frame cap, and zero disk writes of message text or OTP digits.
- **Privacy-preserving clipboard**: bridge-ingested codes use `IsAllowedInHistory = false`, `IsRoamable = false`, 60 s auto-clear, and a 60 s deduplication window (so a delayed Phone Link notification does not double-copy).
- **Distinct paste card**: bridge codes display `<Source> (Bridge) · Copied` on the floating paste card.

## CLI Reference (`otp-clipboard-send.exe`)

```powershell
# Extract an OTP from raw SMS text (default mode)
otp-clipboard-send.exe --source iPhone --text "Your verification code is 482910."

# Pipe UTF-8 text via stdin
"Your verification code is 482910." | otp-clipboard-send.exe --source iPhone

# Send pre-extracted 4-8 digit code only (recommended for untrusted relays)
otp-clipboard-send.exe --source iPhone --code 482910
```

Responses printed to stdout (single line):

| Response | Exit Code | Meaning |
| --- | --- | --- |
| `OK` | `0` | Request accepted. A protected copy can still require Windows Hello. |
| `DUPLICATE` | `0` | Same code already copied within the 60 s bridge window |
| `NO_OTP` | `0` | `text` contained no recognizable verification code |
| `PAUSED` | `2` | OTP Clipboard is paused |
| `REJECTED` | `2` | Malformed frame, invalid `--code`, or oversized payload |
| *(pipe error)* | `1` | Pipe disabled, timeout, or invalid CLI arguments |

---

## iPhone (No Phone Link)

iOS Shortcuts can trigger automatically on incoming SMS without Bluetooth or Microsoft Phone Link.

### Option A: iOS Shortcuts → Self-Hosted `ntfy` → `otp-clipboard-send.exe`

Use a **self-hosted** `ntfy` instance over HTTPS/Tailscale configured so OTPs are never retained on the server:

```yaml
# /etc/ntfy/server.yml (minimum hardened settings)
cache-duration: "0"
auth-default-access: "deny-all"
```

Create separate least-privilege tokens:
- **Phone token**: `write-only` permission on your private topic (e.g., `otp-inbox`).
- **Windows token**: `read-only` permission on `otp-inbox`.

1. **On iPhone (Shortcuts → Automation → `+` → Message)**:
   - Trigger: **Message Contains** `code` (add additional automations for `verification`, `OTP`, `TAN`, or localized keywords as needed).
   - Enable **Run Immediately** (disable *Notify When Run*).
   - Action: **Get Contents of URL**
     - URL: `https://ntfy.example.com/otp-inbox`
     - Method: `POST`
     - Headers: `Authorization: Bearer tk_write_only_example`
     - Request Body: **File** → *Shortcut Input* (raw SMS text), or use **Match Text** (`\b\d{4,8}\b`) first and send only the matched digits if you prefer `code` mode over an untrusted relay.

2. **On Windows** (`%APPDATA%\ntfy\client.yml`):

```yaml
default-host: https://ntfy.example.com
default-token: tk_read_only_example
subscribe:
  # Raw SMS text mode (trusted self-hosted relay):
  - topic: otp-inbox
    command: 'C:\Path\To\otp-clipboard-send.exe --source iPhone --text "$NTFY_MESSAGE"'
  # Or digits-only mode (if the shortcut extracts only the 4-8 digit code):
  # - topic: otp-inbox
  #   command: 'C:\Path\To\otp-clipboard-send.exe --source iPhone --code "$NTFY_MESSAGE"'
```

Run the official `ntfy.exe` subscriber in the background (e.g. via Task Scheduler at logon):

```powershell
ntfy.exe subscribe --from-config
```

### Option B: iOS Shortcuts → Local / Tailscale Webhook → `otp-clipboard-send.exe`

If your Windows PC is reachable directly from your iPhone over LAN or Tailscale, skip any relay server and run a tiny loopback/Tailscale-bound HTTP listener that validates a shared bearer token and invokes `otp-clipboard-send.exe` over stdin:

```powershell
# Example handler body after validating the Authorization header and reading $rawBody:
$rawBody | & 'C:\Path\To\otp-clipboard-send.exe' --source iPhone
```

Point the iOS Shortcuts **Message** automation (`Run Immediately`) at `http://<windows-tailscale-ip>:<port>/otp` with `Authorization: Bearer <shared-secret>` and body set to *Shortcut Input*.

---

## Android (No Phone Link)

### Option A: Native Toast Bridges (Recommended — No Pipe Needed)

**Sefirah** and **KDE Connect** forward Android notifications as native Windows toasts and are supported out of the box when **Phone notifications** is enabled. See [Android notification visibility](windows.md#sefirah-and-kde-connect) for Android 15+ limitations.

### Option B: `SmsForwarder` or `MacroDroid` → `otp-clipboard-send.exe`

If you prefer headless SMS forwarding without mirroring all notifications:

1. Configure **SmsForwarder** or **MacroDroid** on Android to trigger on incoming SMS matching OTP keywords (`code`, `OTP`, `verification`, `TAN`, etc.).
2. Forward either to your self-hosted `ntfy` topic (Option A above, with `--source Android`) or to your LAN/Tailscale webhook (Option B above):

```powershell
otp-clipboard-send.exe --source Android --text "Your login code is 482910"
```

When forwarding over an untrusted relay, extract only the 4–8 digit code on the phone and invoke `otp-clipboard-send.exe --source Android --code 482910` so surrounding message text never leaves the device.
