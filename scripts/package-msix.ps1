param(
    [ValidateSet('Development', 'Store')]
    [string]$Mode = 'Development',
    [string]$Architecture = 'x64',
    [string]$Version,
    [string]$PreviousVersion,
    [switch]$InitialRelease,
    [string]$PackageName,
    [string]$Publisher,
    [string]$DisplayName,
    [string]$PublisherDisplayName,
    [string]$MinOsVersion,
    [string]$Configuration = 'Release',
    [string]$OutputDir,
    [string]$DotNetPath,
    [string]$MakeAppxPath,
    [switch]$StageOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectFile = [System.IO.Path]::Combine($repoRoot, 'src', 'OtpClipboard', 'OtpClipboard.csproj')
$sourceManifest = [System.IO.Path]::Combine($repoRoot, 'src', 'OtpClipboard', 'AppxManifest.xml')
$licensePath = [System.IO.Path]::Combine($repoRoot, 'LICENSE')

. ([System.IO.Path]::Combine($repoRoot, 'packaging', 'DevPackageLifecycle.ps1'))
. ([System.IO.Path]::Combine($repoRoot, 'packaging', 'MsixPackaging.ps1'))

$config = Resolve-MsixConfiguration `
    -Mode $Mode `
    -Architecture $Architecture `
    -Version $Version `
    -PreviousVersion $PreviousVersion `
    -InitialRelease:$InitialRelease `
    -PackageName $PackageName `
    -Publisher $Publisher `
    -DisplayName $DisplayName `
    -PublisherDisplayName $PublisherDisplayName `
    -MinOsVersion $MinOsVersion `
    -SourceManifestPath $sourceManifest

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = [System.IO.Path]::Combine($repoRoot, 'artifacts', 'msix', "$($config.Mode)-$($config.Architecture)-$([guid]::NewGuid().ToString('N'))")
}
$OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
if (Test-Path -LiteralPath $OutputDir) { throw "Choose a fresh output directory: $OutputDir" }
[void](New-Item -ItemType Directory -Path $OutputDir)
$stagingDir = Join-Path $OutputDir 'staging'
$publishOutDir = Join-Path $OutputDir 'publish'

$sdk = Resolve-OtpDotNetSdk -DotNetPath $DotNetPath
$sdkVersion = $sdk.SdkVersion
Write-Host "Using dotnet: $($sdk.DotNetPath) (SDK $sdkVersion)"

$publishArgs = @(
    'publish',
    $projectFile,
    '-c', $Configuration,
    '-r', $config.RuntimeIdentifier,
    '--self-contained', 'true',
    '-p:PublishSingleFile=false',
    '-p:PublishTrimmed=false',
    '-p:PublishReadyToRun=false',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    '-p:TreatWarningsAsErrors=true',
    '-o', $publishOutDir,
    '--nologo'
)
if ($env:OS -ne 'Windows_NT') { $publishArgs += '-p:EnableWindowsTargeting=true' }

Write-Host "Publishing OtpClipboard ($Configuration, $($config.RuntimeIdentifier), self-contained, untrimmed)..."
& $sdk.DotNetPath @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

Write-Host "Staging MSIX layout in $stagingDir ..."
Copy-PublishedFilesToStaging -PublishedDir $publishOutDir -StagingDir $stagingDir -LicensePath $licensePath
New-StagedAppxManifest -SourceManifestPath $sourceManifest -DestinationManifestPath (Join-Path $stagingDir 'AppxManifest.xml') -Config $config

Write-Host "Validating staged MSIX layout ($($config.Mode), $($config.Architecture), v$($config.Version))..."
$validation = Test-StagedMsixLayout -StagingDir $stagingDir -ExpectedConfig $config -PreviousVersion $PreviousVersion

$msixPath = $null
$msixSha256 = $null
if (-not $StageOnly) {
    $makeAppx = Resolve-MakeAppxPath -MakeAppxPath $MakeAppxPath
    $safeName = $config.PackageName -replace '[^A-Za-z0-9._-]', '_'
    $msixPath = Join-Path $OutputDir "${safeName}_$($config.Version)_$($config.Architecture).msix"

    Write-Host "Packing unsigned MSIX with MakeAppx ($makeAppx) -> $msixPath ..."
    & $makeAppx pack /o /v /d $stagingDir /p $msixPath
    if ($LASTEXITCODE -ne 0) {
        throw "MakeAppx pack failed with exit code $LASTEXITCODE."
    }
    if (-not (Test-Path -LiteralPath $msixPath -PathType Leaf) -or (Get-Item -LiteralPath $msixPath).Length -le 0) {
        throw "MakeAppx completed but output MSIX was missing or empty: $msixPath"
    }
    Assert-PackedPayload -StagingDir $stagingDir -MsixPath $msixPath
    $msixSha256 = (Get-FileHash -LiteralPath $msixPath -Algorithm SHA256).Hash.ToLowerInvariant()
}

$sourceSha = $null
if (Get-Command git -ErrorAction SilentlyContinue) {
    $shaOut = & git -C $repoRoot rev-parse HEAD 2>$null
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($shaOut)) {
        $sourceSha = $shaOut.Trim()
    }
}

$metadata = [ordered]@{
    sourceSha         = $sourceSha
    mode              = $config.Mode
    configuration     = $Configuration
    sdkVersion        = $sdkVersion
    runtimeVersion    = $validation.RuntimeVersion
    packageIdentity   = [ordered]@{
        name                 = $config.PackageName
        publisher            = $config.Publisher
        version              = $config.Version
        architecture         = $config.Architecture
        displayName          = $config.DisplayName
        publisherDisplayName = $config.PublisherDisplayName
        minOsVersion         = $config.MinOsVersion
    }
    stagingDir        = $stagingDir
    fileCount         = $validation.FileCount
    stagingSizeBytes  = $validation.StagingSizeBytes
    msixPath          = $msixPath
    msixSha256        = $msixSha256
    timestampUtc      = [DateTime]::UtcNow.ToString('o')
}

$metadataPath = Join-Path $OutputDir 'build-metadata.json'
$metadata | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $metadataPath -Encoding UTF8

Write-Host "Staged $($validation.FileCount) files ($([Math]::Round($validation.StagingSizeBytes / 1MB, 2)) MiB); runtime=$($validation.RuntimeVersion); metadata=$metadataPath"
if ($msixPath) {
    Write-Host "MSIX: $msixPath (SHA-256: $msixSha256)"
}
