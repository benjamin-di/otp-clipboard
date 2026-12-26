OTP Clipboard for Windows x64
https://github.com/benjamin-di/otp-clipboard

This unsigned development build includes the .NET runtime. Use a Windows
10 (build 19041+) or Windows 11 x64 PC where Developer Mode is allowed.
Do not import a certificate or turn off security protections.

1. Use Extract All. Keep the folder somewhere only you can write to.
2. Enable Developer Mode in Windows Settings if you accept that system-wide
   change. It allows development apps to run without a trusted signature.
3. Run Install.cmd as your normal Windows user. Open OTP Clipboard from
   Start, not the executable in app. Try a sample before granting access.

Keep the files in place. Windows runs the app directly from this folder.
The installer checks the extracted app for missing or changed files.
For download verification compare the ZIP's SHA-256 with the release.

Updates are manual. Exit from the tray. Extract the new ZIP to an empty
folder. Keep the old folder as a backup and put the new folder at the
same path before running Install.cmd again. Do not merge app folders.
A source build shares this registration. To switch from source, first
uninstall that build. Removal may erase settings and require fresh consent.

To remove, right-click OTP Clipboard in Start and choose Uninstall before
deleting the extracted folder. Developer Mode is a separate Windows setting.

Help: https://github.com/benjamin-di/otp-clipboard/blob/main/docs/windows.md
Privacy: https://github.com/benjamin-di/otp-clipboard/blob/main/PRIVACY.md

Licenses: app/LICENSE, DOTNET-LICENSE.TXT and DOTNET-THIRD-PARTY-NOTICES.TXT
Windows SDK components: https://aka.ms/WinSDKLicenseURL
