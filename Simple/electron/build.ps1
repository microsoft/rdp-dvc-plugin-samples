#!/usr/bin/env pwsh
# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

<#
.SYNOPSIS
    Build script for RDP DVC Electron implementation

.DESCRIPTION
    Builds the Electron DVC sample app with native modules.
    Outputs packaged executables to bin/{Platform}/{Configuration}/ similar to other Simple projects.

.PARAMETER Configuration
    Build configuration: Debug or Release. Default: Debug

.PARAMETER Platform
    Target platform: x64 or arm64. Default: Current architecture

.PARAMETER Clean
    Clean build artifacts before building

.PARAMETER Install
    Install prerequisites via winget

.PARAMETER NoBuild
    Skip building (useful with -Install to only install prerequisites)

.PARAMETER Package
    Create packaged executable in bin folder. Default: True (use -Package:$false to skip)

.EXAMPLE
    .\build.ps1
    # Builds and packages for current platform in Debug mode

.EXAMPLE
    .\build.ps1 -Package:$false
    # Builds without packaging (development mode)

.EXAMPLE
    .\build.ps1 -Install
    # Install prerequisites via winget

.EXAMPLE
    .\build.ps1 -Configuration Release -Package
    # Builds and packages Release executable (explicit)

.EXAMPLE
    .\build.ps1 -Platform x64 -Configuration Release -Package
    # Cross-compile and package for x64 Release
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
    [switch]$NoBuild,

    [Parameter()]
    [switch]$Package
)

# Package by default unless explicitly disabled
if (-not $PSBoundParameters.ContainsKey('Package')) {
    $Package = $true
}

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $scriptDir

function Test-IsAdmin {
    $wi = [Security.Principal.WindowsIdentity]::GetCurrent()
    $wp = [Security.Principal.WindowsPrincipal]$wi
    return $wp.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-VsInstallerPath {
    $installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vs_installer.exe"
    if (-not (Test-Path $installer)) { return $null }
    return $installer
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
            
            # Execute command and capture output
            # Use Start-Process or direct execution depending on complexity
            if ($commandExpanded -like "*&*" -or $commandExpanded -like "*|*") {
                # Complex command with operators - use Invoke-Expression
                $output = Invoke-Expression $commandExpanded 2>&1 | Out-String
                $exitCode = $LASTEXITCODE
            } else {
                # Simple command - execute directly for better exit code handling
                $output = & { Invoke-Expression $commandExpanded 2>&1 } | Out-String
                $exitCode = $LASTEXITCODE
            }
            
            # Check exit code (but allow null, as some commands don't set it)
            if ($exitCode -and $exitCode -ne 0) {
                Write-Verbose "Command failed with exit code $exitCode"
                Write-Verbose "Command: $commandExpanded"
                Write-Verbose "Output: $output"
                return $false
            }
            
            # Check pattern if specified
            if ($verify.commandPattern) {
                # Trim whitespace and check pattern
                $outputTrimmed = $output.Trim()
                if ($outputTrimmed -notmatch $verify.commandPattern) {
                    Write-Verbose "Command output doesn't match pattern."
                    Write-Verbose "Command: $commandExpanded"
                    Write-Verbose "Pattern: $($verify.commandPattern)"
                    Write-Verbose "Output: '$outputTrimmed'"
                    return $false
                }
            }
            
            return $true
        } catch {
            Write-Verbose "Command execution failed: $_"
            Write-Verbose "Command: $commandExpanded"
            return $false
        }
    }
    
    # If we checked paths/registry without command, consider it verified
    if ($verify.paths -or $verify.registryKeys) {
        return $true
    }
    
    return $false
}

# Determine platform if not specified
if (-not $Platform) {
    $arch = $env:PROCESSOR_ARCHITECTURE
    $Platform = switch ($arch) {
        'AMD64' { 'x64' }
        'ARM64' { 'arm64' }
        default { 'x64' }
    }
}

try {
    # Load prerequisites from JSON
    $prereqJsonPath = Join-Path $PSScriptRoot "prerequisites.json"
    $Prerequisites = @()
    if (Test-Path $prereqJsonPath) {
        $prereqJson = Get-Content $prereqJsonPath -Raw | ConvertFrom-Json
        $Prerequisites = $prereqJson.prerequisites
    }

    # Install prerequisites using winget
    if ($Install) {
        Write-Host "`n========================================" -ForegroundColor Yellow
        Write-Host "Installing Electron Prerequisites" -ForegroundColor Yellow
        Write-Host "========================================`n" -ForegroundColor Yellow
        
        # Check for winget
        if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
            Write-Error "winget is required. Install App Installer from Microsoft Store."
            exit 1
        }

        # Find prerequisites by name from JSON
        $nodePrereq = $Prerequisites | Where-Object { $_.name -match "Node" } | Select-Object -First 1
        $vsPrereq = $Prerequisites | Where-Object { $_.name -match "Visual Studio" } | Select-Object -First 1
        $pythonPrereq = $Prerequisites | Where-Object { $_.name -match "Python" } | Select-Object -First 1

        # Install Node.js if not present
        if ($nodePrereq) {
            Write-Host "Checking $($nodePrereq.name)... " -NoNewline
            if (-not (Test-Prerequisite $nodePrereq)) {
                Write-Host "Missing" -ForegroundColor Red
                Write-Host "Installing $($nodePrereq.name)..." -ForegroundColor Cyan
                Write-Verbose "Running: winget install --id $($nodePrereq.wingetId) --accept-package-agreements --accept-source-agreements"
                winget install --id $nodePrereq.wingetId --accept-package-agreements --accept-source-agreements
                if ($LASTEXITCODE -ne 0 -and $nodePrereq.wingetIdFallback) { 
                    Write-Warning "Primary install failed. Trying fallback..."
                    Write-Verbose "Running: winget install --id $($nodePrereq.wingetIdFallback) --accept-package-agreements --accept-source-agreements"
                    winget install --id $nodePrereq.wingetIdFallback --accept-package-agreements --accept-source-agreements
                }
                Update-SessionEnvironment
            } else {
                Write-Host "[OK] Installed" -ForegroundColor Green
            }
        }

        # Install Visual Studio Build Tools if not found
        if ($vsPrereq) {
            Write-Host "Checking $($vsPrereq.name)... " -NoNewline
            if (-not (Test-Prerequisite $vsPrereq)) {
                Write-Host "Missing" -ForegroundColor Red
                Write-Host "Installing $($vsPrereq.name)..." -ForegroundColor Cyan
                Write-Host "  (This may take several minutes)" -ForegroundColor Yellow

                # Build component list from JSON
                $componentAdds = @()
                foreach ($component in $vsPrereq.components) {
                    $componentAdds += @('--add', $component)
                }
                $componentAdds += @('--includeRecommended')

                $didInstall = $false
                $vsInstaller = Get-VsInstallerPath
                if ($vsInstaller) {
                    # Check if VS Installer is already running
                    $runningInstaller = Get-Process -Name "vs_installer", "vs_installershell", "setup" -ErrorAction SilentlyContinue | 
                        Where-Object { $_.Path -like "*Microsoft Visual Studio\Installer*" }
                    
                    if ($runningInstaller) {
                        Write-Host ""
                        Write-Host "  [!] Visual Studio Installer is currently running (PID: $($runningInstaller.Id -join ', '))" -ForegroundColor Yellow
                        Write-Host "      Automated installation cannot proceed while the installer is open." -ForegroundColor Yellow
                        Write-Host ""
                        Write-Host "  Please CLOSE the Visual Studio Installer window, then:" -ForegroundColor Cyan
                        Write-Host "    Option 1: Press Enter to retry automated installation" -ForegroundColor White
                        Write-Host "    Option 2: Open VS Installer manually and add components (see instructions below)" -ForegroundColor White
                        Write-Host ""
                        
                        $response = Read-Host "  Press Enter to retry, or 'S' to skip and continue"
                        
                        if ($response -ne 'S' -and $response -ne 's') {
                            # Check again if installer is still running
                            $runningInstaller = Get-Process -Name "vs_installer", "vs_installershell", "setup" -ErrorAction SilentlyContinue | 
                                Where-Object { $_.Path -like "*Microsoft Visual Studio\Installer*" }
                            
                            if ($runningInstaller) {
                                Write-Warning "Visual Studio Installer is still running. Skipping automated install."
                                Write-Host "  Falling back to winget..." -ForegroundColor Yellow
                            }
                        } else {
                            Write-Host "  Skipping automated install, falling back to winget..." -ForegroundColor Yellow
                        }
                    }
                    
                    if (-not $runningInstaller) {
                        # Check if we need to modify existing VS or install new
                        $vsWhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
                        $vsPath = $null
                        if (Test-Path $vsWhere) {
                            $vsPath = & $vsWhere -latest -products * -property installationPath 2>$null | 
                                Where-Object { $_ -and (Test-Path $_) } | 
                                Select-Object -First 1
                        }
                        
                        if ($vsPath) {
                            $operation = 'modify'
                        } else {
                            $operation = 'install'
                        }
                        $installerArgs = "$operation --productId Microsoft.VisualStudio.Product.BuildTools --channelId VisualStudio.17.Release $($componentAdds -join ' ') --quiet --norestart"
                        if ($vsPath) { $installerArgs = "$installerArgs --installPath `"$vsPath`"" }
                        $proc = Start-Process -FilePath $vsInstaller -ArgumentList $installerArgs -Wait -PassThru -Verb RunAs -WindowStyle Hidden
                        if ($proc.ExitCode -eq 0) {
                            # Verify components were actually installed
                            Start-Sleep -Seconds 2
                            Update-SessionEnvironment
                            if (Test-Prerequisite $vsPrereq) {
                                $didInstall = $true
                            } else {
                                Write-Warning "vs_installer $operation appeared to succeed but components are still missing; falling back to winget."
                            }
                        } else {
                            Write-Warning "vs_installer $operation failed with exit $($proc.ExitCode); falling back to winget."
                        }
                    }
                }

                if (-not $didInstall) {
                    $override = "--quiet --wait $($componentAdds -join ' ')"
                    $wingetArgs = @(
                        'install', '--id', $vsPrereq.wingetId,
                        '--accept-package-agreements', '--accept-source-agreements',
                        '--override', $override
                    )
                    Write-Verbose "Running: winget $($wingetArgs -join ' ')"
                    try {
                        # Use call operator with splatting for proper argument handling
                        & winget @wingetArgs
                        if ($LASTEXITCODE -ne 0) {
                            Write-Warning "winget install failed with exit code $LASTEXITCODE."
                            Write-Host "  Note: Some winget errors occur even when installation succeeds." -ForegroundColor Yellow
                            Write-Host "  The build will verify VS Build Tools installation below." -ForegroundColor Yellow
                        }
                    } catch {
                        Write-Warning "Error running winget: $_"
                    }
                }
                Update-SessionEnvironment
            } else {
                Write-Host "[OK] Installed" -ForegroundColor Green
            }
        }

        # Install Python if not present (needed for node-gyp)
        if ($pythonPrereq) {
            Write-Host "Checking $($pythonPrereq.name)... " -NoNewline
            if (-not (Test-Prerequisite $pythonPrereq)) {
                Write-Host "Missing" -ForegroundColor Red
                Write-Host "Installing $($pythonPrereq.name)..." -ForegroundColor Cyan
                Write-Verbose "Running: winget install --id $($pythonPrereq.wingetId) --accept-package-agreements --accept-source-agreements"
                winget install --id $pythonPrereq.wingetId --accept-package-agreements --accept-source-agreements
                if ($LASTEXITCODE -eq 0) {
                    Write-Host "[OK] Python installed" -ForegroundColor Green
                    Update-SessionEnvironment
                } else {
                    Write-Warning "Python installation exited with code: $LASTEXITCODE"
                    Write-Host "  Note: Some winget errors occur even when installation succeeds." -ForegroundColor Yellow
                    Write-Host "  The build will verify Python installation below." -ForegroundColor Yellow
                    Update-SessionEnvironment
                }
            } else {
                Write-Host "[OK] Installed" -ForegroundColor Green
            }
        }

        Write-Host "`n========================================" -ForegroundColor Green
        Write-Host "[OK] Prerequisites installation complete!" -ForegroundColor Green
        Write-Host "========================================" -ForegroundColor Green
        Write-Host "`nEnvironment variables have been refreshed in this session." -ForegroundColor Cyan
        
        # Wait a few seconds for installations to fully settle
        Write-Host "  (Waiting 5 seconds for installations to settle...)" -ForegroundColor Yellow
        Start-Sleep -Seconds 5
        
        # Refresh environment one more time before verification
        Update-SessionEnvironment
        
        # Verify all prerequisites are now installed
        Write-Host "`nVerifying installation..." -ForegroundColor Cyan
        $allVerified = $true
        $failedPrereqs = @()
        
        foreach ($prereq in $Prerequisites) {
            Write-Host "  Checking $($prereq.name)... " -NoNewline
            
            # Enable verbose output for verification to help diagnose issues
            $VerbosePreference = 'Continue'
            $verifyResult = Test-Prerequisite $prereq
            $VerbosePreference = 'SilentlyContinue'
            
            if ($verifyResult) {
                Write-Host "[OK]" -ForegroundColor Green
            } else {
                Write-Host "[FAILED]" -ForegroundColor Red
                
                # Show diagnostic info for failed prerequisite
                if ($prereq.verify.command) {
                    $cmd = $ExecutionContext.InvokeCommand.ExpandString($prereq.verify.command)
                    Write-Host "    Debug: Command = $cmd" -ForegroundColor DarkGray
                    try {
                        $testOutput = & { Invoke-Expression $cmd 2>&1 } | Out-String
                        Write-Host "    Debug: Output = '$($testOutput.Trim())'" -ForegroundColor DarkGray
                        if ($prereq.verify.commandPattern) {
                            Write-Host "    Debug: Expected Pattern = $($prereq.verify.commandPattern)" -ForegroundColor DarkGray
                        }
                    } catch {
                        Write-Host "    Debug: Command failed with error: $_" -ForegroundColor DarkGray
                    }
                }
                
                $allVerified = $false
                $failedPrereqs += $prereq
            }
        }
        
        if (-not $allVerified) {
            Write-Host "`n========================================" -ForegroundColor Red
            Write-Host "Prerequisites Installation Failed" -ForegroundColor Red
            Write-Host "========================================" -ForegroundColor Red
            
            # Check if this is the common "VS Installer is installed but no products" issue
            $vswhereExists = Test-Path "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
            $vsInstalled = $false
            if ($vswhereExists) {
                $vsPath = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -all -prerelease -property installationPath 2>$null
                $vsInstalled = $null -ne $vsPath -and $vsPath.Trim() -ne ""
            }
            
            if ($vswhereExists -and -not $vsInstalled) {
                Write-Host "`nDIAGNOSIS: Visual Studio Installer is present, but no Visual Studio products are installed." -ForegroundColor Yellow
                Write-Host "`nThis usually happens if:" -ForegroundColor Cyan
                Write-Host "  1. Visual Studio Installer was running and blocked the installation" -ForegroundColor Gray
                Write-Host "  2. A previous installation was incomplete or was uninstalled" -ForegroundColor Gray
                Write-Host "`nRECOMMENDED FIX:" -ForegroundColor Cyan
                Write-Host "  1. Close ALL Visual Studio Installer windows" -ForegroundColor White
                Write-Host "  2. Open 'Visual Studio Installer' from the Start menu" -ForegroundColor White
                Write-Host "  3. Click 'Install' for Visual Studio Build Tools 2022" -ForegroundColor White
                Write-Host "  4. Select 'Desktop development with C++'` workload" -ForegroundColor White
                Write-Host "  5. Under 'Installation details' (right side), ensure these are checked:" -ForegroundColor White
                Write-Host "     - MSVC v143 - VS 2022 C++ x64/x86 build tools" -ForegroundColor Gray
                Write-Host "     - MSVC v143 - VS 2022 C++ ARM64 build tools" -ForegroundColor Gray
                Write-Host "     - C++ Clang Compiler for Windows" -ForegroundColor Gray
                Write-Host "     - vcpkg package manager" -ForegroundColor Gray
                Write-Host "  6. Click 'Install' and wait for completion" -ForegroundColor White
                Write-Host "`n  After installation, run this script again to verify." -ForegroundColor Yellow
            } else {
                Write-Host "`nPlease install manually:" -ForegroundColor Yellow
                foreach ($prereq in $failedPrereqs) {
                    Write-Host "  - $($prereq.name)" -ForegroundColor White
                    Write-Host "    $($prereq.manualInstall)" -ForegroundColor Gray
                }
            }
            exit 1
        }
        
        Write-Host "`n[OK] All prerequisites verified successfully!" -ForegroundColor Green
        exit 0
    }

    # Clean
    if ($Clean) {
        Write-Host "=== Cleaning ===" -ForegroundColor Yellow
        
        # Standard build artifacts and dependencies
        @("node_modules", "build", "out", ".webpack", "bin") | ForEach-Object {
            if (Test-Path $_) {
                Write-Host "  Removing $_..."
                Remove-Item -Recurse -Force $_
            }
        }
        
        # Additional cleanup for various build artifacts
        @("*.node", "*.log", "*.tmp", ".cache", "dist", ".nyc_output", "coverage") | ForEach-Object {
            Get-ChildItem -Path . -Name $_ -Force -ErrorAction SilentlyContinue | ForEach-Object {
                Write-Host "  Removing $_..."
                Remove-Item -Recurse -Force $_
            }
        }
        
        # Clean TypeScript build info
        if (Test-Path "*.tsbuildinfo") {
            Get-ChildItem -Path . -Name "*.tsbuildinfo" -Force | ForEach-Object {
                Write-Host "  Removing $_..."
                Remove-Item -Force $_
            }
        }
        
        Write-Host "[OK] Clean complete.`n" -ForegroundColor Green

        # Always stop after cleaning to avoid kicking off a build on -Clean
        exit 0
    }

    if ($NoBuild) {
        Write-Host "Skipping build (NoBuild specified)." -ForegroundColor Yellow
        exit 0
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

    Write-Host "`n========================================" -ForegroundColor Cyan
    Write-Host "Building Electron DVC Sample" -ForegroundColor Cyan
    Write-Host "========================================" -ForegroundColor Cyan
    Write-Host "Configuration: $Configuration" -ForegroundColor Cyan
    Write-Host "Platform: $Platform" -ForegroundColor Cyan
    Write-Host "Node.js: $(node --version)" -ForegroundColor Cyan
    Write-Host "npm: $(npm --version)" -ForegroundColor Cyan
    Write-Host "========================================`n" -ForegroundColor Cyan

    # Force MSVC toolset (avoid Clang/LLVM LTCG issues on ARM64 and keep x64 consistent)
    $env:GYP_MSVS_ENABLE_CLANG = "0"
    $env:GYP_MSVS_TOOLSET = "v143"
    $env:GYP_MSVS_VERSION = "2022"
    $env:npm_config_msvs_version = "2022"

    # Configure Python path for node-gyp
    # node-gyp can get confused by broken Python installations in the registry
    # Find a working Python installation and explicitly point node-gyp to it
    
    # First, clear PYTHON env var if it points to Windows Store stub
    if ($env:PYTHON -like "*WindowsApps*") {
        Write-Host "Clearing Windows Store Python stub from PYTHON environment variable" -ForegroundColor Yellow
        $env:PYTHON = $null
    }
    
    $pythonPath = $null
    
    # Try to find a working Python installation
    # Build search paths from prerequisites.json
    $pythonSearchPaths = @()
    
    # Extract Python version from prerequisites.json
    if ($pythonPrereq -and $pythonPrereq.wingetId -match 'Python\.Python\.(\d+)\.(\d+)') {
        $pyMajor = $matches[1]
        $pyMinor = $matches[2]
        $pyVersion = "$pyMajor$pyMinor"
        
        # Add paths for the specified version (from JSON)
        $pythonSearchPaths += "$env:LOCALAPPDATA\Programs\Python\Python$pyVersion\python.exe"
        $pythonSearchPaths += "C:\Python$pyVersion\python.exe"
        $pythonSearchPaths += "$env:ProgramFiles\Python$pyVersion\python.exe"
    }
    
    # Add any python.exe found in PATH (but filter out Windows Store stubs)
    $pythonInPath = Get-Command python -ErrorAction SilentlyContinue
    if ($pythonInPath) {
        foreach ($cmd in $pythonInPath) {
            # Skip Windows Store stubs in WindowsApps folder
            if ($cmd.Source -notlike "*WindowsApps*") {
                $pythonSearchPaths += $cmd.Source
            }
        }
    }
    
    # Test each path to find a working Python 3.10+
    foreach ($testPath in $pythonSearchPaths) {
        if (Test-Path $testPath) {
            try {
                $version = & $testPath --version 2>&1 | Out-String
                if ($LASTEXITCODE -eq 0 -and $version -match "Python (\d+)\.(\d+)") {
                    $major = [int]$matches[1]
                    $minor = [int]$matches[2]
                    # Require Python 3.10 or higher
                    if (($major -eq 3 -and $minor -ge 10) -or $major -gt 3) {
                        $pythonPath = $testPath
                        Write-Host "Configuring node-gyp to use Python: $pythonPath" -ForegroundColor Gray
                        Write-Host "  Version: $($version.Trim())" -ForegroundColor Gray
                        $env:PYTHON = $pythonPath
                        npm config set python "$pythonPath" 2>&1 | Out-Null
                        break
                    }
                }
            } catch {
                # This Python installation doesn't work, try next
                continue
            }
        }
    }
    
    if (-not $pythonPath) {
        Write-Warning "No working Python installation found. node-gyp may fail to build native modules."
        
        # Show the recommended version from prerequisites.json
        $recommendedVersion = "3.14"
        if ($pythonPrereq -and $pythonPrereq.name -match '(\d+\.\d+)') {
            $recommendedVersion = $matches[1]
        }
        Write-Host "Run: .\build.ps1 -Install to install Python $recommendedVersion" -ForegroundColor Yellow
        
        Write-Host "`nAlternatively, set Python path manually:" -ForegroundColor Yellow
        Write-Host '  $env:PYTHON = "C:\Path\To\python.exe"' -ForegroundColor Gray
        Write-Host '  npm config set python "C:\Path\To\python.exe"' -ForegroundColor Gray
        Write-Host ""
        exit 1
    }

    # Install dependencies
    if (-not (Test-Path "node_modules")) {
        Write-Host "=== Installing dependencies ===" -ForegroundColor Yellow
        npm install --loglevel=error
        if ($LASTEXITCODE -ne 0) { throw "npm install failed" }
        Write-Host ""
    }

    # Build native modules for Electron
    Write-Host "=== Building native modules ===" -ForegroundColor Yellow
    
    # Get Electron version from package.json
    $packageJson = Get-Content "package.json" | ConvertFrom-Json
    $electronVersion = $packageJson.devDependencies.electron -replace '[\^~]', ''
    Write-Host "  Electron version: $electronVersion"
    Write-Host "  Target arch: $Platform"

    # Use @electron/node-gyp for proper ABI compatibility
    $gypArgs = @(
        "configure",
        "--target=$electronVersion",
        "--arch=$Platform",
        "--dist-url=https://electronjs.org/headers",
        "--msvs_version=2022"
    )
    
    npx @electron/node-gyp @gypArgs
    if ($LASTEXITCODE -ne 0) { throw "node-gyp configure failed" }

    # Workaround for ARM64: node-gyp generates Win32-only .sln files
    # Patch to add ARM64 configurations
    if ($Platform -eq 'arm64') {
        Write-Host "  Patching binding.sln for ARM64 platform..."
        $slnPath = "build\binding.sln"
        if (Test-Path $slnPath) {
            $content = Get-Content $slnPath -Raw
            
            # Replace Win32 with ARM64 in solution configurations
            $content = $content -replace 'Debug\|Win32', 'Debug|ARM64'
            $content = $content -replace 'Release\|Win32', 'Release|ARM64'
            
            Set-Content $slnPath -Value $content -NoNewline
            Write-Host "    Patched: binding.sln (Win32 -> ARM64)"
        }
        
        # Patch vcxproj files to use ARM64 platform
        Get-ChildItem -Path build -Filter "*.vcxproj" -Recurse | ForEach-Object {
            $content = Get-Content $_.FullName -Raw
            $modified = $false
            
            # Replace Win32 with ARM64 in project configurations
            if ($content -match 'Win32') {
                $content = $content -replace "Win32", "ARM64"
                $modified = $true
            }
            
            if ($modified) {
                Set-Content $_.FullName -Value $content -NoNewline
                Write-Host "    Patched: $($_.Name) (Win32 -> ARM64)"
            }
        }
    }

    # Workaround for Node.js 25+ on ARM64: patches ClangCL toolset to v143
    Write-Host "  Patching vcxproj files for MSVC v143 toolset..."
    Get-ChildItem -Path build -Filter "*.vcxproj" -Recurse | ForEach-Object {
        $content = Get-Content $_.FullName -Raw
        if ($content -match 'ClangCL') {
            $content = $content -replace 'ClangCL', 'v143'
            Set-Content $_.FullName -Value $content -NoNewline
            Write-Host "    Patched: $($_.Name)"
        }
    }

    # Build native modules
    npx @electron/node-gyp build --target=$electronVersion --arch=$Platform
    if ($LASTEXITCODE -ne 0) { throw "node-gyp build failed" }

    Write-Host "[OK] Native modules built successfully.`n" -ForegroundColor Green

    # Package if requested
    if ($Package) {
        Write-Host "=== Packaging Electron app ===" -ForegroundColor Yellow
        
        # Use electron-forge to package
        npx electron-forge package -- --arch=$Platform
        if ($LASTEXITCODE -ne 0) { throw "electron-forge package failed" }
        
        # Find the packaged output
        $forgeOutDir = "out\rdp-dvc-simple-electron-win32-$Platform"
        if (-not (Test-Path $forgeOutDir)) {
            # Try alternate naming
            $forgeOutDir = Get-ChildItem -Path "out" -Directory | Where-Object { $_.Name -match "win32-$Platform" } | Select-Object -First 1 -ExpandProperty FullName
        }
        
        if (-not $forgeOutDir -or -not (Test-Path $forgeOutDir)) {
            throw "Could not find packaged output in 'out' folder"
        }
        
        # Create bin output directory (matching other Simple projects)
        $binDir = Join-Path $scriptDir "bin\$Platform\$Configuration"
        if (-not (Test-Path $binDir)) {
            New-Item -ItemType Directory -Path $binDir -Force | Out-Null
        }
        
        # Copy packaged app to bin folder
        Write-Host "  Copying to $binDir..."
        Copy-Item -Path "$forgeOutDir\*" -Destination $binDir -Recurse -Force
        
        Write-Host "[OK] Package complete.`n" -ForegroundColor Green
        
        # Show output info
        $exePath = Join-Path $binDir "rdp-dvc-simple-electron.exe"
        if (Test-Path $exePath) {
            $exeInfo = Get-Item $exePath
            Write-Host "Output executable:" -ForegroundColor Cyan
            Write-Host "  $exePath" -ForegroundColor White
            Write-Host "  Size: $([math]::Round($exeInfo.Length / 1MB, 2)) MB" -ForegroundColor Gray
        }
    }

    Write-Host "`n========================================" -ForegroundColor Green
    Write-Host "[OK] Build completed successfully" -ForegroundColor Green
    Write-Host "========================================" -ForegroundColor Green

    if (-not $Package) {
        Write-Host "`nDEVELOPMENT MODE (packaging skipped):" -ForegroundColor Cyan
        Write-Host "  npm start" -ForegroundColor White
        Write-Host ""
        Write-Host "To create packaged executable:" -ForegroundColor Cyan
        Write-Host "  .\build.ps1 -Package" -ForegroundColor White
        Write-Host "  .\build.ps1 -Configuration Release" -ForegroundColor White
    } else {
        Write-Host "`nDEPLOYMENT INSTRUCTIONS:" -ForegroundColor Cyan
        Write-Host "========================" -ForegroundColor Cyan
        
        Write-Host "`n[CLIENT] Run and register on local machine:" -ForegroundColor Yellow
        Write-Host "  .\bin\$Platform\$Configuration\rdp-dvc-simple-electron.exe" -ForegroundColor White
        Write-Host "  (Use in-app 'Register Plugin' button to register COM plugin)" -ForegroundColor Gray
        Write-Host "  (Use 'Unregister' button to remove registration)" -ForegroundColor Gray
        
        Write-Host "`n[SERVER] Copy to RDP server machine:" -ForegroundColor Yellow
        Write-Host "  Copy entire folder: .\bin\$Platform\$Configuration\" -ForegroundColor White
        Write-Host "  The Electron app includes both client plugin and server functionality." -ForegroundColor Gray
        Write-Host "  Run rdp-dvc-simple-electron.exe inside the RDP session and use" -ForegroundColor Gray
        Write-Host "  the 'Start Server' button in the app UI." -ForegroundColor Gray
    }
}
catch {
    Write-Host "`nBuild failed: $_" -ForegroundColor Red
    exit 1
}
finally {
    Pop-Location
}
