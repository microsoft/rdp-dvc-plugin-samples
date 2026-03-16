#!/usr/bin/env pwsh
# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

<#
.SYNOPSIS
    Build script for RDP DVC Simple C++ implementation

.DESCRIPTION
    Builds all Simple C++ projects (client, server, protocol) for the specified platform and configuration.
    By default, builds all projects for the current platform architecture in Debug configuration.

.PARAMETER Configuration
    Build configuration: Debug or Release. Default: Debug

.PARAMETER Platform
    Target platform: x64 or ARM64. Default: Current architecture

.PARAMETER Force
    Force rebuild all projects (clean before build)

.PARAMETER Clean
    Clean all build outputs (obj, bin folders) and exit

.PARAMETER Install
    Install prerequisites via winget (or print manual instructions if winget unavailable)

.PARAMETER Project
    Specific project to build: client, server, protocol, or all. Default: all

.EXAMPLE
    .\build.ps1
    # Builds all projects for current platform in Debug mode

.EXAMPLE
    .\build.ps1 -Install
    # Install prerequisites via winget

.EXAMPLE
    .\build.ps1 -Configuration Release -Platform x64
    # Builds all projects for x64 in Release mode

.EXAMPLE
    .\build.ps1 -Force
    # Clean rebuild all projects

.EXAMPLE
    .\build.ps1 -Clean
    # Remove all build outputs

.EXAMPLE
    .\build.ps1 -Project client -Configuration Release
    # Build only the client project in Release mode

.EXAMPLE
    .\build.ps1 -PlatformToolset v143
    # Build using VS 2022 toolset (useful if project targets newer toolset)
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
    [ValidateSet('all', 'client', 'server', 'protocol')]
    [string]$Project = 'all',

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
    "Microsoft.VisualStudio.Workload.VCTools"
)
if ($Install) {
    # Always install both x64 and ARM64 components for cross-compilation support
    $PlatformComponents += "Microsoft.VisualStudio.Component.VC.Tools.ARM64"
} elseif ($TargetPlatform -eq 'ARM64') {
    # During build, only add ARM64 component if actually building for ARM64
    $PlatformComponents += "Microsoft.VisualStudio.Component.VC.Tools.ARM64"
}
$ComponentAddString = ($PlatformComponents | ForEach-Object { "--add $_" }) -join ' '

function Test-IsAdmin {
    $wi = [Security.Principal.WindowsIdentity]::GetCurrent()
    $wp = [Security.Principal.WindowsPrincipal]$wi
    return $wp.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Update-SessionEnvironment {
    <#
    .SYNOPSIS
        Updates environment variables in the current PowerShell session from registry
    .DESCRIPTION
        Refreshes PATH and other environment variables without requiring a shell restart.
        Useful after installing software via winget or other installers.
    #>
    Write-Verbose "Refreshing environment variables..."
    
    # Get system and user PATH from registry
    $machinePath = [System.Environment]::GetEnvironmentVariable("Path", [System.EnvironmentVariableTarget]::Machine)
    $userPath = [System.Environment]::GetEnvironmentVariable("Path", [System.EnvironmentVariableTarget]::User)
    
    # Update PATH in current session
    $env:Path = "$machinePath;$userPath"
    
    # Also refresh other common environment variables
    foreach ($level in "Machine", "User") {
        [Environment]::GetEnvironmentVariables($level).GetEnumerator() | ForEach-Object {
            if ($_.Key -ne "Path") {
                [Environment]::SetEnvironmentVariable($_.Key, $_.Value, "Process")
            }
        }
    }
    
    Write-Verbose "Environment refreshed successfully"
}

# Clean function - removes build artifacts
function Invoke-Clean {
    Write-Host "`n========================================" -ForegroundColor Yellow
    Write-Host "Cleaning all build outputs..." -ForegroundColor Yellow
    Write-Host "========================================`n" -ForegroundColor Yellow

    $foldersToClean = @('bin', 'obj', '.vs')
    $projectFolders = @('rdp-simple-plugin-client', 'rdp-simple-plugin-server', 'rdp-simple-plugin-protocol')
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

# Handle Clean parameter before any build work
if ($Clean) {
    Invoke-Clean
    exit 0
}

# Load prerequisites from JSON
$prereqJsonPath = Join-Path $PSScriptRoot "prerequisites.json"
$prereqJson = Get-Content $prereqJsonPath -Raw | ConvertFrom-Json
$Prerequisites = $prereqJson.prerequisites | ForEach-Object {
    $prereq = $_
    # Add WingetArgs if present in JSON, or compute dynamically for VS Build Tools
    if (-not $prereq.wingetArgs -and $prereq.wingetId -eq "Microsoft.VisualStudio.2022.BuildTools") {
        # Dynamically compute WingetArgs based on platform
        $prereq | Add-Member -NotePropertyName "wingetArgs" -NotePropertyValue @("--override", "$ComponentAddString --includeRecommended --quiet --wait") -Force
        $prereq | Add-Member -NotePropertyName "manualInstall" -NotePropertyValue "Install Visual Studio 2022 Build Tools with C++ workload, or: winget install Microsoft.VisualStudio.2022.BuildTools --override `"$ComponentAddString --includeRecommended --quiet`"" -Force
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

# Detect VS/Build Tools with VC tools installed
function Test-MsvcWithVCTools {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path $vswhere)) {
        $vswhere = "${env:ProgramFiles}\Microsoft Visual Studio\Installer\vswhere.exe"
    }

    if (Test-Path $vswhere) {
        $requires = @("Microsoft.VisualStudio.Component.VC.Tools.x86.x64")
        if ($TargetPlatform -eq 'ARM64') { $requires += "Microsoft.VisualStudio.Component.VC.Tools.ARM64" }

        $requiresArgs = @()
        foreach ($req in $requires) { $requiresArgs += @('-requires', $req) }

        $installPath = & $vswhere -latest -products * @requiresArgs -property installationPath 2>$null | 
            Where-Object { $_ -and (Test-Path $_) } | 
            Select-Object -First 1
        if ($installPath) { return $true }
    }

    $knownRoots = @(
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\BuildTools",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\BuildTools",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\Community",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Community"
    )

    foreach ($root in $knownRoots) {
        if (-not $root) { continue }
        $vcTools = Join-Path $root "VC\Tools\MSVC"
        if (Test-Path $vcTools) { return $true }
    }

    return $false
}

function Get-VsInstallerPath {
    $installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vs_installer.exe"
    if (-not (Test-Path $installer)) { return $null }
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

function Install-Prerequisites {
    Write-Host "`n========================================" -ForegroundColor Yellow
    Write-Host "Installing C++ Prerequisites" -ForegroundColor Yellow
    Write-Host "========================================`n" -ForegroundColor Yellow

    $wingetAvailable = Test-WingetAvailable
    $missingPrereqs = @()

    # Check what's missing
    foreach ($prereq in $Prerequisites) {
        Write-Host "Checking $($prereq.name)... " -NoNewline
        if (Test-Prerequisite $prereq) {
            Write-Host "[OK] Installed" -ForegroundColor Green
        } else {
            Write-Host "[X] Missing" -ForegroundColor Red
            $missingPrereqs += $prereq
        }
    }

    if ($missingPrereqs.Count -eq 0) {
        Write-Host "`n[OK] All prerequisites are already installed!" -ForegroundColor Green
        return
    }

    Write-Host ""

    if (-not $wingetAvailable) {
        Write-Host "[!] winget is not available on this system." -ForegroundColor Yellow
        Write-Host ""
        Write-Host "Please install the following prerequisites manually:" -ForegroundColor Cyan
        Write-Host ""
        foreach ($prereq in $missingPrereqs) {
            Write-Host "  $($prereq.name):" -ForegroundColor White
            Write-Host "    $($prereq.manualInstall)" -ForegroundColor Gray
            Write-Host ""
        }
        Write-Host "After installing, restart your terminal and run this script again." -ForegroundColor Yellow
        exit 1
    }

    # Install missing prerequisites via winget
    foreach ($prereq in $missingPrereqs) {
        Write-Host "Installing $($prereq.name) via winget..." -ForegroundColor Cyan
        
        $wingetArgs = @("install", $prereq.wingetId, "--accept-package-agreements", "--accept-source-agreements")
        if ($prereq.wingetArgs) {
            $wingetArgs += $prereq.wingetArgs
        }

        & winget @wingetArgs

        if ($LASTEXITCODE -ne 0) {
            Write-Host "[!] winget install failed for $($prereq.name)." -ForegroundColor Yellow
            Write-Host "  Manual install: $($prereq.manualInstall)" -ForegroundColor Gray
        } else {
            Write-Host "[OK] $($prereq.name) installed successfully" -ForegroundColor Green
            Update-SessionEnvironment
        }
        Write-Host ""
    }

    # Re-check after winget; if still missing, try adding workload via VS Installer
    foreach ($prereq in $missingPrereqs) {
        if (Test-Prerequisite $prereq) { continue }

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

    # Verify all prerequisites are now installed
    Write-Host "`nVerifying installation..." -ForegroundColor Cyan
    $allVerified = $true
    $failedPrereqs = @()
    
    foreach ($prereq in $Prerequisites) {
        Write-Host "  Checking $($prereq.name)... " -NoNewline
        if (Test-Prerequisite $prereq) {
            Write-Host "[OK]" -ForegroundColor Green
        } else {
            Write-Host "[FAILED]" -ForegroundColor Red
            $allVerified = $false
            $failedPrereqs += $prereq
        }
    }
    
    if (-not $allVerified) {
        Write-Host "`n========================================" -ForegroundColor Red
        Write-Host "Some prerequisites failed to install properly" -ForegroundColor Red
        Write-Host "========================================" -ForegroundColor Red
        Write-Host "`nPlease install manually:" -ForegroundColor Yellow
        foreach ($prereq in $failedPrereqs) {
            Write-Host "  - $($prereq.name)" -ForegroundColor White
            Write-Host "    $($prereq.manualInstall)" -ForegroundColor Gray
        }
        exit 1
    }
    
    Write-Host "`n[OK] All prerequisites verified successfully!" -ForegroundColor Green

    Write-Host "========================================" -ForegroundColor Green
    Write-Host "[OK] Prerequisites installation complete!" -ForegroundColor Green
    Write-Host "========================================" -ForegroundColor Green
    Write-Host "`nEnvironment variables have been refreshed in this session." -ForegroundColor Cyan
}

# Handle Install parameter
if ($Install) {
    if (-not (Test-IsAdmin)) {
        Write-Host "`n[!] WARNING: Running -Install without Administrator privileges." -ForegroundColor Yellow
        Write-Host "    Some installations may fail. For best results, run as Administrator." -ForegroundColor Yellow
        Write-Host ""
    }
    Install-Prerequisites
    exit 0
}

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
$solutionFile = Join-Path $PSScriptRoot 'RdpDvcSimple.sln'
if (-not (Test-Path $solutionFile)) {
    Write-Host "`n[!] Solution file not found: $solutionFile" -ForegroundColor Red
    exit 1
}

# Find MSBuild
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
    Write-Error "MSBuild not found. Please install Visual Studio 2022 or Build Tools with C++ workload."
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
    'client'   = 'rdp-simple-plugin-client\rdp-simple-plugin-client.vcxproj'
    'server'   = 'rdp-simple-plugin-server\rdp-simple-plugin-server.vcxproj'
    'protocol' = 'rdp-simple-plugin-protocol\rdp-simple-plugin-protocol.vcxproj'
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
    if ($PlatformToolset) {
        Write-Host "Toolset: $PlatformToolset" -ForegroundColor Cyan
    }
    Write-Host "Target: $buildTarget" -ForegroundColor Cyan
    Write-Host "========================================`n" -ForegroundColor Cyan

    $buildArgs = @(
        $TargetPath
        "/t:$buildTarget"
        "/p:Configuration=$Configuration"
        "/p:Platform=$Platform"
        "/p:SolutionDir=$PSScriptRoot\"
        "/m"  # Multi-core build
        "/v:minimal"  # Verbosity
        "/nologo"
    )

    # Override platform toolset if specified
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
    $outputBase = "bin\\$Platform\\$Configuration"
    Write-Host "`nDEPLOYMENT INSTRUCTIONS:" -ForegroundColor Cyan
    Write-Host "========================" -ForegroundColor Cyan
    
    Write-Host "`n[CLIENT] Register on local machine:" -ForegroundColor Yellow
    $clientExe = "$outputBase\\rdp-simple-plugin-localserver-cpp.exe"
    if (Test-Path (Join-Path $PSScriptRoot $clientExe)) {
        Write-Host "  $clientExe /register" -ForegroundColor White
        Write-Host "  (Creates HKCU COM registration, no admin required)" -ForegroundColor Gray
        Write-Host "  For machine-wide registration (requires admin): $clientExe /register /machine" -ForegroundColor Gray
        Write-Host "  To unregister: $clientExe /unregister" -ForegroundColor Gray
    }
    
    Write-Host "`n[SERVER] Copy to RDP server machine:" -ForegroundColor Yellow
    $serverExe = "$outputBase\\rdp-simple-plugin-server-cpp.exe"
    if (Test-Path (Join-Path $PSScriptRoot $serverExe)) {
        Write-Host "  $serverExe" -ForegroundColor White
        Write-Host "  (Run inside RDP session)" -ForegroundColor Gray
    }
}
catch {
    Write-Error "Build failed: $_"
    exit 1
}
