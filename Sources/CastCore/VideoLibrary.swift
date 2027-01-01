import Darwin
import Foundation

public struct LibraryItem: Codable, Sendable, Equatable {
    public let id: String
    public let name: String
    public let folder: Bool
    public let size: Int64
    /// Positive for a series, zero for a collection, absent for an ordinary folder or file.
    public var episodes: Int? = nil
}

public struct LibraryPage: Codable, Sendable, Equatable {
    public let id: String
    public let offset: Int
    public let total: Int
    public let items: [LibraryItem]
    /// Older desktop sources omit this flag and only accept ordinary art requests.
    public var backdrop: Int? = nil
}

public enum LibraryError: LocalizedError {
    case unavailable, invalid, changed, busy, differentTV, playback
    public var errorDescription: String? {
        switch self {
        case .unavailable: return "无法访问共享目录，请在 Mac 上重新选择。"
        case .invalid: return "项目已失效，请返回上一级并刷新。"
        case .changed: return "文件或文件夹已更改，请刷新后重试。"
        case .busy: return "Mac 正在投屏，请先停止当前播放。"
        case .differentTV: return "接收设备已变化，请重新选择共享目录。"
        case .playback: return "无法开始播放，请在 Mac 上检查视频和网络连接。"
        }
    }
}

/// A flattened movie or a series cover may sit below a different displayed parent.
private struct LibraryDirectory: Sendable, Equatable {
    let url: URL
    let device: dev_t
    let inode: ino_t

    var current: Bool {
        var info = stat()
        return fstatat(AT_FDCWD, url.path, &info, AT_SYMLINK_NOFOLLOW_ANY) == 0 &&
            info.st_mode & S_IFMT == S_IFDIR && info.st_flags & UInt32(UF_HIDDEN) == 0 &&
            info.st_dev == device && info.st_ino == inode
    }
}

/// The HTTP server and encoder validate the actual open file against the selection.
public struct LibraryVideo: Sendable {
    public let url: URL
    fileprivate let device: dev_t
    fileprivate let inode: ino_t
    fileprivate let parents: [LibraryDirectory]

    func matches(_ file: URL, _ info: stat) -> Bool {
        file == url && device == info.st_dev && inode == info.st_ino && parents.allSatisfy(\.current)
    }
}

/// Only opaque IDs issued to this TV can be requested. Never accept a relative
/// path from the network. Recheck the identity on entry and again at playback.
public actor VideoLibrary {
    public nonisolated let root: URL
    public static let pageSize = 32
    static let torrentLimit = 4 * 1024 * 1024

    private struct Entry: Sendable {
        let url: URL
        let device: dev_t
        let inode: ino_t
        let folder: Bool
        let size: Int64
        let torrent: Bool
        let modified: timespec

        let parents: [LibraryDirectory]

        var current: Bool { parents.allSatisfy(\.current) && sameObject(as: Entry(url)) }
        var stem: String { url.deletingPathExtension().lastPathComponent }
        var season: Bool { LibraryNames.season(url.lastPathComponent) }

        init?(_ url: URL, opened: Int32? = nil, parents: [LibraryDirectory] = []) {
            var info = stat()
            let result = opened.map { fstat($0, &info) } ??
                fstatat(AT_FDCWD, url.path, &info, AT_SYMLINK_NOFOLLOW_ANY)
            guard result == 0, info.st_flags & UInt32(UF_HIDDEN) == 0 else { return nil }
            let directory = info.st_mode & S_IFMT == S_IFDIR
            torrent = !directory && url.pathExtension.lowercased() == "torrent"
            guard directory || (info.st_mode & S_IFMT == S_IFREG && info.st_size > 0 &&
                   (torrent ? info.st_size <= VideoLibrary.torrentLimit :
                    VideoServer.mimeType(for: url) != "application/octet-stream")) else { return nil }
            self.url = url
            self.parents = parents
            device = info.st_dev
            inode = info.st_ino
            size = directory ? 0 : info.st_size
            folder = directory
            modified = info.st_mtimespec
        }

        func sameObject(as other: Entry?) -> Bool {
            guard let other else { return false }
            guard device == other.device, inode == other.inode, folder == other.folder else { return false }
            return !torrent || sameRevision(as: other)
        }

        func sameRevision(as other: Entry) -> Bool {
            size == other.size && modified.tv_sec == other.modified.tv_sec &&
                modified.tv_nsec == other.modified.tv_nsec
        }
    }

    private let base: Entry
    private var ids = [URL: String]()
    private var entries = [String: Entry]()
    // A folder's representative episode never becomes playable through its folder ID.
    private final class PreviewPage {
        var files = [String: Entry]()
    }
    private var thumbnailPage: PreviewPage?

    public init(root: URL) throws {
        // Foundation may abbreviate /private/var as /var, a system symlink.
        // Canonicalize the chosen root once. Children must never follow links.
        guard root.isFileURL, let path = realpath(root.path, nil) else { throw LibraryError.unavailable }
        defer { free(path) }
        let url = URL(fileURLWithPath: String(cString: path), isDirectory: true)
        guard let entry = Entry(url), entry.folder,
              FileManager.default.isReadableFile(atPath: url.path) else { throw LibraryError.unavailable }
        self.root = url
        base = entry
    }

    /// A per-peer index must refer to the same directory as the original grant.
    public nonisolated func sameRoot(as other: VideoLibrary) -> Bool {
        root == other.root && base.sameObject(as: other.base)
    }

    private func entry(_ id: String, folder: Bool) throws -> Entry {
        guard base.sameObject(as: Entry(root)) else { throw LibraryError.unavailable }
        guard let result = id.isEmpty ? base : entries[id], result.folder == folder else {
            throw LibraryError.invalid
        }
        guard result.current else { throw LibraryError.changed }
        return result
    }

    private static func ordered(_ lhs: Entry, _ rhs: Entry) -> Bool {
        if lhs.folder != rhs.folder { return lhs.folder }
        let order = lhs.url.lastPathComponent.localizedStandardCompare(rhs.url.lastPathComponent)
        return order == .orderedSame ? lhs.url.path < rhs.url.path : order == .orderedAscending
    }

    /// One level only. Stop probing once it is clear that a movie shelf would hide content.
    private func contents(_ parent: Entry, includeTorrents: Bool = true, probe: Bool = false) throws -> [Entry] {
        guard parent.current else { throw LibraryError.changed }
        let keys: Set<URLResourceKey> = [.isAliasFileKey, .isPackageKey, .isHiddenKey, .isReadableKey, .isSymbolicLinkKey]
        var failed = false
        guard let urls = FileManager.default.enumerator(at: parent.url, includingPropertiesForKeys: Array(keys),
            options: [.skipsHiddenFiles, .skipsSubdirectoryDescendants],
            errorHandler: { _, _ in failed = true; return false }) else { throw LibraryError.unavailable }
        let parents = parent.parents + [LibraryDirectory(url: parent.url, device: parent.device, inode: parent.inode)]
        var children = [Entry]()
        for case let url as URL in urls {
            try Task.checkCancellation()
            guard let candidate = Entry(url, parents: parents), includeTorrents || !candidate.torrent,
                  let flags = try? url.resourceValues(forKeys: keys),
                  flags.isAliasFile != true, flags.isPackage != true, flags.isHidden != true,
                  flags.isSymbolicLink != true, flags.isReadable == true else { continue }
            children.append(candidate)
            if probe && (candidate.folder || candidate.torrent || children.count > 3) { break }
        }
        guard !failed else { throw LibraryError.unavailable }
        guard parent.current else { throw LibraryError.changed }
        return children
    }

    private func movies(_ folder: Entry, includeTorrents: Bool) throws -> [Entry]? {
        guard folder.folder, !folder.season, !LibraryNames.recording(folder.url.lastPathComponent) else { return nil }
        let videos = try contents(folder, includeTorrents: includeTorrents, probe: true)
        guard (1...3).contains(videos.count),
              videos.allSatisfy({ !$0.folder && !$0.torrent && !LibraryNames.episode($0.stem) &&
                  !LibraryNames.recording($0.stem) }),
              videos.count == 1 || videos.contains(where: { LibraryNames.hasYear($0.stem) }) ||
                  videos.contains(where: { LibraryNames.extra($0.stem) }) else { return nil }
        return videos
    }

    /// Only inspect full contents for visible folders. Look one level further for seasons.
    private func cover(_ folder: Entry) throws -> (file: Entry, episodes: Int)? {
        let children = try contents(folder)
        let videos = children.filter { !$0.folder && !$0.torrent }
        let episodes = videos.filter { LibraryNames.episode($0.stem) }
        if let first = episodes.min(by: Self.ordered) { return (first, episodes.count) }
        if let first = videos.min(by: Self.ordered) { return (first, folder.season ? videos.count : 0) }

        let seasons = children.filter { $0.folder && $0.season }.sorted(by: Self.ordered)
        var representative: Entry?
        var count = 0
        for season in seasons {
            try Task.checkCancellation()
            let videos = try contents(season).filter { !$0.folder && !$0.torrent }
            let numbered = videos.filter { LibraryNames.episode($0.stem) }
            let group = numbered.isEmpty ? videos : numbered
            count += group.count
            if representative == nil { representative = group.min(by: Self.ordered) }
        }
        return representative.map { ($0, count) }
    }

    public func page(id: String, offset: Int, includeTorrents: Bool = false) throws -> LibraryPage {
        thumbnailPage = nil
        guard offset >= 0, offset.isMultiple(of: Self.pageSize) else { throw LibraryError.invalid }
        let parent = try entry(id, folder: true)
        // Date movies and explicitly named seasons before slicing into pages.
        // The actual URL, identity and ordering of the remaining items stay intact.
        let sortByYear = !parent.season && !LibraryNames.recording(parent.url.lastPathComponent)
        var children: [(file: Entry, year: Int)] = []
        for child in try contents(parent, includeTorrents: includeTorrents) {
            try Task.checkCancellation()
            let expanded = try? movies(child, includeTorrents: includeTorrents)
            let single = expanded?.count == 1 ? child.url.lastPathComponent : nil
            for file in expanded ?? [child] {
                let year: Int?
                if !sortByYear || file.torrent {
                    year = nil
                } else if file.folder {
                    // Never infer a series date from individual episodes, or
                    // date arbitrary parent folders that happen to contain digits.
                    year = file.season ? LibraryNames.movieYear(file.url.lastPathComponent) : nil
                } else {
                    year = LibraryNames.movieYear(file.stem, singleMovieFolder: single)
                }
                children.append((file, year ?? 0))
            }
        }
        children.sort {
            if $0.year != $1.year { return $0.year > $1.year }
            return Self.ordered($0.file, $1.file)
        }
        let previews = PreviewPage()
        let start = min(offset, max(0, (children.count - 1) / Self.pageSize * Self.pageSize))
        let items = try children.dropFirst(start).prefix(Self.pageSize).map { row in
            try Task.checkCancellation()
            let child = row.file
            let key: String
            if let old = ids[child.url], let prior = entries[old], child.parents == prior.parents,
               child.sameObject(as: prior) {
                key = old
            } else {
                if let old = ids[child.url] { entries.removeValue(forKey: old) }
                key = UUID().uuidString
                ids[child.url] = key
            }
            entries[key] = child
            let name = child.url.lastPathComponent.components(separatedBy: .controlCharacters).joined(separator: " ")
            var item = LibraryItem(id: key, name: name, folder: child.folder, size: child.size)
            if !child.folder {
                previews.files[key] = child
            } else if let art = try? cover(child) {
                previews.files[key] = art.file
                item.episodes = art.episodes
            }
            return item
        }
        try Task.checkCancellation()
        guard parent.current else { throw LibraryError.changed }
        thumbnailPage = previews
        return LibraryPage(id: id, offset: start, total: children.count, items: items, backdrop: 1)
    }

    public func isPreviewFolder(id: String) -> Bool {
        entries[id]?.folder == true && thumbnailPage?.files[id] != nil
    }

    public func thumbnail(id: String, executable: URL? = AACStream.executable,
                          profile: LibraryThumbnailProfile = .legacyTV) async -> Data? {
        guard let page = thumbnailPage, let file = page.files[id], !Task.isCancelled else { return nil }
        let data = await LibraryThumbnail(profile: profile).make(file.url, video: !file.torrent, executable: executable) { fd in
            guard file.parents.allSatisfy(\.current),
                  let current = Entry(file.url), file.sameObject(as: current),
                  file.sameRevision(as: current) else { return false }
            guard let fd else { return true }
            guard let opened = Entry(file.url, opened: fd) else { return false }
            return file.sameObject(as: opened) && file.sameRevision(as: opened)
        }
        return !Task.isCancelled && thumbnailPage === page ? data : nil
    }

    public func video(id: String) throws -> LibraryVideo {
        let file = try entry(id, folder: false)
        guard !file.torrent else { throw LibraryError.invalid }
        return LibraryVideo(url: file.url, device: file.device, inode: file.inode, parents: file.parents)
    }

    /// Read only the small metainfo file. The TV handles the torrent itself.
    public func torrent(id: String) throws -> Data {
        let file = try entry(id, folder: false)
        guard file.torrent else { throw LibraryError.invalid }
        let fd = open(file.url.path, O_RDONLY | O_NOFOLLOW_ANY | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else { throw LibraryError.changed }
        let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? handle.close() }
        guard file.sameObject(as: Entry(file.url, opened: fd)),
              let bytes = try handle.read(upToCount: Int(file.size)), bytes.count == file.size,
              file.sameObject(as: Entry(file.url, opened: fd)) else { throw LibraryError.changed }
        return bytes
    }
}
