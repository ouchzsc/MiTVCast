import AppKit

let folder = URL(fileURLWithPath: ".build/MiTVCast.iconset", isDirectory: true)
try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
for base in [16, 32, 128, 256, 512] {
    for factor in [1, 2] {
        let pixels = base * factor
        let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: pixels, pixelsHigh: pixels,
                                   bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true,
                                   isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
        let context = NSGraphicsContext.current!.cgContext
        let scale = CGFloat(pixels) / 1024
        context.scaleBy(x: scale, y: scale)
        let tile = NSBezierPath(roundedRect: NSRect(x: 92, y: 92, width: 840, height: 840), xRadius: 195, yRadius: 195)
        let navy = NSColor(srgbRed: 0.035, green: 0.085, blue: 0.14, alpha: 1)
        let teal = NSColor(srgbRed: 0.13, green: 0.83, blue: 0.79, alpha: 1)
        let mint = NSColor(srgbRed: 0.62, green: 1, blue: 0.84, alpha: 1)
        context.setShadow(offset: CGSize(width: 0, height: -12), blur: 27, color: NSColor.black.withAlphaComponent(0.32).cgColor)
        navy.setFill()
        tile.fill()
        context.setShadow(offset: .zero, blur: 0)
        NSGradient(starting: NSColor(srgbRed: 0.13, green: 0.22, blue: 0.28, alpha: 1), ending: navy)!.draw(in: tile, angle: -65)
        let screen = NSBezierPath(roundedRect: NSRect(x: 216, y: 312, width: 592, height: 430), xRadius: 84, yRadius: 84)
        NSGradient(starting: mint, ending: teal)!.draw(in: screen, angle: -45)
        let cut = NSBezierPath()
        cut.move(to: NSPoint(x: 190, y: 264))
        cut.line(to: NSPoint(x: 190, y: 554))
        cut.curve(to: NSPoint(x: 480, y: 264), controlPoint1: NSPoint(x: 350, y: 554), controlPoint2: NSPoint(x: 480, y: 424))
        cut.close()
        navy.setFill()
        cut.fill()
        let play = NSBezierPath()
        play.move(to: NSPoint(x: 491, y: 453))
        play.line(to: NSPoint(x: 625, y: 533))
        play.line(to: NSPoint(x: 491, y: 613))
        play.close()
        play.lineWidth = 30
        play.lineJoinStyle = .round
        navy.setStroke()
        play.fill()
        play.stroke()
        mint.setStroke()
        for radius: CGFloat in [105, 195] {
            let path = NSBezierPath()
            path.appendArc(withCenter: NSPoint(x: 235, y: 268), radius: radius, startAngle: 0, endAngle: 90)
            path.lineWidth = 44
            path.lineCapStyle = .round
            path.stroke()
        }
        mint.setFill()
        NSBezierPath(ovalIn: NSRect(x: 205, y: 238, width: 60, height: 60)).fill()
        NSGraphicsContext.restoreGraphicsState()
        let name = "icon_\(base)x\(base)\(factor == 1 ? "" : "@2x").png"
        try rep.representation(using: .png, properties: [:])!.write(to: folder.appendingPathComponent(name))
    }
}
