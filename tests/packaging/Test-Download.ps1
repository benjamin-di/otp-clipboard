# Run only on an isolated, disposable Windows runner, never a user's desktop.
param([Parameter(Mandatory)][string]$Zip)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:TEST_RUNNER -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'This test changes Developer Mode on a disposable GitHub-hosted Windows runner only.'
}
if (Get-AppxPackage -Name OtpClipboard.Local) { throw 'Unexpected existing installation.' }
$dir = Join-Path $env:RUNNER_TEMP "OTP & user's download!"
Expand-Archive -LiteralPath $Zip -DestinationPath $dir
$manifest = Join-Path $dir 'app\AppxManifest.xml'
$reg = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock'
function Invoke-Installer([bool]$Success, [string]$Expected) {
    $log = & "$env:SystemRoot\System32\cmd.exe" /d /c 'Install.cmd <nul 2>&1' | Out-String
    Write-Host $log
    if (($LASTEXITCODE -eq 0) -ne $Success -or $log -notmatch $Expected) {
        throw "Unexpected installer result ($LASTEXITCODE), expected $Expected."
    }
}
Push-Location -LiteralPath $dir
try {
    # Exercise the actual downloaded launcher and the system Appx cmdlets.
    if (!(Test-Path $reg)) { New-Item $reg | Out-Null }
    Set-ItemProperty $reg AllowDevelopmentWithoutDevLicense 0 -Type DWord
    Invoke-Installer $false 'enable Developer Mode'
    Set-ItemProperty $reg AllowDevelopmentWithoutDevLicense 1 -Type DWord
    $original = [IO.File]::ReadAllBytes($manifest)
    [IO.File]::AppendAllText($manifest, ' ')
    Invoke-Installer $false 'damaged'
    [IO.File]::WriteAllBytes($manifest, $original)
    if (Get-AppxPackage -Name OtpClipboard.Local) { throw 'Failed install registered an app.' }
    Invoke-Installer $true 'Open OTP Clipboard'
    Invoke-Installer $true 'Open OTP Clipboard'
    $pkg = Get-AppxPackage -Name OtpClipboard.Local
    if ($pkg.InstallLocation -ne (Join-Path $dir 'app') -or !$pkg.IsDevelopmentMode -or
        $pkg.Publisher -cne 'CN=OtpClipboardLocal' -or $pkg.Architecture -ne 'X64') {
        throw 'Incorrect package registration.'
    }
    Remove-AppxPackage -Package $pkg.PackageFullName
    if (Get-AppxPackage -Name OtpClipboard.Local) { throw 'Removal failed.' }
    Write-Host 'Registration, repeat installation and removal passed.'
} finally { Pop-Location }
