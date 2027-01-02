import CastCore
import CryptoKit
import Darwin
import Foundation

struct OnlineSource: Identifiable, Equatable, Codable {
    let id: UUID
    let name: String
    let url: URL

    var isLocal: Bool { url.scheme == "mitvcast-playlist" }

    var supportsCinema: Bool {
        let path = url.path.lowercased()
        guard path.hasSuffix("/api.php/provide/vod") || path.hasSuffix("/api.php/provide/vod/"),
              OnlineAddress.resolve(url.absoluteString) == url,
              let parts = URLComponents(url: url, resolvingAgainstBaseURL: false) else { return false }
        let sensitive = ["username", "user", "pass", "password", "passwd", "pwd", "access_token",
                         "api_key", "apikey", "authorization"]
        let fields = (parts.percentEncodedQuery ?? "").split { $0 == "&" || $0 == ";" }
        return fields.allSatisfy { field in
            guard let key = field.prefix(while: { $0 != "=" }).removingPercentEncoding else { return false }
            return !sensitive.contains(key.lowercased())
        }
    }

    // Keep bookmarks attached to the same subscription when its display name changes.
    var cinemaDigest: String? {
        supportsCinema ? OnlineSourceStore.digest(Data(url.absoluteString.utf8)) : nil
    }
}

/// Keep subscriptions and user-imported playlists separate from the shared
/// library. Never persist search terms, remote results or temporary streams.
struct OnlineSourceStore {
    let file: URL
    private let kind: OnlineKind
    private static let playlistLimit = 4 * 1024 * 1024
    private static let indexLimit = 1024 * 1024 - 1

    static var directory: URL {
        URL.applicationSupportDirectory.appending(path: "MiTVCast/Online", directoryHint: .isDirectory)
    }

    init(kind: OnlineKind, directory: URL) {
        self.kind = kind
        file = directory.appendingPathComponent(kind.rawValue + ".json")
    }

    func read() throws -> [OnlineSource] {
        guard FileManager.default.fileExists(atPath: file.path) else { return [] }
        let data = try Self.readFile(file, limit: Self.indexLimit)
        guard let sources = try? JSONDecoder().decode([OnlineSource].self, from: data),
              valid(sources) else { throw OnlineError.storage }
        return sources
    }

    func write(_ sources: [OnlineSource]) throws {
        guard valid(sources), let data = try? JSONEncoder().encode(sources),
              data.count <= Self.indexLimit else { throw OnlineError.storage }
        try Self.save(data, to: file)
    }

    func importPlaylist(_ file: URL, name: String, replacing id: UUID? = nil) throws -> OnlineSource {
        guard file.isFileURL, (file.host ?? "").isEmpty, file.user == nil, file.password == nil,
              file.query == nil, file.fragment == nil,
              ["m3u", "m3u8"].contains(file.pathExtension.lowercased()) else { throw OnlineError.unsupported }
        var sources = try read()
        let old = sources.first { $0.id == id }
        guard id == nil || old != nil else { throw OnlineError.storage }
        guard old != nil || sources.count < 64 else { throw OnlineError.sourceLimit }
        let data = try Self.readFile(file, limit: Self.playlistLimit)
        _ = try OnlineCatalog.parseLocalPlaylist(data, kind: kind)
        let digest = Self.digest(data)
        guard !sources.contains(where: { $0.isLocal && $0.id != id && $0.url.lastPathComponent == digest })
        else { throw OnlineError.duplicate }

        let key = id ?? UUID()
        let title = name.trimmingCharacters(in: .whitespacesAndNewlines)
        let fallback = file.deletingPathExtension().lastPathComponent
        let source = OnlineSource(id: key, name: String((title.isEmpty ? fallback : title).prefix(64)),
                                  url: localURL(key, digest: digest))
        if let index = sources.firstIndex(where: { $0.id == id }) {
            sources[index] = source
        } else {
            sources.append(source)
        }

        // A different revision gets a separate file. Commit the index only
        // after saving it, so a failed replacement leaves the old copy usable.
        let copy = try playlistFile(source)
        try Self.save(data, to: copy)
        do {
            try write(sources)
        } catch {
            if old?.url != source.url { unlink(copy.path) }
            throw error
        }
        if let old, old.url != source.url { removePlaylist(old) }
        return source
    }

    func loadPlaylist(_ source: OnlineSource) throws -> OnlinePage {
        let data = try Self.readFile(playlistFile(source), limit: Self.playlistLimit)
        guard Self.digest(data) == source.url.lastPathComponent else { throw OnlineError.storage }
        return try OnlineCatalog.parseLocalPlaylist(data, kind: kind)
    }

    func removePlaylist(_ source: OnlineSource) {
        guard let url = try? playlistFile(source), let sources = try? read(),
              !sources.contains(where: { $0.url == source.url }),
              url.standardizedFileURL == url.resolvingSymlinksInPath() else { return }
        unlink(url.path)
    }

    private func valid(_ sources: [OnlineSource]) -> Bool {
        guard sources.count <= 64, Set(sources.map(\.id)).count == sources.count else { return false }
        return sources.allSatisfy {
            guard !$0.name.isEmpty else { return false }
            if $0.isLocal { return (try? playlistFile($0)) != nil }
            return OnlineAddress.resolve($0.url.absoluteString) == $0.url
        }
    }

    private func localURL(_ id: UUID, digest: String) -> URL {
        URL(string: "mitvcast-playlist://\(kind.rawValue)/\(id.uuidString)/\(digest)")!
    }

    /// Never use a decoded URL as a path. Only the canonical identifier for
    /// this source, category and revision can select a private copy.
    private func playlistFile(_ source: OnlineSource) throws -> URL {
        let digest = source.url.lastPathComponent
        guard source.isLocal, digest.utf8.count == 64,
              digest.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }),
              source.url.absoluteString == localURL(source.id, digest: digest).absoluteString
        else { throw OnlineError.storage }
        return file.deletingLastPathComponent()
            .appendingPathComponent("playlists-\(kind.rawValue)", isDirectory: true)
            .appendingPathComponent("\(source.id.uuidString)-\(digest).m3u")
    }

    fileprivate static func digest(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }

    private static func readFile(_ file: URL, limit: Int) throws -> Data {
        // Foundation presents /private/var as /var, a system symlink. Check
        // against its normalized URL, then pin the actual path without links.
        guard let path = realpath(file.path, nil) else { throw OnlineError.storage }
        defer { free(path) }
        guard URL(fileURLWithPath: String(cString: path)).standardizedFileURL == file.standardizedFileURL
        else { throw OnlineError.storage }
        let fd = open(path, O_RDONLY | O_NOFOLLOW_ANY | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else { throw OnlineError.storage }
        let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        var info = stat()
        guard fstat(fd, &info) == 0, info.st_mode & S_IFMT == S_IFREG else { throw OnlineError.storage }
        guard info.st_size <= limit else { throw OnlineError.tooLarge }
        guard info.st_size > 0 else { throw OnlineError.empty }
        guard let data = try? handle.read(upToCount: limit + 1), data.count == info.st_size
        else { throw OnlineError.storage }
        return data
    }

    private static func save(_ data: Data, to file: URL) throws {
        let directory = file.deletingLastPathComponent()
        let manager = FileManager.default
        do {
            try manager.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            guard directory.standardizedFileURL == directory.resolvingSymlinksInPath() else { throw OnlineError.storage }
            try manager.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directory.path)
            let temp = directory.appendingPathComponent(UUID().uuidString)
            guard manager.createFile(atPath: temp.path, contents: data, attributes: [.posixPermissions: 0o600]) else {
                throw OnlineError.storage
            }
            defer { try? manager.removeItem(at: temp) }
            guard rename(temp.path, file.path) == 0 else { throw OnlineError.storage }
        } catch { throw OnlineError.storage }
    }
}
