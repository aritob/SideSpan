import Foundation
import CoreGraphics
import ImageIO
import QuartzCore
import UniformTypeIdentifiers

let targetSize = 1024
let oversample = 4
let canvasSize = targetSize * oversample
let canvasPx = CGFloat(canvasSize)
let scaleF = CGFloat(oversample)
let srgb = CGColorSpace(name: CGColorSpace.sRGB)!
let bitmapInfo = CGImageAlphaInfo.premultipliedLast.rawValue | CGBitmapInfo.byteOrder32Big.rawValue

// 1. 原生 CALayer 生成 4x 连续超椭圆遮罩（824x824，cornerRadius = 185.4）
let maskBuf = calloc(canvasSize * canvasSize, 4)!
let maskCtx = CGContext(data: maskBuf, width: canvasSize, height: canvasSize,
                        bitsPerComponent: 8, bytesPerRow: canvasSize * 4,
                        space: srgb, bitmapInfo: bitmapInfo)!
let rootLayer = CALayer()
rootLayer.frame = CGRect(x: 0, y: 0, width: canvasPx, height: canvasPx)
let tile = CALayer()
tile.frame = CGRect(x: 100.0 * scaleF, y: 100.0 * scaleF, width: 824.0 * scaleF, height: 824.0 * scaleF)
tile.backgroundColor = CGColor(colorSpace: srgb, components: [1, 1, 1, 1])!
tile.cornerRadius = 185.4 * scaleF
tile.cornerCurve = .continuous
rootLayer.addSublayer(tile)
rootLayer.render(in: maskCtx)
let maskImage = maskCtx.makeImage()!

// 2. 投影 -> 透明图层 -> 连续圆角遮罩 -> 翻转至顶左坐标系绘制渐变与前景
let hiBuf = calloc(canvasSize * canvasSize, 4)!
let ctx = CGContext(data: hiBuf, width: canvasSize, height: canvasSize,
                    bitsPerComponent: 8, bytesPerRow: canvasSize * 4,
                    space: srgb, bitmapInfo: bitmapInfo)!
ctx.saveGState()
ctx.setShadow(offset: CGSize(width: 0, height: -10.0 * scaleF),
              blur: 22.0 * scaleF,
              color: CGColor(colorSpace: srgb, components: [0, 0, 0, 0.30])!)
ctx.beginTransparencyLayer(auxiliaryInfo: nil)
ctx.clip(to: CGRect(x: 0, y: 0, width: canvasPx, height: canvasPx), mask: maskImage)

ctx.translateBy(x: 0, y: canvasPx)
ctx.scaleBy(x: scaleF, y: -scaleF)
let gradient = CGGradient(colorSpace: srgb, colorComponents: [
    26.0/255, 140.0/255, 1, 1, 0, 102.0/255, 204.0/255, 1
], locations: [0, 1], count: 2)!
ctx.drawLinearGradient(gradient, start: CGPoint(x: 512, y: 100), end: CGPoint(x: 512, y: 924), options: [])
let shift = 40 * hypot(102.0, 190.0) / 190
let blocks: [[(CGFloat, CGFloat, CGFloat)]] = [
    [(196,322,72), (472,322,34), (574,512,34), (472,702,34), (196,702,72)],
    [(472+shift,322,24), (828,322,72), (828,702,72), (472+shift,702,24), (574+shift,512,74)]
]
for (index, block) in blocks.enumerated() {
    let path = CGMutablePath()
    path.move(to: CGPoint(x: (block[0].0 + block[4].0)/2, y: (block[0].1 + block[4].1)/2))
    for (i, v) in block.enumerated() {
        let next = block[(i + 1) % block.count]
        path.addArc(tangent1End: CGPoint(x: v.0, y: v.1),
                    tangent2End: CGPoint(x: next.0, y: next.1), radius: v.2)
    }
    path.closeSubpath()
    ctx.addPath(path)
    ctx.setFillColor(CGColor(colorSpace: srgb, components: [1, 1, 1, index == 0 ? 1 : 117.0/255])!)
    ctx.fillPath()
}
ctx.endTransparencyLayer()
ctx.restoreGState()

// 3. 4x4 预乘盒式下采样至 1024x1024，经 CGImageDestination 写出标准 32 位 RGBA PNG
let pixels = hiBuf.assumingMemoryBound(to: UInt8.self)
let output = CGContext(data: nil, width: targetSize, height: targetSize, bitsPerComponent: 8,
                       bytesPerRow: targetSize * 4, space: srgb, bitmapInfo: bitmapInfo)!
let dst = output.data!.assumingMemoryBound(to: UInt8.self)
for y in 0..<targetSize {
    for x in 0..<targetSize {
        for channel in 0..<4 {
            var sum = 0
            for j in 0..<4 {
                let row = ((4*y+j)*canvasSize + x*4)*4 + channel
                for i in 0..<4 { sum += Int(pixels[row + 4*i]) }
            }
            dst[(y*targetSize+x)*4+channel] = UInt8((sum+8)/16)
        }
    }
}
let url = URL(fileURLWithPath: CommandLine.arguments[1])
let png = CGImageDestinationCreateWithURL(url as CFURL, UTType.png.identifier as CFString, 1, nil)!
CGImageDestinationAddImage(png, output.makeImage()!, nil)
precondition(CGImageDestinationFinalize(png))
