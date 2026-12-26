param(
    [switch]$NoLaunch,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectFile = [System.IO.Path]::Combine($repoRoot, 'src', 'OtpClipboard', 'OtpClipboard.csproj')

. ([System.IO.Path]::Combine($repoRoot, 'packaging', 'DevPackageLifecycle.ps1'))

$devMode = Get-ItemPropertyValue -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock' -Name AllowDevelopmentWithoutDevLicense -ErrorAction SilentlyContinue
if ($devMode -ne 1) {
    throw 'Windows Developer Mode is not enabled. Enable Settings > System > For developers > Developer Mode and re-run.'
}

$sdk = Resolve-OtpDotNetSdk
Write-Host "Using dotnet: $($sdk.DotNetPath) (SDK $($sdk.SdkVersion))"

$targetDir = Resolve-OtpBuildOutputDirectory -DotNetPath $sdk.DotNetPath -ProjectFile $projectFile -Configuration $Configuration

$existingPkg = Get-RegisteredDevPackage
if ($existingPkg -and (Test-NormalizedPathEqual -Left ([string]$existingPkg.InstallLocation) -Right $targetDir)) {
    # The currently registered development package runs directly from the build output directory.
    # Request a normal exit and refuse if still open before modifying build outputs or registration.
    Assert-DevPackageNotRunning -Package $existingPkg -Operation 'scripts\install.ps1'
}

Write-Host "Building OtpClipboard ($Configuration)..."
& $sdk.DotNetPath build $projectFile -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE."
}

$buildOutput = Assert-OtpBuildOutput -OutputDir $targetDir

# Re-check the registered development package right before changing registration.
$existingPkg = Get-RegisteredDevPackage
if ($existingPkg) {
    Assert-DevPackageNotRunning -Package $existingPkg -Operation 'scripts\install.ps1'
}

# Re-register the existing development package in place to retain notification
# permission, startup state and the user's preferences across updates.
Write-Host "Registering package from $($buildOutput.ManifestPath) ..."
Add-AppxPackage -Register $buildOutput.ManifestPath -DisableDevelopmentMode:$false

$pkg = Get-RegisteredDevPackage
if (-not $pkg -or -not (Test-NormalizedPathEqual $pkg.InstallLocation $targetDir)) {
    throw 'Package registration succeeded but Get-AppxPackage did not find OtpClipboard.Local.'
}

Write-Host "Registered: $($pkg.PackageFullName)"

if (-not $NoLaunch) {
    $aumid = "$($pkg.PackageFamilyName)!App"
    Write-Host "Launching $aumid ..."
    Start-Process 'explorer.exe' -ArgumentList "shell:AppsFolder\$aumid"
}
