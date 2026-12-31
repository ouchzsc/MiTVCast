import Darwin
import Foundation

public enum Discovery {
    public static func search() async throws -> [Renderer] {
        let locations = try await discoverLocations()
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 2
        config.timeoutIntervalForResource = 3
        config.connectionProxyDictionary = ["HTTPEnable": false, "HTTPSEnable": false, "SOCKSEnable": false,
                                            "ProxyAutoConfigEnable": false, "ProxyAutoDiscoveryEnable": false]
        config.urlCredentialStorage = nil
        config.httpShouldSetCookies = false
        let session = URLSession(configuration: config, delegate: NoRedirect(), delegateQueue: nil)
        defer { session.invalidateAndCancel() }

        let results = await withTaskGroup(of: [Renderer].self) { group in
            for (location, localIP) in locations {
                group.addTask {
                    // A broken or unresponsive renderer must not hide the others.
                    guard let data = try? await fetch(location, using: session) else { return [] }
                    return renderers(in: data, location: location, localIP: localIP)
                }
            }
            var all = [Renderer]()
            for await items in group { all += items }
            return all
        }
        try Task.checkCancellation()
        return preferredOrder(results)
    }

    static func preferredOrder(_ results: [Renderer]) -> [Renderer] {
        func rank(_ renderer: Renderer) -> Int {
            if renderer.isReceiver { return -1 }
            let text = "\(renderer.name) \(renderer.model)".lowercased()
            if text.contains("hyperdlna") { return 0 }
            if ["qqlivetv", "极光tv", "央视频", "mitv-mftp", "投屏助手"].contains(where: text.contains) { return 3 }
            return renderer.isXiaomi ? 1 : 2
        }
        var seen = Set<URL>()
        return results.sorted { (rank($0), $0.name, $0.id) < (rank($1), $1.name, $1.id) }
            .filter { seen.insert($0.controlURL).inserted }
    }

    private final class NoRedirect: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask,
                        willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest) async -> URLRequest? { nil }
    }

    private static func fetch(_ location: URL, using session: URLSession) async throws -> Data? {
        let (bytes, response) = try await session.bytes(from: location)
        defer { bytes.task.cancel() }
        let limit = 256 * 1024
        guard (response as? HTTPURLResponse)?.statusCode == 200,
              response.expectedContentLength <= limit else { return nil }
        var data = Data()
        for try await byte in bytes {
            guard data.count < limit else { return nil }
            data.append(byte)
        }
        return data
    }

    // Both the description and any advertised control endpoint must belong to the SSDP sender.
    private static func endpoint(_ text: String, host: String, base: URL? = nil) -> URL? {
        guard let url = URL(string: text, relativeTo: base)?.absoluteURL,
              url.scheme?.lowercased() == "http", url.host == host,
              url.user == nil, url.password == nil, url.fragment == nil,
              (1...65535).contains(url.port ?? 80) else { return nil }
        return url
    }

    static func location(in response: String, sender: String) -> URL? {
        let lines = response.split(whereSeparator: \.isNewline)
        guard let status = lines.first?.split(separator: " "), status.count >= 2,
              status[0].hasPrefix("HTTP/1."), status[1] == "200" else { return nil }
        for line in lines.dropFirst() {
            let pair = line.split(separator: ":", maxSplits: 1)
            if pair.count == 2, pair[0].lowercased() == "location" {
                return endpoint(pair[1].trimmingCharacters(in: .whitespaces), host: sender)
            }
        }
        return nil
    }

    static func renderers(in data: Data, location: URL, localIP: String) -> [Renderer] {
        guard let host = location.host, !data.contains(0), data.range(of: Data("<!DOCTYPE".utf8)) == nil,
              let root = try? XMLDocument(data: data, options: .nodeLoadExternalEntitiesNever).rootElement()
        else { return [] }
        var base = location
        if let text = root.field("URLBase") {
            guard let url = endpoint(text, host: host, base: location) else { return [] }
            base = url
        }
        var devices = root.elements("device")
        var results = [Renderer]()
        while let device = devices.popLast() {
            devices += device.elements("deviceList").flatMap { $0.elements("device") }
            guard device.field("deviceType")?.hasPrefix("urn:schemas-upnp-org:device:MediaRenderer:") == true
            else { continue }
            for service in device.elements("serviceList").flatMap({ $0.elements("service") }) {
                let prefix = "urn:schemas-upnp-org:service:AVTransport:"
                guard let type = service.field("serviceType"), type.hasPrefix(prefix),
                      let version = Int(type.dropFirst(prefix.count)), version > 0,
                      let path = service.field("controlURL"),
                      let url = endpoint(path, host: host, base: base) else { continue }
                let model = device.field("modelName") ?? ""
                results.append(Renderer(name: device.field("friendlyName") ?? (model.isEmpty ? host : model),
                                        manufacturer: device.field("manufacturer") ?? "", model: model,
                                        ip: host, localIP: localIP, controlURL: url, serviceType: type))
            }
        }
        return results
    }

    private static func discoverLocations() async throws -> [URL: String] {
        let sockets = LANSocket.openAll()
        defer { sockets.forEach { close($0.fd) } }
        guard !sockets.isEmpty else { throw SearchError.noInterface }
        var sent = false
        var locations = [URL: String]()
        // MX is one second. Give slow responders some slack, then repeat in case of UDP loss.
        for _ in 0..<2 {
            for socket in sockets {
                if socket.sendSearch() { sent = true }
            }
            let deadline = ContinuousClock.now + .milliseconds(1250)
            repeat {
                try await Task.sleep(for: .milliseconds(50))
                for socket in sockets {
                    socket.drain(into: &locations)
                }
            } while ContinuousClock.now < deadline
        }
        guard sent else { throw SearchError.unavailable }
        return locations
    }

    private enum SearchError: LocalizedError {
        case noInterface, unavailable
        var errorDescription: String? {
            switch self {
            case .noInterface: return "找不到可用的局域网，请检查 Wi-Fi 或有线网络连接。"
            case .unavailable: return "无法搜索局域网，请在系统设置的「隐私与安全性 → 本地网络」中允许 MiTVCast 访问。"
            }
        }
    }
}

private extension XMLElement {
    func elements(_ tag: String) -> [XMLElement] {
        (children ?? []).compactMap { $0 as? XMLElement }.filter { $0.localName == tag }
    }

    func field(_ tag: String) -> String? {
        guard let text = elements(tag).first?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines),
              !text.isEmpty else { return nil }
        return text
    }
}

// Bind one ephemeral UDP socket per LAN address so the TV can fetch the video
// on the same interface that received its reply, even on a multi-homed Mac.
private struct LANSocket {
    let fd: Int32
    let address: in_addr
    let mask: in_addr

    static func openAll() -> [LANSocket] {
        var head: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&head) == 0 else { return [] }
        defer { freeifaddrs(head) }
        var sockets = [LANSocket]()
        var cursor = head
        while let interface = cursor?.pointee {
            cursor = interface.ifa_next
            let flags = Int32(bitPattern: interface.ifa_flags)
            let required = IFF_UP | IFF_RUNNING | IFF_MULTICAST
            let name = String(cString: interface.ifa_name)
            guard flags & required == required, flags & (IFF_LOOPBACK | IFF_POINTOPOINT) == 0,
                  ["en", "bridge", "bond", "vlan"].contains(where: name.hasPrefix),
                  let addr = interface.ifa_addr, addr.pointee.sa_family == AF_INET,
                  let mask = interface.ifa_netmask else { continue }
            let size = socklen_t(MemoryLayout<sockaddr_in>.size)
            var local = addr.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
            local.sin_port = 0
            let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
            guard fd >= 0 else { continue }
            let bound = withUnsafePointer(to: &local) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, size) }
            }
            guard bound == 0, setsockopt(fd, IPPROTO_IP, IP_MULTICAST_IF, &local.sin_addr,
                                         socklen_t(MemoryLayout<in_addr>.size)) == 0 else {
                close(fd)
                continue
            }
            let netmask = mask.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr }
            sockets.append(LANSocket(fd: fd, address: local.sin_addr, mask: netmask))
        }
        return sockets
    }

    func sendSearch() -> Bool {
        let size = socklen_t(MemoryLayout<sockaddr_in>.size)
        var remote = sockaddr_in()
        remote.sin_len = UInt8(size)
        remote.sin_family = sa_family_t(AF_INET)
        remote.sin_addr.s_addr = inet_addr("239.255.255.250")
        remote.sin_port = UInt16(1900).bigEndian
        var sent = false
        for type in ["device:MediaRenderer:1", "service:AVTransport:1", "device:MediaRenderer:2"] {
            let search = "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\n" +
                "MAN: \"ssdp:discover\"\r\nMX: 1\r\nST: urn:schemas-upnp-org:\(type)\r\n\r\n"
            let count = withUnsafePointer(to: &remote) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    sendto(fd, search, search.utf8.count, MSG_DONTWAIT, $0, size)
                }
            }
            if count > 0 { sent = true }
        }
        return sent
    }

    func drain(into locations: inout [URL: String]) {
        var data = [UInt8](repeating: 0, count: 8192)
        var sender = sockaddr_in()
        // Bound work per pass even if an unrelated device floods this socket.
        for _ in 0..<64 where locations.count < 64 {
            var size = socklen_t(MemoryLayout<sockaddr_in>.size)
            let count = withUnsafeMutablePointer(to: &sender) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    recvfrom(fd, &data, data.count, MSG_DONTWAIT, $0, &size)
                }
            }
            guard count > 0 else { break }
            let ip = sender.sin_addr.s_addr
            guard ip != address.s_addr, ip & mask.s_addr == address.s_addr & mask.s_addr else { continue }
            let text = String(decoding: data.prefix(count), as: UTF8.self)
            if let location = Discovery.location(in: text, sender: Self.string(sender.sin_addr)) {
                locations[location] = Self.string(address)
            }
        }
    }

    private static func string(_ addr: in_addr) -> String {
        var addr = addr
        var buffer = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        inet_ntop(AF_INET, &addr, &buffer, socklen_t(INET_ADDRSTRLEN))
        return String(cString: buffer)
    }
}
