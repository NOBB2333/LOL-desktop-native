#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Publish and optionally archive self-contained LolDesktop packages for Windows (.NET 11 + AwAUI).
.EXAMPLE
    .\scripts\package-release.ps1
    pwsh -NoProfile -File scripts/package-release.ps1
    pwsh -NoProfile -File scripts/package-release.ps1 -Rid win-arm64 -Archive
    pwsh -NoProfile -File scripts/package-release.ps1 -Rid win-x64 -OutputDir release -FolderName LolDesktop -SkipArchive
.NOTES
    In NativeAOT mode (default on native Windows architecture), outputs a true single-file
    executable directly to dist/LolDesktop-<Version>-<Rid>.exe plus .sha256 (zero external
    Assets/ folder or e_sqlite3.dll). Pass -Archive to also emit a .zip archive.
    Environment variables:
    - LOLDESKTOP_AOT: 'auto' (default, NativeAOT on native arch), 'true', or 'false'.
    - LOLDESKTOP_XWIN_DIR: optional path to a portable Windows CRT/SDK layout created by xwin
      (auto-defaults to %LOCALAPPDATA%\lol-desktop-xwin when VS C++ Build Tools are not installed).
    - LOLDESKTOP_LINKER: optional full path to lld-link.exe (preferred over lld-link.cmd wrappers).
#>
param(
    [ValidateSet('', 'win-x64', 'win-arm64')]
    [string]$Rid = '',
    [string]$Version = '',
    [ValidateSet('Development', 'Production')]
    [string]$Flavor = 'Production',
    [string]$OutputDir = 'dist',
    [string]$FolderName = '',
    [switch]$Archive,
    [switch]$SkipArchive
)

$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Test-VsCppToolsInstalled {
    param([Parameter(Mandatory = $true)][string]$TargetArch)
    $programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    if ([string]::IsNullOrWhiteSpace($programFilesX86)) { return $false }
    $vswhere = Join-Path $programFilesX86 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path $vswhere -PathType Leaf)) { return $false }
    $toolsSuffix = if ($TargetArch -eq 'arm64') { 'ARM64' } else { 'x86.x64' }
    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $installPath = & $vswhere -latest -prerelease -products '*' -requires "Microsoft.VisualStudio.Component.VC.Tools.$toolsSuffix" -property installationPath
        return ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace(($installPath -join '').Trim()))
    }
    catch {
        return $false
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
}

function Resolve-LldLinkExecutable {
    $explicit = $env:LOLDESKTOP_LINKER
    if (-not [string]::IsNullOrWhiteSpace($explicit)) {
        if (-not (Test-Path $explicit -PathType Leaf)) {
            throw "LOLDESKTOP_LINKER does not exist: '$explicit'"
        }
        return (Resolve-Path $explicit).Path
    }

    # Prefer a real lld-link.exe over .cmd/.bat wrappers or mise shims so MSBuild quoting "$(CppLinker)" works reliably.
    $shimFallback = $null
    $allLld = Get-Command 'lld-link' -All -ErrorAction SilentlyContinue | Where-Object {
        $_.Source -and [IO.Path]::GetExtension($_.Source) -ieq '.exe'
    }
    foreach ($cmd in $allLld) {
        if ($cmd.Source -notmatch '[\\/]shims[\\/]') {
            return $cmd.Source
        }
        if (-not $shimFallback) {
            $shimFallback = $cmd.Source
        }
    }

    $searchRoots = New-Object System.Collections.Generic.List[string]
    # Note: `mise activate pwsh` wraps `mise` as a PowerShell Function whose `.Source` is empty;
    # prefer the real Application executable (e.g. mise.exe) before falling back to invoking the CommandInfo.
    $miseCmd = Get-Command 'mise' -All -CommandType Application -ErrorAction SilentlyContinue |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_.Source) -and (Test-Path $_.Source -PathType Leaf) } |
        Select-Object -First 1
    if ($miseCmd) {
        $miseExe = $miseCmd.Source
        $prevEap = $ErrorActionPreference
        try {
            $ErrorActionPreference = 'Continue'
            $miseWhichLines = @(& $miseExe which lld-link 2>$null)
            if ($LASTEXITCODE -eq 0 -and $miseWhichLines.Count -gt 0) {
                $miseWhich = ([string]$miseWhichLines[0]).Trim()
                if ((Test-Path $miseWhich -PathType Leaf) -and [IO.Path]::GetExtension($miseWhich) -ieq '.exe' -and $miseWhich -notmatch '[\\/]shims[\\/]') {
                    return $miseWhich
                }
                if (Test-Path $miseWhich -PathType Leaf) {
                    $binDir = Split-Path -Parent $miseWhich
                    $installRoot = Split-Path -Parent $binDir
                    foreach ($rootDir in @($installRoot, $binDir)) {
                        if ([string]::IsNullOrWhiteSpace($rootDir) -or -not (Test-Path $rootDir -PathType Container)) { continue }
                        foreach ($rel in @('Library\bin\lld-link.exe', 'bin\lld-link.exe', 'lld-link.exe')) {
                            $candidate = Join-Path $rootDir $rel
                            if (Test-Path $candidate -PathType Leaf) {
                                return (Resolve-Path $candidate).Path
                            }
                        }
                    }
                }
            }
            foreach ($spec in @('conda:lld', 'lld')) {
                $miseWhereLines = @(& $miseExe where $spec 2>$null)
                if ($LASTEXITCODE -eq 0 -and $miseWhereLines.Count -gt 0) {
                    $whereDir = ([string]$miseWhereLines[0]).Trim()
                    if (-not [string]::IsNullOrWhiteSpace($whereDir)) {
                        $searchRoots.Add($whereDir)
                    }
                }
            }
        }
        finally {
            $ErrorActionPreference = $prevEap
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($env:MISE_DATA_DIR)) {
        $condaLldBase = Join-Path $env:MISE_DATA_DIR 'installs\conda-lld'
        if (Test-Path $condaLldBase -PathType Container) {
            Get-ChildItem -Path $condaLldBase -Directory -ErrorAction SilentlyContinue |
                Where-Object { -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
                Sort-Object Name -Descending |
                ForEach-Object { $searchRoots.Add($_.FullName) }
        }
    }

    if ($shimFallback -and $shimFallback -match '[\\/]shims[\\/]') {
        $miseDataGuess = Split-Path -Parent (Split-Path -Parent $shimFallback)
        $condaLldGuess = Join-Path $miseDataGuess 'installs\conda-lld'
        if (Test-Path $condaLldGuess -PathType Container) {
            Get-ChildItem -Path $condaLldGuess -Directory -ErrorAction SilentlyContinue |
                Where-Object { -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
                Sort-Object Name -Descending |
                ForEach-Object { $searchRoots.Add($_.FullName) }
        }
    }

    foreach ($rootDir in $searchRoots) {
        if ([string]::IsNullOrWhiteSpace($rootDir) -or -not (Test-Path $rootDir -PathType Container)) { continue }
        foreach ($rel in @('Library\bin\lld-link.exe', 'bin\lld-link.exe', 'lld-link.exe')) {
            $candidate = Join-Path $rootDir $rel
            if (Test-Path $candidate -PathType Leaf) {
                return (Resolve-Path $candidate).Path
            }
        }
    }

    return $shimFallback
}

function Resolve-XwinLayout {
    param(
        [Parameter(Mandatory = $true)][string]$XwinDir,
        [Parameter(Mandatory = $true)][string]$TargetRid
    )
    # Support both default xwin layout (x86_64/aarch64) and --preserve-ms-arch-notation (x64/arm64).
    $archCandidates = if ($TargetRid -eq 'win-arm64') { @('aarch64', 'arm64') } else { @('x86_64', 'x64') }
    $bestArch = $null
    $bestLibs = @()
    foreach ($arch in $archCandidates) {
        $libs = @(@(
            (Join-Path $XwinDir "crt\lib\$arch"),
            (Join-Path $XwinDir "sdk\lib\ucrt\$arch"),
            (Join-Path $XwinDir "sdk\lib\um\$arch")
        ) | Where-Object { Test-Path $_ -PathType Container })
        if ($libs.Count -eq 3) {
            $bestArch = $arch
            $bestLibs = $libs
            break
        }
        if ($libs.Count -gt $bestLibs.Count) {
            $bestArch = $arch
            $bestLibs = $libs
        }
    }

    $includes = @(@(
        (Join-Path $XwinDir 'crt\include'),
        (Join-Path $XwinDir 'sdk\include\ucrt'),
        (Join-Path $XwinDir 'sdk\include\um'),
        (Join-Path $XwinDir 'sdk\include\shared')
    ) | Where-Object { Test-Path $_ -PathType Container })

    return [PSCustomObject]@{
        Arch     = $bestArch
        Libs     = $bestLibs
        Includes = $includes
    }
}

if ($Archive -and $SkipArchive) {
    throw 'Cannot specify both -Archive and -SkipArchive.'
}

$root = Split-Path -Parent $PSScriptRoot
$hostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()

if ([string]::IsNullOrWhiteSpace($Rid)) {
    $Rid = if ($hostArch -eq 'arm64') { 'win-arm64' } else { 'win-x64' }
}
else {
    $Rid = $Rid.Trim().ToLowerInvariant()
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $root 'Directory.Build.props'
    $detectedVersion = ''
    if (Test-Path $propsPath -PathType Leaf) {
        try {
            $propsXml = [xml](Get-Content -Raw -Path $propsPath)
            $versionNode = $propsXml.SelectSingleNode('/Project/PropertyGroup/Version')
            if ($versionNode -and -not [string]::IsNullOrWhiteSpace($versionNode.InnerText)) {
                $detectedVersion = $versionNode.InnerText
            }
        }
        catch {
            $detectedVersion = ''
        }
    }
    $Version = if ([string]::IsNullOrWhiteSpace($detectedVersion)) { '4.2.0' } else { $detectedVersion }
}

$Version = $Version.Trim().TrimStart('v')
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw 'Version cannot be empty.'
}

$dist = if ([IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $root $OutputDir }

Push-Location $root
try {
    $resolvedBaseName = if ([string]::IsNullOrWhiteSpace($FolderName)) { "LolDesktop-$Version-$Rid" } else { $FolderName.Trim() }
    if ([string]::IsNullOrWhiteSpace($resolvedBaseName) -or $resolvedBaseName.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
        throw "Invalid FolderName: '$FolderName'"
    }

    # Enable NativeAOT automatically for native-arch Windows builds.
    # Cross-arch builds (e.g. win-arm64 on win-x64 runner) fall back to PublishTrimmed=partial.
    $targetArch = if ($Rid -eq 'win-arm64') { 'arm64' } else { 'x64' }
    $aotSetting = if ([string]::IsNullOrWhiteSpace($env:LOLDESKTOP_AOT)) { 'auto' } else { $env:LOLDESKTOP_AOT.Trim().ToLowerInvariant() }
    if ($aotSetting -notin @('auto', 'true', 'false')) {
        throw "Invalid LOLDESKTOP_AOT value: '$env:LOLDESKTOP_AOT' (expected auto, true, or false)"
    }
    $useAot = if ($aotSetting -eq 'auto') { $hostArch -eq $targetArch } else { $aotSetting -eq 'true' }
    $publishMode = if ($useAot) { 'NativeAOT single-file' } else { 'self-contained+trimmed' }

    $stageBase = Join-Path $root "artifacts/publish/$Rid"
    $useDirectFolderOutput = (-not $useAot) -and $SkipArchive
    $stageDir = if ($useDirectFolderOutput) { Join-Path $dist $resolvedBaseName } else { Join-Path $stageBase $resolvedBaseName }

    if ($useDirectFolderOutput) {
        if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
    }
    else {
        if (Test-Path $stageBase) { Remove-Item $stageBase -Recurse -Force }
    }

    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    $savedLib = $env:LIB
    $savedInclude = $env:INCLUDE
    $xwinApplied = $false
    $portableLinkerPath = $null
    if ($useAot) {
        $explicitXwinDir = $env:LOLDESKTOP_XWIN_DIR
        $hasExplicitXwin = -not [string]::IsNullOrWhiteSpace($explicitXwinDir)
        $hasVsCppTools = if ($hasExplicitXwin) { $false } else { Test-VsCppToolsInstalled -TargetArch $targetArch }

        if ($hasExplicitXwin -or -not $hasVsCppTools) {
            $candidateXwinDir = if ($hasExplicitXwin) {
                $explicitXwinDir.Trim()
            }
            elseif (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
                Join-Path $env:LOCALAPPDATA 'lol-desktop-xwin'
            }
            else {
                $null
            }

            if ($hasExplicitXwin -and -not (Test-Path $candidateXwinDir -PathType Container)) {
                throw "LOLDESKTOP_XWIN_DIR does not exist: '$candidateXwinDir'"
            }

            $xwinDirExists = (-not [string]::IsNullOrWhiteSpace($candidateXwinDir)) -and (Test-Path $candidateXwinDir -PathType Container)
            $xwinLayout = if ($xwinDirExists) { Resolve-XwinLayout -XwinDir $candidateXwinDir -TargetRid $Rid } else { $null }
            $lldLinkPath = Resolve-LldLinkExecutable

            if ($xwinLayout -and $xwinLayout.Libs.Count -eq 3 -and $lldLinkPath) {
                $env:LIB = (@($xwinLayout.Libs) + @($savedLib) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) -join ';'
                if ($xwinLayout.Includes.Count -gt 0) {
                    $env:INCLUDE = (@($xwinLayout.Includes) + @($savedInclude) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) -join ';'
                }
                $portableLinkerPath = $lldLinkPath
                $xwinApplied = $true
                Write-Host "==> Using portable xwin SDK: $candidateXwinDir ($($xwinLayout.Arch), lld-link=$portableLinkerPath)"
            }
            elseif ($hasExplicitXwin) {
                if (-not $xwinLayout -or $xwinLayout.Libs.Count -lt 3) {
                    throw "LOLDESKTOP_XWIN_DIR '$candidateXwinDir' is missing required crt/lib, sdk/lib/ucrt, or sdk/lib/um directory for $Rid."
                }
                throw "Portable NativeAOT requested via LOLDESKTOP_XWIN_DIR, but lld-link.exe was not found. Set LOLDESKTOP_LINKER or install conda:lld via mise."
            }
            else {
                $missingParts = @()
                if (-not $xwinLayout -or $xwinLayout.Libs.Count -lt 3) {
                    $missingParts += "xwin SDK at '$candidateXwinDir'"
                }
                if (-not $lldLinkPath) {
                    $missingParts += 'lld-link.exe'
                }
                Write-Warning "VS C++ Build Tools not detected and portable toolchain is incomplete (missing: $($missingParts -join ', ')). Falling back to default dotnet NativeAOT toolchain lookup."
            }
        }
    }

    Write-Host "==> Publishing LolDesktop Release ($Rid, v$Version, $Flavor, $publishMode)..."
    $publishArgs = @(
        'publish', 'src/LolDesktop.App/LolDesktop.App.csproj',
        '-c', 'Release',
        '-r', $Rid,
        '--self-contained', 'true',
        '-p:LolDesktopTargetOS=Windows',
        "-p:LolDesktopBuildFlavor=$Flavor",
        "-p:Version=$Version",
        '-p:DebugType=None',
        '-p:DebugSymbols=false'
    )
    if ($useAot) {
        $publishArgs += @(
            '-p:PublishAot=true',
            '-p:StripSymbols=true',
            '-p:IlcGenerateStackTraceData=false',
            '-p:IlcOptimizationPreference=Size'
        )
        if ($portableLinkerPath) {
            $publishArgs += @(
                '-p:IlcUseEnvironmentalTools=true',
                "-p:CppLinker=$portableLinkerPath"
            )
        }
    }
    else {
        $publishArgs += @(
            '-p:PublishTrimmed=true',
            '-p:TrimMode=partial'
        )
    }
    $publishArgs += @('-o', $stageDir)
    try {
        & dotnet @publishArgs
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
    }
    finally {
        if ($xwinApplied) {
            $env:LIB = $savedLib
            $env:INCLUDE = $savedInclude
        }
    }

    $exePath = Join-Path $stageDir 'LolDesktop.exe'
    if (-not (Test-Path $exePath -PathType Leaf)) {
        throw "Expected published executable not found: $exePath"
    }

    Get-ChildItem -Path $stageDir -Include '*.pdb', '*.dbg', '*.xml' -Recurse -File | Remove-Item -Force

    if ($useAot) {
        $stageDirs = @(Get-ChildItem -Path $stageDir -Recurse -Directory -Force)
        $stageFiles = @(Get-ChildItem -Path $stageDir -Recurse -File -Force)
        if ($stageDirs.Count -ne 0 -or $stageFiles.Count -ne 1 -or $stageFiles[0].Name -ine 'LolDesktop.exe') {
            $foundEntries = @($stageDirs | ForEach-Object { "[DIR] $($_.FullName)" }) + @($stageFiles | ForEach-Object { $_.FullName })
            throw "Expected strictly 1 file (LolDesktop.exe) in single-file NativeAOT staging directory '$stageDir', found: $($foundEntries -join '; ')"
        }

        $exeOutName = "$resolvedBaseName.exe"
        $exeOutPath = Join-Path $dist $exeOutName
        $exeShaPath = "$exeOutPath.sha256"
        Copy-Item -Path $exePath -Destination $exeOutPath -Force

        $exeHash = (Get-FileHash -Path $exeOutPath -Algorithm SHA256).Hash.ToLowerInvariant()
        [IO.File]::WriteAllText($exeShaPath, "$exeHash  $exeOutName`n", [Text.UTF8Encoding]::new($false))

        Write-Host "Packaged single-file executable: $exeOutPath"
        Write-Host "Checksum: $exeShaPath ($exeHash)"

        if (-not $Archive) {
            return
        }
    }
    elseif ($SkipArchive) {
        Write-Host "Published standalone folder: $stageDir"
        return
    }

    $zipPath = Join-Path $dist "$resolvedBaseName.zip"
    $shaPath = "$zipPath.sha256"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    if (Test-Path $shaPath) { Remove-Item $shaPath -Force }

    Compress-Archive -Path $stageDir -DestinationPath $zipPath -CompressionLevel Optimal
    $hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $zipName = Split-Path -Leaf $zipPath
    [IO.File]::WriteAllText($shaPath, "$hash  $zipName`n", [Text.UTF8Encoding]::new($false))

    Write-Host "Packaged: $zipPath"
    Write-Host "Checksum: $shaPath ($hash)"
}
finally {
    Pop-Location
}
