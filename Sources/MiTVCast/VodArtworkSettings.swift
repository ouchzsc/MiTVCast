import LocalAuthentication
import Security
import SwiftUI

/// Reading is lazy and non-interactive. Only an explicit save or remove
/// action may ask the user to grant the currently signed app keychain access.
actor VodArtworkKeychain {
    static let shared = VodArtworkKeychain()
    private let key: [String: Any] = [
        kSecClass as String: kSecClassGenericPassword,
        kSecAttrService as String: "local.mitvcast.MiTVCast.TMDB",
        kSecAttrAccount as String: "TMDB"
    ]

    func read() throws -> String {
        let context = LAContext()
        context.interactionNotAllowed = true
        var query = key
        query[kSecUseAuthenticationContext as String] = context
        query[kSecReturnData as String] = true
        var response: CFTypeRef?
        guard SecItemCopyMatching(query as CFDictionary, &response) == errSecSuccess,
              let data = response as? Data, let token = String(data: data, encoding: .utf8) else {
            throw VodArtworkError.keychain
        }
        return token
    }

    func write(_ value: String?) throws {
        if let value {
            let attributes = [kSecValueData as String: Data(value.utf8)]
            var status = SecItemUpdate(key as CFDictionary, attributes as CFDictionary)
            if status == errSecItemNotFound {
                var item = key
                item[kSecValueData as String] = Data(value.utf8)
                item[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
                status = SecItemAdd(item as CFDictionary, nil)
            }
            guard status == errSecSuccess else { throw VodArtworkError.keychain }
        } else {
            let status = SecItemDelete(key as CFDictionary)
            guard status == errSecSuccess || status == errSecItemNotFound else { throw VodArtworkError.keychain }
        }
    }
}

struct VodArtworkSettings: View {
    let artwork: VodArtwork
    @Environment(\.dismiss) private var dismiss
    @State private var input = ""
    @State private var saving = false
    @State private var message: String?
    @State private var cacheCleared = false

    var body: some View {
        VStack(alignment: .leading, spacing: 15) {
            HStack {
                Text("高清海报与背景").font(.title2.bold())
                Spacer()
                if artwork.configured {
                    Label(artwork.warning == nil ? "已启用" : "请检查凭证",
                          systemImage: artwork.warning == nil ? "checkmark.circle" : "exclamationmark.triangle")
                        .foregroundStyle(Color.soft)
                }
            }
            Text("开启后，Mac 会把片名、年份和类型发给 TMDB，获取高清图片、剧情简介和评分。没有匹配结果时仍使用片源资料。")
                .lineSpacing(4).foregroundStyle(Color.soft)
            HStack {
                Text("TMDB 凭证").bold()
                Spacer()
                Link("获取凭证 ↗", destination: URL(string: "https://www.themoviedb.org/settings/api")!)
            }
            SecureField(artwork.configured ? "输入新凭证可替换已保存的凭证" : "API Read Access Token 或 API Key", text: $input)
                .textFieldStyle(.plain).padding(11)
                .background(Color.card, in: RoundedRectangle(cornerRadius: 8))
            Text("凭证保存在这台 Mac 的钥匙串中。图片会缓存在本机。").foregroundStyle(Color.soft)
            if let warning = message ?? artwork.warning {
                Text(warning).foregroundStyle(.orange).fixedSize(horizontal: false, vertical: true)
            }
            HStack {
                Button(cacheCleared ? "已清除" : "清除图片缓存") {
                    Task {
                        await VodArtworkImages.shared.clear()
                        artwork.reset()
                        cacheCleared = true
                    }
                }
                .disabled(cacheCleared)
                if artwork.configured {
                    Button("移除凭证", role: .destructive) { save(nil) }
                }
                Spacer()
                Button("关闭") { dismiss() }.keyboardShortcut(.cancelAction)
                Button(saving ? "处理中…" : "验证并保存") { save(input) }
                    .keyboardShortcut(.defaultAction)
                    .buttonStyle(KeyButton(primary: true, compact: true))
                    .disabled(input.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
            .buttonStyle(KeyButton(compact: true))
            Divider()
            HStack(spacing: 16) {
                Link(destination: URL(string: "https://www.themoviedb.org")!) {
                    if let image = Self.mark {
                        Image(nsImage: image).resizable().scaledToFit().frame(width: 88)
                            .accessibilityLabel("TMDB")
                    } else {
                        Text("TMDB")
                    }
                }
                Text("This product uses the TMDB API but is not endorsed or certified by TMDB.")
                    .font(.callout).foregroundStyle(Color.soft).fixedSize(horizontal: false, vertical: true)
            }
        }
        .disabled(saving)
        .interactiveDismissDisabled(saving)
        .padding(26).frame(width: 510).foregroundStyle(Color.white).background(Color.base)
    }

    private func save(_ value: String?) {
        saving = true
        message = nil
        Task {
            defer { saving = false }
            do {
                try await artwork.setCredential(value)
                input = ""
                dismiss()
            } catch {
                message = (error as? VodArtworkError)?.localizedDescription ?? "暂时无法连接 TMDB，请稍后重试。"
            }
        }
    }

    // Official, unmodified blue_short.svg from https://www.themoviedb.org/about/logos-attribution
    // Bundled with the credits so opening settings never contacts a third party.
    static let mark = NSImage(data: Data(##"""
    <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" viewBox="0 0 273.42 35.52"><defs><style>.cls-1{fill:url(#linear-gradient);}</style><linearGradient id="linear-gradient" y1="17.76" x2="273.42" y2="17.76" gradientUnits="userSpaceOnUse"><stop offset="0" stop-color="#90cea1"/><stop offset="0.56" stop-color="#3cbec9"/><stop offset="1" stop-color="#00b3e5"/></linearGradient></defs><title>Asset 3</title><g id="Layer_2" data-name="Layer 2"><g id="Layer_1-2" data-name="Layer 1"><path class="cls-1" d="M191.85,35.37h63.9A17.67,17.67,0,0,0,273.42,17.7h0A17.67,17.67,0,0,0,255.75,0h-63.9A17.67,17.67,0,0,0,174.18,17.7h0A17.67,17.67,0,0,0,191.85,35.37ZM10.1,35.42h7.8V6.92H28V0H0v6.9H10.1Zm28.1,0H46V8.25h.1L55.05,35.4h6L70.3,8.25h.1V35.4h7.8V0H66.45l-8.2,23.1h-.1L50,0H38.2ZM89.14.12h11.7a33.56,33.56,0,0,1,8.08,1,18.52,18.52,0,0,1,6.67,3.08,15.09,15.09,0,0,1,4.53,5.52,18.5,18.5,0,0,1,1.67,8.25,16.91,16.91,0,0,1-1.62,7.58,16.3,16.3,0,0,1-4.38,5.5,19.24,19.24,0,0,1-6.35,3.37,24.53,24.53,0,0,1-7.55,1.15H89.14Zm7.8,28.2h4a21.66,21.66,0,0,0,5-.55A10.58,10.58,0,0,0,110,26a8.73,8.73,0,0,0,2.68-3.35,11.9,11.9,0,0,0,1-5.08,9.87,9.87,0,0,0-1-4.52,9.17,9.17,0,0,0-2.63-3.18A11.61,11.61,0,0,0,106.22,8a17.06,17.06,0,0,0-4.68-.63h-4.6ZM133.09.12h13.2a32.87,32.87,0,0,1,4.63.33,12.66,12.66,0,0,1,4.17,1.3,7.94,7.94,0,0,1,3,2.72,8.34,8.34,0,0,1,1.15,4.65,7.48,7.48,0,0,1-1.67,5,9.13,9.13,0,0,1-4.43,2.82V17a10.28,10.28,0,0,1,3.18,1,8.51,8.51,0,0,1,2.45,1.85,7.79,7.79,0,0,1,1.57,2.62,9.16,9.16,0,0,1,.55,3.2,8.52,8.52,0,0,1-1.2,4.68,9.32,9.32,0,0,1-3.1,3A13.38,13.38,0,0,1,152.32,35a22.5,22.5,0,0,1-4.73.5h-14.5Zm7.8,14.15h5.65a7.65,7.65,0,0,0,1.78-.2,4.78,4.78,0,0,0,1.57-.65,3.43,3.43,0,0,0,1.13-1.2,3.63,3.63,0,0,0,.42-1.8A3.3,3.3,0,0,0,151,8.6a3.42,3.42,0,0,0-1.23-1.13A6.07,6.07,0,0,0,148,6.9a9.9,9.9,0,0,0-1.85-.18h-5.3Zm0,14.65h7a8.27,8.27,0,0,0,1.83-.2,4.67,4.67,0,0,0,1.67-.7,3.93,3.93,0,0,0,1.23-1.3,3.8,3.8,0,0,0,.47-1.95,3.16,3.16,0,0,0-.62-2,4,4,0,0,0-1.58-1.18,8.23,8.23,0,0,0-2-.55,15.12,15.12,0,0,0-2.05-.15h-5.9Z"/></g></g></svg>
    """##.utf8))
}
