# Using OTP Clipboard on Windows

[Install the ZIP](#install-the-windows-zip) · [Install from source](../README.md#install-from-source) · [Troubleshooting](#troubleshooting) · [Update or uninstall](#update-or-uninstall)

## Install the Windows ZIP

The self-contained x64 ZIP includes .NET 10. It runs as a development package on Windows 10 build 19041 or later and Windows 11. **Developer Mode** is a system-wide setting that permits unsigned development apps. Enabling it may require administrator approval. If your organization blocks it, leave that policy in place.

1. Download [OtpClipboard-win-x64.zip](https://github.com/benjamin-di/otp-clipboard/releases/latest/download/OtpClipboard-win-x64.zip) from [GitHub Releases](https://github.com/benjamin-di/otp-clipboard/releases/latest). The automatic **Source code** archives require the SDK.
2. To check the download, run `Get-FileHash .\OtpClipboard-win-x64.zip` in PowerShell in the download folder. Compare the SHA-256 with the value in the [checksum file](https://github.com/benjamin-di/otp-clipboard/releases/latest/download/OtpClipboard-win-x64.zip.sha256) before extracting. A checksum detects changed bytes. The ZIP has no publisher signature.
3. Choose **Extract All** to a new local folder only you can write to. Search Windows Settings for **Developer Mode** and enable it if you accept that change.
4. Double-click **Install.cmd** as your normal user. Open **OTP Clipboard** from Start and choose **Try a sample**. Keep the extracted folder where it is. The executable needs Windows package registration to work.

The installer verifies the extracted app before registering it. It does not change Developer Mode, install certificates, request notification access or download software. Windows may flag unsigned downloads. If Windows blocks it, keep protections enabled. If files are missing or damaged, verify the ZIP and extract again to a fresh folder.

## Try the paste card

![Windows paste card with a sample six-digit code, Phone Link source, countdown bar and Paste button](paste-card.png)

With a blank Notepad document open, choose **Test Popup Preview** from the tray menu. Focus the blank document and click the card. You should see `482910` typed into the document. The preview uses the same card with a **Preview** label and leaves the clipboard alone.

## Phone codes only

Leave **Phone notifications** selected and keep **Outlook on this PC**, **Other Windows apps** and **Local bridge pipe** off. Select **Continue**. Windows grants notification access to the whole app. OTP Clipboard checks each notification’s source before reading its text.

To change your choices, open OTP Clipboard from Start or select **Settings** in the tray. Choose **Save** to apply them. After setup, you can turn every source off. Closing setup before you continue exits without requesting access or enabling startup.

If permission was denied, use **Open Windows settings** to change notification access and return to the app. Select **Check again** if needed. A dismissed prompt can be retried here. **Try a sample** works without access and only fills the example box in this window.

## Connect a source

### Phone Link

Pair your phone in Microsoft Phone Link and turn on notification sharing. Confirm that a new test message with visible text arrives on the PC. With an iPhone, check the Bluetooth pairing settings for **Share System Notifications**.

OTP Clipboard checks new Windows notifications. It also uses Windows UI Automation to read accessible cards in the Phone Link feed, including when Phone Link is minimized. It doesn’t open conversations or scroll through them. The first feed after startup or resume establishes a baseline so old cards aren’t copied unexpectedly.

### Sefirah and KDE Connect

Pair your Android phone with the desktop app and enable notification sync. Confirm that Windows receives a notification with the message text. Both apps work with **Phone notifications** enabled.

On Android 15 and later, the system may redact verification codes before a notification reaches the PC. Check your bridge’s sensitive notification support and permission guidance. OTP Clipboard can’t recover hidden text.

### Outlook

Enable **Outlook on this PC** in Settings. Both Outlook versions can supply codes through Windows notifications. Classic Outlook also supports reading recent Inbox messages while it’s running. New Outlook relies on visible notification text, so a truncated preview can miss the code.

## Permissions and defaults

| Setting | Initial choice | What it does |
| --- | --- | --- |
| Phone notifications | Selected | Includes Phone Link feed cards, Sefirah and KDE Connect. Mobile Outlook messages mirrored by your phone count as phone notifications. |
| Outlook on this PC | Off | Includes local Outlook notifications and recent Classic Outlook Inbox messages. These codes skip Windows Hello. |
| Other Windows apps | Off | Includes notifications from other apps, excluding recognized phone bridges and local Outlook. |
| Local bridge pipe | Off | Accepts requests from programs running as your Windows user. A bridge-only setup needs no Windows notification access. |
| Require Windows Hello | Off | Masks phone and advanced-source codes until approval, even if the floating card is off. If Hello is unavailable, set it up in Windows **Accounts → Sign-in options**. |
| Floating paste card | On | Click to type into the focused field. Right-click or use × to dismiss. |
| Clear clipboard | On | Tries to remove a copied code after 60 seconds if the clipboard is unchanged and the app is running. |
| Start with Windows | Off on new installs | Starts in the tray at sign-in after setup. Windows policy or **Apps → Startup** can prevent changes. |

Both advanced sources require extra confirmation. A configured local bridge with a matching unlock token can preauthorize one protected copy for a short time. Only enable it for a trusted integration.

**Pause** stops monitoring and disables manual scans. **Resume** starts with a fresh baseline. Locking Windows, changing sources or losing notification access dismisses pending cards and cancels queued work. A code that is still on the clipboard may clear early. [Privacy policy](../PRIVACY.md)

## Troubleshooting

**The card appears, but Ctrl+V pastes something else.**

**Test Popup Preview** only shows a sample. Click it with a blank text field focused to test typing. For a real copy, check that the card says **Copied** and that the 60-second timer hasn’t elapsed.

**A code was already on screen when I started the app.**

Choose **Scan Current Notifications** to look for the newest accessible code. This can replace your clipboard. For an automatic test, wait for a new notification after monitoring starts.

**Clicking the card does nothing.**

Focus the intended field, release modifier keys and try again. Some apps block simulated typing. Use **Ctrl+V** if the code was copied.

**Settings couldn’t be saved.**

Monitoring has stopped. Free space or restore write access to the app’s storage, then select **Retry**. If Windows prevented all changes, old settings could return on restart. Revoke notification access in Windows Settings and keep the app closed until storage works.

**PowerShell can’t run the installer.**

Check that you opened the folder containing `OtpClipboard.sln`, Developer Mode is on and `dotnet --list-sdks` includes a 10.x SDK and `dotnet --version` selects it. If your device blocks scripts or Developer Mode by policy, ask your administrator before continuing.

## Update or uninstall

**Windows ZIP** — Updates are manual. Exit the tray app. Extract the next release into a new folder. Rename the old folder as a backup and move the new one to the original path. Run **Install.cmd** again. Avoid merging files from different releases. To remove, right-click **OTP Clipboard** in Start and choose **Uninstall** before deleting the folder. This may erase saved choices. You can change Developer Mode separately in Windows Settings.

The source build and the ZIP share the same development package name. To switch, uninstall the previous copy first. A separate Store edition would have its own registration.

**Source build** — To update a Git checkout, pull the new version into the same folder and run the [install command](../README.md#install-from-source) again. For a source ZIP, extract the updated files into the existing project folder first. Exit the tray app first. The script builds and registers the development package in place. Older preferences require a fresh confirmation, even if Windows already grants access.

Development and Store packages have separate settings and permissions. If you switch editions, disable startup in the old edition and exit it first. Only one can run in a Windows session. A registered but stopped copy can stay installed. Use the current scripts for development copies only. Older scripts may stop any process with the same name.

To remove a source build, open PowerShell in the original project folder and run the following command **before** deleting the folder.

```powershell
.\scripts\uninstall.ps1
```

## Optional integrations

The standard Windows setup needs no relay. A relay sends codes over the network to a server you control. Anyone who operates the server may be able to see the codes.

- [Local bridge and CLI](bridges.md) covers the Windows named pipe and separate sender.
- [Self-hosted relay](../relay/README.md) covers the server and phone clients. On Windows, use the [relay listener](../src/OtpClipboard.RelayClient/) with **Local bridge pipe** enabled.
- [iPhone Shortcuts](../relay/ios/README.md) covers SMS automation and manually forwarding a copied code from apps such as WhatsApp. This route requires a configured relay.

## Development

The tray app uses .NET 10, WinRT and Win32. The [install script](../scripts/install.ps1) builds the tray app only. The sender and relay listener are separate projects.

The [source filter](../src/OtpClipboard.Core/NotificationSource.cs) checks Windows app identities. The [parser](../src/OtpClipboard.Core/OtpParser.cs) uses surrounding words to recognize formats such as “G-482910 is your Google verification code” and “Your login code is 482 910”. It checks for dates, amounts and other common false matches. The input limit is 16,384 UTF-16 code units and each regex match has a 250 ms timeout.

Run the solution tests on Windows from the project root.

```powershell
dotnet test -c Release -p:TreatWarningsAsErrors=true
```

See [Windows packaging](packaging.md) for unsigned validation builds. See the [parser tests](../tests/OtpClipboard.Core.Tests/OtpParserTests.cs) for supported message formats, including examples that should be ignored. Use synthetic messages in bug reports and remove account details from screenshots.
