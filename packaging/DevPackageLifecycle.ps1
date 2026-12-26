Set-StrictMode -Version Latest

$script:DevPackageName = 'OtpClipboard.Local'
$script:DevPackagePublisher = 'CN=OtpClipboardLocal'
$script:ExpectedExecutableName = 'OtpClipboard.exe'
$script:RequiredDotNetMajor = 10

function Test-NormalizedPathEqual {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Left,
        [Parameter(Mandatory = $true)]
        [string]$Right
    )

    try {
        $normLeft = [System.IO.Path]::GetFullPath($Left).TrimEnd('\', '/')
        $normRight = [System.IO.Path]::GetFullPath($Right).TrimEnd('\', '/')
        return [string]::Equals($normLeft, $normRight, [System.StringComparison]::OrdinalIgnoreCase)
    } catch {
        return $false
    }
}

function Select-DotNetSdkVersion {
    param(
        [string[]]$SdkListLines,
        [int]$RequiredMajor = $script:RequiredDotNetMajor
    )

    $matchesFound = @()
    foreach ($line in @($SdkListLines)) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $trimmed = $line.Trim()
        if ($trimmed -match "^($RequiredMajor\.\d+\.\d+)\s+\[") {
            $fullVersion = $Matches[1]
            $numericPart = ($fullVersion -split '-', 2)[0]
            try {
                $parsed = [version]$numericPart
                $matchesFound += [PSCustomObject]@{
                    FullVersion = $fullVersion
                    SortVersion = $parsed
                }
            } catch {
                continue
            }
        }
    }

    if ($matchesFound.Count -eq 0) {
        return $null
    }

    return ($matchesFound | Sort-Object -Property SortVersion -Descending | Select-Object -First 1).FullVersion
}

function Resolve-OtpDotNetSdk {
    param(
        [string]$DotNetPath,
        [int]$RequiredMajor = $script:RequiredDotNetMajor
    )

    $candidates = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($DotNetPath)) {
        $candidates.Add($DotNetPath)
    } else {
        if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
            $userDotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
            if (Test-Path -LiteralPath $userDotnet) {
                $candidates.Add($userDotnet)
            }
        }
        $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
        if ($dotnetCmd -and -not [string]::IsNullOrWhiteSpace($dotnetCmd.Source)) {
            if (-not $candidates.Contains($dotnetCmd.Source)) {
                $candidates.Add($dotnetCmd.Source)
            }
        }
    }

    foreach ($candidate in $candidates) {
        if (-not (Test-Path -LiteralPath $candidate)) { continue }
        $sdkLines = @(& $candidate --list-sdks 2>$null)
        if ($LASTEXITCODE -ne 0) { continue }
        $selectedVersion = Select-DotNetSdkVersion -SdkListLines $sdkLines -RequiredMajor $RequiredMajor
        if ($selectedVersion) {
            $resolved = & $candidate --version
            if ($LASTEXITCODE -ne 0 -or $resolved -notmatch "^$RequiredMajor\.\d+\.\d+$") { continue }
            return [PSCustomObject]@{
                DotNetPath = $candidate
                SdkVersion = $resolved
            }
        }
    }

    throw ".NET $RequiredMajor SDK was not found. Install Microsoft.DotNet.SDK.$RequiredMajor or run dotnet-install.ps1 -Channel $RequiredMajor.0."
}

function Resolve-OtpBuildOutputDirectory {
    param(
        [Parameter(Mandatory = $true)]
        [string]$DotNetPath,
        [Parameter(Mandatory = $true)]
        [string]$ProjectFile,
        [string]$Configuration = 'Release',
        [string[]]$ExtraBuildProperties = @()
    )

    $msbuildArgs = @(
        'msbuild',
        $ProjectFile,
        '-nologo',
        '-v:q',
        '-getProperty:TargetDir',
        "-p:Configuration=$Configuration"
    )
    foreach ($prop in @($ExtraBuildProperties)) {
        if (-not [string]::IsNullOrWhiteSpace($prop)) {
            $msbuildArgs += "-p:$prop"
        }
    }

    $rawOutput = @(& $DotNetPath @msbuildArgs)
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to resolve MSBuild TargetDir for '$ProjectFile' ($Configuration) with exit code $LASTEXITCODE."
    }

    $nonEmpty = @($rawOutput | ForEach-Object { "$_".Trim() } | Where-Object { $_ -ne '' })
    if ($nonEmpty.Count -eq 0) {
        throw "MSBuild returned an empty TargetDir for '$ProjectFile' ($Configuration)."
    }

    $targetDir = $nonEmpty[$nonEmpty.Count - 1]
    return [System.IO.Path]::GetFullPath($targetDir).TrimEnd('\', '/')
}

function Assert-OtpBuildOutput {
    param(
        [Parameter(Mandatory = $true)]
        [string]$OutputDir
    )

    if (-not (Test-Path -LiteralPath $OutputDir -PathType Container)) {
        throw "Resolved build output directory does not exist: $OutputDir"
    }

    $exePath = Join-Path $OutputDir $script:ExpectedExecutableName
    if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
        throw "$($script:ExpectedExecutableName) was not found in build output directory: $OutputDir"
    }
    if ((Get-Item -LiteralPath $exePath).Length -le 0) {
        throw "$($script:ExpectedExecutableName) is empty in build output directory: $OutputDir"
    }

    $manifestPath = Join-Path $OutputDir 'AppxManifest.xml'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "AppxManifest.xml was not found in build output directory: $OutputDir"
    }
    if ((Get-Item -LiteralPath $manifestPath).Length -le 0) {
        throw "AppxManifest.xml is empty in build output directory: $OutputDir"
    }

    [xml]$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8
    if ($manifest.Package.Identity.Name -cne $script:DevPackageName -or
        $manifest.Package.Identity.Publisher -cne $script:DevPackagePublisher) {
        throw 'Refusing to register a non-development manifest.'
    }
    return [PSCustomObject]@{
        OutputDir      = $OutputDir
        ExecutablePath = $exePath
        ManifestPath   = $manifestPath
    }
}

function Get-RegisteredDevPackage {
    $packages = @(Get-AppxPackage -Name $script:DevPackageName -ErrorAction Stop)
    foreach ($pkg in $packages) {
        if ($null -eq $pkg) { continue }
        $nameProp = $pkg.PSObject.Properties['Name']
        if (-not $nameProp -or $nameProp.Value -cne $script:DevPackageName) { continue }

        $publisherProp = $pkg.PSObject.Properties['Publisher']
        if (-not $publisherProp -or $publisherProp.Value -cne $script:DevPackagePublisher) { continue }

        $installLocProp = $pkg.PSObject.Properties['InstallLocation']
        if (-not $installLocProp -or [string]::IsNullOrWhiteSpace([string]$installLocProp.Value)) {
            continue
        }

        return $pkg
    }

    return $null
}

function Get-OtpCandidateProcesses {
    # Inspect only the current session. Never send messages or termination
    # requests to an unrelated, unregistered or unverifiable executable.
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    Get-CimInstance -ClassName Win32_Process -Filter "Name = '$($script:ExpectedExecutableName)' AND SessionId = $session" -ErrorAction Stop
}

function Request-OtpProcessNormalExit {
    param([int]$ProcessId, [string]$ExpectedExecutablePath, [string]$Family, [int]$WaitSeconds)
    $proc = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if (-not $proc) { return $true }
    try {
        if (-not $Family -or $proc.SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId -or
            -not $proc.Path -or -not (Test-NormalizedPathEqual $proc.Path $ExpectedExecutablePath)) {
            return $false
        }
        if (-not ('OtpDevelopmentHost' -as [type])) {
            Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class OtpDevelopmentHost {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    public static extern int GetPackageFamilyName(IntPtr process, ref uint size, StringBuilder family);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    public static extern IntPtr FindWindow(string name, string title);
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr w, IntPtr l);
}
'@
        }
        [uint32]$size = 256
        $actual = New-Object Text.StringBuilder 256
        if ([OtpDevelopmentHost]::GetPackageFamilyName($proc.Handle, [ref]$size, $actual) -ne 0 -or
            $actual.ToString() -cne $Family) { return $false }
        $window = [OtpDevelopmentHost]::FindWindow('OtpClipboard.DesktopHost', 'OTP Clipboard Host')
        [uint32]$owner = 0
        if ($window -eq [IntPtr]::Zero -or
            [OtpDevelopmentHost]::GetWindowThreadProcessId($window, [ref]$owner) -eq 0 -or
            $owner -ne $ProcessId -or $proc.HasExited) { return $false }
        [void][OtpDevelopmentHost]::PostMessage($window, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
        return $proc.WaitForExit(1000 * $WaitSeconds)
    } catch { return $false }
    finally { $proc.Dispose() }
}

function Assert-DevPackageNotRunning {
    param($Package, [string]$Operation = 'this script', [int]$WaitSeconds = 3)
    if (-not $Package) { return }
    $expectedExe = Join-Path $Package.InstallLocation $script:ExpectedExecutableName
    foreach ($proc in Get-OtpCandidateProcesses) {
        if (-not $proc.ExecutablePath -or -not (Test-NormalizedPathEqual $proc.ExecutablePath $expectedExe)) { continue }
        if (-not (Request-OtpProcessNormalExit -ProcessId $proc.ProcessId -ExpectedExecutablePath $expectedExe -Family $Package.PackageFamilyName -WaitSeconds $WaitSeconds)) {
            throw "The development app is still running at '$expectedExe'. Exit it from the tray and re-run $Operation."
        }
    }
}
