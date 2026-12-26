# OTP Clipboard

**Paste verification codes on Windows without switching apps.**

Choose Phone Link, Outlook or both. When a verification code arrives, OTP Clipboard copies just the digits. Press **Ctrl+V** or click the floating card to type them into the field you’re already using. You can leave your phone in your pocket.

[![Download for Windows x64 (ZIP)](https://img.shields.io/badge/Download_for_Windows_x64-ZIP-0969da?style=for-the-badge)](https://github.com/benjamin-di/otp-clipboard/releases/latest/download/OtpClipboard-win-x64.zip)

**Developer Mode required** · Unsigned ZIP · .NET included · [Install steps](#install-on-windows) · [Release notes and checksum](https://github.com/benjamin-di/otp-clipboard/releases/latest)

![A sample Phone Link message arrives with 482-910. The paste card shows 482 910 and Ctrl+V enters 482910 into the focused field.](docs/paste-demo.gif)

## Why use it with Phone Link?

You don’t have to catch the notification or click **Copy**. OTP Clipboard can also pick up iPhone texts that appear in the Phone Link feed without a Windows notification. The card stays visible for 20 seconds and pauses while you hover over it.

It recognizes **4–8 digit codes** in English, German, French, Spanish, Portuguese and Chinese (Simplified and Traditional). For example, “Your login code is 482-910” becomes `482910`. The app looks for context to avoid copying unrelated numbers. Alphanumeric codes like `AX4P9Z` aren’t supported.

## Install on Windows

1. [Download the Windows x64 ZIP](https://github.com/benjamin-di/otp-clipboard/releases/latest/download/OtpClipboard-win-x64.zip) for Windows 10 (build 19041+) or Windows 11. [Verify the ZIP](docs/windows.md#install-the-windows-zip), then choose **Extract All** to a private folder you’ll keep.
2. Turn on **Developer Mode** in Windows Settings. This allows unsigned development apps on this PC and may require administrator approval.
3. Double-click **Install.cmd** in the extracted folder, then open **OTP Clipboard** from Start. Leave the folder in place.

Choose **Try a sample** to see `482910` in the setup window. This leaves your clipboard alone and works before granting access.

**Phone notifications** is the only source selected initially. Choose **Continue**, then **Allow** when Windows asks for notification access. You can change sources from **Settings** in the tray or by opening OTP Clipboard again.

> **Outlook on this PC** is off by default. Enabling it lets the app read recent Classic Outlook email bodies. Codes from local Outlook skip Windows Hello. [See what each source can read](docs/windows.md#permissions-and-defaults).

[Update or uninstall](docs/windows.md#update-or-uninstall) · [Troubleshooting](docs/windows.md#troubleshooting) · [Install from source](#install-from-source)

## Supported sources

| Where the code arrives | What to set up |
| --- | --- |
| iPhone or Android SMS | Pair with Microsoft Phone Link and enable notification sharing. |
| Android via Sefirah or KDE Connect | Enable notification sync. Android 15+ can hide sensitive text. |
| Classic Outlook | Keep Outlook running. The app can check recent messages when a notification cuts off the code. |
| New Outlook for Windows | Enable Windows notifications with visible message text. |

[Check your setup](docs/windows.md#connect-a-source) · [Use a self-hosted relay instead](docs/windows.md#optional-integrations)

## Privacy

- The Windows app processes codes locally. Its settings file stores preferences and an optional unlock token hash. It leaves out codes and message text.
- Copying replaces your current clipboard. The app requests exclusion from Windows clipboard history and sync. Other apps can still read the current clipboard.
- By default, the app tries to clear the code after **60 seconds** if the clipboard is unchanged. Copying something else leaves that newer item alone.
- Optional **Windows Hello** approval keeps phone codes masked until you verify. [Read the privacy policy](PRIVACY.md) for exceptions and data retention.

## Install from source

**Windows 10 (build 19041+) or Windows 11** · **.NET 10 SDK** · **Developer Mode**

The source build and the prebuilt ZIP share a Windows package name. [Uninstall the existing copy](docs/windows.md#update-or-uninstall) before switching.

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) and enable **Developer Mode** in Windows Settings.
2. [Download the source ZIP](https://github.com/benjamin-di/otp-clipboard/archive/refs/heads/main.zip) and extract it to a folder you’ll keep. Windows runs the app from there.
3. Open PowerShell in the extracted folder containing `OtpClipboard.sln` and run this command.

```powershell
.\scripts\install.ps1
```

[Run tests](docs/windows.md#development)

## License and credits

[MIT License](LICENSE). The tray, floating card, notification listener, clipboard retry logic and startup integration were adapted from [wzp100/OtpClipboard](https://github.com/wzp100/OtpClipboard).
