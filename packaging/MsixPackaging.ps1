Set-StrictMode -Version Latest

$script:DevIdentityName = 'OtpClipboard.Local'
$script:DevIdentityPublisher = 'CN=OtpClipboardLocal'
$script:StoreMinOsFloor = [version]'10.0.26100.0'
$script:SupportedArchitectures = @('x64', 'arm64')

$script:ForbiddenFileNamePatterns = @(
    '*.pdb',
    '*.dbg',
    '*.dSYM',
    '*.pfx',
    '*.p12',
    '*.key',
    '*.pem',
    '*.cer',
    '*.snk',
    '*.env',
    '.env*',
    '*.log',
    '*.user',
    'preferences*.json',
    '*.cfg',
    'settings*.json',
    'otp-relay-listen*',
    'OtpClipboard.RelayClient*',
    'otp-clipboard-send*',
    'OtpClipboard.Send*',
    '*Tests*.dll',
    '*xunit*',
    'testhost*',
    '*secret*',
    '*credential*',
    '*token*'
)

function Resolve-MsixArchitecture {
    param(
        [string]$Architecture
    )

    if ([string]::IsNullOrWhiteSpace($Architecture)) {
        throw "Architecture is required. Supported values: $($script:SupportedArchitectures -join ', ')."
    }

    $normalized = $Architecture.Trim().ToLowerInvariant()
    if ($script:SupportedArchitectures -notcontains $normalized) {
        throw "Unsupported architecture '$Architecture'. Supported values: $($script:SupportedArchitectures -join ', ')."
    }

    return $normalized
}

function Test-ContainsPlaceholder {
    param(
        [string]$Value
    )

    if ([string]::IsNullOrWhiteSpace($Value)) {
        return $true
    }

    return ($Value -match '(?i)(TODO|REPLACE|CHANGEME|PLACEHOLDER|EXAMPLE|YOUR_|<[^>]+>)')
}

function Test-MsixVersion {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Version,
        [ValidateSet('Development', 'Store')]
        [string]$Mode = 'Development',
        [string]$PreviousVersion
    )

    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Package version is required."
    }

    $trimmed = $Version.Trim()
    if ($trimmed -notmatch '^(\d+)\.(\d+)\.(\d+)\.(\d+)$') {
        throw "Invalid MSIX version '$Version'. Expected four-part numeric version major.minor.patch.revision."
    }

    $parts = @(
        [int]$Matches[1],
        [int]$Matches[2],
        [int]$Matches[3],
        [int]$Matches[4]
    )

    foreach ($part in $parts) {
        if ($part -lt 0 -or $part -gt 65535) {
            throw "Invalid MSIX version '$Version'. Each version component must be between 0 and 65535."
        }
    }

    if ($Mode -eq 'Store') {
        if ($parts[0] -lt 1) {
            throw "Invalid Store version '$Version'. Store packages require a nonzero major version (major >= 1)."
        }
        if ($parts[3] -ne 0) {
            throw "Invalid Store version '$Version'. Store packages require a final zero revision (major.minor.patch.0)."
        }
    }

    $parsed = [version]$trimmed
    if (-not [string]::IsNullOrWhiteSpace($PreviousVersion)) {
        $prevTrimmed = $PreviousVersion.Trim()
        if ($prevTrimmed -notmatch '^\d+\.\d+\.\d+\.\d+$') {
            throw "Invalid PreviousVersion '$PreviousVersion'. Expected four-part numeric version."
        }
        $parsedPrev = [version]$prevTrimmed
        if ($parsed -le $parsedPrev) {
            throw "Package version '$trimmed' must be strictly greater than previous version '$prevTrimmed'."
        }
    }

    return $trimmed
}

function Resolve-MsixConfiguration {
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
        [Parameter(Mandatory = $true)]
        [string]$SourceManifestPath
    )

    $arch = Resolve-MsixArchitecture -Architecture $Architecture

    if (-not (Test-Path -LiteralPath $SourceManifestPath -PathType Leaf)) {
        throw "Source AppxManifest.xml not found at: $SourceManifestPath"
    }

    [xml]$sourceXml = Get-Content -LiteralPath $SourceManifestPath -Raw -Encoding UTF8
    $ns = New-Object System.Xml.XmlNamespaceManager($sourceXml.NameTable)
    $ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')

    $sourceIdentity = $sourceXml.SelectSingleNode('/m:Package/m:Identity', $ns)
    $sourceProps = $sourceXml.SelectSingleNode('/m:Package/m:Properties', $ns)
    $sourceTdf = $sourceXml.SelectSingleNode("/m:Package/m:Dependencies/m:TargetDeviceFamily[@Name='Windows.Desktop']", $ns)

    if ($null -eq $sourceIdentity -or $null -eq $sourceProps -or $null -eq $sourceTdf) {
        throw "Source AppxManifest.xml is missing required Identity, Properties, or Windows.Desktop TargetDeviceFamily elements."
    }

    if ($Mode -eq 'Development') {
        $resolvedVersion = if ([string]::IsNullOrWhiteSpace($Version)) {
            [string]$sourceIdentity.GetAttribute('Version')
        } else {
            $Version
        }
        $resolvedVersion = Test-MsixVersion -Version $resolvedVersion -Mode 'Development' -PreviousVersion $PreviousVersion

        $resolvedMinOs = if ([string]::IsNullOrWhiteSpace($MinOsVersion)) {
            [string]$sourceTdf.GetAttribute('MinVersion')
        } else {
            $MinOsVersion.Trim()
        }
        if ($resolvedMinOs -notmatch '^\d+\.\d+\.\d+\.\d+$') {
            throw "Invalid MinOsVersion '$resolvedMinOs'. Expected four-part version."
        }

        return [PSCustomObject]@{
            Mode                 = 'Development'
            Architecture         = $arch
            RuntimeIdentifier    = "win-$arch"
            Version              = $resolvedVersion
            PackageName          = [string]$sourceIdentity.GetAttribute('Name')
            Publisher            = [string]$sourceIdentity.GetAttribute('Publisher')
            DisplayName          = [string]$sourceProps.SelectSingleNode('m:DisplayName', $ns).InnerText
            PublisherDisplayName = [string]$sourceProps.SelectSingleNode('m:PublisherDisplayName', $ns).InnerText
            MinOsVersion         = $resolvedMinOs
        }
    }

    # Store mode: fail closed on missing, placeholder, or development identity/config.
    if ([string]::IsNullOrWhiteSpace($PackageName) -or (Test-ContainsPlaceholder -Value $PackageName)) {
        throw "Store mode requires a valid external PackageName from Partner Center."
    }
    $pkgName = $PackageName.Trim()
    if ($pkgName -eq $script:DevIdentityName) {
        throw "Store mode cannot use the development package identity '$($script:DevIdentityName)'."
    }
    if ($pkgName -notmatch '^[A-Za-z0-9][A-Za-z0-9.-]{1,48}[A-Za-z0-9]$') {
        throw "Invalid Store PackageName '$pkgName'. Must be 3-50 characters using letters, digits, dots, or hyphens."
    }

    if ([string]::IsNullOrWhiteSpace($Publisher) -or (Test-ContainsPlaceholder -Value $Publisher)) {
        throw "Store mode requires a valid external Publisher DN from Partner Center (e.g. CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX)."
    }
    $pub = $Publisher.Trim()
    if ($pub -eq $script:DevIdentityPublisher) {
        throw "Store mode cannot use the development publisher '$($script:DevIdentityPublisher)'."
    }
    if ($pub -notmatch '^CN=[^,=]+(,.*)?$') {
        throw "Invalid Store Publisher '$pub'. Expected a distinguished name starting with 'CN='."
    }

    if ([string]::IsNullOrWhiteSpace($DisplayName) -or (Test-ContainsPlaceholder -Value $DisplayName)) {
        throw "Store mode requires a valid DisplayName from Partner Center."
    }
    $dispName = $DisplayName.Trim()

    if ([string]::IsNullOrWhiteSpace($PublisherDisplayName) -or (Test-ContainsPlaceholder -Value $PublisherDisplayName)) {
        throw "Store mode requires a valid PublisherDisplayName from Partner Center."
    }
    $pubDispName = $PublisherDisplayName.Trim()

    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Store mode requires an explicit -Version (major.minor.patch.0 with major >= 1)."
    }
    if ([bool]$InitialRelease -ne [string]::IsNullOrWhiteSpace($PreviousVersion)) {
        throw 'Specify the highest submitted -PreviousVersion or explicitly select -InitialRelease.'
    }
    $resolvedVersion = Test-MsixVersion -Version $Version -Mode 'Store' -PreviousVersion $PreviousVersion

    $resolvedMinOs = if ([string]::IsNullOrWhiteSpace($MinOsVersion)) {
        $script:StoreMinOsFloor.ToString()
    } else {
        $MinOsVersion.Trim()
    }
    if ($resolvedMinOs -notmatch '^\d+\.\d+\.\d+\.\d+$') {
        throw "Invalid Store MinOsVersion '$resolvedMinOs'. Expected four-part version."
    }
    if ([version]$resolvedMinOs -lt $script:StoreMinOsFloor) {
        throw "Store mode requires MinOsVersion >= $($script:StoreMinOsFloor) (Windows 11 24H2); got '$resolvedMinOs'."
    }

    return [PSCustomObject]@{
        Mode                 = 'Store'
        Architecture         = $arch
        RuntimeIdentifier    = "win-$arch"
        Version              = $resolvedVersion
        PackageName          = $pkgName
        Publisher            = $pub
        DisplayName          = $dispName
        PublisherDisplayName = $pubDispName
        MinOsVersion         = $resolvedMinOs
    }
}

function New-StagedAppxManifest {
    param(
        [Parameter(Mandatory = $true)]
        [string]$SourceManifestPath,
        [Parameter(Mandatory = $true)]
        [string]$DestinationManifestPath,
        [Parameter(Mandatory = $true)]
        $Config
    )

    [xml]$xml = Get-Content -LiteralPath $SourceManifestPath -Raw -Encoding UTF8
    $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
    $ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
    $ns.AddNamespace('uap', 'http://schemas.microsoft.com/appx/manifest/uap/windows10')
    $ns.AddNamespace('uap3', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/3')
    $ns.AddNamespace('desktop', 'http://schemas.microsoft.com/appx/manifest/desktop/windows10')
    $ns.AddNamespace('rescap', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities')

    $identity = $xml.SelectSingleNode('/m:Package/m:Identity', $ns)
    $identity.SetAttribute('Name', $Config.PackageName)
    $identity.SetAttribute('Publisher', $Config.Publisher)
    $identity.SetAttribute('Version', $Config.Version)
    $identity.SetAttribute('ProcessorArchitecture', $Config.Architecture)

    $props = $xml.SelectSingleNode('/m:Package/m:Properties', $ns)
    $props.SelectSingleNode('m:DisplayName', $ns).InnerText = $Config.DisplayName
    $props.SelectSingleNode('m:PublisherDisplayName', $ns).InnerText = $Config.PublisherDisplayName

    $tdf = $xml.SelectSingleNode("/m:Package/m:Dependencies/m:TargetDeviceFamily[@Name='Windows.Desktop']", $ns)
    $tdf.SetAttribute('MinVersion', $Config.MinOsVersion)
    $maxTested = $tdf.GetAttribute('MaxVersionTested')
    if ([string]::IsNullOrWhiteSpace($maxTested) -or ([version]$maxTested -lt [version]$Config.MinOsVersion)) {
        $tdf.SetAttribute('MaxVersionTested', $Config.MinOsVersion)
    }

    $visualElements = $xml.SelectSingleNode('/m:Package/m:Applications/m:Application/uap:VisualElements', $ns)
    if ($null -ne $visualElements) {
        $visualElements.SetAttribute('DisplayName', $Config.DisplayName)
    }

    $startupTask = $xml.SelectSingleNode("/m:Package/m:Applications/m:Application/m:Extensions/desktop:Extension/desktop:StartupTask[@TaskId='OtpClipboardStartup']", $ns)
    if ($null -ne $startupTask) {
        $startupTask.SetAttribute('DisplayName', $Config.DisplayName)
    }

    $destDir = [System.IO.Path]::GetDirectoryName($DestinationManifestPath)
    if (-not [string]::IsNullOrWhiteSpace($destDir) -and -not (Test-Path -LiteralPath $destDir)) {
        [void](New-Item -ItemType Directory -Path $destDir -Force)
    }

    $settings = New-Object System.Xml.XmlWriterSettings
    $settings.Encoding = New-Object System.Text.UTF8Encoding($false)
    $settings.Indent = $true
    $settings.IndentChars = '  '
    $settings.NewLineChars = "`n"

    $writer = [System.Xml.XmlWriter]::Create($DestinationManifestPath, $settings)
    try {
        $xml.Save($writer)
    } finally {
        $writer.Dispose()
    }
}

function Test-IsForbiddenStagingFile {
    param(
        [Parameter(Mandatory = $true)]
        [string]$RelativePath
    )

    $normalized = $RelativePath.Replace('\', '/')
    $fileName = [System.IO.Path]::GetFileName($normalized)

    if ($normalized -match '(^|/)relay(/|$)') {
        return $true
    }

    if ($normalized -notmatch '^(?:Assets/(?:AppIcon\.ico|(?:SplashScreen|StoreLogo|Square44x44Logo|Square150x150Logo|Wide310x150Logo)\.png)|[a-zA-Z0-9._-]+\.dll|(?:createdump|OtpClipboard)\.exe|OtpClipboard\.(?:deps|runtimeconfig)\.json|AppxManifest\.xml|LICENSE)$') {
        return $true
    }
    foreach ($pattern in $script:ForbiddenFileNamePatterns) {
        if ($fileName -like $pattern) {
            return $true
        }
    }

    return $false
}

function Copy-PublishedFilesToStaging {
    param(
        [Parameter(Mandatory = $true)]
        [string]$PublishedDir,
        [Parameter(Mandatory = $true)]
        [string]$StagingDir,
        [Parameter(Mandatory = $true)]
        [string]$LicensePath
    )

    if (-not (Test-Path -LiteralPath $PublishedDir -PathType Container)) {
        throw "Published directory does not exist: $PublishedDir"
    }
    if (-not (Test-Path -LiteralPath $LicensePath -PathType Leaf)) {
        throw "LICENSE file not found at: $LicensePath"
    }

    if (Test-Path -LiteralPath $StagingDir) {
        throw "Choose a fresh staging directory: $StagingDir"
    }
    [void](New-Item -ItemType Directory -Path $StagingDir -Force)

    $publishedFull = [System.IO.Path]::GetFullPath($PublishedDir).TrimEnd('\', '/')
    $files = @(Get-ChildItem -LiteralPath $publishedFull -Recurse -File)

    foreach ($file in $files) {
        $relPath = $file.FullName.Substring($publishedFull.Length).TrimStart('\', '/')
        $relUnix = $relPath.Replace('\', '/')

        # Staged AppxManifest.xml is generated separately from source manifest.
        if ([string]::Equals($relUnix, 'AppxManifest.xml', [System.StringComparison]::OrdinalIgnoreCase)) {
            continue
        }

        if (Test-IsForbiddenStagingFile -RelativePath $relUnix) {
            continue
        }

        $destPath = Join-Path $StagingDir $relPath
        $destParent = [System.IO.Path]::GetDirectoryName($destPath)
        if (-not (Test-Path -LiteralPath $destParent)) {
            [void](New-Item -ItemType Directory -Path $destParent -Force)
        }
        Copy-Item -LiteralPath $file.FullName -Destination $destPath -Force
    }

    Copy-Item -LiteralPath $LicensePath -Destination (Join-Path $StagingDir 'LICENSE') -Force
}

function Get-PeMachineArchitecture {
    param(
        [Parameter(Mandatory = $true)]
        [string]$ExecutablePath
    )

    $stream = [System.IO.File]::OpenRead($ExecutablePath)
    try {
        $reader = New-Object System.IO.BinaryReader($stream)
        if ($stream.Length -lt 64) {
            throw "File '$ExecutablePath' is too small to be a valid Windows PE executable."
        }
        $mz = $reader.ReadUInt16()
        if ($mz -ne 0x5A4D) {
            throw "File '$ExecutablePath' does not have a valid MZ header."
        }
        $stream.Seek(0x3C, [System.IO.SeekOrigin]::Begin) | Out-Null
        $peOffset = $reader.ReadInt32()
        if ($peOffset -lt 0 -or ($peOffset + 6) -gt $stream.Length) {
            throw "File '$ExecutablePath' has an invalid PE header offset."
        }
        $stream.Seek($peOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
        $peSig = $reader.ReadUInt32()
        if ($peSig -ne 0x00004550) {
            throw "File '$ExecutablePath' does not have a valid PE signature."
        }
        $machine = $reader.ReadUInt16()
        switch ($machine) {
            0x8664 { return 'x64' }
            0xAA64 { return 'arm64' }
            0x014C { return 'x86' }
            default { return ("0x{0:X4}" -f $machine) }
        }
    } finally {
        $stream.Dispose()
    }
}

function Get-StagedRuntimeVersion {
    param(
        [Parameter(Mandatory = $true)]
        [string]$StagingDir
    )

    $depsPath = Join-Path $StagingDir 'OtpClipboard.deps.json'
    if (-not (Test-Path -LiteralPath $depsPath -PathType Leaf)) {
        return $null
    }

    try {
        $deps = Get-Content -LiteralPath $depsPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($deps.libraries) {
            foreach ($prop in $deps.libraries.PSObject.Properties) {
                if ($prop.Name -match '^runtimepack\.Microsoft\.NETCore\.App\.Runtime\.win-(?:x64|arm64)/(.+)$') {
                    return $Matches[1]
                }
            }
        }
    } catch {
        return $null
    }

    return $null
}

function Test-StagedMsixLayout {
    param(
        [Parameter(Mandatory = $true)]
        [string]$StagingDir,
        [Parameter(Mandatory = $true)]
        $ExpectedConfig,
        [string]$PreviousVersion
    )

    $errors = New-Object System.Collections.Generic.List[string]

    if (-not (Test-Path -LiteralPath $StagingDir -PathType Container)) {
        throw "Staging directory does not exist: $StagingDir"
    }

    $manifestPath = Join-Path $StagingDir 'AppxManifest.xml'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "Staged AppxManifest.xml is missing at: $manifestPath"
    }

    try {
        [xml]$xml = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8
    } catch {
        throw "Staged AppxManifest.xml is not valid XML: $($_.Exception.Message)"
    }

    $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
    $ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
    $ns.AddNamespace('uap', 'http://schemas.microsoft.com/appx/manifest/uap/windows10')
    $ns.AddNamespace('uap3', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/3')
    $ns.AddNamespace('desktop', 'http://schemas.microsoft.com/appx/manifest/desktop/windows10')
    $ns.AddNamespace('rescap', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities')

    # 1. Identity & Mode checks
    $identity = $xml.SelectSingleNode('/m:Package/m:Identity', $ns)
    if ($null -eq $identity) {
        $errors.Add('Manifest is missing Package/Identity element.')
    } else {
        $actualName = $identity.GetAttribute('Name')
        $actualPublisher = $identity.GetAttribute('Publisher')
        $actualVersion = $identity.GetAttribute('Version')
        $actualArch = $identity.GetAttribute('ProcessorArchitecture')

        if ($actualArch -cne $ExpectedConfig.Architecture) {
            $errors.Add("Manifest ProcessorArchitecture '$actualArch' does not match expected '$($ExpectedConfig.Architecture)'.")
        }
        if ($actualName -cne $ExpectedConfig.PackageName) {
            $errors.Add("Manifest Identity/@Name '$actualName' does not match expected '$($ExpectedConfig.PackageName)'.")
        }
        if ($actualPublisher -cne $ExpectedConfig.Publisher) {
            $errors.Add("Manifest Identity/@Publisher '$actualPublisher' does not match expected '$($ExpectedConfig.Publisher)'.")
        }
        if ($actualVersion -cne $ExpectedConfig.Version) {
            $errors.Add("Manifest Identity/@Version '$actualVersion' does not match expected '$($ExpectedConfig.Version)'.")
        }

        try {
            [void](Test-MsixVersion -Version $actualVersion -Mode $ExpectedConfig.Mode -PreviousVersion $PreviousVersion)
        } catch {
            $errors.Add($_.Exception.Message)
        }

        if ($ExpectedConfig.Mode -eq 'Store') {
            if ($actualName -eq $script:DevIdentityName) {
                $errors.Add("Store manifest must not use development identity '$($script:DevIdentityName)'.")
            }
            if ($actualPublisher -eq $script:DevIdentityPublisher) {
                $errors.Add("Store manifest must not use development publisher '$($script:DevIdentityPublisher)'.")
            }
        }
    }

    # 2. Properties & OS floor
    $props = $xml.SelectSingleNode('/m:Package/m:Properties', $ns)
    if ($null -eq $props) {
        $errors.Add('Manifest is missing Package/Properties element.')
    } else {
        $actualDisp = $props.SelectSingleNode('m:DisplayName', $ns).InnerText
        $actualPubDisp = $props.SelectSingleNode('m:PublisherDisplayName', $ns).InnerText
        if ($actualDisp -cne $ExpectedConfig.DisplayName) {
            $errors.Add("Manifest Properties/DisplayName '$actualDisp' does not match expected '$($ExpectedConfig.DisplayName)'.")
        }
        if ($actualPubDisp -cne $ExpectedConfig.PublisherDisplayName) {
            $errors.Add("Manifest Properties/PublisherDisplayName '$actualPubDisp' does not match expected '$($ExpectedConfig.PublisherDisplayName)'.")
        }
    }

    $tdf = $xml.SelectSingleNode("/m:Package/m:Dependencies/m:TargetDeviceFamily[@Name='Windows.Desktop']", $ns)
    if ($null -eq $tdf) {
        $errors.Add('Manifest is missing Windows.Desktop TargetDeviceFamily.')
    } else {
        $actualMinOs = $tdf.GetAttribute('MinVersion')
        if ($actualMinOs -cne $ExpectedConfig.MinOsVersion) {
            $errors.Add("Manifest TargetDeviceFamily/@MinVersion '$actualMinOs' does not match expected '$($ExpectedConfig.MinOsVersion)'.")
        }
        if ($ExpectedConfig.Mode -eq 'Store') {
            try {
                if ([version]$actualMinOs -lt $script:StoreMinOsFloor) {
                    $errors.Add("Store manifest MinVersion '$actualMinOs' is below production OS floor $($script:StoreMinOsFloor).")
                }
            } catch {
                $errors.Add("Invalid MinVersion '$actualMinOs' in manifest.")
            }
        }
    }

    # 3. Required application, startup task and capabilities
    $app = $xml.SelectSingleNode("/m:Package/m:Applications/m:Application[@Id='App']", $ns)
    if ($null -eq $app) {
        $errors.Add("Manifest is missing Application Id='App'.")
    } else {
        if ($app.GetAttribute('Executable') -ne 'OtpClipboard.exe') {
            $errors.Add("Application Executable must be 'OtpClipboard.exe'.")
        }
        if ($app.GetAttribute('EntryPoint') -ne 'Windows.FullTrustApplication') {
            $errors.Add("Application EntryPoint must be 'Windows.FullTrustApplication'.")
        }
    }

    $startupTask = $xml.SelectSingleNode("/m:Package/m:Applications/m:Application/m:Extensions/desktop:Extension/desktop:StartupTask[@TaskId='OtpClipboardStartup']", $ns)
    if ($null -eq $startupTask) {
        $errors.Add("Manifest is missing StartupTask TaskId='OtpClipboardStartup'.")
    }

    $notifCap = $xml.SelectSingleNode("/m:Package/m:Capabilities/uap3:Capability[@Name='userNotificationListener']", $ns)
    if ($null -eq $notifCap) {
        $errors.Add("Manifest is missing capability 'userNotificationListener'.")
    }
    $fullTrustCap = $xml.SelectSingleNode("/m:Package/m:Capabilities/rescap:Capability[@Name='runFullTrust']", $ns)
    if ($null -eq $fullTrustCap) {
        $errors.Add("Manifest is missing capability 'runFullTrust'.")
    }

    # 4. Referenced assets and executables exist and are non-empty
    $referencedPaths = New-Object System.Collections.Generic.List[string]
    if ($null -ne $props) {
        $logoNode = $props.SelectSingleNode('m:Logo', $ns)
        if ($logoNode -and -not [string]::IsNullOrWhiteSpace($logoNode.InnerText)) {
            $referencedPaths.Add($logoNode.InnerText.Trim())
        }
    }
    $vis = $xml.SelectSingleNode('/m:Package/m:Applications/m:Application/uap:VisualElements', $ns)
    if ($null -ne $vis) {
        foreach ($attr in @('Square150x150Logo', 'Square44x44Logo')) {
            $val = $vis.GetAttribute($attr)
            if (-not [string]::IsNullOrWhiteSpace($val)) { $referencedPaths.Add($val.Trim()) }
        }
        $wideTile = $vis.SelectSingleNode('uap:DefaultTile', $ns)
        if ($wideTile -and -not [string]::IsNullOrWhiteSpace($wideTile.GetAttribute('Wide310x150Logo'))) {
            $referencedPaths.Add($wideTile.GetAttribute('Wide310x150Logo').Trim())
        }
        $splash = $vis.SelectSingleNode('uap:SplashScreen', $ns)
        if ($splash -and -not [string]::IsNullOrWhiteSpace($splash.GetAttribute('Image'))) {
            $referencedPaths.Add($splash.GetAttribute('Image').Trim())
        }
    }
    if ($null -ne $app -and -not [string]::IsNullOrWhiteSpace($app.GetAttribute('Executable'))) {
        $referencedPaths.Add($app.GetAttribute('Executable').Trim())
    }
    $startupExt = $xml.SelectSingleNode("/m:Package/m:Applications/m:Application/m:Extensions/desktop:Extension[@Category='windows.startupTask']", $ns)
    if (-not $vis -or $vis.GetAttribute('DisplayName') -cne $ExpectedConfig.DisplayName -or
        -not $startupTask -or $startupTask.GetAttribute('DisplayName') -cne $ExpectedConfig.DisplayName -or
        $startupTask.GetAttribute('Enabled') -cne 'false' -or -not $startupExt -or
        $startupExt.GetAttribute('Executable') -cne 'OtpClipboard.exe' -or
        $startupExt.GetAttribute('Parameters','http://schemas.microsoft.com/appx/manifest/uap/windows10/10') -cne '--startup') {
        $errors.Add('Incorrect application display name or startup task configuration.')
    }
    if ($null -ne $startupExt -and -not [string]::IsNullOrWhiteSpace($startupExt.GetAttribute('Executable'))) {
        $referencedPaths.Add($startupExt.GetAttribute('Executable').Trim())
    }

    foreach ($relAsset in ($referencedPaths | Select-Object -Unique)) {
        $osRel = $relAsset.Replace('\', [System.IO.Path]::DirectorySeparatorChar)
        $fullAssetPath = Join-Path $StagingDir $osRel
        if (-not (Test-Path -LiteralPath $fullAssetPath -PathType Leaf)) {
            $errors.Add("Manifest-referenced file is missing from staging: $relAsset")
        } elseif ((Get-Item -LiteralPath $fullAssetPath).Length -le 0) {
            $errors.Add("Manifest-referenced file is empty in staging: $relAsset")
        }
    }

    # 5. Required self-contained runtime and license files
    foreach ($reqFile in @('LICENSE', 'OtpClipboard.exe', 'OtpClipboard.dll', 'OtpClipboard.deps.json', 'OtpClipboard.runtimeconfig.json', 'hostfxr.dll', 'coreclr.dll')) {
        $reqPath = Join-Path $StagingDir $reqFile
        if (-not (Test-Path -LiteralPath $reqPath -PathType Leaf)) {
            $errors.Add("Required self-contained package file is missing from staging: $reqFile")
        } elseif ((Get-Item -LiteralPath $reqPath).Length -le 0) {
            $errors.Add("Required self-contained package file is empty in staging: $reqFile")
        }
    }

    # The app host is not listed in .deps.json. The native runtime files are.
    $nativeFiles = @{ 'OtpClipboard.exe' = $true }
    $runtimeVersion = Get-StagedRuntimeVersion -StagingDir $StagingDir
    if ($runtimeVersion -notmatch '^10\.0\.\d+$') { $errors.Add('Expected a self-contained .NET 10 runtime.') }
    try {
        $runtime = Get-Content -LiteralPath (Join-Path $StagingDir 'OtpClipboard.runtimeconfig.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $options = $runtime.runtimeOptions
        if ($options.tfm -cne 'net10.0' -or $options.includedFrameworks.Count -ne 1 -or
            $options.includedFrameworks[0].name -cne 'Microsoft.NETCore.App' -or
            $options.includedFrameworks[0].version -cne $runtimeVersion -or
            $options.PSObject.Properties['framework'] -or $options.PSObject.Properties['frameworks']) {
            $errors.Add('Unexpected self-contained framework in runtimeconfig.json.')
        }
    } catch { $errors.Add('Malformed or missing runtimeconfig.json.') }
    $allowed = @{}
    $depsPath = Join-Path $StagingDir 'OtpClipboard.deps.json'
    if (Test-Path -LiteralPath $depsPath) {
        try {
            $deps = Get-Content -LiteralPath $depsPath -Raw -Encoding UTF8 | ConvertFrom-Json
            $target = ".NETCoreApp,Version=v10.0/win-$($ExpectedConfig.Architecture)"
            if ($deps.runtimeTarget.name -cne $target) { $errors.Add('Runtime architecture mismatch.') }
            foreach ($library in $deps.targets.$target.PSObject.Properties) {
                foreach ($group in $library.Value.PSObject.Properties) {
                    if ($group.Name -notin @('native','runtime')) { continue }
                    foreach ($file in $group.Value.PSObject.Properties.Name) {
                        $allowed[$file] = $true
                        if ($group.Name -eq 'native') { $nativeFiles[$file] = $true }
                        if (-not (Test-Path -LiteralPath (Join-Path $StagingDir $file) -PathType Leaf)) {
                            $errors.Add("Missing dependency: $file")
                        }
                    }
                }
            }
        } catch { $errors.Add('Invalid runtime dependencies.') }
    }

    foreach ($required in @('hostfxr.dll','hostpolicy.dll','coreclr.dll','clrjit.dll')) {
        if (-not $nativeFiles.ContainsKey($required)) { $errors.Add("Missing native dependency: $required") }
    }
    foreach ($binary in $nativeFiles.Keys) {
        try {
            $peArch = Get-PeMachineArchitecture -ExecutablePath (Join-Path $StagingDir $binary)
            if ($peArch -cne $ExpectedConfig.Architecture) {
                $errors.Add("$binary PE architecture '$peArch' does not match expected '$($ExpectedConfig.Architecture)'.")
            }
        } catch { $errors.Add("$binary failed PE validation. $($_.Exception.Message)") }
    }

    # 7. Forbidden files scan
    $stagingFull = [System.IO.Path]::GetFullPath($StagingDir).TrimEnd('\', '/')
    $allFiles = @(Get-ChildItem -LiteralPath $stagingFull -Recurse -File -Force)
    $totalBytes = [int64]0
    foreach ($file in $allFiles) {
        $totalBytes += $file.Length
        $rel = $file.FullName.Substring($stagingFull.Length).TrimStart('\', '/').Replace('\', '/')
        if ((Test-IsForbiddenStagingFile -RelativePath $rel) -or
            ($rel -match '\.(dll|exe)$' -and $rel -ne 'OtpClipboard.exe' -and -not $allowed.ContainsKey($rel))) {
            $errors.Add("Forbidden file present in staging: $rel")
        }
    }

    if ($errors.Count -gt 0) {
        throw ("Staged MSIX validation failed:`n - " + ($errors -join "`n - "))
    }

    return [PSCustomObject]@{
        FileCount        = $allFiles.Count
        StagingSizeBytes = $totalBytes
        RuntimeVersion   = $runtimeVersion
    }
}

function Resolve-MakeAppxPath {
    param(
        [string]$MakeAppxPath
    )

    if (-not [string]::IsNullOrWhiteSpace($MakeAppxPath)) {
        if (-not (Test-Path -LiteralPath $MakeAppxPath -PathType Leaf)) {
            throw "Specified MakeAppxPath does not exist: $MakeAppxPath"
        }
        return $MakeAppxPath
    }

    $cmd = Get-Command makeappx.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    $kitsRoot = ${env:ProgramFiles(x86)}
    if (-not [string]::IsNullOrWhiteSpace($kitsRoot)) {
        $binRoot = [System.IO.Path]::Combine($kitsRoot, 'Windows Kits', '10', 'bin')
        if (Test-Path -LiteralPath $binRoot -PathType Container) {
            $candidates = @(Get-ChildItem -LiteralPath $binRoot -Directory | Sort-Object -Property Name -Descending)
            foreach ($dir in $candidates) {
                foreach ($archDir in @('x64', 'arm64', 'x86')) {
                    $probe = [System.IO.Path]::Combine($dir.FullName, $archDir, 'makeappx.exe')
                    if (Test-Path -LiteralPath $probe -PathType Leaf) {
                        return $probe
                    }
                }
            }
        }
    }

    throw "MakeAppx.exe was not found. Install the Windows 10/11 SDK, pass -MakeAppxPath, or use -StageOnly."
}

function Assert-PackedPayload {
    param([string]$StagingDir, [string]$MsixPath, [switch]$Exact)
    $expected = @{}
    foreach ($file in Get-ChildItem -LiteralPath $StagingDir -File -Recurse -Force) {
        $relative = $file.FullName.Substring($StagingDir.Length + 1).Replace('\','/')
        $expected[$relative] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    $archive = [IO.Compression.ZipFile]::OpenRead($MsixPath)
    try {
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName.Replace('\','/')
            if (-not $Exact -and $name -in @('AppxBlockMap.xml', '[Content_Types].xml')) { continue }
            if (-not $expected.ContainsKey($name)) { throw "Unexpected packed file: $name" }
            $stream = $entry.Open()
            try { $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
            finally { $stream.Dispose() }
            if ($hash -ne $expected[$name]) { throw "Changed packed file: $name" }
            $expected.Remove($name)
        }
        if ($expected.Count) { throw "Missing packed files: $($expected.Keys -join ', ')" }
    } finally { $archive.Dispose() }
}
