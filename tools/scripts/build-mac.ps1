<#
.SYNOPSIS
  Sync sources to Mac and execute a remote build command (swift build / cmake / xcodebuild), saving the log locally.
#>
[CmdletBinding()]
param(
    [string]$RemoteHost = 'mac',
    [string]$RemoteRoot = '~/sidespan-build',
    [ValidateSet('macos', 'third_party', 'custom')]
    [string]$Target = 'macos',
    [string]$BuildCommand = '',
    [switch]$SkipSync
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$logDir = Join-Path $repoRoot '.local\logs\mac-remote'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logFile = Join-Path $logDir "build-$Target-$timestamp.log"

if (-not $SkipSync) {
    $syncTargets = switch ($Target) {
        'macos'       { @('src/macos', 'third_party') }
        'third_party' { @('third_party') }
        'custom'      { @('src/macos', 'third_party') }
    }
    & (Join-Path $PSScriptRoot 'sync-to-mac.ps1') -RemoteHost $RemoteHost -RemoteRoot $RemoteRoot -Targets $syncTargets
}

if ([string]::IsNullOrWhiteSpace($BuildCommand)) {
    $BuildCommand = switch ($Target) {
        'macos'       { "cd $RemoteRoot/src/macos && bash ./build-app.sh release" }
        'third_party' { "cd $RemoteRoot/third_party && ./build-macos.sh" }
        'custom'      { throw "Provide -BuildCommand when -Target is custom" }
    }
}

Write-Host "Running on $RemoteHost`: $BuildCommand"
Write-Host "Logging to $logFile"

$wrapped = "export PATH=`$HOME/sidespan-tools/cmake/CMake.app/Contents/bin:/usr/local/bin:/opt/homebrew/bin:`$PATH; set -o pipefail; { $BuildCommand; } 2>&1"
ssh -o ConnectTimeout=10 -o BatchMode=yes $RemoteHost $wrapped | Tee-Object -FilePath $logFile
$exitCode = $LASTEXITCODE
Write-Host "Remote build exited with code $exitCode. Log: $logFile"
exit $exitCode
