import Foundation

/// AVTransport instance 0 controls the default playback session on a DLNA renderer.
public struct Transport: Sendable {
    typealias Sender = @Sendable (URLRequest) async throws -> (Data, Int)
    private let renderer: Renderer
    private let send: Sender

    public init(_ renderer: Renderer) {
        self.init(renderer, send: { try await DirectHTTP.post($0) })
    }

    init(_ renderer: Renderer, send: @escaping Sender) {
        self.renderer = renderer
        self.send = send
    }

    public func cast(url: URL, title: String, mime: String, size: Int64) async throws {
        try await startPlayback(url: url, title: title, mime: mime,
                                features: VideoServer.contentFeatures, size: size)
    }

    /// A live conversion has no known byte length even when its duration is available.
    public func castStream(url: URL, title: String, duration: Int) async throws {
        try await startPlayback(url: url, title: title, mime: "video/mp2t",
                                features: VideoServer.streamFeatures, duration: duration)
    }

    private func startPlayback(url: URL, title: String, mime: String, features: String,
                               size: Int64? = nil, duration: Int = 0) async throws {
        let uri = url.absoluteString
        let sizeAttribute = size.map { " size=\"\($0)\"" } ?? ""
        let durationAttribute = duration > 0 ? " duration=\"\(clock(duration)).000\"" : ""
        // Metadata is itself an XML document nested as text in the SOAP envelope.
        let metadata = """
        <DIDL-Lite xmlns="urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/" \
        xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:upnp="urn:schemas-upnp-org:metadata-1-0/upnp/">
        <item id="1" parentID="0" restricted="1">
        <dc:title>\(escape(title))</dc:title>
        <upnp:class>object.item.videoItem</upnp:class>
        <res protocolInfo="http-get:*:\(escape(mime)):\(features)"\(sizeAttribute)\(durationAttribute)>\(escape(uri))</res>
        </item></DIDL-Lite>
        """
        func setURI(_ info: String) async throws {
            try await call("SetAVTransportURI", [("CurrentURI", uri), ("CurrentURIMetaData", info)])
        }
        do {
            try await setURI(metadata)
        } catch let error as TransportError where error.mayRejectMetadata {
            // A few renderers only accept an empty CurrentURIMetaData.
            try await setURI("")
        }
        do {
            try await play()
        } catch TransportError.fault(701) {
            // Some TVs start playback as soon as the URI is set.
            guard (try? await state()) == "PLAYING" else { throw TransportError.fault(701) }
        }
    }

    public func play() async throws { try await call("Play", [("Speed", "1")]) }
    public func pause() async throws { try await call("Pause") }
    public func stop() async throws { try await call("Stop") }

    public func seek(to seconds: Int) async throws {
        try await call("Seek", [("Unit", "REL_TIME"), ("Target", clock(seconds))])
    }

    private func clock(_ seconds: Int) -> String {
        let s = max(0, seconds)
        return String(format: "%02lld:%02lld:%02lld", s / 3600, s / 60 % 60, s % 60)
    }

    public func state() async throws -> String {
        let reply = try await call("GetTransportInfo")
        guard let value = reply["CurrentTransportState"], !value.isEmpty else {
            throw TransportError.invalidResponse
        }
        return value.uppercased()
    }

    public func position() async throws -> (elapsed: Int, duration: Int, uri: String) {
        let reply = try await call("GetPositionInfo")
        let elapsed = seconds(reply["RelTime"]) ?? seconds(reply["AbsTime"]) ?? 0
        let uri = reply["TrackURI"] ?? ""
        return (elapsed, seconds(reply["TrackDuration"]) ?? 0, uri == "NOT_IMPLEMENTED" ? "" : uri)
    }

    private func seconds(_ value: String?) -> Int? {
        guard let clock = value?.split(separator: ".").first else { return nil }
        let parts = clock.split(separator: ":", omittingEmptySubsequences: false)
        guard parts.count == 3, let h = Int(parts[0]), (0...999999).contains(h),
              let m = Int(parts[1]), (0..<60).contains(m),
              let s = Int(parts[2]), (0..<60).contains(s) else { return nil }
        return h * 3600 + m * 60 + s
    }

    @discardableResult
    private func call(_ action: String, _ args: [(String, String)] = []) async throws -> [String: String] {
        try Task.checkCancellation()
        let target = renderer.controlURL
        let service = renderer.serviceType
        guard target.scheme == "http", target.host == renderer.ip, target.user == nil, target.password == nil,
              service.range(of: #"^urn:schemas-upnp-org:service:AVTransport:[0-9]+\z"#,
                            options: .regularExpression) != nil else { throw TransportError.invalidDevice }
        let arguments = args.map { "<\($0)>\(escape($1))</\($0)>" }.joined()
        let body = """
        <?xml version="1.0" encoding="utf-8"?>
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" \
        s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/">
        <s:Body><u:\(action) xmlns:u="\(service)"><InstanceID>0</InstanceID>\(arguments)</u:\(action)></s:Body>
        </s:Envelope>
        """
        var request = URLRequest(url: target)
        request.httpMethod = "POST"
        request.setValue("text/xml; charset=\"utf-8\"", forHTTPHeaderField: "Content-Type")
        request.setValue("\"\(service)#\(action)\"", forHTTPHeaderField: "SOAPAction")
        request.httpBody = Data(body.utf8)
        do {
            let (data, status) = try await send(request)
            return try parseReply(data, status: status, action: action)
        } catch let error as URLError {
            if error.code == .cancelled { throw CancellationError() }
            throw TransportError.unreachable
        }
    }

    private func parseReply(_ data: Data, status: Int, action: String) throws -> [String: String] {
        let success = (200..<300).contains(status)
        if success && data.isEmpty && !action.hasPrefix("Get") { return [:] }
        guard !data.contains(0), data.range(of: Data("<!DOCTYPE".utf8)) == nil,
              let document = try? XMLDocument(data: data, options: .nodeLoadExternalEntitiesNever),
              let body = document.rootElement()?.children?.first(where: { $0.localName == "Body" }),
              let response = body.children?.first(where: { $0.kind == .element }) else {
            throw success ? TransportError.invalidResponse : TransportError.http(status)
        }
        if response.localName == "Fault" {
            let code = try response.nodes(forXPath: ".//*[local-name()='errorCode']").first?.stringValue
            throw TransportError.fault(Int(code?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "") ?? 0)
        }
        guard success else { throw TransportError.http(status) }
        guard response.localName == action + "Response" else { throw TransportError.invalidResponse }
        var values: [String: String] = [:]
        for child in response.children ?? [] where child.kind == .element {
            guard let name = child.localName else { continue }
            values[name] = child.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        return values
    }

    private func escape(_ value: String) -> String {
        let clean = value.unicodeScalars.filter { $0.value >= 32 && $0.value != 0xfffe && $0.value != 0xffff }
        return String(clean).replacingOccurrences(of: "&", with: "&amp;")
            .replacingOccurrences(of: "<", with: "&lt;").replacingOccurrences(of: ">", with: "&gt;")
            .replacingOccurrences(of: "\"", with: "&quot;").replacingOccurrences(of: "'", with: "&apos;")
    }
}

private final class DirectHTTP: NSObject, URLSessionTaskDelegate {
    private static let session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.connectionProxyDictionary = ["HTTPEnable": false, "HTTPSEnable": false, "SOCKSEnable": false,
                                            "ProxyAutoConfigEnable": false, "ProxyAutoDiscoveryEnable": false]
        config.urlCredentialStorage = nil
        config.httpCookieStorage = nil
        config.timeoutIntervalForRequest = 5
        config.timeoutIntervalForResource = 8
        return URLSession(configuration: config, delegate: DirectHTTP(), delegateQueue: nil)
    }()

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest) async -> URLRequest? { nil }

    static func post(_ request: URLRequest) async throws -> (Data, Int) {
        let (bytes, response) = try await session.bytes(for: request)
        guard let http = response as? HTTPURLResponse else { throw TransportError.invalidResponse }
        var data = Data()
        for try await byte in bytes {
            guard data.count < 256 * 1024 else {
                bytes.task.cancel()
                throw TransportError.invalidResponse
            }
            data.append(byte)
        }
        return (data, http.statusCode)
    }
}

private enum TransportError: LocalizedError {
    case invalidDevice, invalidResponse, unreachable, fault(Int), http(Int)

    var mayRejectMetadata: Bool {
        switch self {
        case .fault(402), .fault(501), .fault(600), .fault(601), .fault(714),
             .http(400), .http(415), .http(500): return true
        default: return false
        }
    }

    var errorDescription: String? {
        switch self {
        case .invalidDevice: return "投屏服务地址无效，请重新搜索电视。"
        case .invalidResponse: return "电视返回的数据无法识别，请尝试其他投屏服务。"
        case .unreachable: return "无法连接电视，请确认电视已开机且与 Mac 在同一局域网。"
        case .http(let code): return "电视未接受请求（HTTP \(code)），请重新搜索或更换投屏服务。"
        case .fault(701): return "电视当前无法执行该操作，请稍后再试。"
        case .fault(710), .fault(711): return "电视无法跳转到该位置。"
        case .fault(714): return "电视不支持这种视频格式，请尝试 MP4 文件。"
        case .fault(716), .fault(739): return "电视无法读取视频，请检查 Mac 的防火墙和局域网连接。"
        case .fault(let code): return "电视拒绝了操作（DLNA \(code)），请尝试其他投屏服务。"
        }
    }
}
