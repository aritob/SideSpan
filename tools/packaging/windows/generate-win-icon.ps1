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
if ([string]::IsNullOrWhiteSpace($OutPreviewPng)) { $OutPreviewPng = Join-Path $RepoRoot "docs\020-v1.2.0-连接会话网卡同步与状态一致性加固\附件\win-icon-preview.png" }

foreach ($p in @($OutIco, $OutTitlebarPng, $OutPreviewPng)) {
    $dir = Split-Path $p -Parent
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
}

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

public static class SideSpanR1
{
static GraphicsPath AppleContinuousRect(RectangleF rect, float r)
{
    float k0 = 1.528665f * r, k1 = 1.088493f * r, k2 = 0.868407f * r;
    float k3 = 0.631494f * r, k4 = 0.074911f * r;
    float k5 = 0.372824f * r, k6 = 0.169060f * r;
    PointF[] corner = {
        new PointF(0,k0), new PointF(0,k1), new PointF(0,k2), new PointF(k4,k3),
        new PointF(k6,k5), new PointF(k5,k6), new PointF(k3,k4),
        new PointF(k2,0), new PointF(k1,0), new PointF(k0,0)
    };
    GraphicsPath path = new GraphicsPath();
    // 顺时针拼合四角（左上 → 右上 → 右下 → 左下），AddBeziers 自动用直线连接相邻角
    for (int i = 0; i < 4; i++)
    {
        bool right = i == 1 || i == 2;
        bool bottom = i >= 2;
        PointF[] pts = new PointF[corner.Length];
        for (int j = 0; j < pts.Length; j++)
        {
            PointF p = corner[right != bottom ? corner.Length - 1 - j : j];
            pts[j] = new PointF(right ? rect.Right - p.X : rect.Left + p.X,
                bottom ? rect.Bottom - p.Y : rect.Top + p.Y);
        }
        path.AddBeziers(pts);
    }
    path.CloseFigure();
    return path;
}

    static GraphicsPath Panel(double[,] p)
    {
        var path = new GraphicsPath();
        for (int i=0; i<5; ++i)
        {
            int a=(i+4)%5, b=(i+1)%5;
            double x=p[i,0], y=p[i,1], r=p[i,2];
            double u=Math.Atan2(p[a,1]-y, p[a,0]-x);
            double v=Math.Atan2(p[b,1]-y, p[b,0]-x);
            double angle=Math.Atan2(Math.Sin(v-u), Math.Cos(v-u));
            double d=r/Math.Sin(Math.Abs(angle)/2);
            double cx=x+d*Math.Cos(u+angle/2), cy=y+d*Math.Sin(u+angle/2);
            double start=u-Math.Sign(angle)*Math.PI/2;
            double sweep=angle-Math.Sign(angle)*Math.PI;
            path.AddArc((float)(cx-r),(float)(cy-r),(float)(2*r),(float)(2*r),
                        (float)(start*180/Math.PI),(float)(sweep*180/Math.PI));
        }
        path.CloseFigure();
        return path;
    }

    public static Bitmap Render(int size)
    {
        int n=4*size;
        double s=40*Math.Sqrt(102*102+190*190)/190;
        var image=new Bitmap(size,size,PixelFormat.Format32bppArgb);
        using(var hi=new Bitmap(n,n,PixelFormat.Format32bppPArgb))
        {
            // Compensate the bicubic fringe at the clipped master boundary only.
            float bleed = size == 1024 ? 0.125f : 0f;
            using(var g=Graphics.FromImage(hi))
            using(var tile=AppleContinuousRect(new RectangleF(100-bleed,100-bleed,824+2*bleed,824+2*bleed),185.4f))
            using(var blue=new LinearGradientBrush(new Point(0,100),new Point(0,924),Color.FromArgb(26,140,255),Color.FromArgb(0,102,204)))
            using(var ice=new SolidBrush(Color.FromArgb(117,255,255,255)))
            using(var left=Panel(new double[,]{{196,322,72},{472,322,34},{574,512,34},{472,702,34},{196,702,72}}))
            using(var right=Panel(new double[,]{{472+s,322,24},{828,322,72},{828,702,72},{472+s,702,24},{574+s,512,74}}))
            {
                g.SmoothingMode=SmoothingMode.AntiAlias;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                g.ScaleTransform(n/1024f,n/1024f);
                blue.WrapMode=WrapMode.TileFlipXY;
                g.FillPath(blue,tile);
                g.FillPath(Brushes.White,left);
                g.FillPath(ice,right);
            }
            using(var g=Graphics.FromImage(image))
            using(var attr=new ImageAttributes())
            {
                attr.SetWrapMode(WrapMode.TileFlipXY);
                g.PixelOffsetMode=PixelOffsetMode.Half;
                g.InterpolationMode=InterpolationMode.HighQualityBicubic;
                g.CompositingMode=CompositingMode.SourceCopy;
                if(size==1024) g.SetClip(new Rectangle(100,100,824,824));
                g.DrawImage(hi,new Rectangle(0,0,size,size),0,0,n,n,GraphicsUnit.Pixel,attr);
            }
        }
        return image;
    }
}
'@

function Render-FlatIconBitmap([int]$size) {
    return [SideSpanR1]::Render($size)
}

$large = Render-FlatIconBitmap 1024
$large.Save((Join-Path (Split-Path $OutPreviewPng) 'win-icon-1024.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$large.Dispose()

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
    $bmp = Render-FlatIconBitmap $sz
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
$tbBmp = Render-FlatIconBitmap 64
$tbBmp.Save($OutTitlebarPng, [System.Drawing.Imaging.ImageFormat]::Png)
$tbBmp.Dispose()

# 3. Preview sheet (256 / 64 / 32 / 16 px on both Dark & Light backgrounds)
$pw = 1040; $ph = 760
$rowH = $ph / 2
$prev = New-Object System.Drawing.Bitmap($pw, $ph, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$pg = [System.Drawing.Graphics]::FromImage($prev)
$pg.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$pg.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::ClearTypeGridFit

$lightBg = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0xFF, 0xFF, 0xFF))
$darkBg = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0x1E, 0x1E, 0x1E))
$pg.FillRectangle($lightBg, 0, 0, $pw, $rowH)
$pg.FillRectangle($darkBg, 0, $rowH, $pw, $rowH)
$lightBg.Dispose(); $darkBg.Dispose()

$fontTitle = New-Object System.Drawing.Font("Segoe UI", 13, [System.Drawing.FontStyle]::Bold)
$fontLbl = New-Object System.Drawing.Font("Segoe UI", 10, [System.Drawing.FontStyle]::Regular)
$txtDark = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0x1A, 0x1A, 0x1A))
$txtLight = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0xFF, 0xFF, 0xFF))

$pg.DrawString("SideSpan R1 — Light Background", $fontTitle, $txtDark, 32, 20)
$pg.DrawString("SideSpan R1 — Dark Background", $fontTitle, $txtLight, 32, $rowH + 20)

$slots = @()
$x = 42
foreach ($size in @(256,128,64,48,32,24,16)) {
    $slots += @{ Sz = $size; X = $x }
    $x += $size + 63
}
foreach ($row in 0..1) {
    $baseY = if ($row -eq 0) { 0 } else { $rowH }
    $brush = if ($row -eq 0) { $txtDark } else { $txtLight }
    foreach ($sl in $slots) {
        $sz = $sl.Sz
        $bmp = Render-FlatIconBitmap $sz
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
