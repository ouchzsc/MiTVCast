import AppKit
import CoreText

// scripts/swift.sh scripts/Icon.swift       -> .build/MiTVCast.iconset
// scripts/swift.sh scripts/Icon.swift --tv  -> Android launcher and TV banner
private let rgb = CGColorSpace(name: CGColorSpace.sRGB)!

private func color(_ hex: Int, alpha: CGFloat = 1) -> CGColor {
    let channels = [16, 8, 0].map { CGFloat((hex >> $0) & 255) / 255 }
    return CGColor(colorSpace: rgb, components: channels + [alpha])!
}

private func png(_ url: URL, width: Int, height: Int, draw: (CGContext) -> Void) throws {
    let ctx = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8,
                        bytesPerRow: 0, space: rgb, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    draw(ctx)
    let bitmap = NSBitmapImageRep(cgImage: ctx.makeImage()!)
    try bitmap.representation(using: .png, properties: [:])!.write(to: url, options: .atomic)
}

// Match the in-app three-colour mark. The 34 × 28 SVG has 32 × 24 visible bounds.
private func mark(_ ctx: CGContext, center: CGPoint, width: CGFloat) {
    ctx.saveGState()
    ctx.translateBy(x: center.x, y: center.y)
    ctx.scaleBy(x: width / 32, y: -width / 32)
    ctx.translateBy(x: -17, y: -14)
    func facet(_ hex: Int, _ points: [(Int, Int)]) {
        ctx.addLines(between: points.map { CGPoint(x: $0.0, y: $0.1) })
        ctx.closePath()
        ctx.setFillColor(color(hex))
        ctx.fillPath()
    }
    facet(0xf51328, [(1,26), (1,2), (6,2), (17,13), (28,2), (33,2),
                     (33,26), (26,26), (26,13), (17,22), (8,13), (8,26)])
    facet(0xbd0818, [(1,2), (6,2), (17,13), (17,22)])
    facet(0xff2d3a, [(28,2), (33,2), (17,22), (17,13)])
    ctx.restoreGState()
}

private func icon(_ url: URL, pixels: Int, shadow: Bool) throws {
    try png(url, width: pixels, height: pixels) { ctx in
        let scale = CGFloat(pixels) / 1024
        ctx.scaleBy(x: scale, y: scale)
        let bounds = CGRect(x: 92, y: 92, width: 840, height: 840)
        let tile = CGPath(roundedRect: bounds, cornerWidth: 195, cornerHeight: 195, transform: nil)
        if shadow {
            // Quartz measures the shadow in device pixels, even with a scaled CTM.
            ctx.saveGState()
            ctx.setShadow(offset: CGSize(width: 0, height: -12 * scale), blur: 24 * scale,
                          color: color(0, alpha: 0.34))
            ctx.addPath(tile)
            ctx.fillPath()
            ctx.restoreGState()
        }
        ctx.addPath(tile)
        ctx.clip()
        let gradient = CGGradient(colorsSpace: rgb, colors: [color(0x1b1b1e), color(0x0b0b0c)] as CFArray,
                                  locations: nil)!
        ctx.drawLinearGradient(gradient, start: CGPoint(x: 512, y: bounds.maxY),
                               end: CGPoint(x: 512, y: bounds.minY), options: [])
        ctx.addPath(tile)
        ctx.setStrokeColor(color(0xffffff, alpha: 0.10))
        ctx.setLineWidth(4)
        ctx.strokePath()
        mark(ctx, center: CGPoint(x: bounds.midX, y: bounds.midY), width: bounds.width * 0.63)
    }
}

private func banner(_ url: URL) throws {
    try png(url, width: 320, height: 180) { ctx in
        ctx.setFillColor(color(0x0b0b0c))
        ctx.fill(CGRect(x: 0, y: 0, width: 320, height: 180))
        mark(ctx, center: CGPoint(x: 160, y: 114), width: 104)
        let wordmark = NSAttributedString(string: "MiTVCast", attributes: [
            .font: NSFont.systemFont(ofSize: 34, weight: .bold), .kern: -1,
            .foregroundColor: NSColor.white
        ])
        let line = CTLineCreateWithAttributedString(wordmark)
        let bounds = CTLineGetBoundsWithOptions(line, .useGlyphPathBounds)
        ctx.textPosition = CGPoint(x: (160 - bounds.midX).rounded(), y: (41 - bounds.midY).rounded())
        CTLineDraw(line, ctx)
    }
}

switch Array(CommandLine.arguments.dropFirst()) {
case []:
    let folder = URL(fileURLWithPath: ".build/MiTVCast.iconset", isDirectory: true)
    try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    for base in [16, 32, 128, 256, 512] {
        for factor in [1, 2] {
            let name = "icon_\(base)x\(base)\(factor == 1 ? "" : "@2x").png"
            try icon(folder.appendingPathComponent(name), pixels: base * factor, shadow: true)
        }
    }
case ["--tv"]:
    let folder = URL(fileURLWithPath: "tv/app/src/main/res/drawable-nodpi", isDirectory: true)
    try icon(folder.appendingPathComponent("ic_launcher.png"), pixels: 256, shadow: false)
    try banner(folder.appendingPathComponent("banner.png"))
default:
    fputs("Usage: scripts/swift.sh scripts/Icon.swift [--tv]\n", stderr)
    exit(2)
}
