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
        case .changed: return "视频或文件夹已更改，请刷新后重试。"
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

    private struct Entry {
        let url: URL
        let device: dev_t
        let inode: ino_t
        let folder: Bool
        let size: Int64

        init?(_ url: URL) {
            var info = stat()
            guard fstatat(AT_FDCWD, url.path, &info, AT_SYMLINK_NOFOLLOW_ANY) == 0,
                  info.st_flags & UInt32(UF_HIDDEN) == 0 else { return nil }
            let directory = info.st_mode & S_IFMT == S_IFDIR
            guard directory || (info.st_mode & S_IFMT == S_IFREG && info.st_size > 0 &&
                   VideoServer.mimeType(for: url) != "application/octet-stream") else { return nil }
            self.url = url
            device = info.st_dev
            inode = info.st_ino
            size = directory ? 0 : info.st_size
            folder = directory
        }

        func sameObject(as other: Entry?) -> Bool {
            guard let other else { return false }
            return device == other.device && inode == other.inode && folder == other.folder
        }
    }

    private let base: Entry
    private var ids = [URL: String]()
    private var entries = [String: Entry]()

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

    private func entry(_ id: String, folder: Bool) throws -> Entry {
        guard base.sameObject(as: Entry(root)) else { throw LibraryError.unavailable }
        guard let result = id.isEmpty ? base : entries[id], result.folder == folder else {
            throw LibraryError.invalid
        }
        guard result.sameObject(as: Entry(result.url)) else { throw LibraryError.changed }
        return result
    }

    public func page(id: String, offset: Int) throws -> LibraryPage {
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
            guard let candidate = Entry(url),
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
        return LibraryPage(id: id, offset: start, total: children.count, items: items)
    }

    public func video(id: String) throws -> LibraryVideo {
        let file = try entry(id, folder: false)
        return LibraryVideo(url: file.url, device: file.device, inode: file.inode)
    }
}
