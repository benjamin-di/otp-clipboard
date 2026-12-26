@echo off
setlocal DisableDelayedExpansion
set "OTP_FOLDER=%~dp0"
cd /d "%SystemRoot%\System32" || exit /b 1
echo Checking OTP Clipboard for Windows x64...
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command ^
  "$ErrorActionPreference = 'Stop';" ^
  "if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64') { throw 'This download requires Windows x64.' };" ^
  "$key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock';" ^
  "if ((Get-ItemPropertyValue $key AllowDevelopmentWithoutDevLicense -ErrorAction SilentlyContinue) -ne 1) { throw 'Please enable Developer Mode in Windows Settings and try again.' };" ^
  "$app = Join-Path $env:OTP_FOLDER 'app';" ^
  "$list = Join-Path $env:OTP_FOLDER 'files.csv';" ^
  "$bad = 'Incomplete or damaged download. Extract the entire ZIP to an empty folder.';" ^
  "if ((Get-FileHash -LiteralPath $list).Hash -ne '@CATALOG@') { throw $bad };" ^
  "$files = @(Import-Csv -LiteralPath $list);" ^
  "if (@(Get-ChildItem -LiteralPath $app -File -Recurse -Force).Count -ne $files.Count) { throw $bad };" ^
  "foreach ($file in $files) { if ((Get-FileHash -LiteralPath (Join-Path $app $file.Path)).Hash -ne $file.Hash) { throw $bad } };" ^
  "$name = 'OtpClipboard.Local';" ^
  "$old = Get-AppxPackage -Name $name;" ^
  "if ($old -and ($old.InstallLocation -ne $app -or $old.Publisher -cne 'CN=OtpClipboardLocal' -or !$old.IsDevelopmentMode)) { throw 'Already installed elsewhere. See the update instructions in README.txt.' };" ^
  "Add-AppxPackage -Register (Join-Path $app 'AppxManifest.xml');" ^
  "$pkg = Get-AppxPackage -Name $name;" ^
  "if (!$pkg.IsDevelopmentMode -or $pkg.InstallLocation -ne $app -or $pkg.Publisher -cne 'CN=OtpClipboardLocal') { throw 'Registration failed.' }"
if errorlevel 1 (
  echo Installation failed. See README.txt for help.
  pause
  exit /b 1
)
echo Installed. Open OTP Clipboard from Start. Keep this folder in place.
pause
exit /b 0
