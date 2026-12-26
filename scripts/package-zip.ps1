# Build only from a fresh, validated x64 development layout.
param([Parameter(Mandatory)][string]$OutputDir, [switch]$StageOnly)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
. (Join-Path $root 'packaging/MsixPackaging.ps1')
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
[xml]$props = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
if ($version -cnotmatch '^[1-9][0-9]*\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' -or
    $props.Project.PropertyGroup.Version -cne $version) {
    throw 'Use the same numeric major.minor.patch version in VERSION and Directory.Build.props.'
}
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
& "$PSScriptRoot/package-msix.ps1" -Mode Development -Architecture x64 -Version "$version.0" `
    -OutputDir $OutputDir -StageOnly:$StageOnly
$download = Join-Path $OutputDir 'download'
$app = Join-Path $download 'app'
[void](New-Item -ItemType Directory -Path $download)
Copy-Item -LiteralPath (Join-Path $OutputDir 'staging') -Destination $app -Recurse
# Ship the notices from the exact runtime pack used by this publish.
$assets = Get-Content -LiteralPath (Join-Path $root 'src/OtpClipboard/obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
$runtime = Get-StagedRuntimeVersion -StagingDir $app
$pack = $assets.packageFolders.Keys | ForEach-Object {
    Join-Path $_ "microsoft.netcore.app.runtime.win-x64/$runtime"
} | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (!$pack) { throw 'Cannot locate the published runtime notices.' }
foreach ($notice in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
    Copy-Item -LiteralPath (Join-Path $pack $notice) -Destination (Join-Path $download "DOTNET-$notice")
}

$catalog = Join-Path $download 'files.csv'
Get-ChildItem -LiteralPath $app -File -Recurse -Force | Sort-Object FullName | ForEach-Object {
    [pscustomobject]@{
        Path = $_.FullName.Substring($app.Length + 1).Replace('\','/')
        Hash = (Get-FileHash -LiteralPath $_.FullName).Hash
    }
} | Export-Csv -LiteralPath $catalog -NoTypeInformation -Encoding ascii
$template = Join-Path $root 'packaging/download'
$launcher = Get-Content -LiteralPath (Join-Path $template 'Install.cmd') -Raw
$launcher = $launcher.Replace('@CATALOG@', (Get-FileHash -LiteralPath $catalog).Hash)
[IO.File]::WriteAllText((Join-Path $download 'Install.cmd'), ($launcher -replace "`r?`n", "`r`n"), [Text.Encoding]::ASCII)
Copy-Item -LiteralPath (Join-Path $template 'README.txt') -Destination $download

$zipName = 'OtpClipboard-win-x64.zip'
$zip = Join-Path $OutputDir $zipName
[IO.Compression.ZipFile]::CreateFromDirectory($download, $zip)
Assert-PackedPayload -StagingDir $download -MsixPath $zip -Exact
$hash = (Get-FileHash -LiteralPath $zip).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$zip.sha256", "$hash  $zipName`n", [Text.Encoding]::ASCII)
Write-Host "Verified $zipName v$version ($hash)"
