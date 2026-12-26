$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. ([System.IO.Path]::Combine($repoRoot, 'packaging', 'DevPackageLifecycle.ps1'))

$pkg = Get-RegisteredDevPackage
if (-not $pkg) {
    Write-Host 'OTP Clipboard development package (OtpClipboard.Local) is not currently registered.'
    return
}

Assert-DevPackageNotRunning -Package $pkg -Operation 'scripts\uninstall.ps1'

Write-Host "Removing $($pkg.PackageFullName) ..."
$pkg | Remove-AppxPackage
Write-Host 'Uninstalled OTP Clipboard development package.'
