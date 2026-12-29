<#
.SYNOPSIS
  Sync src/macos/ and third_party/ from Windows to the Mac build node over direct Ethernet SSH.
#>
[CmdletBinding()]
param(
    [string]$RemoteHost = 'mac',
    [string]$RemoteRoot = '~/sidespan-build',
    [string[]]$Targets = @('src/macos', 'third_party'),
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$logDir = Join-Path $repoRoot '.local\logs\mac-remote'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logFile = Join-Path $logDir "sync-$timestamp.log"

function Write-Log([string]$msg) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $msg
    Write-Host $line
    Add-Content -Path $logFile -Value $line -Encoding utf8
}

Write-Log "Syncing to $RemoteHost`:$RemoteRoot"
ssh -o ConnectTimeout=8 -o BatchMode=yes $RemoteHost "mkdir -p $RemoteRoot"
if ($LASTEXITCODE -ne 0) { throw "SSH mkdir failed ($LASTEXITCODE)" }

# Sync root VERSION single-source-of-truth file
$versionPath = Join-Path $repoRoot 'VERSION'
if (Test-Path $versionPath) {
    if ($DryRun) {
        Write-Log "DRYRUN would sync $versionPath -> $RemoteHost`:$RemoteRoot/VERSION"
    } else {
        scp -o ConnectTimeout=10 -q $versionPath "$RemoteHost`:$RemoteRoot/VERSION"
        if ($LASTEXITCODE -ne 0) { throw "scp VERSION failed ($LASTEXITCODE)" }
        Write-Log "Synced VERSION OK"
    }
}

foreach ($rel in $Targets) {
    $localPath = Join-Path $repoRoot $rel
    if (-not (Test-Path $localPath)) {
        Write-Log "SKIP missing target: $rel"
        continue
    }

    $remoteTarName = ($rel -replace '[\\/]', '_') + ".tar"
    $localTar = Join-Path $env:TEMP "sidespan-$remoteTarName"
    if (Test-Path $localTar) { Remove-Item $localTar -Force }

    # Pack with tar (Windows built-in bsdtar), excluding build artifacts and secrets
    $parent = Split-Path -Parent $localPath
    $leaf = Split-Path -Leaf $localPath
    if (-not $parent) { $parent = $repoRoot }

    if ($DryRun) {
        Write-Log "DRYRUN would sync $localPath -> $RemoteHost`:$RemoteRoot/$rel"
        continue
    }

    Write-Log "Packing $rel..."
    tar -cf $localTar `
        --exclude='.git' `
        --exclude='.build' `
        --exclude='build' `
        --exclude='DerivedData' `
        --exclude='.DS_Store' `
        --exclude='*.app' `
        --exclude='*.dmg' `
        --exclude='*prefs*.plist' `
        -C $parent $leaf
    if ($LASTEXITCODE -ne 0) { throw "tar pack failed for $rel ($LASTEXITCODE)" }

    $remoteParent = if ($rel -match '[\\/]') {
        "$RemoteRoot/" + (($rel -replace '\\', '/') -replace '/[^/]+$', '')
    } else {
        $RemoteRoot
    }

    Write-Log "Uploading $rel -> $remoteParent ..."
    scp -o ConnectTimeout=10 -q $localTar "$RemoteHost`:/tmp/$remoteTarName"
    if ($LASTEXITCODE -ne 0) { throw "scp failed for $rel ($LASTEXITCODE)" }

    $remoteLeafPath = "$RemoteRoot/" + ($rel -replace '\\', '/')
    # Avoid single-quoting '~' so zsh/bash expands $HOME properly
    $rpExpr = $remoteParent -replace '^~', '$HOME'
    $rlExpr = $remoteLeafPath -replace '^~', '$HOME'
    $extractCmd = "mkdir -p `"$rpExpr`" && rm -rf `"$rlExpr`" && tar -xf `"/tmp/$remoteTarName`" -C `"$rpExpr`" && rm -f `"/tmp/$remoteTarName`""
    ssh -o ConnectTimeout=10 -o BatchMode=yes $RemoteHost $extractCmd
    if ($LASTEXITCODE -ne 0) { throw "remote extract failed for $rel ($LASTEXITCODE)" }

    Remove-Item $localTar -Force
    Write-Log "Synced $rel OK"
}

Write-Log "Done. Log: $logFile"
