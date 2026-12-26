# Using OTP Clipboard on Windows

[Install from source](../README.md#install-from-source) · [Troubleshooting](#troubleshooting) · [Update or uninstall](#update-or-uninstall)

## Try the paste card

![Windows paste card with a sample six-digit code, Phone Link source, countdown bar and Paste button](paste-card.png)

With a blank Notepad document open, choose **Test Popup Preview** from the tray menu. Focus the blank document and click the card. You should see `482910` typed into the document. The preview uses the same card with a **Preview** label and leaves the clipboard alone.

## Phone codes only

Windows grants notification access to the app as a whole. The tray menu controls which sources the app processes.

1. If you want to exclude Outlook from the start, decline the first notification access prompt.
2. Right-click the OTP Clipboard tray icon. Keep **Phone Bridges Only** checked and uncheck **Local Outlook (Direct Copy)**.
3. Choose **Grant Notification Access...**. If Windows opens notification privacy settings, enable access for OTP Clipboard there. Restart the app from Start if the tray still reports access denied.

The tray status should read **Listening (Phone Bridges)**. If it mentions Outlook, check both settings again. Turning off **Phone Bridges Only** allows notifications from any Windows app, including Outlook, even when direct Outlook monitoring is off.

## Connect a source

### Phone Link

Pair your phone in Microsoft Phone Link and turn on notification sharing. Confirm that a new test message with visible text arrives on the PC. With an iPhone, check the Bluetooth pairing settings for **Share System Notifications**.

OTP Clipboard checks new Windows notifications. It also uses Windows UI Automation to read accessible cards in the Phone Link feed, including when Phone Link is minimized. It doesn’t open conversations or scroll through them. The first feed after startup or resume establishes a baseline so old cards aren’t copied unexpectedly.

### Sefirah and KDE Connect

Pair your Android phone with the desktop app and enable notification sync. Confirm that Windows receives a notification with the message text. Both apps work with **Phone Bridges Only** enabled.

On Android 15 and later, the system may redact verification codes before a notification reaches the PC. Check your bridge’s sensitive notification support and permission guidance. OTP Clipboard can’t recover hidden text.

### Outlook

Enable **Local Outlook (Direct Copy)** in the tray. Both Outlook versions can supply codes through Windows notifications. Classic Outlook also supports reading recent Inbox messages while it’s running. New Outlook relies on visible notification text, so a truncated preview can miss the code.

## Permissions and defaults

| Tray setting | Default | Effect |
| --- | --- | --- |
| Phone Bridges Only | On | Filters Windows notifications to Phone Link, Sefirah and KDE Connect, plus the separate Outlook exception below. |
| Local Outlook (Direct Copy) | On | Allows local Outlook notifications and recent Classic Outlook Inbox checks. These codes copy directly even when Require Unlock is on. |
| Require Unlock (Windows Hello) | Off | When enabled, phone codes normally appear masked and wait for approval before copying. |
| Floating Paste Card | On | Click to type into the focused field. Right-click or use × to dismiss. |
| Auto-Clear Clipboard (60s) | On | Attempts to remove the copied code if it still owns the clipboard. The timer needs the app to stay running. |
| Allow Local Bridge Pipe | Off | Accepts messages from programs running as your Windows user. Only enable it for a trusted integration. |

An advanced local bridge integration can preauthorize a single copy with a short-lived unlock lease. This requires configuring an unlock token hash and enabling the local pipe.

Use **Pause** to suspend automatic monitoring and **Resume** to restart it. **Start with Windows** controls launch at sign-in. The app keeps preferences in local app storage. Other software, including notification sources and clipboard managers, may retain its own history.

## Troubleshooting

**The card appears, but Ctrl+V pastes something else.**

**Test Popup Preview** only shows a sample. Click it with a blank text field focused to test typing. For a real copy, check that the card says **Copied** and that the 60-second timer hasn’t elapsed.

**A code was already on screen when I started the app.**

Choose **Scan Current Notifications** to look for the newest accessible code. This can replace your clipboard. For an automatic test, wait for a new notification after monitoring starts.

**Clicking the card does nothing.**

Focus the intended field, release modifier keys and try again. Some apps block simulated typing. Use **Ctrl+V** if the code was copied.

**PowerShell can’t run the installer.**

Check that you opened the folder containing `OtpClipboard.sln`, Developer Mode is on and `dotnet --list-sdks` includes an 8.x SDK. If your device blocks scripts or Developer Mode by policy, ask your administrator before continuing.

## Update or uninstall

To update a Git checkout, pull the new version into the same folder and run the [install command](../README.md#install-from-source) again. For a source ZIP, extract the updated files into the existing project folder first. The script stops the running app, rebuilds it and registers it in place.

To remove OTP Clipboard, open PowerShell in the original project folder and run the following command **before** deleting the folder.

```powershell
.\scripts\uninstall.ps1
```

## Optional integrations

The standard Windows setup needs no relay. A relay sends codes over the network to a server you control. Anyone who operates the server may be able to see the codes.

- [Local bridge and CLI](bridges.md) covers the Windows named pipe and separate sender.
- [Self-hosted relay](../relay/README.md) covers the server and phone clients. On Windows, use the [relay listener](../src/OtpClipboard.RelayClient/) with **Allow Local Bridge Pipe** enabled.
- [iPhone Shortcuts](../relay/ios/README.md) covers SMS automation and manually forwarding a copied code from apps such as WhatsApp. This route requires a configured relay.

## Development

The tray app uses .NET 8, WinRT and Win32. The [install script](../scripts/install.ps1) builds the tray app only. The sender and relay listener are separate projects.

The [source filter](../src/OtpClipboard.Core/NotificationSource.cs) checks Windows app identities. The [parser](../src/OtpClipboard.Core/OtpParser.cs) uses surrounding words to recognize formats such as “G-482910 is your Google verification code” and “Your login code is 482 910”. It checks for dates, amounts and other common false matches. The input limit is 16,384 UTF-16 code units and each regex match has a 250 ms timeout.

Run the solution tests on Windows from the project root.

```powershell
dotnet test -c Release -p:TreatWarningsAsErrors=true
```

See the [parser tests](../tests/OtpClipboard.Core.Tests/OtpParserTests.cs) for supported message formats, including examples that should be ignored. Use synthetic messages in bug reports and remove account details from screenshots.
