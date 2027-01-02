import Darwin
import Foundation

/// Only user-selected public HTTPS sources may be used by the online library.
/// A subscription must never turn a remote file into a local or LAN request.
public enum OnlineAddress {
    public static func resolve(_ text: String, relativeTo base: URL? = nil) -> URL? {
        let value = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !value.isEmpty, value.utf8.count <= 4096, !value.contains("\\"),
              value.rangeOfCharacter(from: .controlCharacters) == nil,
              let url = URL(string: value, relativeTo: base)?.absoluteURL,
              url.absoluteString.utf8.count <= 4096, url.scheme?.lowercased() == "https",
              url.user == nil, url.password == nil, url.fragment == nil,
              (1...65535).contains(url.port ?? 443),
              let host = url.host(percentEncoded: true)?.lowercased(), !host.contains("%"),
              host.count <= 253, !host.hasSuffix("."), host.contains("."),
              host != "home.arpa",
              ![".local", ".localhost", ".localdomain", ".internal", ".lan", ".home", ".home.arpa", ".onion"].contains(where: host.hasSuffix)
        else { return nil }
        var address = in_addr()
        if inet_aton(host, &address) != 0 {
            let octets = host.split(separator: ".", omittingEmptySubsequences: false)
            guard octets.count == 4, octets.allSatisfy({ part in
                guard let number = UInt8(part) else { return false }
                return part == String(number)
            }), isPublic(address) else { return nil }
        } else {
            let labels = host.split(separator: ".", omittingEmptySubsequences: false)
            guard labels.last?.contains(where: { $0.isLetter }) == true,
                  labels.allSatisfy({ (1...63).contains($0.count) && $0.first != "-" && $0.last != "-" &&
                      $0.utf8.allSatisfy { (97...122).contains($0) || (48...57).contains($0) || $0 == 45 }
                  }) else { return nil }
        }
        return url
    }

    public static func isMedia(_ url: URL, kind: OnlineKind) -> Bool {
        guard resolve(url.absoluteString) != nil else { return false }
        let ext = url.pathExtension.lowercased()
        return ext == "m3u8" || (kind == .vod && ext == "mp4")
    }

    /// Check every DNS answer before starting the TLS request. No resolver
    /// work on the main actor, and untrusted names never bypass TLS by IP.
    public static func checkHost(_ url: URL) async throws {
        _ = try await checkedHost(url, allowCatalogPin: false)
    }

    /// A Teredo answer must never reach the transport. Only the catalog
    /// client can pin a separate public IPv4 answer from this same lookup.
    struct Answers {
        private var ipv4: UInt32?
        private var teredo = false

        mutating func add(_ ip: in_addr) throws {
            guard isPublic(ip) else { throw OnlineError.invalidURL }
            if ipv4 == nil { ipv4 = ip.s_addr }
        }

        mutating func add(_ ip: in6_addr) throws {
            try withUnsafeBytes(of: ip) { bytes in
                if bytes.starts(with: [0x20, 0x01, 0, 0]) { teredo = true; return }
                guard bytes[0] & 0xe0 == 0x20, !bytes.starts(with: [0x20, 0x01, 0x0d, 0xb8]),
                      !bytes.starts(with: [0x20, 0x02]) else { throw OnlineError.invalidURL }
            }
        }

        func pin(allowed: Bool) throws -> UInt32? {
            guard teredo else { return nil }
            guard allowed, let ipv4 else { throw OnlineError.invalidURL }
            return ipv4
        }
    }

    static func checkedHost(_ url: URL, allowCatalogPin: Bool) async throws -> UInt32? {
        guard let host = resolve(url.absoluteString)?.host else { throw OnlineError.invalidURL }
        try Task.checkCancellation()
        let pin = try await Task.detached(priority: .utility) {
            var hints = addrinfo()
            hints.ai_family = AF_UNSPEC
            hints.ai_socktype = SOCK_STREAM
            var result: UnsafeMutablePointer<addrinfo>?
            guard getaddrinfo(host, nil, &hints, &result) == 0, let result else { throw OnlineError.network }
            defer { freeaddrinfo(result) }
            var current: UnsafeMutablePointer<addrinfo>? = result
            var answers = Answers()
            while let row = current?.pointee {
                guard let pointer = row.ai_addr else { throw OnlineError.network }
                switch row.ai_family {
                case AF_INET:
                    let ip = pointer.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr }
                    try answers.add(ip)
                case AF_INET6:
                    let ip = pointer.withMemoryRebound(to: sockaddr_in6.self, capacity: 1) { $0.pointee.sin6_addr }
                    try answers.add(ip)
                default: throw OnlineError.invalidURL
                }
                current = row.ai_next
            }
            return try answers.pin(allowed: allowCatalogPin)
        }.value
        try Task.checkCancellation()
        return pin
    }

    private static func isPublic(_ address: in_addr) -> Bool {
        let n = UInt32(bigEndian: address.s_addr)
        let a = n >> 24, b = n >> 16 & 255, c = n >> 8 & 255
        if a == 0 || a == 10 || a == 127 || a >= 224 { return false }
        switch (a, b, c) {
        case (100, 64...127, _), (169, 254, _), (172, 16...31, _),
             (192, 0, 0), (192, 0, 2), (192, 88, 99), (192, 168, _),
             (198, 18...19, _), (198, 51, 100), (203, 0, 113): return false
        default: return true
        }
    }
}
