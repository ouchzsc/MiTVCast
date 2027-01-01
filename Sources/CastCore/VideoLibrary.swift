import Darwin
import Foundation

public struct LibraryItem: Codable, Sendable, Equatable {
    public let id: String
    public let name: String
    public let folder: Bool
    public let size: Int64
}

public struct LibraryPage: Codable, Sendable, Equatable {
    public let id: String
    public let offset: Int
    public let total: Int
    public let items: [LibraryItem]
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

/// The HTTP server and encoder validate the actual open file against the selection.
public struct LibraryVideo: Sendable {
    public let url: URL
    fileprivate let device: dev_t
    fileprivate let inode: ino_t

    func matches(_ file: URL, _ info: stat) -> Bool {
        file == url && device == info.st_dev && inode == info.st_ino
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

        init?(_ url: URL, opened: Int32? = nil) {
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
    private var thumbnailPage: (parent: Entry, ids: Set<String>)?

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
        guard result.sameObject(as: Entry(result.url)) else { throw LibraryError.changed }
        return result
    }

    public func page(id: String, offset: Int, includeTorrents: Bool = false) throws -> LibraryPage {
        thumbnailPage = nil
        guard offset >= 0, offset.isMultiple(of: Self.pageSize) else { throw LibraryError.invalid }
        let parent = try entry(id, folder: true)
        let keys: Set<URLResourceKey> = [.isAliasFileKey, .isPackageKey, .isHiddenKey, .isReadableKey, .isSymbolicLinkKey]
        guard let urls = try? FileManager.default.contentsOfDirectory(at: parent.url,
                includingPropertiesForKeys: Array(keys), options: [.skipsHiddenFiles]) else {
            throw LibraryError.unavailable
        }
        var children = [Entry]()
        for url in urls {
            try Task.checkCancellation()
            guard let candidate = Entry(url), includeTorrents || !candidate.torrent,
                  let flags = try? url.resourceValues(forKeys: keys),
                  flags.isAliasFile != true, flags.isPackage != true, flags.isHidden != true,
                  flags.isSymbolicLink != true, flags.isReadable == true else { continue }
            children.append(candidate)
        }
        children.sort {
            if $0.folder != $1.folder { return $0.folder }
            return $0.url.lastPathComponent.localizedStandardCompare($1.url.lastPathComponent) == .orderedAscending
        }
        guard parent.sameObject(as: Entry(parent.url)) else { throw LibraryError.changed }
        let start = min(offset, max(0, (children.count - 1) / Self.pageSize * Self.pageSize))
        let items = children.dropFirst(start).prefix(Self.pageSize).map { child in
            let key: String
            if let old = ids[child.url], child.sameObject(as: entries[old]) {
                key = old
            } else {
                if let old = ids[child.url] { entries.removeValue(forKey: old) }
                key = UUID().uuidString
                ids[child.url] = key
            }
            entries[key] = child
            let name = child.url.lastPathComponent.components(separatedBy: .controlCharacters).joined(separator: " ")
            return LibraryItem(id: key, name: name, folder: child.folder, size: child.size)
        }
        thumbnailPage = (parent, Set(items.filter { !$0.folder }.map(\.id)))
        return LibraryPage(id: id, offset: start, total: children.count, items: items)
    }

    public func thumbnail(id: String, executable: URL? = AACStream.executable) async -> Data? {
        guard let page = thumbnailPage, page.ids.contains(id), let file = entries[id], !file.folder,
              !Task.isCancelled else { return nil }
        let parent = page.parent
        let data = await LibraryThumbnail().make(file.url, video: !file.torrent, executable: executable) { [base] fd in
            guard base.sameObject(as: Entry(base.url)), parent.sameObject(as: Entry(parent.url)),
                  let current = Entry(file.url), file.sameObject(as: current),
                  file.sameRevision(as: current) else { return false }
            guard let fd else { return true }
            guard let opened = Entry(file.url, opened: fd) else { return false }
            return file.sameObject(as: opened) && file.sameRevision(as: opened)
        }
        return !Task.isCancelled && thumbnailPage?.ids.contains(id) == true ? data : nil
    }

    public func video(id: String) throws -> LibraryVideo {
        let file = try entry(id, folder: false)
        guard !file.torrent else { throw LibraryError.invalid }
        return LibraryVideo(url: file.url, device: file.device, inode: file.inode)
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
