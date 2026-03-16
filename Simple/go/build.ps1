#!/usr/bin/env pwsh
# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

<#
.SYNOPSIS
    Build script for RDP DVC Simple Go implementation

.DESCRIPTION
    Builds all Simple Go projects (protocol, client, server)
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

.PARAMETER Install
    Install Go prerequisites via winget

.PARAMETER Test
    Run tests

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
    # Install Go prerequisites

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
    [ValidateSet('x64', 'ARM64')]
    [string]$Platform,

    [Parameter()]
    [switch]$Force,

    [Parameter()]
    [switch]$Clean,

    [Parameter()]
    [switch]$Install,

    [Parameter()]
    [switch]$Test,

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

function Install-Prerequisites {
    Write-Host "`n========================================" -ForegroundColor Yellow
    Write-Host "Installing Go Prerequisites" -ForegroundColor Yellow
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
        Write-Host "Installing $($prereq.Name) via winget..." -ForegroundColor Cyan
        
        & winget install $prereq.WingetId --accept-package-agreements --accept-source-agreements

        if ($LASTEXITCODE -ne 0) {
            Write-Host "[!] winget install failed for $($prereq.Name)." -ForegroundColor Yellow
            Write-Host "  Manual install: $($prereq.ManualInstall)" -ForegroundColor Gray
        } else {
            Write-Host "[OK] $($prereq.Name) installed successfully" -ForegroundColor Green
            Update-SessionEnvironment
        }
        Write-Host ""
    }

    Write-Host "========================================" -ForegroundColor Green
    Write-Host "[OK] Prerequisites installation complete!" -ForegroundColor Green
    Write-Host "========================================" -ForegroundColor Green
    Write-Host "`nEnvironment variables have been refreshed in this session." -ForegroundColor Cyan
}

# Handle Install parameter
if ($Install) {
    Install-Prerequisites
    exit 0
}

# Handle Test parameter
if ($Test) {
    Write-Host "`n========================================" -ForegroundColor Yellow
    Write-Host "Running Tests" -ForegroundColor Yellow
    Write-Host "========================================`n" -ForegroundColor Yellow

    $testDirs = @(
        'rdp-simple-plugin-protocol'
    )

    $allPassed = $true
    foreach ($dir in $testDirs) {
        $testPath = Join-Path $PSScriptRoot $dir
        if (Test-Path $testPath) {
            Write-Host "Testing: $dir" -ForegroundColor Cyan
            Push-Location $testPath
            try {
                go test -v .
                if ($LASTEXITCODE -ne 0) {
                    $allPassed = $false
                }
            } finally {
                Pop-Location
            }
            Write-Host ""
        }
    }

    if ($allPassed) {
        Write-Host "[OK] All tests passed!" -ForegroundColor Green
    } else {
        Write-Host "[X] Some tests failed!" -ForegroundColor Red
        exit 1
    }
    exit 0
}

# Determine current platform if not specified
if (-not $Platform) {
    $arch = $env:PROCESSOR_ARCHITECTURE
    $Platform = switch ($arch) {
        'AMD64' { 'x64' }
        'ARM64' { 'ARM64' }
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

# Find go CLI
$goPath = Get-Command go -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
if (-not $goPath) {
    Write-Host "`n[!] go CLI not found. Please install Go or run: .\build.ps1 -Install" -ForegroundColor Red
    exit 1
}

Write-Host "Using go: $goPath" -ForegroundColor Green

# Map platform to Go environment
$goArchMap = @{
    'x64' = 'amd64'
    'ARM64' = 'arm64'
}
$goArch = $goArchMap[$Platform]

# Build settings
$ldflags = if ($Configuration -eq 'Release') { "-s -w" } else { "" }

# Project directories
$projectDirs = @{
    'protocol' = 'rdp-simple-plugin-protocol'
    'client'   = 'rdp-simple-plugin-client'
    'server'   = 'rdp-simple-plugin-server'
}

# Output directory
$outDir = Join-Path $PSScriptRoot "bin\$Platform\$Configuration"

# Build function
function Build-Project {
    param(
        [string]$ProjectName,
        [string]$ProjectDir
    )

    $projectPath = Join-Path $PSScriptRoot $ProjectDir

    Write-Host "`n----------------------------------------" -ForegroundColor Cyan
    Write-Host "Building: $ProjectName" -ForegroundColor Cyan
    Write-Host "  Platform: $Platform (GOARCH=$goArch)" -ForegroundColor Gray
    Write-Host "  Configuration: $Configuration" -ForegroundColor Gray
    Write-Host "----------------------------------------`n" -ForegroundColor Cyan

    if (-not (Test-Path $projectPath)) {
        Write-Host "  Skipping (directory not found: $projectPath)" -ForegroundColor Yellow
        return
    }

    # Check if it's a library (protocol) or executable
    $goFiles = Get-ChildItem -Path $projectPath -Filter "*.go" -File
    $hasMain = $goFiles | ForEach-Object { 
        (Get-Content $_.FullName -Raw) -match 'package main' 
    } | Where-Object { $_ -eq $true }

    if (-not $hasMain) {
        # Library - just verify it compiles
        Write-Host "  Building library..." -ForegroundColor Gray
        Push-Location $projectPath
        try {
            $env:GOOS = "windows"
            $env:GOARCH = $goArch
            go build .
            if ($LASTEXITCODE -ne 0) {
                Write-Error "Build failed for $ProjectName"
                exit $LASTEXITCODE
            }
        } finally {
            Pop-Location
        }
        Write-Host "[OK] $ProjectName built successfully (library)" -ForegroundColor Green
        return
    }

    # Executable - build to output directory
    $exeName = "$ProjectName-go.exe"
    $outPath = Join-Path $outDir $exeName

    # Ensure output directory exists
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null

    Push-Location $projectPath
    try {
        $env:GOOS = "windows"
        $env:GOARCH = $goArch
        $env:CGO_ENABLED = "0"

        $buildArgs = @("build", "-o", $outPath)
        if ($ldflags) {
            $buildArgs += @("-ldflags", $ldflags)
        }
        $buildArgs += "."

        go @buildArgs

        if ($LASTEXITCODE -ne 0) {
            Write-Error "Build failed for $ProjectName"
            exit $LASTEXITCODE
        }
    } finally {
        Pop-Location
    }

    Write-Host "[OK] $ProjectName built successfully" -ForegroundColor Green
    Write-Host "  Output: $outPath" -ForegroundColor Gray
}

# Main build logic
Write-Host "`n========================================" -ForegroundColor Yellow
Write-Host "RDP DVC Simple Go Build" -ForegroundColor Yellow
Write-Host "========================================" -ForegroundColor Yellow
Write-Host "  Configuration: $Configuration" -ForegroundColor Gray
Write-Host "  Platform: $Platform" -ForegroundColor Gray
Write-Host "  Project: $Project" -ForegroundColor Gray

if ($Force) {
    Write-Host "  Force: Clean rebuild" -ForegroundColor Yellow
    Invoke-Clean
}

if ($Project -eq 'all') {
    # Build in dependency order
    Build-Project "rdp-simple-plugin-protocol" $projectDirs['protocol']
    Build-Project "rdp-simple-plugin-client" $projectDirs['client']
    Build-Project "rdp-simple-plugin-server" $projectDirs['server']
} else {
    Build-Project "rdp-simple-plugin-$Project" $projectDirs[$Project]
}

Write-Host "`n========================================" -ForegroundColor Green
Write-Host "[OK] Build completed successfully" -ForegroundColor Green
Write-Host "========================================" -ForegroundColor Green

# Deployment instructions
$outputBase = "bin\\$Platform\\$Configuration"
Write-Host "`nDEPLOYMENT INSTRUCTIONS:" -ForegroundColor Cyan
Write-Host "========================" -ForegroundColor Cyan

Write-Host "`n[CLIENT] Register on local machine:" -ForegroundColor Yellow
$clientExe = "$outputBase\\rdp-simple-plugin-client-go.exe"
if (Test-Path (Join-Path $PSScriptRoot $clientExe)) {
    Write-Host "  $clientExe /register" -ForegroundColor White
    Write-Host "  (Per-user registration, no admin required)" -ForegroundColor Gray
    Write-Host "`n  For machine-wide registration (requires admin):" -ForegroundColor Gray
    Write-Host "  $clientExe /register /machine" -ForegroundColor Gray
    Write-Host "`n  To unregister:" -ForegroundColor Gray
    Write-Host "  $clientExe /unregister" -ForegroundColor Gray
}

Write-Host "`n[SERVER] Copy to RDP server machine:" -ForegroundColor Yellow
$serverExe = "$outputBase\\rdp-simple-plugin-server-go.exe"
if (Test-Path (Join-Path $PSScriptRoot $serverExe)) {
    Write-Host "  $serverExe" -ForegroundColor White
    Write-Host "  (Run inside RDP session)" -ForegroundColor Gray
}
