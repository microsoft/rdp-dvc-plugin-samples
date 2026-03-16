# build.ps1 - Build script for Rust Simple RDP DVC Plugin
# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

#
# Usage:
#   .\build.ps1                    # Build debug x64
#   .\build.ps1 -Release           # Build release x64
#   .\build.ps1 -Platform ARM64    # Build debug ARM64
#   .\build.ps1 -Clean             # Clean build artifacts
#   .\build.ps1 -Test              # Run tests
#   .\build.ps1 -Install           # Install prerequisites via winget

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
    [switch]$Test,

    [Parameter()]
    [switch]$Install
)

$ErrorActionPreference = 'Stop'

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
    Write-Host "Installing Rust Prerequisites" -ForegroundColor Yellow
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
    $rustInstalled = $false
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
            Update-SessionEnvironment
            if ($prereq.Name -eq "Rust") {
                $rustInstalled = $true
            }
        }
        Write-Host ""
    }

    # If Rust was just installed, install targets for cross-compilation
    if ($rustInstalled) {
        Write-Host "Installing Rust targets..." -ForegroundColor Cyan
        $targets = @("x86_64-pc-windows-msvc", "aarch64-pc-windows-msvc")
        foreach ($target in $targets) {
            Write-Host "  Adding target: $target"
            rustup target add $target 2>$null
        }
        Write-Host ""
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

    Write-Host "`n========================================" -ForegroundColor Green
    Write-Host "[OK] Prerequisites installation complete!" -ForegroundColor Green
    Write-Host "========================================" -ForegroundColor Green
    Write-Host "`nEnvironment variables have been refreshed in this session." -ForegroundColor Cyan
}

Push-Location $PSScriptRoot

try {
    if ($Install) {
        Install-Prerequisites
        exit 0
    }

    if ($Clean) {
        Write-Host "Cleaning Rust build artifacts..." -ForegroundColor Cyan
        if (Get-Command cargo -ErrorAction SilentlyContinue) {
            cargo clean
        } else {
            Write-Host "cargo not found; skipping cargo clean" -ForegroundColor Yellow
        }
        @('bin', 'target', 'obj') | ForEach-Object {
            if (Test-Path $_) { Remove-Item -Recurse -Force $_ }
        }
        Write-Host "Clean complete." -ForegroundColor Green
        exit 0
    }

    if ($Test) {
        Write-Host "Running tests..." -ForegroundColor Cyan
        cargo test
        if ($LASTEXITCODE -ne 0) {
            Write-Host "Tests failed!" -ForegroundColor Red
            exit $LASTEXITCODE
        }
        Write-Host "Tests passed." -ForegroundColor Green
        exit 0
    }

    # Map platform to Rust target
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

    $targetMap = @{
        'x64' = 'x86_64-pc-windows-msvc'
        'ARM64' = 'aarch64-pc-windows-msvc'
    }
    $rustTarget = $targetMap[$Platform]

    # Check if the Rust target is installed
    Write-Host "Checking Rust target $rustTarget... " -NoNewline
    $installedTargets = rustup target list --installed 2>$null
    if ($installedTargets -notcontains $rustTarget) {
        Write-Host "Missing" -ForegroundColor Yellow
        Write-Host "Installing Rust target $rustTarget..." -ForegroundColor Cyan
        rustup target add $rustTarget
        if ($LASTEXITCODE -ne 0) {
            Write-Host "`n[!] Failed to install Rust target $rustTarget. Run: rustup target add $rustTarget" -ForegroundColor Red
            exit 1
        }
        Write-Host "[OK] Target installed" -ForegroundColor Green
    } else {
        Write-Host "[OK]" -ForegroundColor Green
    }

    $config = $Configuration
    Write-Host "Building Rust ($config, $Platform)..." -ForegroundColor Cyan

    $cargoArgs = @("build", "--target", $rustTarget)
    if ($Configuration -eq 'Release') {
        $cargoArgs += "--release"
    }

    cargo @cargoArgs

    if ($LASTEXITCODE -ne 0) {
        Write-Host "Build failed!" -ForegroundColor Red
        exit $LASTEXITCODE
    }

    # Copy outputs to bin folder (matching cpp/dotnet structure)
    $cargoConfig = if ($Configuration -eq 'Release') { "release" } else { "debug" }
    $srcDir = "obj/$rustTarget/$cargoConfig"
    $outDir = "bin/$Platform/$config"
    
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    
    Copy-Item "$srcDir/rdp-simple-plugin-client-rust.exe" "$outDir/" -Force
    Copy-Item "$srcDir/rdp-simple-plugin-server-rust.exe" "$outDir/" -Force
    
    # Copy PDBs if they exist (debug builds)
    if (Test-Path "$srcDir/rdp_simple_plugin_client_rust.pdb") {
        Copy-Item "$srcDir/rdp_simple_plugin_client_rust.pdb" "$outDir/" -Force
    }
    if (Test-Path "$srcDir/rdp_simple_plugin_server_rust.pdb") {
        Copy-Item "$srcDir/rdp_simple_plugin_server_rust.pdb" "$outDir/" -Force
    }

    Write-Host ""
    Write-Host "Build successful!" -ForegroundColor Green
    Write-Host "Output: $outDir"
    
    # Deployment instructions
    Write-Host "`nDEPLOYMENT INSTRUCTIONS:" -ForegroundColor Cyan
    Write-Host "========================" -ForegroundColor Cyan
    
    Write-Host "`n[CLIENT] Register on local machine:" -ForegroundColor Yellow
    Write-Host "  $outDir\\rdp-simple-plugin-client-rust.exe /register" -ForegroundColor White
    Write-Host "  (Per-user registration, no admin required)" -ForegroundColor Gray
    Write-Host "`n  For machine-wide registration (requires admin):" -ForegroundColor Gray
    Write-Host "  $outDir\\rdp-simple-plugin-client-rust.exe /register /machine" -ForegroundColor Gray
    Write-Host "`n  To unregister:" -ForegroundColor Gray
    Write-Host "  $outDir\\rdp-simple-plugin-client-rust.exe /unregister" -ForegroundColor Gray
    
    Write-Host "`n[SERVER] Copy to RDP server machine:" -ForegroundColor Yellow
    Write-Host "  $outDir\\rdp-simple-plugin-server-rust.exe" -ForegroundColor White
    Write-Host "  (Run inside RDP session)" -ForegroundColor Gray
}
finally {
    Pop-Location
}
