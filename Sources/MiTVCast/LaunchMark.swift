import SwiftUI

/// The same 34 × 28 vector grid as the device header's red M. Draw in
/// points so the sweep remains sharp on Retina and at any window size.
struct LaunchMark: View {
    let elapsed: TimeInterval

    private static let ink = Color(red: 245/255, green: 19/255, blue: 40/255)
    private static let shadow = Color(red: 189/255, green: 8/255, blue: 24/255)
    private static let light = Color(red: 1, green: 45/255, blue: 58/255)
    private static let background = Color(red: 11/255, green: 11/255, blue: 12/255)

    private static func polygon(_ points: [(CGFloat, CGFloat)]) -> Path {
        Path { path in
            path.addLines(points.map { CGPoint(x: $0.0, y: $0.1) })
            path.closeSubpath()
        }
    }

    private static let outline = polygon([
        (1,26), (1,2), (6,2), (17,13), (28,2), (33,2), (33,26),
        (26,26), (26,13), (17,22), (8,13), (8,26)
    ])
    private static let leftFold = polygon([(1,2), (6,2), (17,13), (17,22)])
    private static let rightFold = polygon([(28,2), (33,2), (17,22), (17,13)])

    // Extend the clipping masks past the silhouette. The outline remains
    // the only outside edge, even along the two sloping creases.
    private static let strokes: [(mask: Path, from: CGPoint, to: CGPoint)] = [
        (polygon([(0,0), (8,10.75), (8,27), (0,27)]), .init(x: 4, y: 26), .init(x: 4, y: 2)),
        (polygon([(0,1), (17.1,1), (17.1,23), (7.8,13), (7.8,11)]), .init(x: 1, y: 2), .init(x: 17, y: 18)),
        (polygon([(16.9,1), (34,1), (26.2,11), (26.2,13), (16.9,23)]), .init(x: 17, y: 22), .init(x: 33, y: 2)),
        (polygon([(26,10.75), (34,0), (34,27), (26,27)]), .init(x: 30, y: 2), .init(x: 30, y: 26))
    ]

    private func ease(_ start: Double, _ end: Double) -> Double {
        let t = min(1, max(0, (elapsed - start) / (end - start)))
        return t * t * (3 - 2 * t)
    }

    var body: some View {
        let exit = ease(1.5, 2.2)
        let pulse = ease(0.68, 0.75) * (1 - ease(0.75, 1.35))
        Canvas { context, size in
            context.fill(Path(CGRect(origin: .zero, size: size)), with: .color(Self.background))
            let unit = min(size.width * 0.18 / 32, size.height * 0.48 / 24)
            let scale = unit * (1 + 0.018 * pulse + 0.085 * exit)
            context.translateBy(x: size.width / 2, y: size.height / 2)
            context.scaleBy(x: scale, y: scale)
            context.translateBy(x: -17, y: -14)

            let halo = Self.ink.opacity(ease(0, 0.75) * (0.09 + pulse * 0.33))
            context.fill(Path(CGRect(x: -24, y: -27, width: 82, height: 82)),
                         with: .radialGradient(Gradient(colors: [halo, .clear]),
                                               center: CGPoint(x: 17, y: 14), startRadius: 0, endRadius: 41))
            if elapsed < 0.75 {
                for (index, stroke) in Self.strokes.enumerated() {
                    let progress = (elapsed - Double(index) * 0.18) / 0.21
                    guard progress > 0 else { continue }
                    var part = context
                    part.clip(to: stroke.mask)
                    let dx = stroke.to.x - stroke.from.x
                    let dy = stroke.to.y - stroke.from.y
                    let leading = progress * 1.34
                    func position(_ fraction: Double) -> CGPoint {
                        CGPoint(x: stroke.from.x + dx * fraction, y: stroke.from.y + dy * fraction)
                    }
                    func sweep(_ color: Color) -> GraphicsContext.Shading {
                        if progress >= 1 { return .color(color) }
                        return .linearGradient(Gradient(stops: [
                            .init(color: color, location: 0),
                            .init(color: Self.light, location: 0.52),
                            .init(color: Color(red: 1, green: 0.74, blue: 0.63), location: 0.84),
                            .init(color: .clear, location: 1)
                        ]), startPoint: position(leading - 0.32), endPoint: position(leading))
                    }
                    part.fill(Self.outline, with: sweep(Self.ink))
                    part.fill(Self.leftFold, with: sweep(Self.shadow))
                    part.fill(Self.rightFold, with: sweep(Self.light))
                    if progress < 1 {
                        let tip = position(leading - 0.045)
                        let glint = Self.light.opacity(0.54 * sin(.pi * progress))
                        context.fill(Path(ellipseIn: CGRect(x: tip.x - 8, y: tip.y - 8, width: 16, height: 16)),
                                     with: .radialGradient(Gradient(colors: [glint, .clear]),
                                                           center: tip, startRadius: 0, endRadius: 8))
                    }
                }
            } else {
                context.fill(Self.outline, with: .color(Self.ink))
                context.fill(Self.leftFold, with: .color(Self.shadow))
                context.fill(Self.rightFold, with: .color(Self.light))
            }
            if pulse > 0 {
                context.fill(Self.outline, with: .color(.white.opacity(0.20 * pulse)))
            }
        }
        .contentShape(Rectangle())
        .opacity(1 - exit)
        .accessibilityHidden(true)
    }
}
