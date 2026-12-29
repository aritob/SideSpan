param(
    [string]$OutIco = "",
    [string]$OutTitlebarPng = "",
    [string]$OutPreviewPng = ""
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path
if ([string]::IsNullOrWhiteSpace($OutIco)) { $OutIco = Join-Path $RepoRoot "src\windows\SideSpan.Host\Assets\SideSpan.ico" }
if ([string]::IsNullOrWhiteSpace($OutTitlebarPng)) { $OutTitlebarPng = Join-Path $RepoRoot "src\windows\SideSpan.Host\Assets\SideSpan-titlebar.png" }
if ([string]::IsNullOrWhiteSpace($OutPreviewPng)) { $OutPreviewPng = Join-Path $RepoRoot "docs\013-扁平化图标与Windows端WinUI3原生界面重构\附件\icon-preview.png" }

foreach ($p in @($OutIco, $OutTitlebarPng, $OutPreviewPng)) {
    $dir = Split-Path $p -Parent
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
}

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2.0
    if ($d -gt $w) { $d = $w }
    if ($d -gt $h) { $d = $h }
    if ($d -le 0) {
        $gp.AddRectangle([System.Drawing.RectangleF]::new($x, $y, $w, $h))
    } else {
        $gp.AddArc($x, $y, $d, $d, 180, 90)
        $gp.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
        $gp.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
        $gp.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
        $gp.CloseFigure()
    }
    return $gp
}

function Render-FlatIconBitmap([int]$size, [bool]$tightSmall) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = $size / 1024.0
    # Tighter margins at <=32px maximize legibility in taskbar/tray/titlebar
    $bgPad = if ($tightSmall -and $size -le 32) { 16.0 * $s } else { 64.0 * $s }
    $bgW = $size - 2.0 * $bgPad
    $bgR = if ($tightSmall -and $size -le 32) { 180.0 * $s } else { 200.0 * $s }

    $blue = [System.Drawing.Color]::FromArgb(255, 0x00, 0x78, 0xD4)
    $white = [System.Drawing.Color]::FromArgb(255, 0xFF, 0xFF, 0xFF)
    $whiteSoft = [System.Drawing.Color]::FromArgb(62, 0xFF, 0xFF, 0xFF)

    $bgBrush = New-Object System.Drawing.SolidBrush($blue)
    $bgPath = New-RoundedRectPath $bgPad $bgPad $bgW $bgW $bgR
    $g.FillPath($bgBrush, $bgPath)
    $bgPath.Dispose(); $bgBrush.Dispose()

    $scaleSym = if ($tightSmall -and $size -le 32) { 1.12 } else { 1.0 }
    $cx = $size / 2.0
    $cy = $size / 2.0

    $sw = [Math]::Max($(if ($size -le 24) { 1.4 } else { 2.0 }), 54.0 * $s * $scaleSym)
    $scrW = 308.0 * $s * $scaleSym
    $scrH = 368.0 * $s * $scaleSym
    $scrGap = 56.0 * $s * $scaleSym
    $scrR = 44.0 * $s * $scaleSym

    $lx = $cx - $scrGap / 2.0 - $scrW
    $rx = $cx + $scrGap / 2.0
    $sy = $cy - $scrH / 2.0

    $pen = New-Object System.Drawing.Pen($white, $sw)
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    $lPath = New-RoundedRectPath $lx $sy $scrW $scrH $scrR
    $g.DrawPath($pen, $lPath)
    $lPath.Dispose()

    $rBrush = New-Object System.Drawing.SolidBrush($whiteSoft)
    $rPath = New-RoundedRectPath $rx $sy $scrW $scrH $scrR
    $g.FillPath($rBrush, $rPath)
    $g.DrawPath($pen, $rPath)
    $rPath.Dispose(); $rBrush.Dispose()
    $pen.Dispose()

    # Flat bridge connecting both screens
    $brW = 280.0 * $s * $scaleSym
    $brH = [Math]::Max($(if ($size -le 24) { 1.8 } else { 2.5 }), 74.0 * $s * $scaleSym)
    $brX = $cx - $brW / 2.0
    $brY = $cy - $brH / 2.0
    $wBrush = New-Object System.Drawing.SolidBrush($white)
    $brPath = New-RoundedRectPath $brX $brY $brW $brH ($brH / 2.0)
    $g.FillPath($wBrush, $brPath)
    $brPath.Dispose(); $wBrush.Dispose()

    $g.Dispose()
    return $bmp
}

function Convert-BitmapToPngBytes([System.Drawing.Bitmap]$bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()
    $ms.Dispose()
    return ,$bytes
}

# 1. Multi-frame ICO (PNG-encoded frames per modern Windows Vista+/Win11 spec)
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$frames = @()
foreach ($sz in $sizes) {
    $bmp = Render-FlatIconBitmap $sz $true
    $png = Convert-BitmapToPngBytes $bmp
    $frames += [PSCustomObject]@{ Size = $sz; Bytes = $png }
    $bmp.Dispose()
}

$fs = [System.IO.File]::Create($OutIco)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([UInt16]0)             # reserved
$bw.Write([UInt16]1)             # icon type
$bw.Write([UInt16]$frames.Count) # image count

$offset = 6 + (16 * $frames.Count)
foreach ($f in $frames) {
    $dim = if ($f.Size -ge 256) { [byte]0 } else { [byte]$f.Size }
    $bw.Write($dim)
    $bw.Write($dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$f.Bytes.Length)
    $bw.Write([UInt32]$offset)
    $offset += $f.Bytes.Length
}
foreach ($f in $frames) { $bw.Write([byte[]]$f.Bytes) }
$bw.Dispose(); $fs.Dispose()

# 2. Crisp 64px titlebar PNG
$tbBmp = Render-FlatIconBitmap 64 $true
$tbBmp.Save($OutTitlebarPng, [System.Drawing.Imaging.ImageFormat]::Png)
$tbBmp.Dispose()

# 3. Preview sheet (256 / 64 / 32 / 16 px on both Dark & Light backgrounds)
$pw = 1040; $ph = 760
$rowH = $ph / 2
$prev = New-Object System.Drawing.Bitmap($pw, $ph, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$pg = [System.Drawing.Graphics]::FromImage($prev)
$pg.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$pg.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::ClearTypeGridFit

$lightBg = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0xF3, 0xF3, 0xF3))
$darkBg = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0x20, 0x20, 0x20))
$pg.FillRectangle($lightBg, 0, 0, $pw, $rowH)
$pg.FillRectangle($darkBg, 0, $rowH, $pw, $rowH)
$lightBg.Dispose(); $darkBg.Dispose()

$fontTitle = New-Object System.Drawing.Font("Segoe UI", 13, [System.Drawing.FontStyle]::Bold)
$fontLbl = New-Object System.Drawing.Font("Segoe UI", 10, [System.Drawing.FontStyle]::Regular)
$txtDark = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0x1A, 0x1A, 0x1A))
$txtLight = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0xF3, 0xF3, 0xF3))

$pg.DrawString("SideSpan Flat Icon (#0078D4) — Light Background", $fontTitle, $txtDark, 32, 20)
$pg.DrawString("SideSpan Flat Icon (#0078D4) — Dark Background", $fontTitle, $txtLight, 32, $rowH + 20)

$slots = @(
    @{ Sz = 256; X = 90 },
    @{ Sz = 64;  X = 480 },
    @{ Sz = 32;  X = 690 },
    @{ Sz = 16;  X = 870 }
)
foreach ($row in 0..1) {
    $baseY = if ($row -eq 0) { 0 } else { $rowH }
    $brush = if ($row -eq 0) { $txtDark } else { $txtLight }
    foreach ($sl in $slots) {
        $sz = $sl.Sz
        $bmp = Render-FlatIconBitmap $sz $true
        $y = $baseY + 190 - ($sz / 2)
        $pg.DrawImage($bmp, [int]$sl.X, [int]$y, [int]$sz, [int]$sz)
        $bmp.Dispose()
        $pg.DrawString("${sz}px", $fontLbl, $brush, [float]($sl.X + ($sz / 2) - 18), [float]($baseY + 332))
    }
}
$txtDark.Dispose(); $txtLight.Dispose(); $fontTitle.Dispose(); $fontLbl.Dispose(); $pg.Dispose()
$prev.Save($OutPreviewPng, [System.Drawing.Imaging.ImageFormat]::Png)
$prev.Dispose()

Write-Host "Generated ICO: $OutIco ($((Get-Item $OutIco).Length) bytes)"
Write-Host "Generated PNG: $OutTitlebarPng"
Write-Host "Generated Preview: $OutPreviewPng"
