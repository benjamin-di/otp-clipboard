# OTP Clipboard privacy policy

Effective December 26, 2026 · Windows tray app

OTP Clipboard looks for verification codes in sources you select on your PC. The tray app processes them locally. It has no analytics, advertising, account or developer-operated collection service. It does not send message text or codes to the developer.

## What the app can read

**Try a sample** uses made-up digits in the setup window. It needs no notification access and leaves the clipboard unchanged. Monitoring starts only after you confirm your choices.

Windows grants notification access across apps. OTP Clipboard checks source identifiers before extracting notification text. Windows can supply metadata such as notification IDs and times for other apps. The app also requires this Windows permission for Phone Link feed and Classic Outlook checks.

- **Phone notifications** is initially selected. It covers Phone Link, Sefirah and KDE Connect. Messages mirrored from your phone can include email. The app uses Windows UI Automation to read visible notification cards in the Phone Link feed. It watches Windows notification database file changes as a signal to check again, without reading the database contents.
- **Outlook on this PC** is optional. It includes local Outlook notifications and can read recent Inbox subjects and message bodies through an already running Classic Outlook instance. Direct Outlook copies skip Windows Hello.
- **Other Windows apps** is optional. It covers remaining notifications, excluding recognized phone bridges and local Outlook. Notification text can contain sensitive information unrelated to a code.
- **Local bridge pipe** is optional. Other programs running as your Windows user can submit text or codes. This source works independently of notification access. A separately configured bridge can preauthorize one protected copy using a short-lived approval. Only enable this for a trusted integration.

## Clipboard, cards and retention

Copying replaces the current clipboard. The app asks Windows to exclude the code from clipboard history and sync. Other apps can read or retain the current clipboard. Clicking a card types digits into the focused field. Check the target first.

The app checks clipboard ownership and text when clearing a code. By default it tries to clear after 60 seconds if the clipboard is unchanged. This is best effort and requires the app to remain running. Pausing, locking or changing sources may clear the code sooner. You can turn off the timer. A card normally stays visible for 20 seconds and pauses while hovered.

Message processing, duplicate detection and the last code for **Recopy** use memory. The last code can remain available after the card closes, especially if automatic clearing is off. Exiting releases the app’s memory. OTP Clipboard does not save message text or codes in its settings or diagnostic messages. Its package-local settings file holds your choices, a format version and an optional bridge unlock token hash. Windows manages notification permission and startup separately.

## Your controls

Open **Settings** from the tray or Start. Disable individual sources or all of them, or use **Pause**. Revoke access under Windows notification privacy settings. For the independent local bridge, disable it in the app. Uninstalling the app removes its local settings under normal Windows app removal. Clear any remaining clipboard item separately.

Phone apps, Windows, Outlook and clipboard managers can retain their own copies. Optional relay software is separate. If you configure it, messages may travel over a network and be visible to the relay operator. The standard Windows setup needs no relay.

## Support and changes

Read the [Windows guide](docs/windows.md) or [contact the project on GitHub](https://github.com/benjamin-di/otp-clipboard/issues). Issues are public. Use synthetic examples and omit real codes, names, account details and message text. Opening external links uses your browser and the destination’s privacy policy applies. Changes to this policy will appear here with an updated date.
