#!/usr/bin/env pwsh
# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

<#
.SYNOPSIS
    Build script for RDP DVC Advanced C++ implementation

.DESCRIPTION
    Builds all Advanced C++ projects (common, protocol, server, localserver, inprocserver, loadlibrary)
    for the specified platform and configuration.
    By default, builds all projects for the current platform architecture in Debug configuration.

.PARAMETER Configuration
    Build configuration: Debug or Release. Default: Debug

.PARAMETER Platform
    Target platform: x64 or ARM64. Default: Current architecture


.PARAMETER Force
    Force rebuild all projects (clean before build)

.PARAMETER Clean
    Clean all build outputs (obj, bin folders) and exit

.PARAMETER Project
    Specific project to build: all, common, protocol, server, localserver, inprocserver, loadlibrary. Default: all

.PARAMETER ProtobufLink
    Protobuf linking mode: static or dynamic. Default: static (matches vcpkg triplet)

.EXAMPLE
    .\build.ps1
    # Builds all projects for current platform in Debug mode with static protobuf

.EXAMPLE
    .\build.ps1 -Configuration Release -Platform x64
    # Builds all projects for x64 in Release mode

.EXAMPLE
    .\build.ps1 -ProtobufLink dynamic
    # Builds with dynamic protobuf linking (uses arm64-windows triplet instead of arm64-windows-static)

.EXAMPLE
    .\build.ps1 -Force
    # Clean rebuild all projects

.EXAMPLE
    .\build.ps1 -Clean
    # Remove all build outputs

.EXAMPLE
    .\build.ps1 -Project server -Configuration Release
    # Build only the server project in Release mode

.EXAMPLE
    .\build.ps1 -Project inprocserver
    # Build only the inprocserver plugin in Debug mode
#>

[CmdletBinding()]
param(
    [Parameter()]
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',

    [Parameter()]
    [ValidateSet('x64', 'ARM64')]
    [string]$Platform,

    [Parameter()]
    [switch]$Force,

    [Parameter()]
    [switch]$Clean,

    [Parameter()]
    [switch]$Install,

    [Parameter()]
    [ValidateSet('all', 'common', 'protocol', 'server', 'localserver', 'inprocserver', 'loadlibrary')]
    [string]$Project = 'all',

    [Parameter()]
    [ValidateSet('static', 'dynamic')]
    [string]$ProtobufLink = 'static',

    [Parameter()]
    [string]$PlatformToolset
)

$ErrorActionPreference = 'Stop'

# Resolve target platform early (used for install component selection)
function Get-TargetPlatform {
    if ($Platform) { return $Platform }

    $arch = $env:PROCESSOR_ARCHITECTURE
    switch ($arch) {
        'AMD64'   { return 'x64' }
        'ARM64' { return 'ARM64' }
        default {
            Write-Error "Unsupported architecture: $arch. Please specify -Platform x64 or ARM64"
            exit 1
        }
    }
}

$TargetPlatform = Get-TargetPlatform
$Platform = $TargetPlatform

# VS component selection based on target platform
# During Install, always include both x64 and ARM64 to support cross-compilation
# During Build, only include components for the target platform
$PlatformComponents = @(
    "Microsoft.VisualStudio.Workload.VCTools",
    "Microsoft.VisualStudio.Component.Vcpkg"
)
if ($Install) {
    # Always install both x64 and ARM64 components for cross-compilation support
    $PlatformComponents += "Microsoft.VisualStudio.Component.VC.Tools.ARM64"
} elseif ($TargetPlatform -eq 'ARM64') {
    # During build, only add ARM64 component if actually building for ARM64
    $PlatformComponents += "Microsoft.VisualStudio.Component.VC.Tools.ARM64"
}
$ComponentAddString = ($PlatformComponents | ForEach-Object { "--add $_" }) -join ' '

# Resolve or install vcpkg
function Get-VcpkgRoot {
    param(
        [string]$PreferredPath
    )

    $candidates = @()

    if ($env:VCPKG_ROOT) { $candidates += $env:VCPKG_ROOT }
    if ($PreferredPath) { $candidates += $PreferredPath }
    if ($env:VCInstallDir) { $candidates += (Join-Path $env:VCInstallDir 'vcpkg') }
    $candidates += "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Shared\vcpkg"
    $candidates += "${env:ProgramFiles}\Microsoft Visual Studio\Shared\vcpkg"
    
    # Check common VS editions (Enterprise, Professional, Community, BuildTools)
    $editions = @('Enterprise', 'Professional', 'Community', 'BuildTools')
    foreach ($edition in $editions) {
        $candidates += "${env:ProgramFiles}\Microsoft Visual Studio\2022\$edition\VC\vcpkg"
        $candidates += "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\$edition\VC\vcpkg"
    }

    # VS install root discovery via vswhere for vcpkg component
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path $vswhere)) {
        $vswhere = "${env:ProgramFiles}\Microsoft Visual Studio\Installer\vswhere.exe"
    }
    if (Test-Path $vswhere) {
        $installPath = & $vswhere -latest -products * -property installationPath 2>$null | 
            Where-Object { $_ -and (Test-Path $_) } | 
            Select-Object -First 1
        if ($installPath) {
            $candidates += (Join-Path $installPath 'VC\vcpkg')
            $candidates += (Join-Path $installPath 'vcpkg')
        }
    }

    foreach ($candidate in $candidates) {
        if (-not $candidate -or $candidate.Length -gt 260) { continue }
        $exe = Join-Path $candidate 'vcpkg.exe'
        if (Test-Path $exe) {
            return (Resolve-Path $candidate).Path
        }
    }

    return $null
}

function Install-Vcpkg {
    param(
        [string]$Destination
    )

    Write-Host "vcpkg not found; attempting installation via winget (VS Build Tools component)..." -ForegroundColor Cyan

    if (-not (Test-WingetAvailable)) {
        Write-Host "`n[!] winget is not available. Install the 'Microsoft.VisualStudio.Component.Vcpkg' component manually via Visual Studio Installer, then re-run -Install." -ForegroundColor Red
        exit 1
    }

    $wingetArgs = @(
        "install",
        "Microsoft.VisualStudio.2022.BuildTools",
        "--accept-package-agreements",
        "--accept-source-agreements",
        "--override",
        "$ComponentAddString --includeRecommended --quiet --wait"
    )

    & winget @wingetArgs

    if ($LASTEXITCODE -ne 0) {
        Write-Host "winget install reported exit $LASTEXITCODE; trying Visual Studio Installer modify..." -ForegroundColor Yellow

        $vsInstaller = Get-VsInstallerPath
        if (-not $vsInstaller) {
            Write-Host "`n[!] winget failed and vs_installer.exe not found. Add 'Microsoft.VisualStudio.Component.Vcpkg' via Visual Studio Installer and retry." -ForegroundColor Red
            exit 1
        }

        $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
        if (-not (Test-Path $vswhere)) {
            $vswhere = "${env:ProgramFiles}\Microsoft Visual Studio\Installer\vswhere.exe"
        }

        $installPath = $null
        if (Test-Path $vswhere) {
            $installPath = & $vswhere -latest -products * -property installationPath 2>$null | 
                Where-Object { $_ -and (Test-Path $_) } | 
                Select-Object -First 1
        }

        if (-not $installPath) {
            Write-Host "`n[!] winget failed and no VS install path found. Add 'Microsoft.VisualStudio.Component.Vcpkg' manually and retry." -ForegroundColor Red
            exit 1
        }

        # Check if VS Installer is already running
        $runningInstaller = Get-Process -Name "vs_installer", "vs_installershell", "setup" -ErrorAction SilentlyContinue | 
            Where-Object { $_.Path -like "*Microsoft Visual Studio\Installer*" }
        
        if ($runningInstaller) {
            Write-Host "`n[!] Visual Studio Installer is already running. Please close it and add 'vcpkg' component manually, then retry." -ForegroundColor Red
            exit 1
        }

        $args = "modify --productId Microsoft.VisualStudio.Product.BuildTools --channelId VisualStudio.17.Release --installPath `"$installPath`" $ComponentAddString --includeRecommended --passive --norestart"
        Write-Host "Running Visual Studio Installer modify to add vcpkg..." -ForegroundColor Yellow
        $proc = Start-Process -FilePath $vsInstaller -ArgumentList $args -Wait -PassThru -WindowStyle Hidden -Verb RunAs
        if ($proc.ExitCode -ne 0) {
            Write-Host "`n[!] Visual Studio Installer modify failed with exit $($proc.ExitCode). Add 'Microsoft.VisualStudio.Component.Vcpkg' manually and retry." -ForegroundColor Red
            exit 1
        }
    }

    # Re-resolve after install
    $resolved = Get-VcpkgRoot -PreferredPath $Destination
    if (-not $resolved) {
        Write-Host "`n[!] vcpkg still not found after winget install. Use Visual Studio Installer to add the vcpkg component and retry." -ForegroundColor Red
        exit 1
    }

    return $resolved
}

function Ensure-Vcpkg {
    param(
        [string]$PreferredPath = (Join-Path $PSScriptRoot 'vcpkg')
    )

    $existing = Get-VcpkgRoot -PreferredPath $PreferredPath
    if ($existing) {
        Write-Host "[OK] vcpkg found at $existing" -ForegroundColor Green
        return $existing
    }

    return Install-Vcpkg -Destination $PreferredPath
}

# Clean function - removes build artifacts
function Invoke-Clean {
    Write-Host "`n========================================" -ForegroundColor Yellow
    Write-Host "Cleaning all build outputs..." -ForegroundColor Yellow
    Write-Host "========================================`n" -ForegroundColor Yellow

    $foldersToClean = @('bin', 'obj', '.vs')
    $projectFolders = @('rdp-plugin-common', 'rdp-plugin-protocol', 'rdp-plugin-server', 'rdp-plugin-localserver', 'rdp-plugin-inprocserver', 'rdp-plugin-loadlibrary')
    $totalRemoved = 0

    foreach ($folder in $foldersToClean) {
        $folderPath = Join-Path $PSScriptRoot $folder
        if (Test-Path $folderPath) {
            Write-Host "  Removing: $folderPath" -ForegroundColor Gray
            Remove-Item -Path $folderPath -Recurse -Force -ErrorAction SilentlyContinue
            $totalRemoved++
        }
    }

    foreach ($proj in $projectFolders) {
        foreach ($sub in @('bin', 'obj')) {
            $subPath = Join-Path $PSScriptRoot "$proj\$sub"
            if (Test-Path $subPath) {
                Write-Host "  Removing: $subPath" -ForegroundColor Gray
                Remove-Item -Path $subPath -Recurse -Force -ErrorAction SilentlyContinue
                $totalRemoved++
            }
        }
    }

    if ($totalRemoved -eq 0) {
        Write-Host "`n[OK] Nothing to clean - already clean`n" -ForegroundColor Green
    }
    else {
        Write-Host "`n[OK] Clean completed ($totalRemoved folders removed)`n" -ForegroundColor Green
    }
}

# Handle Clean before any elevation or build work
if ($Clean) {
    Invoke-Clean
    exit 0
}

function Test-IsAdmin {
    $wi = [Security.Principal.WindowsIdentity]::GetCurrent()
    $wp = [Security.Principal.WindowsPrincipal]$wi
    return $wp.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if ($Install -and -not (Test-IsAdmin)) {
    Write-Host "`n[!] WARNING: Running -Install without Administrator privileges." -ForegroundColor Yellow
    Write-Host "    Some installations may fail. For best results, run as Administrator." -ForegroundColor Yellow
    Write-Host ""
}

# Load prerequisites from JSON
$prereqJsonPath = Join-Path $PSScriptRoot "prerequisites.json"
$prereqJson = Get-Content $prereqJsonPath -Raw | ConvertFrom-Json
$Prerequisites = $prereqJson.prerequisites | ForEach-Object {
    $prereq = $_
    # Add WingetArgs dynamically for VS Build Tools based on platform
    if ($_.wingetId -eq "Microsoft.VisualStudio.2022.BuildTools") {
        # Create a copy and add computed properties
        $prereq = $_ | Select-Object -Property *
        $prereq | Add-Member -NotePropertyName 'WingetArgs' -NotePropertyValue @("--override", ($ComponentAddString + " --includeRecommended --quiet --wait")) -Force
        $prereq | Add-Member -NotePropertyName 'ManualInstall' -NotePropertyValue ("Install Visual Studio 2022 Build Tools with C++ workload and vcpkg component, or: winget install Microsoft.VisualStudio.2022.BuildTools --override `"" + $ComponentAddString + " --includeRecommended --quiet`"") -Force
    }
    $prereq
}

function Test-WingetAvailable {
    try {
        $null = Get-Command winget -ErrorAction Stop
        return $true
    } catch {
        return $false
    }
}

function Update-SessionEnvironment {
    <#
    .SYNOPSIS
        Updates environment variables in the current PowerShell session from registry
    .DESCRIPTION
        Refreshes PATH and other environment variables without requiring a shell restart.
    #>
    Write-Verbose "Refreshing environment variables..."
    
    $machinePath = [System.Environment]::GetEnvironmentVariable("Path", [System.EnvironmentVariableTarget]::Machine)
    $userPath = [System.Environment]::GetEnvironmentVariable("Path", [System.EnvironmentVariableTarget]::User)
    $env:Path = "$machinePath;$userPath"
    
    foreach ($level in "Machine", "User") {
        [Environment]::GetEnvironmentVariables($level).GetEnumerator() | ForEach-Object {
            if ($_.Key -ne "Path") {
                [Environment]::SetEnvironmentVariable($_.Key, $_.Value, "Process")
            }
        }
    }
    
    Write-Verbose "Environment refreshed successfully"
}

# Detect VS/Build Tools with C++ workload installed
function Test-Prerequisite {
    <#
    .SYNOPSIS
        Tests if a prerequisite is installed using verification methods from JSON
    .PARAMETER Prerequisite
        The prerequisite object from prerequisites.json with verify section
    .RETURNS
        $true if installed and verified, $false otherwise
    #>
    param($Prerequisite)
    
    if (-not $Prerequisite.verify) {
        Write-Verbose "No verification method specified for $($Prerequisite.name), assuming not installed"
        return $false
    }
    
    $verify = $Prerequisite.verify
    
    # Check paths first (fastest check)
    if ($verify.paths) {
        $allPathsExist = $true
        foreach ($pathTemplate in $verify.paths) {
            $path = $ExecutionContext.InvokeCommand.ExpandString($pathTemplate)
            if (-not (Test-Path $path)) {
                Write-Verbose "Path not found: $path"
                $allPathsExist = $false
                break
            }
        }
        if (-not $allPathsExist) {
            return $false
        }
    }
    
    # Check registry keys
    if ($verify.registryKeys) {
        foreach ($regKeySpec in $verify.registryKeys) {
            $parts = $regKeySpec -split '\|'
            $regPath = $parts[0]
            $regValue = if ($parts.Count -gt 1) { $parts[1] } else { $null }
            
            try {
                if ($regValue) {
                    $value = Get-ItemProperty -Path $regPath -Name $regValue -ErrorAction Stop | Select-Object -ExpandProperty $regValue
                    if ($verify.registryPattern) {
                        if ($value -notmatch $verify.registryPattern) {
                            Write-Verbose "Registry value doesn't match pattern: $value"
                            return $false
                        }
                    }
                } else {
                    if (-not (Test-Path $regPath)) {
                        Write-Verbose "Registry path not found: $regPath"
                        return $false
                    }
                }
            } catch {
                Write-Verbose "Registry check failed: $_"
                return $false
            }
        }
    }
    
    # Check command execution
    if ($verify.command) {
        try {
            $commandExpanded = $ExecutionContext.InvokeCommand.ExpandString($verify.command)
            $output = Invoke-Expression $commandExpanded 2>&1 | Out-String
            
            if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne $null) {
                Write-Verbose "Command failed with exit code $LASTEXITCODE"
                return $false
            }
            
            if ($verify.commandPattern -and $output -notmatch $verify.commandPattern) {
                Write-Verbose "Command output doesn't match pattern. Output: $output"
                return $false
            }
            
            return $true
        } catch {
            Write-Verbose "Command execution failed: $_"
            return $false
        }
    }
    
    # If we checked paths/registry without command, consider it verified
    if ($verify.paths -or $verify.registryKeys) {
        return $true
    }
    
    return $false
}

function Get-VsInstallerPath {
    $installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vs_installer.exe"
    if (-not (Test-Path $installer)) {
        return $null
    }
    return $installer
}

function Add-VCToolsWorkload {
    param(
        [string]$InstallPath
    )

    $vsInstaller = Get-VsInstallerPath
    if (-not $vsInstaller) {
        Write-Host "vs_installer.exe not found; cannot add C++ workload automatically." -ForegroundColor Yellow
        return $false
    }

    # Check if VS Installer is already running
    $runningInstaller = Get-Process -Name "vs_installer", "vs_installershell", "setup" -ErrorAction SilentlyContinue | 
        Where-Object { $_.Path -like "*Microsoft Visual Studio\Installer*" }
    
    if ($runningInstaller) {
        Write-Host "[!] Visual Studio Installer is already running. Please close it and try again." -ForegroundColor Yellow
        Write-Host "    Or use the Visual Studio Installer GUI to add 'Desktop development with C++' workload." -ForegroundColor Gray
        return $false
    }

    # Match the manual guidance: add the VC tools workload with recommended components
    $args = "modify --productId Microsoft.VisualStudio.Product.BuildTools --channelId VisualStudio.17.Release --installPath `"$InstallPath`" $ComponentAddString --includeRecommended --passive --norestart"
    Write-Host "Attempting to add C++ workload to existing Visual Studio install at $InstallPath" -ForegroundColor Cyan

    $proc = Start-Process -FilePath $vsInstaller -ArgumentList $args -Wait -PassThru -WindowStyle Hidden -Verb RunAs
    if ($proc.ExitCode -eq 0) {
        Write-Host "[OK] C++ workload add/repair completed" -ForegroundColor Green
        return $true
    }

    Write-Host "[!] vs_installer modify failed with exit code $($proc.ExitCode). Run elevated or use the Visual Studio Installer UI." -ForegroundColor Yellow
    return $false
}

function Install-Prerequisites {
    Write-Host "`n========================================" -ForegroundColor Yellow
    Write-Host "Installing C++ Prerequisites" -ForegroundColor Yellow
    Write-Host "========================================`n" -ForegroundColor Yellow

    $wingetAvailable = Test-WingetAvailable
    $missingPrereqs = @()

    foreach ($prereq in $Prerequisites) {
        Write-Host "Checking $($prereq.Name)... " -NoNewline
        if (Test-Prerequisite $prereq) {
            Write-Host "[OK] Installed" -ForegroundColor Green
        } else {
            Write-Host "[X] Missing" -ForegroundColor Red
            $missingPrereqs += $prereq
        }
    }

    if ($missingPrereqs.Count -eq 0) {
        Write-Host "`n[OK] All prerequisites are already installed!" -ForegroundColor Green
    }
    else {
        Write-Host ""

        if (-not $wingetAvailable) {
            Write-Host "[!] winget is not available on this system." -ForegroundColor Yellow
            Write-Host ""
            Write-Host "Please install the following prerequisites manually:" -ForegroundColor Cyan
            Write-Host ""
            foreach ($prereq in $missingPrereqs) {
                Write-Host "  $($prereq.Name):" -ForegroundColor White
                Write-Host "    $($prereq.ManualInstall)" -ForegroundColor Gray
                Write-Host ""
            }
            Write-Host "After installing, restart your terminal and run this script again." -ForegroundColor Yellow
            exit 1
        }

    }

    foreach ($prereq in $missingPrereqs) {
        Write-Host "Installing $($prereq.Name) via winget..." -ForegroundColor Cyan
        $wingetArgs = @("install", $prereq.WingetId, "--accept-package-agreements", "--accept-source-agreements")
        if ($prereq.WingetArgs) {
            $wingetArgs += $prereq.WingetArgs
        }

        & winget @wingetArgs

        if ($LASTEXITCODE -ne 0) {
            Write-Host "[!] winget install failed for $($prereq.Name)." -ForegroundColor Yellow
            Write-Host "  Manual install: $($prereq.ManualInstall)" -ForegroundColor Gray
        } else {
            Write-Host "[OK] $($prereq.Name) installed successfully" -ForegroundColor Green
        }
        Write-Host ""
    }

    # Re-check after winget; if still missing (e.g., package present but workload absent), try adding the workload directly.
    foreach ($prereq in $missingPrereqs) {
        if (Test-Prerequisite $prereq) { continue }

        # Try to locate an existing VS/Build Tools install and add the VC tools workload.
        $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
        if (-not (Test-Path $vswhere)) {
            $vswhere = "${env:ProgramFiles}\Microsoft Visual Studio\Installer\vswhere.exe"
        }

        if (Test-Path $vswhere) {
            $installPath = & $vswhere -latest -products * -property installationPath 2>$null | 
                Where-Object { $_ -and (Test-Path $_) } | 
                Select-Object -First 1
            if ($installPath) {
                Add-VCToolsWorkload -InstallPath $installPath | Out-Null
            }
        }

        if (-not (Test-Prerequisite $prereq)) {
            Write-Host "[!] C++ workload still missing. Run Visual Studio Installer and add 'Desktop development with C++' (Build Tools)." -ForegroundColor Yellow
        }
    }

    # Final detection pass for logging clarity
    foreach ($prereq in $Prerequisites) {
        if (Test-Prerequisite $prereq) {
            Write-Host "[OK] $($prereq.Name) detected after install" -ForegroundColor Green
        }
    }

    # Ensure vcpkg is available and set VCPKG_ROOT (even when everything else was already present)
    $vcpkgRoot = Ensure-Vcpkg
    $env:VCPKG_ROOT = $vcpkgRoot
    [Environment]::SetEnvironmentVariable('VCPKG_ROOT', $vcpkgRoot, 'User')
    Write-Host "vcpkg ready at $vcpkgRoot" -ForegroundColor Green
    Update-SessionEnvironment

    Write-Host "========================================" -ForegroundColor Green
    Write-Host "[OK] Prerequisites installation complete!" -ForegroundColor Green
    Write-Host "========================================" -ForegroundColor Green
    Write-Host "`nEnvironment variables have been refreshed in this session." -ForegroundColor Cyan
}

# Handle Install before any build actions
if ($Install) {
    Install-Prerequisites
    exit 0
}

# Resolve vcpkg root for build (after Install or normal run)
$vcpkgRoot = Get-VcpkgRoot -PreferredPath (Join-Path $PSScriptRoot 'vcpkg')
if (-not $vcpkgRoot) {
    Write-Host "`n[!] vcpkg.exe not found. Run .\build.ps1 -Install or set VCPKG_ROOT / pass /p:VcpkgRoot." -ForegroundColor Red
    exit 1
}

$env:VCPKG_ROOT = $vcpkgRoot

# Determine current platform if not specified
if (-not $Platform) {
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture
    $Platform = switch ($arch) {
        'X64' { 'x64' }
        'Arm64' { 'ARM64' }
        default { 
            Write-Host "`n[!] Unsupported architecture: $arch. Please specify -Platform x64 or ARM64" -ForegroundColor Red
            exit 1
        }
    }
    Write-Host "Auto-detected platform: $Platform" -ForegroundColor Cyan
}

# Verify all prerequisites before building
Write-Host "`nChecking prerequisites..." -ForegroundColor Cyan
$missingPrereqs = @()

foreach ($prereq in $Prerequisites) {
    Write-Host "  Checking $($prereq.name)... " -NoNewline
    if (Test-Prerequisite $prereq) {
        Write-Host "[OK]" -ForegroundColor Green
    } else {
        Write-Host "[MISSING]" -ForegroundColor Red
        $missingPrereqs += $prereq
    }
}

if ($missingPrereqs.Count -gt 0) {
    Write-Host "`n========================================" -ForegroundColor Red
    Write-Host "Missing Prerequisites" -ForegroundColor Red
    Write-Host "========================================" -ForegroundColor Red
    Write-Host "`nThe following prerequisites are not installed:" -ForegroundColor Yellow
    foreach ($prereq in $missingPrereqs) {
        Write-Host "  - $($prereq.name)" -ForegroundColor White
    }
    Write-Host "`nTo install automatically, run:" -ForegroundColor Yellow
    Write-Host "  .\build.ps1 -Install" -ForegroundColor Cyan
    Write-Host "`nOr install manually:" -ForegroundColor Yellow
    foreach ($prereq in $missingPrereqs) {
        Write-Host "  - $($prereq.name): $($prereq.manualInstall)" -ForegroundColor Gray
    }
    Write-Host ""
    exit 1
}

Write-Host "[OK] All prerequisites verified.`n" -ForegroundColor Green

# Solution file path
$solutionFile = Join-Path $PSScriptRoot 'RdpDvcAdvanced.sln'
if (-not (Test-Path $solutionFile)) {
    Write-Host "`n[!] Solution file not found: $solutionFile" -ForegroundColor Red
    exit 1
}

# Find MSBuild (match Simple C++ script behavior)
$msbuildPath = $null

# Try vswhere first
$vswhereExe = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhereExe)) {
    $vswhereExe = "${env:ProgramFiles}\Microsoft Visual Studio\Installer\vswhere.exe"
}

if (Test-Path $vswhereExe) {
    $msbuildPath = & $vswhereExe `
        -latest `
        -requires Microsoft.Component.MSBuild `
        -find MSBuild\**\Bin\MSBuild.exe `
        -prerelease 2>$null | Select-Object -First 1
}

# Fallback: check well-known paths if vswhere didn't find anything
if (-not $msbuildPath -or -not (Test-Path $msbuildPath)) {
    $fallbackPaths = @(
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe"
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe"
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe"
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe"
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
        "${env:ProgramFiles}\Microsoft Visual Studio\18\Enterprise\MSBuild\Current\Bin\MSBuild.exe"
    )
    foreach ($path in $fallbackPaths) {
        if (Test-Path $path) {
            $msbuildPath = $path
            break
        }
    }
}

if (-not $msbuildPath -or -not (Test-Path $msbuildPath)) {
    Write-Host "`n[!] MSBuild not found. Please install Visual Studio 2022 or Build Tools with C++ workload." -ForegroundColor Red
    exit 1
}

Write-Host "Using MSBuild: $msbuildPath" -ForegroundColor Green

# Resolve default PlatformToolset if not specified: prefer v143 (Build Tools 2022), fallback to v145
if (-not $PlatformToolset) {
    $toolsetRoot = Join-Path (Split-Path $msbuildPath -Parent) "..\\..\\Microsoft\\VC\\v170\\PlatformToolsets"
    $v143Path = Join-Path $toolsetRoot "v143"
    $v145Path = Join-Path $toolsetRoot "v145"

    if (Test-Path $v143Path) {
        $PlatformToolset = 'v143'
    }
    elseif (Test-Path $v145Path) {
        $PlatformToolset = 'v145'
    }

    if ($PlatformToolset) {
        Write-Host "Auto-selected PlatformToolset: $PlatformToolset" -ForegroundColor Cyan
    }
}

# Project mappings
$projectMap = @{
    'common'       = 'rdp-plugin-common\rdp-plugin-common.vcxproj'
    'protocol'     = 'rdp-plugin-protocol\rdp-plugin-protocol.vcxproj'
    'server'       = 'rdp-plugin-server\rdp-plugin-server.vcxproj'
    'localserver'  = 'rdp-plugin-localserver\rdp-plugin-localserver.vcxproj'
    'inprocserver' = 'rdp-plugin-inprocserver\rdp-plugin-inprocserver.vcxproj'
    'loadlibrary'  = 'rdp-plugin-loadlibrary\rdp-plugin-loadlibrary.vcxproj'
}

# Build function
function Invoke-Build {
    param(
        [string]$TargetPath,
        [string]$TargetName
    )

    $buildTarget = if ($Force) { 'Rebuild' } else { 'Build' }
    
    Write-Host "`n========================================" -ForegroundColor Cyan
    Write-Host "Building: $TargetName" -ForegroundColor Cyan
    Write-Host "Configuration: $Configuration" -ForegroundColor Cyan
    Write-Host "Platform: $Platform" -ForegroundColor Cyan
    Write-Host "Target: $buildTarget" -ForegroundColor Cyan
    Write-Host "========================================`n" -ForegroundColor Cyan

    $buildArgs = @(
        $TargetPath
        "/t:$buildTarget"
        "/p:Configuration=$Configuration"
        "/p:Platform=$Platform"
        "/p:ProtobufLink=$ProtobufLink"
        "/p:VcpkgRoot=$vcpkgRoot"
        "/p:SolutionDir=$PSScriptRoot\"
        "/m"  # Multi-core build
        "/v:minimal"  # Verbosity
        "/nologo"
    )

    if ($PlatformToolset) {
        $buildArgs += "/p:PlatformToolset=$PlatformToolset"
    }

    & $msbuildPath @buildArgs
    
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Build failed for $TargetName with exit code $LASTEXITCODE"
        exit $LASTEXITCODE
    }

    Write-Host "`n[OK] $TargetName build succeeded`n" -ForegroundColor Green
}

# Main build logic
try {
    $startTime = Get-Date

    if ($Project -eq 'all') {
        # Build solution (all projects)
        Invoke-Build -TargetPath $solutionFile -TargetName "All Projects"
    }
    else {
        # Build specific project
        $projectPath = Join-Path $PSScriptRoot $projectMap[$Project]
        if (-not (Test-Path $projectPath)) {
            Write-Error "Project file not found: $projectPath"
            exit 1
        }
        Invoke-Build -TargetPath $projectPath -TargetName $Project
    }

    $elapsed = (Get-Date) - $startTime
    Write-Host "========================================" -ForegroundColor Green
    Write-Host "[OK] Build completed successfully" -ForegroundColor Green
    Write-Host "Time elapsed: $($elapsed.ToString('mm\:ss'))" -ForegroundColor Green
    Write-Host "========================================" -ForegroundColor Green
    
    # Deployment instructions
    $outputBase = "bin\$Platform\$Configuration"
    Write-Host "`nDEPLOYMENT INSTRUCTIONS:" -ForegroundColor Cyan
    Write-Host "========================" -ForegroundColor Cyan
    
    Write-Host "`n[CLIENT] Choose ONE of the following plugin implementations:" -ForegroundColor Yellow
    
    Write-Host "`n1. LocalServer (Out-of-process EXE):" -ForegroundColor White
    $localserverExe = "$outputBase\rdp-plugin-localserver-cpp.exe"
    if (Test-Path (Join-Path $PSScriptRoot $localserverExe)) {
        Write-Host "   $localserverExe /register" -ForegroundColor White
        Write-Host "   (Creates HKCU COM registration, no admin required)" -ForegroundColor Gray
        Write-Host "   For machine-wide registration (requires admin): $localserverExe /register /machine" -ForegroundColor Gray
        Write-Host "   To unregister: $localserverExe /unregister" -ForegroundColor Gray
    }
    
    Write-Host "`n2. InprocServer (In-process DLL):" -ForegroundColor White
    $inprocDll = "$outputBase\rdp-plugin-inprocserver-cpp.dll"
    if (Test-Path (Join-Path $PSScriptRoot $inprocDll)) {
        Write-Host "   regsvr32 $inprocDll" -ForegroundColor White
        Write-Host "   (Requires admin for HKLM registration)" -ForegroundColor Gray
        Write-Host "   To unregister: regsvr32 /u $inprocDll" -ForegroundColor Gray
    }
    
    Write-Host "`n3. LoadLibrary (In-process DLL, alternative to InprocServer):" -ForegroundColor White
    $loadlibraryDll = "$outputBase\rdp-plugin-loadlibrary-cpp.dll"
    if (Test-Path (Join-Path $PSScriptRoot $loadlibraryDll)) {
        Write-Host "   regsvr32 $loadlibraryDll" -ForegroundColor White
        Write-Host "   (Requires admin for HKLM registration)" -ForegroundColor Gray
        Write-Host "   To unregister: regsvr32 /u $loadlibraryDll" -ForegroundColor Gray
    }
    
    Write-Host "`n[SERVER] Copy to RDP server machine:" -ForegroundColor Yellow
    $serverExe = "$outputBase\rdp-plugin-server-cpp.exe"
    if (Test-Path (Join-Path $PSScriptRoot $serverExe)) {
        Write-Host "  $serverExe" -ForegroundColor White
        Write-Host "  (Run inside RDP session)" -ForegroundColor Gray
    }
}
catch {
    Write-Error "Build failed: $_"
    exit 1
}
