# iPhone Setup (`Forward-OTP.shortcut`)

Forward incoming iPhone SMS verification codes to your desktop over the ephemeral OTP relay without Microsoft Phone Link or a Mac.

## 1. Import the Signed Shortcut (1 Tap)

1. Mint a **`write`** token on your OTP Relay web page and copy it.
2. On your iPhone in Safari, download the pre-signed, zero-secret shortcut:
   - **[Download `Forward-OTP.shortcut`](https://raw.githubusercontent.com/benjamin-di/otp-clipboard/main/relay/ios/Forward-OTP.shortcut)**
3. Tap the downloaded file → **Set Up Shortcut**, and fill in the two Import Questions:
   - **Relay API URL:** `https://<your-relay>/otp/api/otp`
   - **Write token:** paste your `write` token
4. Tap **Add Shortcut**.

## 2. Grant One-Time `Always Allow` Permission (Required for Lock-Screen Runs)

iOS blocks the first HTTP request to a new domain while the phone is locked. Approve it once while unlocked:

1. Copy any 6-digit number (e.g. `123456`) on your iPhone.
2. Open **`Forward-OTP`** in Shortcuts → tap **`Continue`** (under *"If there's no input:"*) → pick **`Get Clipboard`**.
3. Tap **▶** (bottom-right) → tap **`Always Allow`** when iOS prompts to send data to your relay host.
4. Confirm **`123 456`** pops up on your desktop, then switch **`Get Clipboard`** back to **`Continue`**.

## 3. Attach the SMS Automation (4 Taps)

Apple does not allow importing Automations, so attach the trigger once in Shortcuts:

1. Open **Shortcuts → Automation → `+` → Message**.
2. Set **Message Contains:** `cod` (case-insensitive substring — one trigger matches English *"verification code"* / *"security code"* / *"passcode"*, unaccented Portuguese/Spanish *"Codigo Autorizacao"*, German *"Bestätigungscode"* / *"Sicherheitscode"*, French *"code de vérification"*, and Italian *"codice"*).
3. Enable **Automation** / **Run Immediately** and turn **OFF** **Confirm Before Run** / **Notify When Run**. Make sure no empty **Sender** filter is left attached (delete it with `⊖` if shown, otherwise iOS disables the automation).
4. Add **`Run Shortcut`** → pick **`Forward-OTP`** → set **Input** to **`Message`** (tap `Message` → **`Content`** if shown) → save.

### Optional: Extra Keywords
Multiple filters inside one Message automation are **AND**, not **OR**. If any bank sends SMS without the substring `cod`, create a separate Message automation pointing to the same **`Forward-OTP`** shortcut for:
- `cód` (accented Portuguese/Spanish *"Código de autorização"*, *"Código de verificação"*)
- `OTP`
- `password` (*"one-time password"*)
- `PIN` or `TAN`
- `碼` or `码` (Traditional / Simplified Chinese SMS)

## WhatsApp & Other "Copy code" Apps (`Forward-Copied-OTP.shortcut`)

WhatsApp shows business verification codes (authentication templates) **only on the primary phone**; WhatsApp Web/Desktop, linked devices and WhatsApp-based servers receive a masked "view it on your primary device" placeholder instead. iOS also cannot run automations on WhatsApp messages. Two routes reach the desktop:

- **At your desk (0 taps):** Microsoft Phone Link mirrors the iPhone's WhatsApp notification and OTP Clipboard copies the code from it. Needs Phone Link paired over Bluetooth, WhatsApp notifications allowed in Phone Link, and WhatsApp → Settings → Notifications → **Show Preview** on.
- **Anywhere (2 taps):** tap WhatsApp's **Copy code** button, then run `Forward-Copied-OTP` (e.g. by Back Tap). It sends the clipboard to the relay only when it is exactly one 4–8 digit code (spaces/hyphens ignored), labelled `iPhone copy`, and shows *OTP sent* or *No code copied*.

Setup:

1. Download **[`Forward-Copied-OTP.shortcut`](https://raw.githubusercontent.com/benjamin-di/otp-clipboard/main/relay/ios/Forward-Copied-OTP.shortcut)** in Safari → **Set Up Shortcut** → enter the same **Relay API URL** and **write token** as `Forward-OTP` → **Add Shortcut**.
2. Copy any 6-digit number, run the shortcut once from the Shortcuts app, and tap **Always Allow** for the relay host (and **Allow** if iOS asks to paste).
3. Assign a trigger: **Settings → Accessibility → Touch → Back Tap → Double Tap → `Forward-Copied-OTP`** (or the Action button / a Control Center control).

## Regenerating & Re-Signing the Shortcuts

Both shortcuts are generated from [`scripts/generate-ios-shortcut.py`](../../scripts/generate-ios-shortcut.py) with zero embedded secrets or private URLs (`--variant copied` builds `Forward-Copied-OTP`; sign it the same way with its own file names):

```bash
python3 scripts/generate-ios-shortcut.py -o /tmp/Forward-OTP.unsigned.shortcut
python3 scripts/generate-ios-shortcut.py --variant copied -o /tmp/Forward-Copied-OTP.unsigned.shortcut
```

Sign the binary plist into an Apple `AEA1` archive (required by iOS 15+):

- **On macOS (signed into iCloud):**
  ```bash
  shortcuts sign --mode anyone \
    --input /tmp/Forward-OTP.unsigned.shortcut \
    --output relay/ios/Forward-OTP.shortcut
  ```
- **From Linux / Windows (via RoutineHub HubSign):**
  ```bash
  curl -fsS \
    -F "shortcut=@/tmp/Forward-OTP.unsigned.shortcut" \
    -F "name=Forward OTP" \
    "https://hubsign.routinehub.services/sign" \
    -o relay/ios/Forward-OTP.shortcut
  ```
- Verify the `AEA1` header before committing:
  ```bash
  python3 -c 'assert open("relay/ios/Forward-OTP.shortcut","rb").read(4) == b"AEA1"'
  ```
