$ErrorActionPreference = 'Stop'

Get-Process -Name 'OtpClipboard' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

$pkg = Get-AppxPackage -Name 'OtpClipboard.Local' -ErrorAction SilentlyContinue
if ($pkg) {
    Write-Host "Removing $($pkg.PackageFullName) ..."
    $pkg | Remove-AppxPackage
    Write-Host 'Uninstalled OTP Clipboard.'
} else {
    Write-Host 'OTP Clipboard is not currently registered.'
}
