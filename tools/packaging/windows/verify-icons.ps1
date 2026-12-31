# Windows PowerShell 5.1. Supply the iconutil -c iconset output and the native
# Notes.app 1024 PNG captured via NSWorkspace on the test Mac.
param(
    [string]$InstallRoot = (Resolve-Path "$PSScriptRoot\..\..\..").Path,
    [string]$MacIconSet = "$PSScriptRoot\..\..\..\.local\deployed.iconset",
    [string]$NativeReference = "$PSScriptRoot\..\..\..\.local\notes020.png"
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..\..").Path
$archive = Join-Path (Get-ChildItem "$root\docs\020-*" -Directory).FullName '附件'
$icons = Join-Path $root 'src\windows\SideSpan.Host\Assets'
$repeat = Join-Path $root '.local\icon-check\windows'
& "$PSScriptRoot\generate-win-icon.ps1" -OutIco "$repeat\SideSpan.ico" -OutTitlebarPng "$repeat\SideSpan-titlebar.png" -OutPreviewPng "$repeat\win-icon-preview.png"
foreach ($name in 'SideSpan.ico','SideSpan-titlebar.png','win-icon-1024.png','win-icon-preview.png') {
    $base = if ($name.StartsWith('win-')) { $archive } else { $icons }
    $expected = (Get-FileHash -LiteralPath (Join-Path $base $name)).Hash
    if ($expected -ne (Get-FileHash -LiteralPath (Join-Path $repeat $name)).Hash) {
        throw "Non-deterministic icon $name"
    }
    Write-Output "$name SHA256=$expected"
}
Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing,System.Core -TypeDefinition @'
using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Runtime.InteropServices;
public static class IconCheck {
    [DllImport("kernel32", CharSet=CharSet.Unicode)]
    static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32")] static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32")] static extern IntPtr FindResource(IntPtr module, IntPtr id, IntPtr kind);
    [DllImport("kernel32")] static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32")] static extern IntPtr LockResource(IntPtr handle);
    [DllImport("kernel32")] static extern int SizeofResource(IntPtr module, IntPtr resource);
    delegate bool EnumName(IntPtr module, IntPtr kind, IntPtr name, IntPtr data);
    [DllImport("kernel32")] static extern bool EnumResourceNames(IntPtr module, IntPtr kind, EnumName callback, IntPtr data);

    static byte[] Read(IntPtr mod, IntPtr name, int kind) {
        IntPtr res=FindResource(mod,name,(IntPtr)kind);
        if(res==IntPtr.Zero) throw new InvalidDataException("Missing PE icon resource");
        var bytes=new byte[SizeofResource(mod,res)];
        Marshal.Copy(LockResource(LoadResource(mod,res)),bytes,0,bytes.Length);
        return bytes;
    }

    public static void CheckPE(string exe,string ico) {
        var file=File.ReadAllBytes(ico);
        IntPtr mod=LoadLibraryEx(exe,IntPtr.Zero,2);
        if(mod==IntPtr.Zero) throw new IOException(exe);
        try {
            byte[] group=null;
            EnumResourceNames(mod,(IntPtr)14,delegate(IntPtr m,IntPtr t,IntPtr n,IntPtr d){
                group=Read(m,n,14); return false;
            },IntPtr.Zero);
            if(group==null || BitConverter.ToUInt16(group,4)!=7 || !group.Take(6).SequenceEqual(file.Take(6)))
                throw new InvalidDataException("Expected 7 frames");
            for(int i=0;i<7;i++) {
                int g=6+i*14, f=6+i*16;
                int offset=BitConverter.ToInt32(file,f+12), count=BitConverter.ToInt32(file,f+8);
                int id=BitConverter.ToUInt16(group,g+12);
                if(!group.Skip(g).Take(12).SequenceEqual(file.Skip(f).Take(12)) ||
                   !Read(mod,(IntPtr)id,3).SequenceEqual(file.Skip(offset).Take(count)))
                    throw new InvalidDataException(exe+" frame "+i);
            }
            Console.WriteLine(Path.GetFileName(exe)+" RT_GROUP_ICON + 7/7 RT_ICON exact");
        } finally { FreeLibrary(mod); }
    }

    public static void Measure(string path,bool mac) {
        using(var bmp=new Bitmap(path)) {
            if(bmp.Width!=1024 || bmp.Height!=1024 || Image.GetPixelFormatSize(bmp.PixelFormat)!=32)
                throw new InvalidDataException("Expected 1024 RGBA");
            int l=1024,t=1024,r=0,b=0,leaks=0,d1=1024,d2=1024;
            for(int y=0;y<1024;y++) for(int x=0;x<1024;x++) {
                int a=bmp.GetPixel(x,y).A;
                if((x==0||x==1023)&&(y==0||y==1023)&&a!=0) throw new InvalidDataException("Corner");
                if(a>0 && (x<100||x>923||y<100||y>923)) leaks++;
                if(a<240) continue;
                l=Math.Min(l,x);t=Math.Min(t,y);r=Math.Max(r,x);b=Math.Max(b,y);
                if(x==y) d1=Math.Min(d1,y-100);
                if(x+y==1023) d2=Math.Min(d2,y-100);
            }
            // Verify both panels and the 40 px concentric cut, independent of the outer mask.
            int left=0,right=0;
            for(int x=196;x<828;x++) {
                int red=bmp.GetPixel(x,512).R;
                if(red>=134) left=x;
                if(red>=70 && red<180 && x>580 && right==0) right=x;
            }
            int gap=right-left-1;
            if(Math.Abs(gap-40)>1 || bmp.GetPixel(220,400).R<250 || bmp.GetPixel(800,400).R<100 ||
               bmp.GetPixel(400,330).R<250 || bmp.GetPixel(590,512).R>40)
                throw new InvalidDataException("R1 panels or seam");
            Console.WriteLine("R1 center seam pixels="+gap);
            int top=bmp.GetPixel(512,92).A, bottom=bmp.GetPixel(512,932).A;
            Console.WriteLine("{0}: {1},{2}..{3},{4} diagonal={5}/{6} outside={7} top={8} bottom={9}",
                Path.GetFileName(path),l,t,r,b,d1,d2,leaks,top,bottom);
            if(l!=100||t!=100||r!=923||b!=923||Math.Abs(d1-54)>1||Math.Abs(d2-54)>1||
               (mac ? bottom<=top+25 : leaks!=0)) throw new InvalidDataException("Icon gate");
        }
    }
}
'@
$mac = "$archive\mac-icon-1024.png"
foreach ($edge in 16,32,128,256,512) {
    foreach ($suffix in '', '@2x') {
        $file = Join-Path $MacIconSet ("icon_{0}x{0}{1}.png" -f $edge,$suffix)
        $slot = [Drawing.Image]::FromFile($file)
        try {
            $scale = if ($suffix) { 2 } else { 1 }
            if ($slot.Width -ne ($edge*$scale) -or $slot.Height -ne ($edge*$scale)) {
                throw "Invalid iconset slot $file"
            }
        } finally { $slot.Dispose() }
    }
}
Write-Output 'Mac iconset: 10/10'
Copy-Item -LiteralPath "$MacIconSet\icon_512x512@2x.png" -Destination $mac -Force
[IconCheck]::Measure("$archive\win-icon-1024.png",$false)
[IconCheck]::Measure($mac,$true)
$sheet = [Drawing.Bitmap]::new(1280,1240)
$g = [Drawing.Graphics]::FromImage($sheet)
$g.Clear([Drawing.Color]::FromArgb(245,245,247))
$dark = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(30,30,30))
$g.FillRectangle($dark,0,620,1280,620)
foreach ($row in 0,1) {
    $x = 40
    foreach ($size in 512,256,128,64,32,16) {
        $file = if ($size -eq 64) { 'icon_32x32@2x.png' } else { "icon_$($size)x$size.png" }
        $img = [Drawing.Image]::FromFile("$MacIconSet\$file")
        $g.DrawImageUnscaled($img,$x,[int](300+620*$row-$size/2))
        $x += $size+40
        $img.Dispose()
    }
}
$sheet.Save("$archive\mac-icon-preview.png",[Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $sheet.Dispose(); $dark.Dispose()
$sheet = [Drawing.Bitmap]::new(2048,1024)
$g = [Drawing.Graphics]::FromImage($sheet)
$g.Clear([Drawing.Color]::FromArgb(245,245,247))
$x = 0
foreach ($path in $mac,$NativeReference) {
    $img = [Drawing.Image]::FromFile($path)
    $g.DrawImageUnscaled($img,$x,0)
    $img.Dispose()
    $x += 1024
}
$pen = [Drawing.Pen]::new([Drawing.Color]::FromArgb(175,220,35,70))
foreach ($y in 100,924) { $g.DrawLine($pen,0,$y,2048,$y) }
foreach ($x in 100,924,1124,1948) { $g.DrawLine($pen,$x,0,$x,1024) }
$sheet.Save("$archive\mac-vs-Notes-100.png",[Drawing.Imaging.ImageFormat]::Png)
$pen.Dispose(); $g.Dispose(); $sheet.Dispose()
foreach ($exe in 'SideSpan.exe','runtime\host\SideSpan.Host.exe') {
    [IconCheck]::CheckPE((Join-Path $InstallRoot $exe),"$icons\SideSpan.ico")
}
