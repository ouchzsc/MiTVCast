import SwiftUI

extension Color {
    static let sea = Color(red: 0.38, green: 0.93, blue: 0.81)
    static let ink = Color(red: 0.04, green: 0.12, blue: 0.15)
    static let base = Color(red: 0.068, green: 0.082, blue: 0.102)
    static let card = Color(red: 0.102, green: 0.12, blue: 0.143)
    static let soft = Color(red: 0.65, green: 0.69, blue: 0.74)
    static let edge = Color.white.opacity(0.09)
}

struct KeyButton: ButtonStyle {
    var primary = false
    var compact = false

    func makeBody(configuration: Configuration) -> some View {
        Face(configuration: configuration, primary: primary, compact: compact)
    }

    private struct Face: View {
        let configuration: ButtonStyle.Configuration
        let primary: Bool
        let compact: Bool
        @Environment(\.isEnabled) var enabled
        @State var hover = false
        var body: some View {
            configuration.label
                .font(.system(size: compact ? 13 : 14, weight: .semibold))
                .foregroundStyle(primary ? Color.ink : .white)
                .padding(.horizontal, compact ? 15 : 22)
                .frame(height: compact ? 36 : 43)
                .background(primary ? Color.sea : Color.white.opacity(0.095), in: RoundedRectangle(cornerRadius: 11))
                .overlay(RoundedRectangle(cornerRadius: 11).stroke(primary ? .clear : Color.edge, lineWidth: 1))
                .brightness(hover && enabled ? 0.06 : 0)
                .scaleEffect(configuration.isPressed ? 0.97 : 1)
                .opacity(enabled ? 1 : 0.42)
                .onHover { hover = $0 }
                .animation(.easeOut(duration: 0.12), value: hover)
        }
    }
}

struct StageArtwork: View {
    var body: some View {
        ZStack {
            ForEach(0..<3, id: \.self) { index in
                Ellipse()
                    .stroke(Color.sea.opacity(0.10 - Double(index) * 0.022), lineWidth: 1)
                    .frame(width: 178 + CGFloat(index) * 50, height: 74 + CGFloat(index) * 17)
                    .rotationEffect(.degrees(-13))
            }
            RoundedRectangle(cornerRadius: 14)
                .fill(LinearGradient(colors: [.teal, .indigo.opacity(0.55)], startPoint: .topLeading, endPoint: .bottomTrailing))
                .overlay(RoundedRectangle(cornerRadius: 14).stroke(.white.opacity(0.2)))
                .frame(width: 95, height: 66)
                .rotationEffect(.degrees(-13)).offset(x: -8, y: -8)
            RoundedRectangle(cornerRadius: 15)
                .fill(LinearGradient(colors: [Color(red: 0.70, green: 1, blue: 0.91), .sea, Color(red: 0.15, green: 0.69, blue: 0.75)], startPoint: .topLeading, endPoint: .bottomTrailing))
                .overlay(RoundedRectangle(cornerRadius: 15).stroke(.white.opacity(0.45)))
                .overlay(Image(systemName: "play.fill").font(.system(size: 27)).foregroundStyle(Color.ink).offset(x: 2))
                .frame(width: 100, height: 70)
                .rotationEffect(.degrees(7)).offset(x: 7, y: 5)
                .shadow(color: .black.opacity(0.2), radius: 8, y: 6)
            Circle().fill(Color.sea).frame(width: 5).offset(x: -93, y: 33)
            Circle().fill(.cyan.opacity(0.8)).frame(width: 4).offset(x: 109, y: -40)
            Image(systemName: "sparkle").font(.system(size: 14)).foregroundStyle(Color.sea).offset(x: 71, y: -48)
        }
        .frame(width: 290, height: 118)
        .accessibilityHidden(true)
    }
}

struct InlineIcon: View {
    let symbol: String
    var color: Color = .soft
    @State private var hover = false
    var body: some View {
        Image(systemName: symbol)
            .font(.system(size: 14, weight: .medium))
            .foregroundStyle(hover ? .white : color)
            .frame(width: 28, height: 28)
            .background(Color.white.opacity(hover ? 0.10 : 0), in: Circle())
            .contentShape(Circle())
            .onHover { hover = $0 }
    }
}
