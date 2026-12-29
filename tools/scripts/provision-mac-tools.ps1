<#
.SYNOPSIS
  Upload offline Mac build tools (CMake universal tarball + OpenSSL 3.x LTS source tarball)
  from Windows tmp/ cache to ~/sidespan-tools/ on the Mac build node over direct Ethernet SSH.
#>
[CmdletBinding()]
param(
    [string]$RemoteHost = 'mac',
    [string]$RemoteToolsRoot = '$HOME/sidespan-tools',
    [string]$CmakeTar = 'cmake-3.31.6-macos-universal.tar.gz',
    [string]$OpenSslTar = 'openssl-3.5.10.tar.gz'
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$tmpDir = Join-Path $repoRoot '.local\tmp'
$localCmake = Join-Path $tmpDir $CmakeTar
$localOssl = Join-Path $tmpDir $OpenSslTar

if (-not (Test-Path $localCmake)) { throw "Missing $localCmake" }
if (-not (Test-Path $localOssl)) { throw "Missing $localOssl" }

Write-Host "Preparing remote directories on $RemoteHost..."
ssh -o ConnectTimeout=8 -o BatchMode=yes $RemoteHost "mkdir -p ~/sidespan-tools/cmake ~/sidespan-tools/src ~/sidespan-deps/build ~/sidespan-deps/macos-x86_64"
if ($LASTEXITCODE -ne 0) { throw "SSH mkdir failed ($LASTEXITCODE)" }

Write-Host "Uploading $CmakeTar..."
scp -o ConnectTimeout=15 -q $localCmake "$RemoteHost`:~/sidespan-tools/src/$CmakeTar"
if ($LASTEXITCODE -ne 0) { throw "scp cmake failed ($LASTEXITCODE)" }

Write-Host "Uploading $OpenSslTar..."
scp -o ConnectTimeout=15 -q $localOssl "$RemoteHost`:~/sidespan-tools/src/$OpenSslTar"
if ($LASTEXITCODE -ne 0) { throw "scp openssl failed ($LASTEXITCODE)" }

$installCmd = @"
set -e
rm -rf ~/sidespan-tools/cmake/*
tar -xzf ~/sidespan-tools/src/$CmakeTar -C ~/sidespan-tools/cmake --strip-components=1
~/sidespan-tools/cmake/CMake.app/Contents/bin/cmake --version
ls -lh ~/sidespan-tools/src/
"@ -replace "`r`n", "`n"

$installCmd = ($installCmd -replace "`r", "") + "`n"
Write-Host "Extracting CMake on $RemoteHost and verifying..."
$installCmd | ssh -o ConnectTimeout=15 -o BatchMode=yes $RemoteHost "tr -d '\r' | bash -s"
if ($LASTEXITCODE -ne 0) { throw "Remote CMake extraction/verify failed ($LASTEXITCODE)" }
Write-Host "Offline Mac toolchain provisioned successfully!"
