import AppKit
import CoreGraphics
import Foundation

// Pure flat CoreGraphics/AppKit 1024x1024 icon generator for SideSpan macOS AppIcon.icns.
// Matches assets/icon/sidespan-icon.svg: classic system blue #0078D4 + pure white dual-screen bridge.
// Strictly NO radial glow, NO drop shadow, NO gradient, NO bevel, NO display stand.
guard CommandLine.arguments.count >= 2 else {
    fputs("Usage: generate-icon.swift <output-1024.png>\n", stderr)
    exit(1)
}
let outPath = CommandLine.arguments[1]
let size = 1024
let rect = CGRect(x: 0, y: 0, width: size, height: size)

guard let rep = NSBitmapImageRep(
    bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size,
    bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
    colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0
) else {
    fputs("Failed to allocate bitmap\n", stderr)
    exit(2)
}

NSGraphicsContext.saveGraphicsState()
let nsCtx = NSGraphicsContext(bitmapImageRep: rep)!
NSGraphicsContext.current = nsCtx
let ctx = nsCtx.cgContext
ctx.setAllowsAntialiasing(true)
ctx.setShouldAntialias(true)
ctx.clear(rect)

// macOS squircle-style flat #0078D4 background
let bgRect = rect.insetBy(dx: 64, dy: 64)
let bgPath = CGPath(roundedRect: bgRect, cornerWidth: 200, cornerHeight: 200, transform: nil)
ctx.addPath(bgPath)
ctx.setFillColor(CGColor(red: 0x00 / 255.0, green: 0x78 / 255.0, blue: 0xD4 / 255.0, alpha: 1.0))
ctx.fillPath()

let white = CGColor(red: 1.0, green: 1.0, blue: 1.0, alpha: 1.0)
let whiteSoft = CGColor(red: 1.0, green: 1.0, blue: 1.0, alpha: 0.24)

// Left primary display (flat crisp white outline)
let leftScreen = CGRect(x: 176, y: 328, width: 308, height: 368)
let leftPath = CGPath(roundedRect: leftScreen, cornerWidth: 44, cornerHeight: 44, transform: nil)
ctx.addPath(leftPath)
ctx.setStrokeColor(white)
ctx.setLineWidth(52)
ctx.setLineJoin(.round)
ctx.strokePath()

// Right extended display (flat translucent white fill + crisp white outline)
let rightScreen = CGRect(x: 540, y: 328, width: 308, height: 368)
let rightPath = CGPath(roundedRect: rightScreen, cornerWidth: 44, cornerHeight: 44, transform: nil)
ctx.addPath(rightPath)
ctx.setFillColor(whiteSoft)
ctx.fillPath()
ctx.addPath(rightPath)
ctx.setStrokeColor(white)
ctx.setLineWidth(52)
ctx.setLineJoin(.round)
ctx.strokePath()

// Flat horizontal bridge bar uniting both displays
let bridgeRect = CGRect(x: 372, y: 476, width: 280, height: 72)
let bridgePath = CGPath(roundedRect: bridgeRect, cornerWidth: 36, cornerHeight: 36, transform: nil)
ctx.addPath(bridgePath)
ctx.setFillColor(white)
ctx.fillPath()

NSGraphicsContext.restoreGraphicsState()

guard let png = rep.representation(using: .png, properties: [:]) else {
    fputs("Failed to encode PNG\n", stderr)
    exit(3)
}
try png.write(to: URL(fileURLWithPath: outPath))
print("[Icon] Generated flat #0078D4 icon: \(outPath)")
