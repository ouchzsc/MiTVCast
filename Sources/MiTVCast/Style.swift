import SwiftUI

extension Color {
    static let sea = Color(red: 1, green: 48/255, blue: 58/255)
    static let actionRed = Color(red: 229/255, green: 9/255, blue: 20/255)
    static let ink = Color.white
    static let base = Color(red: 11/255, green: 11/255, blue: 12/255)
    static let card = Color(red: 27/255, green: 27/255, blue: 30/255)
    static let soft = Color(red: 163/255, green: 163/255, blue: 172/255)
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
                .foregroundStyle(.white)
                .padding(.horizontal, compact ? 15 : 22)
                .frame(height: compact ? 36 : 43)
                .background(primary ? Color.actionRed : Color.white.opacity(0.095), in: RoundedRectangle(cornerRadius: 8))
                .overlay(RoundedRectangle(cornerRadius: 8).stroke(primary ? .clear : Color.edge, lineWidth: 1))
                .brightness(hover && enabled ? (primary ? -0.06 : 0.06) : 0)
                .scaleEffect(configuration.isPressed ? 0.97 : 1)
                .opacity(enabled ? 1 : 0.42)
                .onHover { hover = $0 }
                .animation(.easeOut(duration: 0.12), value: hover)
        }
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
