import CastCore
import Foundation

/// AVPlayer sees only opaque, loopback URLs. Each request, including a live
/// playlist refresh, must pass the host policy before opening an upstream task.
final class OnlineRelay: @unchecked Sendable {
    private let relay: LibraryPlayerRelay

    convenience init(_ url: URL) throws {
        guard OnlineAddress.isMedia(url, kind: .vod) else { throw OnlineError.invalidURL }
        try self.init(url, resolve: { OnlineAddress.resolve($0, relativeTo: $1) },
                      checkHost: { try await OnlineAddress.checkHost($0) })
    }

    init(_ url: URL, resolve: @escaping OnlineRoutes.Resolve, checkHost: @escaping OnlineRoutes.CheckHost) throws {
        guard let source = resolve(url.absoluteString, nil),
              ["mp4", "m3u8"].contains(source.pathExtension.lowercased()) else { throw OnlineError.invalidURL }
        let routes = OnlineRoutes(source, resolve: resolve, checkHost: checkHost)
        relay = try LibraryPlayerRelay(online: routes)
    }

    func start() async throws -> URL {
        try await withTaskCancellationHandler {
            try Task.checkCancellation()
            let url = try await relay.start()
            try Task.checkCancellation()
            return url
        } onCancel: { self.stop() }
    }

    func stop() { relay.stop() }
    deinit { relay.stop() }
}

/// After initialization only LibraryPlayerRelay's serial queue accesses this
/// directory. Neither client requests nor playlist text can set a local path.
final class OnlineRoutes {
    typealias Resolve = @Sendable (String, URL?) -> URL?
    typealias CheckHost = @Sendable (URL) async throws -> Void
    static let playlistLimit = 1024 * 1024
    private static let routeLimit = 8192

    struct Resource: Hashable {
        enum Kind { case playlist, video, segment, key }
        let url: URL
        let kind: Kind

        var suffix: String {
            switch kind {
            case .playlist: return "m3u8"
            case .video: return "mp4"
            case .key: return "key"
            case .segment:
                let ext = url.pathExtension.lowercased()
                return Self.types[ext] == nil ? "bin" : ext
            }
        }

        private static let types = [
            "ts": "video/mp2t", "m4s": "video/mp4", "mp4": "video/mp4", "cmfv": "video/mp4",
            "m4a": "audio/mp4", "cmfa": "audio/mp4", "aac": "audio/aac", "mp3": "audio/mpeg",
            "ac3": "audio/ac3", "ec3": "audio/eac3", "vtt": "text/vtt", "webvtt": "text/vtt"
        ]

        // Do not pass through arbitrary upstream MIME types or response headers.
        func contentType(_ raw: String?) -> String? {
            let mime = raw?.lowercased() ?? "application/octet-stream"
            if kind == .playlist { return "application/vnd.apple.mpegurl" }
            guard !mime.contains("mpegurl"), !mime.contains("html"), !mime.contains("xml") else { return nil }
            if mime == "application/octet-stream" || mime == "binary/octet-stream" {
                return Self.types[suffix] ?? "application/octet-stream"
            }
            if kind == .key { return "application/octet-stream" }
            if kind == .video { return ["video/mp4", "application/mp4"].contains(mime) ? "video/mp4" : nil }
            if mime == "application/mp4" || mime == "video/iso.segment" { return "video/mp4" }
            return Self.types.values.contains(mime) ? mime : nil
        }
    }

    let source: URL
    let root: String
    let checkHost: CheckHost
    private let resolve: Resolve
    private var routes: [String: Resource]
    private var paths: [Resource: String]
    private var touched = [String: ContinuousClock.Instant]()

    init(_ source: URL, resolve: @escaping Resolve, checkHost: @escaping CheckHost) {
        self.source = source
        self.resolve = resolve
        self.checkHost = checkHost
        let resource = Resource(url: source, kind: source.pathExtension.lowercased() == "m3u8" ? .playlist : .video)
        root = "/\(UUID().uuidString)/media.\(resource.suffix)"
        routes = [root: resource]
        paths = [resource: root]
    }

    func lookup(_ path: String) -> Resource? {
        guard let resource = routes[path] else { return nil }
        touched[path] = .now
        return resource
    }

    func rewrite(_ data: Data, from source: URL) throws -> Data {
        // Keep URLs stable across adjacent live refreshes, reclaim older segments,
        // and fail closed if a pathological manifest fills the entire directory.
        if routes.count >= Self.routeLimit / 2 {
            let cutoff = ContinuousClock.now - .seconds(120)
            for (path, last) in touched where path != root && last < cutoff {
                if let old = routes.removeValue(forKey: path) { paths.removeValue(forKey: old) }
                touched.removeValue(forKey: path)
            }
        }
        return try OnlinePlaylist.rewrite(data) { raw, kind in
            guard !raw.isEmpty, raw.utf8.count <= 4096, !raw.contains("\\"),
                  let url = self.resolve(raw, source), url.absoluteString.utf8.count <= 4096 else {
                throw OnlineError.invalidURL
            }
            let nested = kind == .segment && url.pathExtension.lowercased() == "m3u8"
            let resource = Resource(url: url, kind: nested ? .playlist : kind)
            if let path = self.paths[resource] {
                self.touched[path] = .now
                return path
            }
            guard self.routes.count < Self.routeLimit else { throw OnlineError.tooLarge }
            let path = "/\(UUID().uuidString)/media.\(resource.suffix)"
            self.routes[path] = resource
            self.paths[resource] = path
            self.touched[path] = .now
            return path
        }
    }
}
