#!/usr/bin/env pwsh
# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

<#
.SYNOPSIS
    Build script for RDP DVC Simple .NET Framework implementation

.DESCRIPTION
    Builds all Simple .NET Framework 4.8 projects (protocol, client, server)
    for the specified platform and configuration.
    By default, builds all projects for the current platform architecture in Debug configuration.

.PARAMETER Configuration
    Build configuration: Debug or Release. Default: Debug

.PARAMETER Platform
    Target platform: x64, x86, or ARM64. Default: Current architecture

.PARAMETER Force
    Force rebuild all projects (clean before build)

.PARAMETER Clean
    Clean all build outputs (obj, bin folders) and exit

.PARAMETER Install
    Install prerequisites via winget (or print manual instructions if winget unavailable)

.PARAMETER Project
    Specific project to build: all, protocol, client, server. Default: all

.EXAMPLE
    .\build.ps1
    # Builds all projects for current platform in Debug mode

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
    .\build.ps1 -Install
    # Install prerequisites via winget

.EXAMPLE
    .\build.ps1 -Project server -Configuration Release
    # Build only the server project in Release mode
#>

[CmdletBinding()]
param(
    [Parameter()]
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',

    [Parameter()]
    [ValidateSet('x64', 'x86', 'ARM64')]
    [string]$Platform,

    [Parameter()]
    [switch]$Force,

    [Parameter()]
    [switch]$Clean,

    [Parameter()]
    [switch]$Install,

    [Parameter()]
    [ValidateSet('all', 'protocol', 'client', 'server')]
    [string]$Project = 'all'
)

$ErrorActionPreference = 'Stop'

# Clean function - removes all build artifacts
function Invoke-Clean {
    Write-Host "`n========================================" -ForegroundColor Yellow
    Write-Host "Cleaning all build outputs..." -ForegroundColor Yellow
    Write-Host "========================================`n" -ForegroundColor Yellow

    $foldersToClean = @(
        'bin'
        'obj'
    )

    $totalRemoved = 0

    foreach ($folder in $foldersToClean) {
        $folderPath = Join-Path $PSScriptRoot $folder
        if (Test-Path $folderPath) {
            Write-Host "  Removing: $folderPath" -ForegroundColor Gray
            Remove-Item -Path $folderPath -Recurse -Force -ErrorAction SilentlyContinue
            $totalRemoved++
        }
    }

    # Clean project-level obj folders
    $projects = @('rdp-simple-plugin-protocol', 'rdp-simple-plugin-client', 'rdp-simple-plugin-server')
    foreach ($proj in $projects) {
        $objPath = Join-Path $PSScriptRoot "$proj\obj"
        if (Test-Path $objPath) {
            Write-Host "  Removing: $objPath" -ForegroundColor Gray
            Remove-Item -Path $objPath -Recurse -Force -ErrorAction SilentlyContinue
            $totalRemoved++
        }
    }

    # Clean .vs folder (Visual Studio cache)
    $vsFolder = Join-Path $PSScriptRoot '.vs'
    if (Test-Path $vsFolder) {
        Write-Host "  Removing: $vsFolder" -ForegroundColor Gray
        Remove-Item -Path $vsFolder -Recurse -Force -ErrorAction SilentlyContinue
        $totalRemoved++
    }

    if ($totalRemoved -eq 0) {
        Write-Host "`n[OK] Nothing to clean - already clean`n" -ForegroundColor Green
    } else {
        Write-Host "`n[OK] Clean completed ($totalRemoved folders removed)`n" -ForegroundColor Green
    }
}

# Handle Clean parameter first
if ($Clean) {
    Invoke-Clean
    exit 0
}

# Prerequisites definition
# Load prerequisites from JSON
$prereqJsonPath = Join-Path $PSScriptRoot "prerequisites.json"
$prereqJson = Get-Content $prereqJsonPath -Raw | ConvertFrom-Json
$Prerequisites = $prereqJson.prerequisites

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
    if (-not (Test-Path $installer)) { return $null }
    return $installer
}

function Add-DotNetTargetingPack {
    <#
    .SYNOPSIS
        Adds .NET Framework 4.8.1 targeting pack to existing Visual Studio installation
    #>
    param(
        [string]$InstallPath
    )

    $vsInstaller = Get-VsInstallerPath
    if (-not $vsInstaller) {
        Write-Host "[!] vs_installer.exe not found; cannot add .NET Framework 4.8.1 targeting pack automatically." -ForegroundColor Yellow
        return $false
    }

    # Check if VS Installer is already running
    $runningInstaller = Get-Process -Name "vs_installer", "vs_installershell", "setup" -ErrorAction SilentlyContinue | 
        Where-Object { $_.Path -like "*Microsoft Visual Studio\Installer*" }
    
    if ($runningInstaller) {
        Write-Host "[!] Visual Studio Installer is already running. Please close it and try again." -ForegroundColor Yellow
        Write-Host "    Or use the Visual Studio Installer GUI to add '.NET Framework 4.8.1 targeting pack' component." -ForegroundColor Gray
        return $false
    }

    # Check if Visual Studio processes are running (prevents exit code 8006)
    $vsProcesses = Get-Process -Name "devenv", "msbuild", "vbcscompiler", "ServiceHub*" -ErrorAction SilentlyContinue
    if ($vsProcesses) {
        Write-Host "`n[!] Visual Studio processes are currently running:" -ForegroundColor Yellow
        $vsProcesses | Select-Object -Unique Name | ForEach-Object { 
            Write-Host "    - $($_.Name)" -ForegroundColor Gray 
        }
        Write-Host "`nVisual Studio Installer cannot modify the installation while these processes are running." -ForegroundColor Yellow
        Write-Host "Please close Visual Studio and any build processes, then try again." -ForegroundColor Yellow
        Write-Host "`nAlternatively, you can manually install via Visual Studio Installer:" -ForegroundColor Gray
        Write-Host "  Open Visual Studio Installer > Modify > Individual components > .NET Framework 4.8.1 targeting pack" -ForegroundColor Gray
        return $false
    }

    $args = "modify --productId Microsoft.VisualStudio.Product.BuildTools --channelId VisualStudio.17.Release --installPath `"$InstallPath`" --add Microsoft.Net.Component.4.8.1.TargetingPack --includeRecommended --passive --norestart"
    Write-Host "  Attempting to add .NET Framework 4.8.1 targeting pack to Visual Studio at $InstallPath" -ForegroundColor Cyan

    $proc = Start-Process -FilePath $vsInstaller -ArgumentList $args -Wait -PassThru -WindowStyle Hidden -Verb RunAs
    if ($proc.ExitCode -eq 0) {
        Write-Host "  [OK] .NET Framework 4.8.1 targeting pack add completed" -ForegroundColor Green
        return $true
    } elseif ($proc.ExitCode -eq 8006) {
        Write-Host "  [!] vs_installer modify failed: Visual Studio processes are still running (exit code 8006)." -ForegroundColor Yellow
        Write-Host "      Please close all Visual Studio windows and build processes, then try again." -ForegroundColor Yellow
    } else {
        Write-Host "  [!] vs_installer modify failed with exit code $($proc.ExitCode)." -ForegroundColor Yellow
    }
    return $false
}

function Install-Prerequisites {
    Write-Host "`n========================================" -ForegroundColor Yellow
    Write-Host "Installing .NET Framework Prerequisites" -ForegroundColor Yellow
    Write-Host "========================================`n" -ForegroundColor Yellow

    $wingetAvailable = Test-WingetAvailable
    $missingPrereqs = @()

    # Check what's missing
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
        return
    }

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

    # Install missing prerequisites via winget
    foreach ($prereq in $missingPrereqs) {
        # Skip prerequisites that don't have a winget package
        if ($prereq.WingetId -eq "none" -or -not $prereq.WingetId) {
            Write-Host "[!] $($prereq.Name) cannot be installed automatically via winget." -ForegroundColor Yellow
            Write-Host "  Manual install: $($prereq.ManualInstall)" -ForegroundColor Gray
            Write-Host "  Note: This may be installed as part of Visual Studio Build Tools components." -ForegroundColor Cyan
            Write-Host ""
            continue
        }
        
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
            Update-SessionEnvironment
        }
        Write-Host ""
    }

    # After installing VS Build Tools, check if .NET Framework 4.8.1 is still missing
    # and try to add it via VS Installer
    $dotnetPrereq = $Prerequisites | Where-Object { $_.Name -match "\.NET Framework 4\.8\.1" } | Select-Object -First 1
    if ($dotnetPrereq -and -not (Test-Prerequisite $dotnetPrereq)) {
        Write-Host ""
        Write-Host "Checking for .NET Framework 4.8.1 Developer Pack..." -ForegroundColor Cyan
        
        # Try to add it via VS Installer
        $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
        if (Test-Path $vswhere) {
            $vsPath = & $vswhere -latest -products * -property installationPath 2>$null | 
                Where-Object { $_ -and (Test-Path $_) } | 
                Select-Object -First 1
            if ($vsPath) {
                Write-Host ".NET Framework 4.8.1 targeting pack not found. Adding via Visual Studio Installer..." -ForegroundColor Yellow
                $added = Add-DotNetTargetingPack -InstallPath $vsPath
                if ($added) {
                    Update-SessionEnvironment
                    Start-Sleep -Seconds 2
                } else {
                    Write-Host "[!] Could not add .NET Framework 4.8.1 targeting pack automatically." -ForegroundColor Yellow
                    Write-Host "  Please install manually: $($dotnetPrereq.ManualInstall)" -ForegroundColor Gray
                }
            }
        }
    }

    Write-Host "`n========================================" -ForegroundColor Green
    Write-Host "[OK] Prerequisites installation complete!" -ForegroundColor Green
    Write-Host "========================================" -ForegroundColor Green
    Write-Host "`nEnvironment variables have been refreshed in this session." -ForegroundColor Cyan
}

# Handle Install parameter
if ($Install) {
    Install-Prerequisites
    exit 0
}

# Determine current platform if not specified
if (-not $Platform) {
    $arch = $env:PROCESSOR_ARCHITECTURE
    $Platform = switch ($arch) {
        'AMD64' { 'x64' }
        'x86' { 'x86' }
        'ARM64' { 'ARM64' }
        default { 
            Write-Host "`n[!] Unsupported architecture: $arch. Please specify -Platform x64, x86, or ARM64" -ForegroundColor Red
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
$solutionFile = Join-Path $PSScriptRoot 'RdpDvcSimpleNetFx.sln'
if (-not (Test-Path $solutionFile)) {
    Write-Host "`n[!] Solution file not found: $solutionFile" -ForegroundColor Red
    exit 1
}

# Find MSBuild or dotnet CLI
$msbuildPath = $null
$dotnetPath = Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source

# Try to find MSBuild from Visual Studio using vswhere
$vsWhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (Test-Path $vsWhere) {
    $vsPath = & $vsWhere -latest -requires Microsoft.Component.MSBuild -find MSBuild\**\Bin\MSBuild.exe 2>$null | Select-Object -First 1
    if ($vsPath -and (Test-Path $vsPath)) {
        $msbuildPath = $vsPath
    }
}

# Fallback: scan common MSBuild locations directly (works when vswhere returns empty)
if (-not $msbuildPath) {
    $msbuildSearchPaths = @(
        "${env:ProgramFiles}\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\MSBuild.exe"
    )
    foreach ($pattern in $msbuildSearchPaths) {
        $found = Get-ChildItem -Path $pattern -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($found) {
            $msbuildPath = $found.FullName
            break
        }
    }
}

if (-not $msbuildPath -and -not $dotnetPath) {
    Write-Host "`n[!] Neither MSBuild nor dotnet CLI found. Please install Visual Studio 2019/2022 or .NET SDK." -ForegroundColor Red
    exit 1
}

# Prefer MSBuild for .NET Framework projects (old-style csproj doesn't work well with dotnet)
if ($msbuildPath) {
    Write-Host "Using MSBuild: $msbuildPath" -ForegroundColor Green
    $useMSBuild = $true
} elseif ($dotnetPath) {
    Write-Host "Using dotnet: $dotnetPath" -ForegroundColor Green
    Write-Host "  Note: dotnet CLI may have issues with .NET Framework projects. Install VS Build Tools for best results." -ForegroundColor Yellow
    $useMSBuild = $false
}

# Project mappings
$projectMap = @{
    'protocol' = 'rdp-simple-plugin-protocol\rdp-simple-plugin-protocol.csproj'
    'client'   = 'rdp-simple-plugin-client\rdp-simple-plugin-client.csproj'
    'server'   = 'rdp-simple-plugin-server\rdp-simple-plugin-server.csproj'
}

# Build function
function Build-Project {
    param(
        [string]$ProjectPath,
        [string]$ProjectName
    )

    Write-Host "`n----------------------------------------" -ForegroundColor Cyan
    Write-Host "Building: $ProjectName" -ForegroundColor Cyan
    Write-Host "  Platform: $Platform" -ForegroundColor Gray
    Write-Host "  Configuration: $Configuration" -ForegroundColor Gray
    Write-Host "----------------------------------------`n" -ForegroundColor Cyan

    if ($useMSBuild) {
        $buildArgs = @(
            $ProjectPath
            "/p:Configuration=$Configuration"
            "/p:Platform=$Platform"
            "/v:minimal"
            "/restore"
        )

        if ($Force) {
            Write-Host "  Cleaning project first (Force mode)..." -ForegroundColor Yellow
            & $msbuildPath $ProjectPath /t:Clean "/p:Configuration=$Configuration" 2>&1 | Out-Null
        }

        & $msbuildPath @buildArgs

        if ($LASTEXITCODE -ne 0) {
            Write-Host "`n[!] Build failed for $ProjectName" -ForegroundColor Red
            exit $LASTEXITCODE
        }
    } else {
        $buildArgs = @(
            'build'
            $ProjectPath
            "-c", $Configuration
            "-p:Platform=$Platform"
        )

        if ($Force) {
            # Clean first
            Write-Host "  Cleaning project first (Force mode)..." -ForegroundColor Yellow
            & $dotnetPath clean $ProjectPath -c $Configuration 2>&1 | Out-Null
        }

        & $dotnetPath @buildArgs

        if ($LASTEXITCODE -ne 0) {
            Write-Host "`n[!] Build failed for $ProjectName" -ForegroundColor Red
            exit $LASTEXITCODE
        }
    }

    Write-Host "[OK] $ProjectName built successfully" -ForegroundColor Green
}

# Main build logic
try {
    $startTime = Get-Date

    Write-Host "`n========================================" -ForegroundColor Yellow
    Write-Host "RDP DVC Simple .NET Framework Build" -ForegroundColor Yellow
    Write-Host "========================================" -ForegroundColor Yellow
    Write-Host "  Configuration: $Configuration" -ForegroundColor Gray
    Write-Host "  Platform: $Platform" -ForegroundColor Gray
    Write-Host "  Project: $Project" -ForegroundColor Gray

    if ($Project -eq 'all') {
        # Build in dependency order
        Build-Project (Join-Path $PSScriptRoot $projectMap['protocol']) "rdp-simple-plugin-protocol"
        Build-Project (Join-Path $PSScriptRoot $projectMap['client']) "rdp-simple-plugin-client"
        Build-Project (Join-Path $PSScriptRoot $projectMap['server']) "rdp-simple-plugin-server"
    } else {
        $projectPath = Join-Path $PSScriptRoot $projectMap[$Project]
        Build-Project $projectPath "rdp-simple-plugin-$Project"
    }

    $elapsed = (Get-Date) - $startTime

    Write-Host "`n========================================" -ForegroundColor Green
    Write-Host "[OK] Build completed successfully" -ForegroundColor Green
    Write-Host "Time elapsed: $($elapsed.ToString('mm\:ss'))" -ForegroundColor Green
    Write-Host "========================================" -ForegroundColor Green
    
    # Deployment instructions
    $outputBase = "bin\$Platform\$Configuration"
    Write-Host "`nDEPLOYMENT INSTRUCTIONS:" -ForegroundColor Cyan
    Write-Host "========================" -ForegroundColor Cyan
    
    Write-Host "`n[CLIENT] Register on local machine:" -ForegroundColor Yellow
    $clientExe = "$outputBase\rdp-simple-plugin-client-csharp-netfx.exe"
    if (Test-Path (Join-Path $PSScriptRoot $clientExe)) {
        Write-Host "  $clientExe /register" -ForegroundColor White
        Write-Host "  (Per-user registration, no admin required)" -ForegroundColor Gray
        Write-Host "`n  For machine-wide registration (requires admin):" -ForegroundColor Gray
        Write-Host "  $clientExe /register /machine" -ForegroundColor Gray
        Write-Host "`n  To unregister:" -ForegroundColor Gray
        Write-Host "  $clientExe /unregister" -ForegroundColor Gray
    }
    
    Write-Host "`n[SERVER] Copy to RDP server machine:" -ForegroundColor Yellow
    $serverExe = "$outputBase\rdp-simple-plugin-server-csharp-netfx.exe"
    if (Test-Path (Join-Path $PSScriptRoot $serverExe)) {
        Write-Host "  $serverExe" -ForegroundColor White
        Write-Host "  (Run inside RDP session)" -ForegroundColor Gray
    }
}
catch {
    Write-Host "`n[!] Build failed: $_" -ForegroundColor Red
    exit 1
}
