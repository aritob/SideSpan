param(
    [string]$RemoteHost = "mac",
    [string]$RemoteRoot = "~/sidespan-build"
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$Version = (Get-Content (Join-Path $RepoRoot "VERSION") -Raw).Trim()
$DistDir = Join-Path $RepoRoot "dist"
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

Write-Host "=== Syncing macOS release inputs to ${RemoteHost}:${RemoteRoot} (v$Version) ==="
ssh $RemoteHost "mkdir -p $RemoteRoot/src $RemoteRoot/tools/packaging/macos $RemoteRoot/dist"
if ($LASTEXITCODE -ne 0) { throw "SSH mkdir failed" }

# Sync root metadata files
scp (Join-Path $RepoRoot "VERSION") (Join-Path $RepoRoot "LICENSE") (Join-Path $RepoRoot "THIRD_PARTY_NOTICES.md") "${RemoteHost}:${RemoteRoot}/"
if ($LASTEXITCODE -ne 0) { throw "SCP root metadata failed" }

# Sync src/macos and tools/packaging/macos via tar-over-ssh (fast & preserves clean tree)
$tmpTar = Join-Path $RepoRoot ".local\tmp\mac-rel-sync.tar"
New-Item -ItemType Directory -Force -Path (Split-Path $tmpTar -Parent) | Out-Null

foreach ($folder in @("src/macos", "tools/packaging/macos")) {
    if (Test-Path $tmpTar) { Remove-Item $tmpTar -Force }
    Push-Location $RepoRoot
    try {
        tar --exclude=".build" --exclude="build" --exclude=".DS_Store" -cf $tmpTar $folder
        if ($LASTEXITCODE -ne 0) { throw "tar failed for $folder" }
    } finally { Pop-Location }
    scp $tmpTar "${RemoteHost}:${RemoteRoot}/_sync.tar"
    if ($LASTEXITCODE -ne 0) { throw "scp failed for $folder" }
    $parentRel = ($folder -replace '/[^/]+$', '')
    ssh $RemoteHost "rm -rf $RemoteRoot/$folder && mkdir -p $RemoteRoot/$parentRel && tar -xf $RemoteRoot/_sync.tar -C $RemoteRoot && rm -f $RemoteRoot/_sync.tar"
    if ($LASTEXITCODE -ne 0) { throw "remote extract failed for $folder" }
}
Remove-Item $tmpTar -Force -ErrorAction SilentlyContinue

Write-Host "=== Building release DMG on $RemoteHost ==="
ssh $RemoteHost "cd $RemoteRoot && bash ./tools/packaging/macos/build-dmg.sh"
if ($LASTEXITCODE -ne 0) { throw "Remote build-dmg.sh failed ($LASTEXITCODE)" }

$DmgName = "SideSpan-$Version-x86_64.dmg"
$LocalDmg = Join-Path $DistDir $DmgName
if (Test-Path $LocalDmg) { Remove-Item $LocalDmg -Force }

$RemoteHashLine = ssh $RemoteHost "shasum -a 256 $RemoteRoot/dist/$DmgName"
if ($LASTEXITCODE -ne 0) { throw "Remote shasum failed" }
$RemoteHash = ($RemoteHashLine -split '\s+')[0].Trim().ToLowerInvariant()

scp "${RemoteHost}:${RemoteRoot}/dist/${DmgName}" $LocalDmg
if ($LASTEXITCODE -ne 0) { throw "SCP download DMG failed" }

$LocalHash = (Get-FileHash $LocalDmg -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "Remote SHA256: $RemoteHash"
Write-Host "Local  SHA256: $LocalHash"
if ($RemoteHash -ne $LocalHash) {
    throw "DMG SHA-256 mismatch between Mac and Windows!"
}

# Update dist\SHA256SUMS.txt cleanly (C4: keep ONLY current version artifacts, never merge stale versions)
$SumsPath = Join-Path $DistDir "SHA256SUMS.txt"
$Existing = @{}
if (Test-Path $SumsPath) {
    Get-Content $SumsPath | ForEach-Object {
        if ($_ -match '^([0-9A-Fa-f]{64})\s+(.+)$') {
            $entryName = $matches[2].Trim()
            if ($entryName -like "*$Version*") {
                $Existing[$entryName] = $matches[1].ToLowerInvariant()
            }
        }
    }
}
$Existing[$DmgName] = $LocalHash
$Lines = $Existing.Keys | Sort-Object | ForEach-Object { "$($Existing[$_])  $_" }
[System.IO.File]::WriteAllLines($SumsPath, $Lines, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "=== Downloaded & verified: $LocalDmg ($('{0:N2}' -f ((Get-Item $LocalDmg).Length / 1MB)) MB) ==="
Get-Content $SumsPath
