import SwiftUI

enum AppVersion {
    static let number: String? = {
        guard let value = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String,
              !value.isEmpty else { return nil }
        return value
    }()
    static let description = number ?? "开发版"
}

struct AppVersionLabel: View {
    var body: some View {
        Text(AppVersion.number.map { "v" + $0 } ?? AppVersion.description)
            .font(.callout).monospacedDigit().foregroundStyle(Color.soft)
            .fixedSize()
            .accessibilityLabel("本机版本 " + AppVersion.description)
    }
}
