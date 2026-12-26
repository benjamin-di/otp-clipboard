# OTP Clipboard

**Paste verification codes on Windows without switching apps.**

When a code arrives through Phone Link or Outlook, OTP Clipboard copies just the digits. Press **Ctrl+V** or click the floating card to type them into the field you’re already using. You can leave your phone in your pocket.

[Install from source](#install-from-source) · [Supported sources](#supported-sources) · [Privacy](#privacy) · [Troubleshooting](docs/windows.md#troubleshooting)

![A sample Phone Link message arrives with 482-910. The paste card shows 482 910 and Ctrl+V enters 482910 into the focused field.](docs/paste-demo.gif)

## Why use it with Phone Link?

You don’t have to catch the notification or click **Copy**. OTP Clipboard can also pick up iPhone texts that appear in the Phone Link feed without a Windows notification. The card stays visible for 20 seconds and pauses while you hover over it.

It recognizes **4–8 digit codes** in English, German, French, Spanish, Portuguese and Chinese (Simplified and Traditional). For example, “Your login code is 482-910” becomes `482910`. The app looks for context to avoid copying unrelated numbers. Alphanumeric codes like `AX4P9Z` aren’t supported.

## Install from source

**Windows 10 (build 19041+) or Windows 11** · **.NET 8 SDK** · **Developer Mode**

This is a source build. The install script still requires .NET 8, which [reached end of support on November 10, 2026](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core). There’s no packaged download yet.

> **Before you grant access**
>
> Local Outlook monitoring is on by default, even with **Phone Bridges Only** checked. It can read recent Classic Outlook email bodies and copy email codes without a Windows Hello prompt. For phone codes only, [set up without Outlook](docs/windows.md#phone-codes-only).

1. Install the [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) and enable **Developer Mode** in Windows Settings.
2. [Download the source ZIP](https://github.com/benjamin-di/otp-clipboard/archive/refs/heads/main.zip) and extract it to a folder you’ll keep. Windows runs the app from there.
3. Open PowerShell in the extracted folder containing `OtpClipboard.sln` and run this command.

```powershell
.\scripts\install.ps1
```

To use the defaults, choose **Allow** when Windows asks for notification access. Right-click the tray icon and choose **Test Popup Preview** to see a sample card without changing the clipboard. You can [try the card in Notepad](docs/windows.md#try-the-paste-card).

[Update or uninstall](docs/windows.md#update-or-uninstall) · [Run tests](docs/windows.md#development)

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
- **Require Unlock (Windows Hello)** is optional for phone codes. [Review permissions and defaults](docs/windows.md#permissions-and-defaults) before using a shared PC.

## License and credits

[MIT License](LICENSE). The tray, floating card, notification listener, clipboard retry logic and startup integration were adapted from [wzp100/OtpClipboard](https://github.com/wzp100/OtpClipboard).
