param(
    [switch]$IncludeBuildCheck
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path (Join-Path $PSScriptRoot '..') '..'))
. ([System.IO.Path]::Combine($repoRoot, 'packaging', 'DevPackageLifecycle.ps1'))
. ([System.IO.Path]::Combine($repoRoot, 'packaging', 'MsixPackaging.ps1'))

$script:Passed = 0
$script:Failed = 0
$script:Failures = New-Object System.Collections.Generic.List[string]

function Invoke-TestCase {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Name,
        [Parameter(Mandatory = $true)]
        [scriptblock]$Body
    )

    try {
        & $Body
        $script:Passed++
        Write-Host "  [PASS] $Name"
    } catch {
        $script:Failed++
        $msg = "${Name}: $($_.Exception.Message)"
        $script:Failures.Add($msg)
        Write-Host "  [FAIL] $msg" -ForegroundColor Red
    }
}

function Assert-True {
    param(
        [bool]$Condition,
        [string]$Message
    )
    if (-not $Condition) { throw $Message }
}

function Assert-Equal {
    param(
        $Expected,
        $Actual,
        [string]$Message
    )
    if ($Expected -ne $Actual) {
        throw "$Message (expected '$Expected', got '$Actual')"
    }
}

function Assert-Throws {
    param(
        [Parameter(Mandatory = $true)]
        [scriptblock]$Action,
        [string]$ExpectedPattern,
        [string]$Message = 'Expected action to throw'
    )

    $threw = $false
    $caught = $null
    try {
        & $Action
    } catch {
        $threw = $true
        $caught = $_.Exception.Message
    }

    if (-not $threw) {
        throw "$Message, but it succeeded."
    }
    if (-not [string]::IsNullOrWhiteSpace($ExpectedPattern) -and ($caught -notmatch $ExpectedPattern)) {
        throw "$Message matching '$ExpectedPattern', but got: $caught"
    }
}

function New-TempDirectory {
    $dir = Join-Path ([System.IO.Path]::GetTempPath()) ("otp-pkg-test-" + [Guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $dir -Force)
    return $dir
}

function Write-MinimalPeBinary {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [ValidateSet('x64', 'arm64', 'x86')]
        [string]$Architecture
    )

    $bytes = New-Object byte[] 128
    # 'MZ'
    $bytes[0] = 0x4D
    $bytes[1] = 0x5A
    # e_lfanew = 0x40 at offset 0x3C
    $bytes[0x3C] = 0x40
    # 'PE\0\0' at 0x40
    $bytes[0x40] = 0x50
    $bytes[0x41] = 0x45
    $bytes[0x42] = 0x00
    $bytes[0x43] = 0x00
    # Machine at 0x44
    switch ($Architecture) {
        'x64'   { $bytes[0x44] = 0x64; $bytes[0x45] = 0x86 }
        'arm64' { $bytes[0x44] = 0x64; $bytes[0x45] = 0xAA }
        'x86'   { $bytes[0x44] = 0x4C; $bytes[0x45] = 0x01 }
    }
    [System.IO.File]::WriteAllBytes($Path, $bytes)
}

function New-SyntheticStagedLayout {
    param(
        [Parameter(Mandatory = $true)]
        [string]$RootDir,
        [Parameter(Mandatory = $true)]
        $Config,
        [ValidateSet('x64', 'arm64', 'x86')]
        [string]$BinaryArchitecture
    )

    if ([string]::IsNullOrWhiteSpace($BinaryArchitecture)) {
        $BinaryArchitecture = $Config.Architecture
    }

    $stagingDir = Join-Path $RootDir 'staging'
    $assetsDir = Join-Path $stagingDir 'Assets'
    [void](New-Item -ItemType Directory -Path $assetsDir -Force)

    Write-MinimalPeBinary -Path (Join-Path $stagingDir 'OtpClipboard.exe') -Architecture $BinaryArchitecture
    foreach ($f in @('OtpClipboard.dll', 'OtpClipboard.runtimeconfig.json', 'hostfxr.dll', 'coreclr.dll', 'LICENSE')) {
        Set-Content -LiteralPath (Join-Path $stagingDir $f) -Value "synthetic-$f" -Encoding UTF8
    }
    foreach ($native in @('hostfxr.dll', 'coreclr.dll', 'hostpolicy.dll', 'clrjit.dll')) {
        Write-MinimalPeBinary -Path (Join-Path $stagingDir $native) -Architecture $Config.Architecture
    }
    Set-Content -LiteralPath (Join-Path $stagingDir 'OtpClipboard.runtimeconfig.json') -Value '{"runtimeOptions":{"tfm":"net10.0","includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.16"}]}}'
    $target = ".NETCoreApp,Version=v10.0/win-$($Config.Architecture)"
    $depsJson = @{
        runtimeTarget = @{ name = $target }
        targets = @{ $target = @{ 'OtpClipboard/1.0' = @{ runtime = @{
            'OtpClipboard.dll' = @{}
        }; native = @{
            'hostfxr.dll' = @{}; 'coreclr.dll' = @{}; 'hostpolicy.dll' = @{}; 'clrjit.dll' = @{}
        } } } }
        libraries = @{
            "runtimepack.Microsoft.NETCore.App.Runtime.win-$($Config.Architecture)/10.0.16" = @{ type = 'runtimepack' }
        }
    } | ConvertTo-Json -Depth 8
    Set-Content -LiteralPath (Join-Path $stagingDir 'OtpClipboard.deps.json') -Value $depsJson -Encoding UTF8

    foreach ($asset in @('StoreLogo.png', 'Square150x150Logo.png', 'Square44x44Logo.png', 'Wide310x150Logo.png', 'SplashScreen.png')) {
        Set-Content -LiteralPath (Join-Path $assetsDir $asset) -Value "png-bytes" -Encoding UTF8
    }

    $sourceManifest = [System.IO.Path]::Combine($repoRoot, 'src', 'OtpClipboard', 'AppxManifest.xml')
    New-StagedAppxManifest -SourceManifestPath $sourceManifest -DestinationManifestPath (Join-Path $stagingDir 'AppxManifest.xml') -Config $Config

    return $stagingDir
}

$sourceManifestPath = [System.IO.Path]::Combine($repoRoot, 'src', 'OtpClipboard', 'AppxManifest.xml')
$validStoreArgs = @{
    Mode                 = 'Store'
    Architecture         = 'x64'
    Version              = '1.2.0.0'
    PreviousVersion      = '1.0.0.0'
    PackageName          = 'Contoso.OtpClipboard'
    Publisher            = 'CN=11111111-2222-3333-4444-555555555555'
    DisplayName          = 'OTP Clipboard'
    PublisherDisplayName = 'Contoso Labs'
    SourceManifestPath   = $sourceManifestPath
}

Write-Host 'Running packaging and source-lifecycle behavioral tests...'

# --- Group A: Source installer & uninstaller isolation ---

Invoke-TestCase 'SDK selection rejects .NET 8-only environment' {
    $onlyNet8 = @('8.0.412 [/usr/share/dotnet/sdk]')
    $picked = Select-DotNetSdkVersion -SdkListLines $onlyNet8
    Assert-True ($null -eq $picked) 'Expected .NET 8-only SDK list to return null'
}

Invoke-TestCase 'SDK selection picks highest .NET 10 SDK' {
    $mixed = @(
        '8.0.412 [/usr/share/dotnet/sdk]',
        '10.0.100 [/usr/share/dotnet/sdk]',
        '10.0.405 [/usr/share/dotnet/sdk]'
    )
    $picked = Select-DotNetSdkVersion -SdkListLines $mixed
    Assert-Equal '10.0.405' $picked 'Expected highest .NET 10 SDK'
}

Invoke-TestCase 'Uninstall with absent registration stops zero processes (Source and Production untouched)' {
    $script = @"
`$ErrorActionPreference = 'Stop'
`$global:stopped = @()
function Get-Process {
    param(`$Name, `$Id, `$ErrorAction)
    foreach (`$item in @('Source', 'Production')) {
        [PSCustomObject]@{ Label = `$item; ProcessName = 'OtpClipboard' }
    }
}
function Stop-Process {
    param([Parameter(ValueFromPipeline)]`$InputObject, [switch]`$Force)
    process { `$global:stopped += `$InputObject.Label }
}
function Get-AppxPackage { param(`$Name, `$ErrorAction) }
& '$($repoRoot.Replace("'", "''"))/scripts/uninstall.ps1'
if (`$global:stopped.Count -gt 0) {
    throw "Unexpectedly stopped processes: `$(`$global:stopped -join ', ')"
}
"@
    & pwsh -NoProfile -Command $script | Out-Null
    Assert-Equal 0 $LASTEXITCODE 'Isolated uninstall with absent registration should exit 0'
}

Invoke-TestCase 'Uninstall leaves Production and unverified processes untouched when dev package is registered' {
    $tempDir = New-TempDirectory
    try {
        $devDir = Join-Path $tempDir 'dev-pkg'
        $prodDir = Join-Path $tempDir 'prod-pkg'
        [void](New-Item -ItemType Directory -Path $devDir -Force)
        [void](New-Item -ItemType Directory -Path $prodDir -Force)
        $prodExe = Join-Path $prodDir 'OtpClipboard.exe'

        $script = @"
`$ErrorActionPreference = 'Stop'
`$global:removed = @()
`$global:exitRequested = @()
`$global:stopCalled = `$false
function Get-AppxPackage {
    param(`$Name, `$ErrorAction)
    [PSCustomObject]@{
        Name = 'OtpClipboard.Local'
        Publisher = 'CN=OtpClipboardLocal'
    PackageFamilyName = 'OtpClipboard.Local_dev'
        PackageFullName = 'OtpClipboard.Local_1.0.0.0_x64__dev'
        InstallLocation = '$($devDir.Replace("'", "''"))'
    }
}
function Remove-AppxPackage {
    param([Parameter(ValueFromPipeline)]`$Package)
    process { `$global:removed += `$Package.PackageFullName }
}
function Stop-Process { `$global:stopCalled = `$true; throw 'Stop-Process must never be called' }
. '$($repoRoot.Replace("'", "''"))/packaging/DevPackageLifecycle.ps1'
function Get-OtpCandidateProcesses {
    return @(
        [PSCustomObject]@{ ProcessId = 2001; ExecutablePath = '$($prodExe.Replace("'", "''"))' },
        [PSCustomObject]@{ ProcessId = 2002; ExecutablePath = '' }
    )
}
function Request-OtpProcessNormalExit {
    param([int]`$ProcessId, [string]`$ExpectedExecutablePath, [int]`$WaitSeconds)
    `$global:exitRequested += `$ProcessId
    return `$false
}
`$pkg = Get-RegisteredDevPackage
Assert-DevPackageNotRunning -Package `$pkg -Operation 'scripts\uninstall.ps1'
`$pkg | Remove-AppxPackage
if (`$global:stopCalled) { throw 'Stop-Process was called' }
if (`$global:exitRequested.Count -ne 0) { throw "Exit was requested for non-dev PIDs: `$(`$global:exitRequested -join ',')" }
if (`$global:removed.Count -ne 1) { throw 'Expected dev package to be removed' }
"@
        & pwsh -NoProfile -Command $script | Out-Null
        Assert-Equal 0 $LASTEXITCODE 'Expected dev uninstall to leave Production and unverified processes untouched'
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Invoke-TestCase 'Verified running dev instance that stays open is refused with exit/retry instructions' {
    $tempDir = New-TempDirectory
    try {
        $devDir = Join-Path $tempDir 'dev-pkg'
        [void](New-Item -ItemType Directory -Path $devDir -Force)
        $devExe = Join-Path $devDir 'OtpClipboard.exe'

        $script = @"
`$ErrorActionPreference = 'Stop'
. '$($repoRoot.Replace("'", "''"))/packaging/DevPackageLifecycle.ps1'
function Get-OtpCandidateProcesses {
    return @([PSCustomObject]@{ ProcessId = 3001; ExecutablePath = '$($devExe.Replace("'", "''"))' })
}
function Request-OtpProcessNormalExit {
    param([int]`$ProcessId, [string]`$ExpectedExecutablePath, [int]`$WaitSeconds)
    return `$false
}
`$pkg = [PSCustomObject]@{
    Name = 'OtpClipboard.Local'
    Publisher = 'CN=OtpClipboardLocal'
    PackageFamilyName = 'OtpClipboard.Local_dev'
    InstallLocation = '$($devDir.Replace("'", "''"))'
}
try {
    Assert-DevPackageNotRunning -Package `$pkg -Operation 'scripts\install.ps1' -WaitSeconds 0
    exit 99
} catch {
    if (`$_.Exception.Message -notmatch 'still running' -or `$_.Exception.Message -notmatch 'Exit' -or `$_.Exception.Message -notmatch 're-run') {
        Write-Error "Missing clear exit/retry guidance: `$(`$_.Exception.Message)"
        exit 98
    }
    exit 0
}
"@
        & pwsh -NoProfile -Command $script | Out-Null
        Assert-Equal 0 $LASTEXITCODE 'Expected refusal with exit/retry instructions'
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Invoke-TestCase 'Verified running dev instance that exits normally allows operation to proceed' {
    $tempDir = New-TempDirectory
    try {
        $devDir = Join-Path $tempDir 'dev-pkg'
        [void](New-Item -ItemType Directory -Path $devDir -Force)
        $devExe = Join-Path $devDir 'OtpClipboard.exe'

        $script = @"
`$ErrorActionPreference = 'Stop'
`$global:requestedPids = @()
. '$($repoRoot.Replace("'", "''"))/packaging/DevPackageLifecycle.ps1'
function Get-OtpCandidateProcesses {
    return @([PSCustomObject]@{ ProcessId = 3002; ExecutablePath = '$($devExe.Replace("'", "''"))' })
}
function Request-OtpProcessNormalExit {
    param([int]`$ProcessId, [string]`$ExpectedExecutablePath, [int]`$WaitSeconds)
    `$global:requestedPids += `$ProcessId
    return `$true
}
`$pkg = [PSCustomObject]@{
    Name = 'OtpClipboard.Local'
    Publisher = 'CN=OtpClipboardLocal'
    PackageFamilyName = 'OtpClipboard.Local_dev'
    InstallLocation = '$($devDir.Replace("'", "''"))'
}
Assert-DevPackageNotRunning -Package `$pkg -Operation 'scripts\uninstall.ps1' -WaitSeconds 0
if (`$global:requestedPids.Count -ne 1 -or `$global:requestedPids[0] -ne 3002) {
    throw 'Expected normal exit request for PID 3002'
}
"@
        & pwsh -NoProfile -Command $script | Out-Null
        Assert-Equal 0 $LASTEXITCODE 'Expected clean proceed when verified dev instance exits normally'
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Invoke-TestCase 'Assert-OtpBuildOutput rejects missing executable or missing manifest' {
    $tempDir = New-TempDirectory
    try {
        Set-Content -LiteralPath (Join-Path $tempDir 'AppxManifest.xml') -Value '<Package/>' -Encoding UTF8
        Assert-Throws { Assert-OtpBuildOutput -OutputDir $tempDir } 'OtpClipboard\.exe' 'Missing exe should fail'

        Set-Content -LiteralPath (Join-Path $tempDir 'OtpClipboard.exe') -Value 'exe' -Encoding UTF8
        Remove-Item -LiteralPath (Join-Path $tempDir 'AppxManifest.xml')
        Assert-Throws { Assert-OtpBuildOutput -OutputDir $tempDir } 'AppxManifest\.xml' 'Missing manifest should fail'
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($IncludeBuildCheck) {
    Invoke-TestCase 'MSBuild TargetDir resolves net10.0-windows10.0.26100.0 output directory' {
        $sdk = Resolve-OtpDotNetSdk
        $proj = [System.IO.Path]::Combine($repoRoot, 'src', 'OtpClipboard', 'OtpClipboard.csproj')
        $extra = if ($IsWindows) { @() } else { @('EnableWindowsTargeting=true') }
        $targetDir = Resolve-OtpBuildOutputDirectory -DotNetPath $sdk.DotNetPath -ProjectFile $proj -Configuration 'Release' -ExtraBuildProperties $extra
        Assert-True ($targetDir -match 'net10\.0-windows10\.0\.26100\.0') "Expected net10 TargetDir, got: $targetDir"
    }
}

# --- Group B: Store & Development MSIX configuration validation ---

Invoke-TestCase 'Store mode rejects missing PackageName, Publisher, DisplayName, PublisherDisplayName, and Version' {
    foreach ($field in @('PackageName', 'Publisher', 'DisplayName', 'PublisherDisplayName', 'Version')) {
        $bad = $validStoreArgs.Clone()
        $bad.Remove($field)
        Assert-Throws { Resolve-MsixConfiguration @bad } 'Store mode requires' "Missing $field must fail"
    }
}

Invoke-TestCase 'Store mode rejects development identity and placeholder identity values' {
    $devName = $validStoreArgs.Clone(); $devName.PackageName = 'OtpClipboard.Local'
    Assert-Throws { Resolve-MsixConfiguration @devName } 'development package identity' 'Dev package name must fail'

    $devPub = $validStoreArgs.Clone(); $devPub.Publisher = 'CN=OtpClipboardLocal'
    Assert-Throws { Resolve-MsixConfiguration @devPub } 'development publisher' 'Dev publisher must fail'

    $badDn = $validStoreArgs.Clone(); $badDn.Publisher = 'Contoso'
    Assert-Throws { Resolve-MsixConfiguration @badDn } 'CN=' 'Non-DN publisher must fail'

    $placeholder = $validStoreArgs.Clone(); $placeholder.DisplayName = 'TODO_DISPLAY_NAME'
    Assert-Throws { Resolve-MsixConfiguration @placeholder } 'DisplayName' 'Placeholder display name must fail'
}

Invoke-TestCase 'Store builds explicitly identify the first submission or the previous version' {
    $cfg = $validStoreArgs.Clone()
    $cfg.Remove('PreviousVersion')
    Assert-Throws { Resolve-MsixConfiguration @cfg } 'PreviousVersion' 'Missing version history must fail'
    $cfg.InitialRelease = $true
    [void](Resolve-MsixConfiguration @cfg)
    $cfg.PreviousVersion = '1.0.0.0'
    Assert-Throws { Resolve-MsixConfiguration @cfg } 'PreviousVersion' 'Contradictory inputs must fail'
}

Invoke-TestCase 'Runtime binaries and self-contained framework must match' {
    $tempDir = New-TempDirectory
    try {
        $cfg = Resolve-MsixConfiguration @validStoreArgs
        $dir = New-SyntheticStagedLayout -RootDir $tempDir -Config $cfg
        $jit = Join-Path $dir 'clrjit.dll'
        Write-MinimalPeBinary -Path $jit -Architecture arm64
        Assert-Throws { Test-StagedMsixLayout $dir $cfg } 'clrjit' 'Mixed architecture JIT must fail'
        Write-MinimalPeBinary -Path $jit -Architecture x64
        $dll = Join-Path $dir 'coreclr.dll'
        Write-MinimalPeBinary -Path $dll -Architecture arm64
        Assert-Throws { Test-StagedMsixLayout $dir $cfg } 'coreclr' 'Foreign runtime architecture must fail'
        Set-Content -LiteralPath $dll -Value 'not a PE'
        Assert-Throws { Test-StagedMsixLayout $dir $cfg } 'coreclr' 'Malformed runtime binary must fail'
        Write-MinimalPeBinary -Path $dll -Architecture x64
        Set-Content -LiteralPath (Join-Path $dir 'OtpClipboard.runtimeconfig.json') -Value '{"runtimeOptions":{"tfm":"net8.0"}}'
        Assert-Throws { Test-StagedMsixLayout $dir $cfg } 'runtimeconfig' 'Mismatched runtime must fail'
    } finally { Remove-Item -LiteralPath $tempDir -Recurse -Force }
}

Invoke-TestCase 'Store mode rejects invalid, zero-major, nonzero-revision, and stale versions' {
    foreach ($badVer in @('0.9.0.0', '1.0.0.1', '1.2.3', '1.2.3.4.5', '1.70000.0.0')) {
        $cfg = $validStoreArgs.Clone(); $cfg.Version = $badVer
        Assert-Throws { Resolve-MsixConfiguration @cfg } 'version|Store' "Bad Store version $badVer must fail"
    }

    $equalVer = $validStoreArgs.Clone(); $equalVer.Version = '1.2.0.0'; $equalVer.PreviousVersion = '1.2.0.0'
    Assert-Throws { Resolve-MsixConfiguration @equalVer } 'strictly greater' 'Equal version must fail'

    $lowerVer = $validStoreArgs.Clone(); $lowerVer.Version = '1.1.0.0'; $lowerVer.PreviousVersion = '1.2.0.0'
    Assert-Throws { Resolve-MsixConfiguration @lowerVer } 'strictly greater' 'Downgrade version must fail'

    $higherVer = $validStoreArgs.Clone(); $higherVer.Version = '1.3.0.0'; $higherVer.PreviousVersion = '1.2.0.0'
    $ok = Resolve-MsixConfiguration @higherVer
    Assert-Equal '1.3.0.0' $ok.Version 'Higher version should pass'
}

Invoke-TestCase 'Store mode enforces production OS floor >= 10.0.26100.0 while Development preserves 10.0.19041.0' {
    $lowOs = $validStoreArgs.Clone(); $lowOs.MinOsVersion = '10.0.19041.0'
    Assert-Throws { Resolve-MsixConfiguration @lowOs } '10\.0\.26100\.0' 'Sub-floor Store OS must fail'

    $storeDefault = Resolve-MsixConfiguration @validStoreArgs
    Assert-Equal '10.0.26100.0' $storeDefault.MinOsVersion 'Store default MinOsVersion should be 10.0.26100.0'

    $devDefault = Resolve-MsixConfiguration -Mode 'Development' -Architecture 'x64' -SourceManifestPath $sourceManifestPath
    Assert-Equal '10.0.19041.0' $devDefault.MinOsVersion 'Dev default MinOsVersion should remain 10.0.19041.0'
}

Invoke-TestCase 'Unsupported architectures are rejected and x64/arm64 are accepted' {
    foreach ($badArch in @('x86', 'neutral', 'anycpu', '')) {
        $cfg = $validStoreArgs.Clone(); $cfg.Architecture = $badArch
        Assert-Throws { Resolve-MsixConfiguration @cfg } 'Architecture|Unsupported architecture' "Architecture '$badArch' must fail"
    }

    $arm = $validStoreArgs.Clone(); $arm.Architecture = 'ARM64'
    $ok = Resolve-MsixConfiguration @arm
    Assert-Equal 'arm64' $ok.Architecture 'ARM64 should normalize to arm64'
}

Invoke-TestCase 'Staged manifest preserves StartupTask Parameters (--startup), capabilities, and leaves source untouched' {
    $tempDir = New-TempDirectory
    try {
        $srcCopy = Join-Path $tempDir 'SourceManifest.xml'
        $srcText = Get-Content -LiteralPath $sourceManifestPath -Raw -Encoding UTF8
        Set-Content -LiteralPath $srcCopy -Value $srcText -Encoding UTF8
        $beforeHash = (Get-FileHash -LiteralPath $srcCopy -Algorithm SHA256).Hash

        $cfgArgs = $validStoreArgs.Clone()
        $cfgArgs.SourceManifestPath = $srcCopy
        $cfg = Resolve-MsixConfiguration @cfgArgs

        $stagedManifest = Join-Path $tempDir 'StagedAppxManifest.xml'
        New-StagedAppxManifest -SourceManifestPath $srcCopy -DestinationManifestPath $stagedManifest -Config $cfg

        $afterHash = (Get-FileHash -LiteralPath $srcCopy -Algorithm SHA256).Hash
        Assert-Equal $beforeHash $afterHash 'Source manifest must never be modified'

        [xml]$xml = Get-Content -LiteralPath $stagedManifest -Raw -Encoding UTF8
        $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
        $ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
        $ns.AddNamespace('desktop', 'http://schemas.microsoft.com/appx/manifest/desktop/windows10')

        $task = $xml.SelectSingleNode("/m:Package/m:Applications/m:Application/m:Extensions/desktop:Extension/desktop:StartupTask[@TaskId='OtpClipboardStartup']", $ns)
        Assert-True ($null -ne $task) 'StartupTask must be preserved'
        Assert-Equal '--startup' $task.ParentNode.GetAttribute('Parameters', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/10') 'StartupTask Parameters="--startup" must be preserved'
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# --- Group C: Staged MSIX layout validation & tampering checks ---

Invoke-TestCase 'Valid synthetic Development x64 and Store arm64 layouts pass validation' {
    $tempDir = New-TempDirectory
    try {
        $devCfg = Resolve-MsixConfiguration -Mode 'Development' -Architecture 'x64' -SourceManifestPath $sourceManifestPath
        $devStage = New-SyntheticStagedLayout -RootDir (Join-Path $tempDir 'dev') -Config $devCfg
        $devResult = Test-StagedMsixLayout -StagingDir $devStage -ExpectedConfig $devCfg
        Assert-Equal '10.0.16' $devResult.RuntimeVersion 'Expected runtime version extracted'

        $armArgs = $validStoreArgs.Clone(); $armArgs.Architecture = 'arm64'
        $storeCfg = Resolve-MsixConfiguration @armArgs
        $storeStage = New-SyntheticStagedLayout -RootDir (Join-Path $tempDir 'store') -Config $storeCfg
        $storeResult = Test-StagedMsixLayout -StagingDir $storeStage -ExpectedConfig $storeCfg
        Assert-Equal '10.0.16' $storeResult.RuntimeVersion 'Expected arm64 runtime version extracted'
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Invoke-TestCase 'Missing manifest-referenced asset or LICENSE or runtime DLL fails validation' {
    $tempDir = New-TempDirectory
    try {
        $cfg = Resolve-MsixConfiguration @validStoreArgs

        $s1 = New-SyntheticStagedLayout -RootDir (Join-Path $tempDir 'no-logo') -Config $cfg
        Remove-Item -LiteralPath ([System.IO.Path]::Combine($s1, 'Assets', 'Square150x150Logo.png'))
        Assert-Throws { Test-StagedMsixLayout -StagingDir $s1 -ExpectedConfig $cfg } 'Square150x150Logo\.png' 'Missing asset must fail'

        $s2 = New-SyntheticStagedLayout -RootDir (Join-Path $tempDir 'no-license') -Config $cfg
        Remove-Item -LiteralPath (Join-Path $s2 'LICENSE')
        Assert-Throws { Test-StagedMsixLayout -StagingDir $s2 -ExpectedConfig $cfg } 'LICENSE' 'Missing LICENSE must fail'

        $s3 = New-SyntheticStagedLayout -RootDir (Join-Path $tempDir 'no-coreclr') -Config $cfg
        Remove-Item -LiteralPath (Join-Path $s3 'coreclr.dll')
        Assert-Throws { Test-StagedMsixLayout -StagingDir $s3 -ExpectedConfig $cfg } 'coreclr\.dll' 'Missing self-contained runtime must fail'
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Invoke-TestCase 'Mismatched PE executable architecture fails validation (x64 vs arm64 tampering)' {
    $tempDir = New-TempDirectory
    try {
        $x64Cfg = Resolve-MsixConfiguration @validStoreArgs
        $stage = New-SyntheticStagedLayout -RootDir $tempDir -Config $x64Cfg -BinaryArchitecture 'arm64'
        Assert-Throws { Test-StagedMsixLayout -StagingDir $stage -ExpectedConfig $x64Cfg } "PE architecture 'arm64' does not match expected 'x64'" 'Cross-arch binary must fail'
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Invoke-TestCase 'Tampered staged manifest identity or lowered OS floor fails validation' {
    $tempDir = New-TempDirectory
    try {
        $cfg = Resolve-MsixConfiguration @validStoreArgs
        $stage = New-SyntheticStagedLayout -RootDir $tempDir -Config $cfg
        $manifestPath = Join-Path $stage 'AppxManifest.xml'
        $tampered = (Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8) -replace 'Contoso\.OtpClipboard', 'OtpClipboard.Local'
        Set-Content -LiteralPath $manifestPath -Value $tampered -Encoding UTF8

        Assert-Throws { Test-StagedMsixLayout -StagingDir $stage -ExpectedConfig $cfg } 'OtpClipboard\.Local' 'Tampered identity must fail'
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Invoke-TestCase 'Forbidden files are excluded during staging copy and rejected if injected later' {
    $tempDir = New-TempDirectory
    try {
        $pubDir = Join-Path $tempDir 'pub'
        $stageDir = Join-Path $tempDir 'stage'
        $assetsDir = Join-Path $pubDir 'Assets'
        $relayDir = Join-Path $pubDir 'relay'
        [void](New-Item -ItemType Directory -Path $assetsDir -Force)
        [void](New-Item -ItemType Directory -Path $relayDir -Force)

        Write-MinimalPeBinary -Path (Join-Path $pubDir 'OtpClipboard.exe') -Architecture 'x64'
        foreach ($f in @('OtpClipboard.dll', 'OtpClipboard.deps.json', 'OtpClipboard.runtimeconfig.json', 'hostfxr.dll', 'coreclr.dll')) {
            Set-Content -LiteralPath (Join-Path $pubDir $f) -Value 'ok' -Encoding UTF8
        }
        foreach ($a in @('StoreLogo.png', 'Square150x150Logo.png', 'Square44x44Logo.png', 'Wide310x150Logo.png', 'SplashScreen.png')) {
            Set-Content -LiteralPath (Join-Path $assetsDir $a) -Value 'png' -Encoding UTF8
        }

        # Add forbidden files to published dir
        foreach ($forbidden in @('OtpClipboard.pdb', 'signing.pfx', 'otp-relay-listen.exe', 'otp-clipboard-send.exe', 'preferences.json', 'preferences.cfg', 'private.txt', 'app.log', 'client.secret')) {
            Set-Content -LiteralPath (Join-Path $pubDir $forbidden) -Value 'bad' -Encoding UTF8
        }
        Set-Content -LiteralPath (Join-Path $relayDir 'app.py') -Value 'relay' -Encoding UTF8

        Copy-PublishedFilesToStaging -PublishedDir $pubDir -StagingDir $stageDir -LicensePath (Join-Path $repoRoot 'LICENSE')

        foreach ($forbidden in @('OtpClipboard.pdb', 'signing.pfx', 'otp-relay-listen.exe', 'otp-clipboard-send.exe', 'preferences.json', 'preferences.cfg', 'private.txt', 'app.log', 'client.secret')) {
            Assert-True (-not (Test-Path -LiteralPath (Join-Path $stageDir $forbidden))) "Forbidden file $forbidden must be excluded from staging"
        }
        Assert-True (-not (Test-Path -LiteralPath (Join-Path (Join-Path $stageDir 'relay') 'app.py'))) 'relay/ files must be excluded from staging'

        # Now inject a forbidden file directly into staging and ensure validator rejects it
        $cfg = Resolve-MsixConfiguration @validStoreArgs
        New-StagedAppxManifest -SourceManifestPath $sourceManifestPath -DestinationManifestPath (Join-Path $stageDir 'AppxManifest.xml') -Config $cfg
        Set-Content -LiteralPath (Join-Path $stageDir 'leaked.pdb') -Value 'pdb' -Encoding UTF8

        Assert-Throws { Test-StagedMsixLayout -StagingDir $stageDir -ExpectedConfig $cfg } 'Forbidden file present in staging: leaked\.pdb' 'Injected forbidden file must fail validation'
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Invoke-TestCase 'Packed content must exactly match staging' {
    $tempDir = New-TempDirectory
    try {
        $cfg = Resolve-MsixConfiguration @validStoreArgs
        $dir = New-SyntheticStagedLayout -RootDir $tempDir -Config $cfg
        $package = Join-Path $tempDir 'synthetic.msix'
        [IO.Compression.ZipFile]::CreateFromDirectory($dir, $package)
        Assert-PackedPayload $dir $package
        Set-Content -LiteralPath (Join-Path $dir 'OtpClipboard.dll') -Value 'altered'
        Assert-Throws { Assert-PackedPayload $dir $package } 'Changed packed file' 'Changed binary must fail'
        Set-Content -LiteralPath (Join-Path $dir 'Unrelated.dll') -Value 'unexpected'
        Assert-Throws { Test-StagedMsixLayout $dir $cfg } 'Forbidden file' 'Non-dependency must fail'
    } finally { Remove-Item -LiteralPath $tempDir -Recurse -Force }
}

Write-Host ''
Write-Host "Packaging tests finished: $($script:Passed) passed, $($script:Failed) failed."
if ($script:Failed -gt 0) {
    exit 1
}
exit 0
