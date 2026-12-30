param(
    [string]$SunshineSourceDir = "$env:LOCALAPPDATA\Programs\Sunshine",
    [string]$IsccPath = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    [string]$RepoUrl = "",
    [switch]$SkipTests,
    [switch]$DeployLocal
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path
$VersionFile = Join-Path $RepoRoot "VERSION"
if (-not (Test-Path $VersionFile)) { throw "VERSION file not found: $VersionFile" }
$Version = (Get-Content $VersionFile -Raw).Trim()
if ([string]::IsNullOrWhiteSpace($Version)) { throw "VERSION file is empty." }

$StagingDir = Join-Path $RepoRoot ".local\tmp\staging-win"
$DistDir = Join-Path $RepoRoot "dist"
$SlnPath = Join-Path $RepoRoot "src\windows\SideSpan.sln"
$HostProj = Join-Path $RepoRoot "src\windows\SideSpan.Host\SideSpan.Host.csproj"
$IssPath = Join-Path $PSScriptRoot "SideSpan.iss"

Write-Host "=== SideSpan Windows Release Build v$Version ==="
Write-Host "RepoRoot    : $RepoRoot"
Write-Host "SunshineSrc : $SunshineSourceDir"
Write-Host "ISCC        : $IsccPath"

if (-not $SkipTests) {
    Write-Host "=== 1. Running unit tests (Release) ==="
    dotnet test $SlnPath -c Release --no-restore -m:1 -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed ($LASTEXITCODE)" }
}

Write-Host "=== 2. Publishing self-contained SideSpan.Host into runtime\host\ (win-x64, zero PDB) ==="
if (Test-Path $StagingDir) { Remove-Item $StagingDir -Recurse -Force }
$HostOutDir = Join-Path $StagingDir "runtime\host"
New-Item -ItemType Directory -Force -Path $HostOutDir | Out-Null
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

dotnet publish $HostProj -c Release -r win-x64 --self-contained true -o $HostOutDir -m:1 -p:UseSharedCompilation=false -p:DebugType=none -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# Prune redundant satellite locale folders (keep only en/en-US/zh-CN/zh-Hans/zh-Hant/zh-TW)
$KeepLocales = @("en", "en-US", "zh-CN", "zh-Hans", "zh-Hant", "zh-TW")
$PrunedCount = 0
Get-ChildItem -Path $HostOutDir -Directory | Where-Object {
    $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]{2,8})*$' -and ($KeepLocales -notcontains $_.Name)
} | ForEach-Object {
    Remove-Item $_.FullName -Recurse -Force
    $PrunedCount++
}
Write-Host "Pruned $PrunedCount redundant satellite locale folders from runtime\host\."

# Verify PE version of host binary
$HostExe = Join-Path $HostOutDir "SideSpan.Host.exe"
$vi = (Get-Item $HostExe).VersionInfo
Write-Host "Host PE FileVersion=$($vi.FileVersion) ProductVersion=$($vi.ProductVersion)"
if ($vi.FileVersion -ne "$Version.0" -or -not ($vi.ProductVersion.StartsWith($Version))) {
    throw "PE version mismatch! Expected $Version.0 / $Version, got $($vi.FileVersion) / $($vi.ProductVersion)"
}

Write-Host "=== 2b. Compiling minimalist root launcher SideSpan.exe (C1 dynamic version) ==="
$CscPath = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $CscPath)) { throw "csc.exe not found at: $CscPath" }
$LauncherSrc = Join-Path $PSScriptRoot "Launcher.cs"
$LauncherManifestSrc = Join-Path $PSScriptRoot "launcher.manifest"
$LauncherIcon = Join-Path $RepoRoot "src\windows\SideSpan.Host\Assets\SideSpan.ico"
$LauncherExe = Join-Path $StagingDir "SideSpan.exe"

$GenDir = Join-Path $RepoRoot ".local\tmp\launcher-gen"
New-Item -ItemType Directory -Force -Path $GenDir | Out-Null
$LauncherVerFile = Join-Path $GenDir "LauncherVersion.g.cs"
$LauncherManifestGen = Join-Path $GenDir "launcher.manifest.g"
try {
    $verCode = @"
using System.Reflection;
[assembly: AssemblyVersion("$Version.0")]
[assembly: AssemblyFileVersion("$Version.0")]
"@
    [System.IO.File]::WriteAllText($LauncherVerFile, $verCode, (New-Object System.Text.UTF8Encoding($false)))

    $manifestText = [System.IO.File]::ReadAllText($LauncherManifestSrc, [System.Text.Encoding]::UTF8)
    $manifestText = $manifestText -replace 'assemblyIdentity version="[^"]+"', "assemblyIdentity version=`"$Version.0`""
    [System.IO.File]::WriteAllText($LauncherManifestGen, $manifestText, (New-Object System.Text.UTF8Encoding($false)))

    & $CscPath /nologo /debug- /target:winexe /platform:x64 /optimize+ "/win32icon:$LauncherIcon" "/win32manifest:$LauncherManifestGen" "/out:$LauncherExe" $LauncherSrc $LauncherVerFile
    if ($LASTEXITCODE -ne 0) { throw "csc.exe launcher compile failed ($LASTEXITCODE)" }
}
finally {
    if (Test-Path $GenDir) { Remove-Item $GenDir -Recurse -Force -ErrorAction SilentlyContinue }
}
Write-Host "Created launcher: $LauncherExe ($((Get-Item $LauncherExe).Length) B)"

Write-Host "=== 3. Copying strict whitelist runtime\sunshine\ and bundled runtime\mac\ ==="
$SunDest = Join-Path $StagingDir "runtime\sunshine"
New-Item -ItemType Directory -Force -Path $SunDest | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $SunDest "tools") | Out-Null

$WhitelistFiles = @(
    @{ Src = "sunshine.exe"; Dst = "sunshine.exe" },
    @{ Src = "zlib1.dll";    Dst = "zlib1.dll" },
    @{ Src = "tools\dxgi-info.exe";  Dst = "tools\dxgi-info.exe" },
    @{ Src = "tools\audio-info.exe"; Dst = "tools\audio-info.exe" }
)
foreach ($item in $WhitelistFiles) {
    $srcPath = Join-Path $SunshineSourceDir $item.Src
    if (-not (Test-Path $srcPath)) { throw "Required Sunshine runtime file missing: $srcPath" }
    Copy-Item -Path $srcPath -Destination (Join-Path $SunDest $item.Dst) -Force
}
$assetsSrc = Join-Path $SunshineSourceDir "assets"
if (-not (Test-Path $assetsSrc)) { throw "Required Sunshine assets folder missing: $assetsSrc" }
Copy-Item -Path $assetsSrc -Destination (Join-Path $SunDest "assets") -Recurse -Force

# Bundle latest macOS DMG under runtime\mac\ (fail loudly if missing)
$MacDmgSrc = Join-Path $DistDir "SideSpan-$Version-x86_64.dmg"
if (-not (Test-Path $MacDmgSrc)) {
    throw "Bundled Mac DMG missing: $MacDmgSrc. Build macOS DMG first via tools\scripts\build-mac-release.ps1."
}
$MacDestDir = Join-Path $StagingDir "runtime\mac"
New-Item -ItemType Directory -Force -Path $MacDestDir | Out-Null
Copy-Item -Path $MacDmgSrc -Destination (Join-Path $MacDestDir (Split-Path $MacDmgSrc -Leaf)) -Force
Write-Host "Bundled Mac DMG: runtime\mac\$(Split-Path $MacDmgSrc -Leaf) ($('{0:N2}' -f ((Get-Item $MacDmgSrc).Length / 1MB)) MB)"

# Copy EXACT 3 compliance texts to minimalist root (total root items = 5)
Copy-Item (Join-Path $RepoRoot "LICENSE") (Join-Path $StagingDir "LICENSE") -Force
Copy-Item (Join-Path $RepoRoot "THIRD_PARTY_NOTICES.md") (Join-Path $StagingDir "THIRD_PARTY_NOTICES.md") -Force
Copy-Item (Join-Path $PSScriptRoot "SUNSHINE_SOURCE_OFFER.txt") (Join-Path $StagingDir "SUNSHINE_SOURCE_OFFER.txt") -Force

$TopItems = (Get-ChildItem -Path $StagingDir | Sort-Object Name).Name
Write-Host ("Staging root items (" + $TopItems.Count + "): " + ($TopItems -join ", "))
if ($TopItems.Count -ne 5) {
    throw "Expected exactly 5 items at staging root, got $($TopItems.Count): $($TopItems -join ', ')"
}

Write-Host "=== 4. Running strict privacy/secret/PDB zero-residue scan (C2) ==="
$ForbiddenPatterns = @("*.pdb", "*.pem", "*.key", "*.pfx", "*.p12", "*.dpapi", "*.log", "sunshine_state.json", "sunshine_creds.json", "sunshine.conf")
$Violations = @()
foreach ($pat in $ForbiddenPatterns) {
    $hits = Get-ChildItem -Path $StagingDir -Recurse -File -Filter $pat -ErrorAction SilentlyContinue
    if ($hits) { $Violations += $hits.FullName }
}
$ConfigDirs = Get-ChildItem -Path $SunDest -Recurse -Directory -Filter "config" -ErrorAction SilentlyContinue
if ($ConfigDirs) { $Violations += $ConfigDirs.FullName }
if ($Violations.Count -gt 0) {
    Write-Error ("FORBIDDEN FILES DETECTED IN STAGING:`n" + ($Violations -join "`n"))
    exit 9
}

$PiiNeedles = @()
if (-not [string]::IsNullOrWhiteSpace($env:USERNAME)) { $PiiNeedles += $env:USERNAME }
$PiiNeedles += "Program Files\SideSpan"
$PiiNeedles += "C:\Users\"
$ScanBins = @(
    $LauncherExe,
    (Join-Path $HostOutDir "SideSpan.Host.dll"),
    (Join-Path $HostOutDir "SideSpan.Core.dll")
)
$PiiHits = @()
foreach ($bin in $ScanBins) {
    if (-not (Test-Path $bin)) { throw "Missing scan target binary: $bin" }
    $bytes = [System.IO.File]::ReadAllBytes($bin)
    $ascii = [System.Text.Encoding]::ASCII.GetString($bytes)
    $utf16 = [System.Text.Encoding]::Unicode.GetString($bytes)
    # Exclude public GitHub repository URLs before checking build-machine username
    $asciiClean = $ascii -replace 'github\.com/aritob/SideSpan', 'github.com/REPO/SideSpan' -replace 'repos/aritob/SideSpan', 'repos/REPO/SideSpan'
    $utf16Clean = $utf16 -replace 'github\.com/aritob/SideSpan', 'github.com/REPO/SideSpan' -replace 'repos/aritob/SideSpan', 'repos/REPO/SideSpan'
    foreach ($needle in $PiiNeedles) {
        if ($asciiClean.IndexOf($needle, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 -or
            $utf16Clean.IndexOf($needle, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            $PiiHits += "$(Split-Path $bin -Leaf) matched '$needle'"
        }
    }
}
if ($PiiHits.Count -gt 0) {
    Write-Error ("BUILD MACHINE PII LEAK DETECTED:`n" + ($PiiHits -join "`n"))
    exit 10
}
Write-Host "Privacy & whitelist scan PASSED (0 forbidden/PDB files, 0 config dirs, 0 PII path hits across $($ScanBins.Count) binaries)."

Write-Host "=== 5. Building portable zip ==="
$ZipPath = Join-Path $DistDir "SideSpan-Portable-$Version-win-x64.zip"
if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
Compress-Archive -Path (Join-Path $StagingDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal
Add-Type -AssemblyName System.IO.Compression.FileSystem
$z = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
try {
    $pdbInZip = @($z.Entries | Where-Object { $_.FullName -like '*.pdb' })
    if ($pdbInZip.Count -gt 0) {
        throw "PDB_COUNT in Portable ZIP is $($pdbInZip.Count) (expected 0)!"
    }
}
finally { $z.Dispose() }
Write-Host "Created: $ZipPath ($('{0:N2}' -f ((Get-Item $ZipPath).Length / 1MB)) MB, PDB_COUNT=0)"

Write-Host "=== 6. Compiling Inno Setup installer ==="
if (-not (Test-Path $IsccPath)) { throw "Inno Setup ISCC.exe not found at: $IsccPath" }
& $IsccPath "/DAppVersion=$Version" "/DAppUrl=$RepoUrl" "/DStagingDir=$StagingDir" "/DOutputDir=$DistDir" $IssPath
if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)" }

$SetupPath = Join-Path $DistDir "SideSpan-Setup-$Version-x64.exe"
if (-not (Test-Path $SetupPath)) { throw "Expected installer missing: $SetupPath" }
Write-Host "Created: $SetupPath ($('{0:N2}' -f ((Get-Item $SetupPath).Length / 1MB)) MB)"

Write-Host "=== 7. Regenerating clean dist\SHA256SUMS.txt for v$Version ONLY (C4) ==="
$SumsPath = Join-Path $DistDir "SHA256SUMS.txt"
$CurrentArtifacts = @($MacDmgSrc, $ZipPath, $SetupPath) | Sort-Object { Split-Path $_ -Leaf }
$Lines = @()
foreach ($file in $CurrentArtifacts) {
    if (-not (Test-Path $file)) { throw "Expected release artifact missing for SHA256SUMS: $file" }
    $name = Split-Path $file -Leaf
    $hash = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
    $Lines += "$hash  $name"
}
[System.IO.File]::WriteAllLines($SumsPath, $Lines, (New-Object System.Text.UTF8Encoding($false)))
Get-Content $SumsPath

if ($DeployLocal) {
    Write-Host "=== 8. Deploying local portable runtime into repo root ($RepoRoot) ==="
    Get-CimInstance Win32_Process -Filter "Name='SideSpan.exe' OR Name='SideSpan.Host.exe' OR Name='sunshine.exe'" |
        Where-Object { $_.ExecutablePath -and ($_.ExecutablePath.StartsWith($RepoRoot, [System.StringComparison]::OrdinalIgnoreCase)) -and ($_.ExecutablePath -notmatch '\\tmp\\') } |
        ForEach-Object {
            Write-Host "Stopping local PID=$($_.ProcessId) $($_.ExecutablePath)"
            Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
        }
    Start-Sleep -Milliseconds 400

    $LocalRuntime = Join-Path $RepoRoot "runtime"
    if (Test-Path $LocalRuntime) { Remove-Item $LocalRuntime -Recurse -Force }
    Copy-Item -Path (Join-Path $StagingDir "SideSpan.exe") -Destination (Join-Path $RepoRoot "SideSpan.exe") -Force
    Copy-Item -Path (Join-Path $StagingDir "runtime") -Destination $LocalRuntime -Recurse -Force
    Write-Host "Deployed: $(Join-Path $RepoRoot 'SideSpan.exe') + runtime\"
}

if (Test-Path $StagingDir) { Remove-Item $StagingDir -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host "=== Windows Release Build COMPLETE ==="
