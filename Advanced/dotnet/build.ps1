#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Build script for RDP DVC Advanced .NET implementation

.DESCRIPTION
    Builds all Advanced .NET projects (common, protocol, server, localserver, inprocserver, loadlibrary)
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

.PARAMETER Project
    Specific project to build: all, common, protocol, server, localserver, inprocserver, loadlibrary. Default: all

.PARAMETER Publish
    Publish all projects (client and server) instead of just building them.
    Note: The loadlibrary project (Native AOT) always requires publish regardless of this flag.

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
    .\build.ps1 -Project server -Configuration Release
    # Build only the server project in Release mode

.EXAMPLE
    .\build.ps1 -Publish
    # Publish all projects (client and server) for deployment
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
    [ValidateSet('all', 'common', 'protocol', 'server', 'localserver', 'inprocserver', 'loadlibrary')]
    [string]$Project = 'all',

    [Parameter()]
    [switch]$Publish
)

$ErrorActionPreference = 'Stop'

# Prerequisites (align with Simple .NET build)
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
    Write-Host "Installing .NET SDK Prerequisites" -ForegroundColor Yellow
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

# Handle Install before build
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
$solutionFile = Join-Path $PSScriptRoot 'RdpDvcAdvanced.sln'
if (-not (Test-Path $solutionFile)) {
    Write-Host "`n[!] Solution file not found: $solutionFile" -ForegroundColor Red
    exit 1
}

# Find dotnet CLI
$dotnetPath = Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
if (-not $dotnetPath) {
    Write-Host "`n[!] dotnet CLI not found. Please install .NET 8.0 SDK or later." -ForegroundColor Red
    exit 1
}

Write-Host "Using dotnet: $dotnetPath" -ForegroundColor Green

# Project mappings
$projectMap = @{
    'common'       = 'rdp-plugin-client-common\rdp-plugin-client-common.csproj'
    'protocol'     = 'rdp-plugin-protocol\rdp-plugin-protocol.csproj'
    'server'       = 'rdp-plugin-server\rdp-plugin-server.csproj'
    'localserver'  = 'rdp-plugin-client-localserver\rdp-plugin-client-localserver.csproj'
    'inprocserver' = 'rdp-plugin-client-inprocserver\rdp-plugin-client-inprocserver.csproj'
    'loadlibrary'  = 'rdp-plugin-client-loadlibrary\rdp-plugin-client-loadlibrary.csproj'
}

# Function to set up Native AOT build environment
# This ensures the linker finds the correct x64/ARM64 libraries instead of x86
function Set-NativeAotEnvironment {
    param(
        [Parameter(Mandatory)]
        [string]$TargetPlatform
    )

    # Map platform to MSVC/SDK architecture folder names
    $libArch = switch ($TargetPlatform) {
        'x64' { 'x64' }
        'ARM64' { 'arm64' }
        'x86' { 'x86' }
        default { 'x64' }
    }

    # Find Visual Studio installation using vswhere
    $vswherePath = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path $vswherePath)) {
        Write-Warning "vswhere.exe not found. Native AOT linking may fail if wrong libraries are in PATH."
        return
    }

    $vsInstallPath = & $vswherePath -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vsInstallPath) {
        Write-Warning "Visual Studio with C++ workload not found. Native AOT linking may fail."
        return
    }

    # Find the latest MSVC tools version
    $vcToolsPath = Join-Path $vsInstallPath "VC\Tools\MSVC"
    if (-not (Test-Path $vcToolsPath)) {
        Write-Warning "MSVC tools not found at $vcToolsPath"
        return
    }

    $latestMsvc = Get-ChildItem $vcToolsPath -Directory | Sort-Object Name -Descending | Select-Object -First 1
    if (-not $latestMsvc) {
        Write-Warning "No MSVC version found in $vcToolsPath"
        return
    }

    $msvcLibPath = Join-Path $latestMsvc.FullName "lib\$libArch"

    # Find Windows SDK
    $windowsKitsPath = "${env:ProgramFiles(x86)}\Windows Kits\10\lib"
    if (-not (Test-Path $windowsKitsPath)) {
        Write-Warning "Windows SDK not found at $windowsKitsPath"
        return
    }

    $latestSdk = Get-ChildItem $windowsKitsPath -Directory | Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } | Sort-Object Name -Descending | Select-Object -First 1
    if (-not $latestSdk) {
        Write-Warning "No Windows SDK version found in $windowsKitsPath"
        return
    }

    $ucrtLibPath = Join-Path $latestSdk.FullName "ucrt\$libArch"
    $umLibPath = Join-Path $latestSdk.FullName "um\$libArch"

    # Verify paths exist
    $allPathsExist = (Test-Path $msvcLibPath) -and (Test-Path $ucrtLibPath) -and (Test-Path $umLibPath)
    if (-not $allPathsExist) {
        Write-Warning "Some library paths not found. Native AOT may use wrong architecture."
        Write-Warning "  MSVC lib: $msvcLibPath (exists: $(Test-Path $msvcLibPath))"
        Write-Warning "  UCRT lib: $ucrtLibPath (exists: $(Test-Path $ucrtLibPath))"
        Write-Warning "  UM lib: $umLibPath (exists: $(Test-Path $umLibPath))"
        return
    }

    # Set LIB environment variable for the linker
    $env:LIB = "$msvcLibPath;$ucrtLibPath;$umLibPath"
    Write-Host "Native AOT environment configured for $TargetPlatform" -ForegroundColor DarkGray
    Write-Host "  LIB=$env:LIB" -ForegroundColor DarkGray
}

# Build function
function Invoke-Build {
    param(
        [string]$TargetPath,
        [string]$TargetName,
        [bool]$IsPublish = $false,
        [string]$RuntimeId = $null
    )

    $buildAction = if ($IsPublish) { 'publish' } else { 'build' }
    $actionName = if ($IsPublish) { 'Publishing' } else { 'Building' }
    
    Write-Host "`n========================================" -ForegroundColor Cyan
    Write-Host "${actionName}: $TargetName" -ForegroundColor Cyan
    Write-Host "Configuration: $Configuration" -ForegroundColor Cyan
    Write-Host "Platform: $Platform" -ForegroundColor Cyan
    if ($RuntimeId) {
        Write-Host "RuntimeIdentifier: $RuntimeId" -ForegroundColor Cyan
    }
    Write-Host "========================================`n" -ForegroundColor Cyan

    $buildArgs = @(
        $buildAction
        $TargetPath
        "-c", $Configuration
        "-p:Platform=$Platform"
    )

    if ($RuntimeId) {
        $buildArgs += "-r", $RuntimeId
    }

    if ($Force) {
        $buildArgs += "--no-incremental"
    }

    & $dotnetPath @buildArgs
    
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Build failed for $TargetName with exit code $LASTEXITCODE"
        exit $LASTEXITCODE
    }

    Write-Host "`n[OK] $TargetName build succeeded`n" -ForegroundColor Green
}

# Map Platform to RuntimeIdentifier for Native AOT
$runtimeIdMap = @{
    'x64'   = 'win-x64'
    'x86'   = 'win-x86'
    'ARM64' = 'win-arm64'
}

# Main build logic
try {
    $startTime = Get-Date

    # Force clean if requested
    if ($Force) {
        Invoke-Clean
    }

    $isPublish = $Publish.IsPresent
    $runtimeId = $runtimeIdMap[$Platform]

    if ($Project -eq 'all') {
        if ($isPublish) {
            Write-Host "`n========================================" -ForegroundColor Cyan
            Write-Host "Publishing ALL projects (client and server)" -ForegroundColor Cyan
            Write-Host "========================================`n" -ForegroundColor Cyan
        }
        
        # Build solution (all projects except loadlibrary)
        # Exclude loadlibrary from solution build since it requires publish
        $excludeLoadlibrary = Join-Path $PSScriptRoot $projectMap['loadlibrary']
        
        # Build other projects first
        foreach ($proj in @('protocol', 'common', 'inprocserver', 'localserver', 'server')) {
            $projPath = Join-Path $PSScriptRoot $projectMap[$proj]
            Invoke-Build -TargetPath $projPath -TargetName $proj -IsPublish $isPublish
        }
        
        # Always publish loadlibrary project for Native AOT
        Write-Host "`n>>> Native AOT: Publishing loadlibrary project..." -ForegroundColor Yellow
        Set-NativeAotEnvironment -TargetPlatform $Platform
        $loadlibraryPath = Join-Path $PSScriptRoot $projectMap['loadlibrary']
        Invoke-Build -TargetPath $loadlibraryPath -TargetName "loadlibrary (Native AOT)" -IsPublish $true -RuntimeId $runtimeId
    }
    elseif ($Project -eq 'loadlibrary') {
        # loadlibrary always requires publish for Native AOT with explicit RuntimeIdentifier
        $projectPath = Join-Path $PSScriptRoot $projectMap[$Project]
        if (-not (Test-Path $projectPath)) {
            Write-Error "Project file not found: $projectPath"
            exit 1
        }
        Write-Host ">>> Native AOT project - using publish instead of build" -ForegroundColor Yellow
        Set-NativeAotEnvironment -TargetPlatform $Platform
        Invoke-Build -TargetPath $projectPath -TargetName $Project -IsPublish $true -RuntimeId $runtimeId
    }
    else {
        # Build specific project
        $projectPath = Join-Path $PSScriptRoot $projectMap[$Project]
        if (-not (Test-Path $projectPath)) {
            Write-Error "Project file not found: $projectPath"
            exit 1
        }
        Invoke-Build -TargetPath $projectPath -TargetName $Project -IsPublish $isPublish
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
    $localserverExe = "$outputBase\rdp-plugin-client-localserver-csharp.exe"
    if (Test-Path (Join-Path $PSScriptRoot $localserverExe)) {
        Write-Host "   $localserverExe /register" -ForegroundColor White
        Write-Host "   (Per-user registration, no admin required)" -ForegroundColor Gray
        Write-Host "   For machine-wide: $localserverExe /register /machine" -ForegroundColor Gray
        Write-Host "   To unregister: $localserverExe /unregister" -ForegroundColor Gray
    }
    
    Write-Host "`n2. InprocServer (In-process DLL with COM host):" -ForegroundColor White
    $inprocComhost = "$outputBase\rdp-plugin-client-inprocserver-csharp.comhost.dll"
    if (Test-Path (Join-Path $PSScriptRoot $inprocComhost)) {
        Write-Host "   regsvr32 $inprocComhost" -ForegroundColor White
        Write-Host "   (Requires admin for HKLM registration)" -ForegroundColor Gray
        Write-Host "   To unregister: regsvr32 /u $inprocComhost" -ForegroundColor Gray
        Write-Host "   Note: Requires both rdp-plugin-client-inprocserver-csharp.dll and .comhost.dll" -ForegroundColor Gray
    }
    
    Write-Host "`n3. LoadLibrary (Native AOT DLL, alternative to InprocServer):" -ForegroundColor White
    $loadlibraryDllPath = "$outputBase\native\rdp-plugin-client-loadlibrary-csharp.dll"
    if (Test-Path (Join-Path $PSScriptRoot $loadlibraryDllPath)) {
        Write-Host "   regsvr32 $loadlibraryDllPath" -ForegroundColor White
        Write-Host "   (Requires admin for HKLM registration)" -ForegroundColor Gray
        Write-Host "   To unregister: regsvr32 /u $loadlibraryDllPath" -ForegroundColor Gray
    }
    
    Write-Host "`n[SERVER] Copy to RDP server machine:" -ForegroundColor Yellow
    $serverExe = "$outputBase\rdp-plugin-server-csharp.exe"
    if (Test-Path (Join-Path $PSScriptRoot $serverExe)) {
        Write-Host "  $serverExe" -ForegroundColor White
        Write-Host "  (Run inside RDP session)" -ForegroundColor Gray
    }
}
catch {
    Write-Error "Build failed: $_"
    exit 1
}
