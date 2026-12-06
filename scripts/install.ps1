param(
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectFile = Join-Path $repoRoot 'src\OtpClipboard\OtpClipboard.csproj'

function Resolve-DotNet {
    $userDotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    if (Test-Path $userDotnet) {
        $sdks = & $userDotnet --list-sdks 2>$null
        if ($sdks -match '^8\.') { return $userDotnet }
    }
    $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    $sysDotnet = if ($dotnetCmd) { $dotnetCmd.Source } else { $null }
    if ($sysDotnet) {
        $sdks = & $sysDotnet --list-sdks 2>$null
        if ($sdks -match '^8\.') { return $sysDotnet }
    }
    throw '.NET 8 SDK was not found. Install Microsoft.DotNet.SDK.8 or run dotnet-install.ps1 -Channel 8.0.'
}

$devMode = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock' -ErrorAction SilentlyContinue).AllowDevelopmentWithoutDevLicense
if ($devMode -ne 1) {
    throw 'Windows Developer Mode is not enabled. Enable Settings > System > For developers > Developer Mode and re-run.'
}

$dotnet = Resolve-DotNet
Write-Host "Using dotnet: $dotnet"

# Stop any running instance and wait for file handles to release before building.
$running = Get-Process -Name 'OtpClipboard' -ErrorAction SilentlyContinue
if ($running) {
    $running | Stop-Process -Force -ErrorAction SilentlyContinue
    $running | Wait-Process -Timeout 5 -ErrorAction SilentlyContinue
}

Write-Host 'Building OtpClipboard (Release)...'
& $dotnet build $projectFile -c Release --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE."
}

$manifestPath = Join-Path $repoRoot 'src\OtpClipboard\bin\Release\net8.0-windows10.0.26100.0\AppxManifest.xml'
if (-not (Test-Path $manifestPath)) {
    throw "AppxManifest.xml not found at $manifestPath"
}

# Re-register the existing development package in place to retain notification
# permission, startup state and the user's preferences across updates.
Write-Host "Registering package from $manifestPath ..."
Add-AppxPackage -Register $manifestPath -DisableDevelopmentMode:$false

$pkg = Get-AppxPackage -Name 'OtpClipboard.Local'
if (-not $pkg) {
    throw 'Package registration succeeded but Get-AppxPackage did not find OtpClipboard.Local.'
}

Write-Host "Registered: $($pkg.PackageFullName)"

if (-not $NoLaunch) {
    $aumid = "$($pkg.PackageFamilyName)!App"
    Write-Host "Launching $aumid ..."
    Start-Process 'explorer.exe' -ArgumentList "shell:AppsFolder\$aumid"
}
