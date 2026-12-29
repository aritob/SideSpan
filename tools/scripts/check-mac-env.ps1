<#
.SYNOPSIS
  Check Mac build node toolchain status over SSH and save a snapshot log.
#>
[CmdletBinding()]
param(
    [string]$RemoteHost = 'mac'
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$logDir = Join-Path $repoRoot '.local\logs\mac-remote'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$logFile = Join-Path $logDir ("env-check-{0}.log" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))

$cmd = @'
export PATH=/usr/local/bin:/opt/homebrew/bin:$PATH
echo "=== OS ==="
sw_vers
uname -m
echo "=== Developer Dir ==="
xcode-select -p 2>&1 || true
xcodebuild -version 2>&1 || true
echo "=== Toolchain ==="
for t in git swift clang cmake ninja pkg-config brew openssl; do
  if command -v "$t" >/dev/null 2>&1; then
    echo "$t: $(command -v "$t")"
  else
    echo "$t: MISSING"
  fi
done
git --version 2>&1 || true
swift --version 2>&1 | head -n 2 || true
cmake --version 2>&1 | head -n 1 || true
echo "=== Hardware ==="
sysctl -n machdep.cpu.brand_string hw.ncpu hw.memsize
df -h / | tail -n 1
echo "=== Direct Ethernet ==="
networksetup -getinfo AX88179B 2>&1 || true
ifconfig en7 2>&1 || true
'@

ssh -o ConnectTimeout=8 -o BatchMode=yes $RemoteHost $cmd | Tee-Object -FilePath $logFile
exit $LASTEXITCODE
