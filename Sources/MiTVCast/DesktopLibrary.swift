import AVFoundation
import CastCore
import Foundation
import ImageIO
import Observation
import UniformTypeIdentifiers

struct LibraryPlayback: Equatable {
    let active, paused: Bool
    let elapsed, duration: Int

    static let ended = LibraryPlayback(active: false, paused: false, elapsed: 0, duration: 0)

    var wire: String { "state,\(active ? 1 : 0),\(paused ? 1 : 0),\(elapsed),\(duration)" }

    static func parse(_ reply: String) throws -> Self {
        let fields = reply.split(separator: ",", omittingEmptySubsequences: false)
        guard fields.count == 5, fields[0] == "state",
              ["0","1"].contains(fields[1]), ["0","1"].contains(fields[2]),
              fields[1] == "1" || fields[2] == "0",
              let elapsed = Int(fields[3]), let duration = Int(fields[4]),
              (0...Int(Int32.max)).contains(elapsed), (0...Int(Int32.max)).contains(duration) else {
            throw PeerFailure("无法读取电视播放进度。")
        }
        return Self(active: fields[1] == "1", paused: fields[2] == "1", elapsed: elapsed, duration: duration)
    }
}

/// A TV bookmark never grants access to another computer. The user explicitly
/// selects a desktop share, with separate opaque file IDs per discovered host.
@MainActor @Observable
final class DesktopLibrary {
    private struct Share: Codable {
        let bookmark: Data
        let inode: UInt64
        let volume: String
        static func identity(_ url: URL) throws -> (UInt64, String) {
            let keys = try url.resourceValues(forKeys: [.volumeUUIDStringKey])
            var info = stat()
            guard fstatat(AT_FDCWD, url.path, &info, AT_SYMLINK_NOFOLLOW_ANY) == 0 else {
                throw LibraryError.unavailable
            }
            return (info.st_ino, keys.volumeUUIDString ?? String(info.st_dev))
        }
    }

    private final class Reader {
        let address: String
        let library: VideoLibrary
        var blobs = [LibraryBlob]()
        var backdrop: LibraryBlob?
        var stream: (id: String, server: VideoServer)?
        var inFlight = 0
        init(address: String, library: VideoLibrary) {
            self.address = address
            self.library = library
        }
        func end() {
            stream?.server.stop()
            stream = nil
            blobs.forEach { $0.stop() }
            blobs.removeAll()
            backdrop?.stop()
            backdrop = nil
        }
    }

    private struct Art: Codable {
        let image: Data?
        let duration: Int
    }

    private static let preference = "MiTVCast.desktopLibrary.v1"
    private static let localPreference = "MiTVCast.localLibrary.v1"
    @ObservationIgnored private let defaults: UserDefaults
    @ObservationIgnored private let link: PeerControl
    @ObservationIgnored private let executable: URL?
    private let television: FolderShare?
    @ObservationIgnored weak var owner: CastController?
    private var shared: VideoLibrary?
    private var selected: VideoLibrary?
    @ObservationIgnored private var readers = [String: Reader]()
    @ObservationIgnored private var checking: Task<Void, Never>?
    @ObservationIgnored private var casting: (source: String, id: String, ticket: UUID)?
    @ObservationIgnored private var previews = 0
    // Only `shared` may issue grants to peers. Picking a folder on this Mac
    // must never change what an existing computer or TV can browse.
    var root: URL? { shared?.root }
    private var local: VideoLibrary? { selected ?? shared ?? television?.localLibrary }
    var localRoot: URL? { local?.root }
    var hasLocalSelection: Bool { selected != nil }

    init(defaults: UserDefaults, link: PeerControl, television: FolderShare? = nil,
         executable: URL? = AACStream.executable) {
        self.executable = executable
        self.defaults = defaults
        self.link = link
        self.television = television
        link.libraryAccessChanged = { [weak self] in self?.prune() }
        link.libraryHandler = { [weak self] sender, address, value in
            guard let self else { throw LibraryError.unavailable }
            do { return try await self.serve(sender: sender, address: address, value: value) }
            catch let failure as PeerFailure { throw failure }
            catch let error as LibraryError { throw PeerFailure(error.localizedDescription) }
            catch { throw PeerFailure("无法读取共享内容，请在片源电脑检查共享设置。") }
        }
        shared = restore(Self.preference)
        selected = restore(Self.localPreference)
    }

    private func restore(_ key: String) -> VideoLibrary? {
        guard let data = defaults.data(forKey: key) else { return nil }
        do {
            let saved = try JSONDecoder().decode(Share.self, from: data)
            var stale = false
            let url = try URL(resolvingBookmarkData: saved.bookmark, options: [.withoutUI, .withoutMounting],
                              relativeTo: nil, bookmarkDataIsStale: &stale)
            let library = try VideoLibrary(root: url)
            guard !stale, try Share.identity(library.root) == (saved.inode, saved.volume) else {
                throw LibraryError.changed
            }
            return library
        } catch {
            defaults.removeObject(forKey: key)
            return nil
        }
    }

    private func save(_ url: URL, for key: String) throws -> VideoLibrary {
        let library = try VideoLibrary(root: url)
        let (inode, volume) = try Share.identity(library.root)
        let item = Share(bookmark: try library.root.bookmarkData(options: .minimalBookmark),
                         inode: inode, volume: volume)
        defaults.set(try JSONEncoder().encode(item), forKey: key)
        return library
    }

    func selectLocalFolder(_ url: URL) throws {
        selected = try save(url, for: Self.localPreference)
    }

    func clearLocalFolder() {
        selected = nil
        defaults.removeObject(forKey: Self.localPreference)
    }

    func share(_ url: URL) throws {
        let library = try save(url, for: Self.preference)
        disconnect()
        shared = library
    }

    func stop() {
        disconnect()
        shared = nil
        defaults.removeObject(forKey: Self.preference)
    }

    func disconnect() {
        checking?.cancel()
        checking = nil
        for reader in readers.values { reader.end() }
        readers.removeAll()
        endCast()
    }

    deinit { checking?.cancel() }

    private func endCast() {
        guard let ticket = casting?.ticket else { return }
        casting = nil
        owner?.releaseLibrarySession(ticket)
    }

    private func prune() {
        for (sender, reader) in readers where !link.allowsLibrary(from: sender, address: reader.address) {
            reader.end()
            readers[sender] = nil
            if casting?.source == sender { endCast() }
        }
        if readers.isEmpty {
            checking?.cancel()
            checking = nil
        }
    }

    private func reader(for sender: String, at address: String) throws -> Reader {
        prune()
        guard link.allowsLibrary(from: sender, address: address) else { throw LibraryError.invalid }
        guard let shared else { throw PeerFailure("这台电脑还没有共享视频。") }
        if let reader = readers[sender] { return reader }
        guard readers.count < 16 else { throw PeerFailure("正在访问共享目录的电脑过多。") }
        let library = try VideoLibrary(root: shared.root)
        guard shared.sameRoot(as: library) else { throw LibraryError.changed }
        let reader = Reader(address: address, library: library)
        readers[sender] = reader
        if checking == nil {
            checking = Task { [weak self] in
                while !Task.isCancelled {
                    do { try await Task.sleep(for: .seconds(1)) } catch { return }
                    guard let self else { return }
                    self.prune()
                }
            }
        }
        return reader
    }

    private func serve(sender: String, address: String, value: String) async throws -> String {
        // PeerMessage has already validated the command, UUIDs, IP and bounds.
        let fields = value.components(separatedBy: ",")
        guard fields.count >= 2 else { throw LibraryError.invalid }
        let reader = try reader(for: sender, at: address)
        guard reader.inFlight < 8 else { throw LibraryError.busy }
        reader.inFlight += 1
        defer { reader.inFlight -= 1 }
        let library = reader.library, id = fields[1]
        func check() throws {
            guard readers[sender] === reader, link.allowsLibrary(from: sender, address: address) else {
                throw LibraryError.changed
            }
        }
        func publish<T: Encodable>(_ object: T) throws -> String {
            try check()
            let blob = try LibraryBlob(data: JSONEncoder().encode(object), localIP: LibraryBlob.localIP(for: address),
                                       peerIP: address)
            if reader.blobs.count >= 32 { reader.blobs.removeFirst().stop() }
            reader.blobs.append(blob)
            return blob.offer
        }
        switch fields[0] {
        case "list":
            guard fields.count == 3, let offset = Int(fields[2]) else { throw LibraryError.invalid }
            reader.backdrop?.stop()
            reader.backdrop = nil
            return try publish(await library.page(id: id == "-" ? "" : id, offset: offset))
        case "art":
            let art = try await inspect(library, id: id)
            return try publish(art)
        case "backdrop":
            // One active background per reader. Reuse the current page's
            // thumbnail grant, including for a collection's representative.
            guard let jpeg = await library.thumbnail(id: id, executable: executable, profile: .backdrop)
            else { throw LibraryError.unavailable }
            try check()
            let blob = try LibraryBlob(data: jpeg, localIP: LibraryBlob.localIP(for: address), peerIP: address)
            reader.backdrop?.stop()
            reader.backdrop = blob
            return blob.offer
        case "open":
            let video = try await library.video(id: id)
            try check()
            let server = VideoServer()
            let url = try await server.start(file: video.url, localIP: LibraryBlob.localIP(for: address),
                                             tvIP: address, selection: video)
            try check()
            let offer = try LibraryBlob.streamOffer(url)
            reader.stream?.server.stop()
            reader.stream = (id, server)
            return offer
        case "close":
            if reader.stream?.id == id {
                reader.stream?.server.stop()
                reader.stream = nil
            }
            return "ok"
        case "cast":
            guard fields.count == 3, let group = owner?.televisions.first(where: { $0.id == fields[2] }) else {
                throw PeerFailure("片源电脑没有发现这台电视，请确认电视在线。")
            }
            let video = try await library.video(id: id)
            try check()
            return try await beginCast(source: sender, id: id, video: video, tv: group.primary).wire
        default:
            let seconds = fields.count == 3 ? Int(fields[2]) ?? -1 : 0
            return try await operate(source: sender, id: id, action: fields[0], seconds: seconds).wire
        }
    }

    private func fetch(_ peer: PeerComputer, _ request: String) async throws -> Data {
        guard let address = peer.address else { throw PeerFailure("片源电脑已离线。") }
        let offer = try await link.libraryRequest(peer, value: request)
        let data = try await LibraryBlob.fetch(offer, from: address)
        guard link.computers.contains(where: { $0.id == peer.id && $0.address == address && $0.canControl }) else {
            throw PeerFailure("电脑地址或权限已变化，请重新选择。")
        }
        try Task.checkCancellation()
        return data
    }

    static func decodePage(_ data: Data, folder: String, offset: Int) throws -> LibraryPage {
        guard data.count <= 128 * 1024, let result = try? JSONDecoder().decode(LibraryPage.self, from: data),
              result.id == folder, (0...Int(Int32.max)).contains(result.total),
              result.offset >= 0, result.offset.isMultiple(of: VideoLibrary.pageSize),
              result.offset == min(offset, max(0, result.total - 1) / VideoLibrary.pageSize * VideoLibrary.pageSize),
              result.items.count == min(result.total - result.offset, VideoLibrary.pageSize) else {
            throw LibraryError.invalid
        }
        var issued = Set<UUID>()
        for item in result.items {
            guard let uuid = UUID(uuidString: item.id), uuid != UUID(uuid: (0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0)),
                  issued.insert(uuid).inserted, !item.name.isEmpty, item.name.utf8.count <= 1024,
                  !item.name.contains("/"), item.name.rangeOfCharacter(from: .controlCharacters) == nil,
                  item.folder ? item.size == 0 : item.size > 0 else { throw LibraryError.invalid }
            if let count = item.episodes {
                guard item.folder, (0...Int(Int32.max)).contains(count) else { throw LibraryError.invalid }
            }
        }
        return result
    }

    func page(_ peer: PeerComputer?, folder: String, offset: Int) async throws -> LibraryPage {
        if let peer {
            let command = "list,\(folder.isEmpty ? "-" : folder),\(offset)"
            let payload = try await fetch(peer, command)
            return try Self.decodePage(payload, folder: folder, offset: offset)
        }
        guard let local else { throw PeerFailure("请先为本机片库选择文件夹。") }
        let page = try await local.page(id: folder, offset: offset)
        guard self.local === local else { throw LibraryError.changed }
        return page
    }

    private func inspect(_ library: VideoLibrary, id: String) async throws -> Art {
        if await library.isPreviewFolder(id: id) {
            let image = await library.thumbnail(id: id, executable: executable, profile: .desktop)
            return Art(image: image, duration: 0)
        }
        let selection = try await library.video(id: id)
        async let cover = library.thumbnail(id: id, executable: executable, profile: .desktop)
        var time = 0.0
        if ["mp4", "mov", "m4v", "3gp"].contains(selection.url.pathExtension.lowercased()) {
            let asset = AVURLAsset(url: selection.url)
            time = (try? await asset.load(.duration))?.seconds ?? 0
        }
        if !time.isFinite || time <= 0 || time >= 1e8 {
            time = await selection.probeDuration(executable: executable) ?? 0
        }
        let duration = time > 0 && time < 1e8 ? Int(time.rounded(.up)) : 0
        let image = await cover
        _ = try await library.video(id: id)
        return Art(image: image, duration: duration)
    }

    func preview(_ peer: PeerComputer?, id: String) async throws -> (image: Data?, duration: Int) {
        while previews >= 3 { try await Task.sleep(for: .milliseconds(35)) }
        try Task.checkCancellation()
        previews += 1
        defer { previews -= 1 }
        let art: Art
        if let peer {
            let data = try await fetch(peer, "art,\(id)")
            guard data.count <= 128 * 1024, let decoded = try? JSONDecoder().decode(Art.self, from: data),
                  (0...Int(Int32.max)).contains(decoded.duration) else { throw LibraryError.invalid }
            if let image = decoded.image {
                guard image.count <= 64 * 1024, image.starts(with: [0xff, 0xd8, 0xff]),
                      let source = CGImageSourceCreateWithData(image as CFData, nil),
                      let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
                      let width = props[kCGImagePropertyPixelWidth] as? Int,
                      let height = props[kCGImagePropertyPixelHeight] as? Int,
                      (1...2048).contains(width), (1...2048).contains(height) else { throw LibraryError.invalid }
            }
            art = decoded
        } else {
            guard let local else { throw LibraryError.unavailable }
            art = try await inspect(local, id: id)
            guard self.local === local else { throw LibraryError.changed }
        }
        return (art.image, art.duration)
    }

    // Check dimensions before creating a full-size bitmap from a remote JPEG.
    static func validBackdrop(_ bytes: Data) -> Bool {
        let profile = LibraryThumbnailProfile.backdrop
        guard bytes.count <= profile.byteLimit, bytes.starts(with: [0xff, 0xd8, 0xff]),
              bytes.suffix(2).elementsEqual([0xff, 0xd9]),
              let source = CGImageSourceCreateWithData(bytes as CFData, nil),
              CGImageSourceGetType(source) as String? == UTType.jpeg.identifier,
              CGImageSourceGetCount(source) == 1,
              let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = props[kCGImagePropertyPixelWidth] as? Int,
              let height = props[kCGImagePropertyPixelHeight] as? Int else { return false }
        return (1...profile.width).contains(width) && (1...profile.height).contains(height)
    }

    func backdrop(_ peer: PeerComputer?, id: String) async throws -> Data? {
        try Task.checkCancellation()
        if let peer {
            let bytes = try await fetch(peer, "backdrop,\(id)")
            guard Self.validBackdrop(bytes) else { throw LibraryError.invalid }
            return bytes
        }
        guard let local else { throw LibraryError.unavailable }
        let bytes = await local.thumbnail(id: id, executable: executable, profile: .backdrop)
        guard self.local === local else { throw LibraryError.changed }
        return bytes
    }

    func playURL(_ peer: PeerComputer?, id: String) async throws -> URL {
        if let peer {
            guard let address = peer.address else { throw PeerFailure("片源电脑已离线。") }
            return try await LibraryBlob.streamURL(link.libraryRequest(peer, value: "open,\(id)"), from: address)
        }
        guard let local else { throw LibraryError.unavailable }
        let video = try await local.video(id: id)
        guard self.local === local else { throw LibraryError.changed }
        return video.url
    }

    func close(_ peer: PeerComputer?, id: String) async {
        guard let peer else { return }
        _ = try? await link.libraryRequest(peer, value: "close,\(id)")
    }

    func cast(_ peer: PeerComputer?, id: String, to tv: Renderer) async throws -> LibraryPlayback {
        if let peer {
            return try await LibraryPlayback.parse(link.libraryRequest(peer, value: "cast,\(id),\(tv.ip)"))
        }
        guard let local else { throw LibraryError.unavailable }
        let video = try await local.video(id: id)
        guard self.local === local else { throw LibraryError.changed }
        return try await beginCast(source: "", id: id, video: video, tv: tv)
    }

    private func beginCast(source: String, id: String, video: LibraryVideo, tv: Renderer) async throws -> LibraryPlayback {
        guard let owner, !owner.computers.updating, !owner.busy, !owner.checkingAudio else {
            throw LibraryError.busy
        }
        guard owner.televisions.contains(where: { $0.services.contains(tv) }) else {
            throw PeerFailure("片源电脑没有发现这台电视，请确认电视在线。")
        }
        // Only a confirmed selection for the very same TV may replace a cast.
        // Resolve and validate the new file before stopping the current one.
        _ = try VideoServer.mediaID(for: video.url, selection: video)
        if owner.active {
            guard owner.selected?.ip == tv.ip else { throw PeerFailure("片源电脑正在向另一台电视投屏。") }
            let granted = source.isEmpty ? local : shared
            let reader = readers[source]
            await owner.perform(.stop)
            guard !owner.active, !owner.busy, (source.isEmpty ? local : shared) === granted,
                  reader === readers[source] else {
                throw LibraryError.changed
            }
            if !source.isEmpty {
                guard let reader, link.allowsLibrary(from: source, address: reader.address) else {
                    throw LibraryError.changed
                }
            }
        }
        let ticket = UUID()
        casting = (source, id, ticket)
        do {
            try await owner.playFromLibrary(video, on: tv, session: ticket)
            prune()
            guard casting?.ticket == ticket, owner.librarySession == ticket else { throw LibraryError.changed }
            return snapshot(owner)
        } catch {
            if casting?.ticket == ticket { endCast() }
            throw error
        }
    }

    func control(_ peer: PeerComputer?, id: String, action: String, seconds: Int = 0) async throws -> LibraryPlayback {
        guard ["state","pause","resume","seek","stop"].contains(action), seconds >= 0 else { throw LibraryError.invalid }
        if let peer {
            let command = action == "seek" ? "seek,\(id),\(seconds)" : "\(action),\(id)"
            return try await LibraryPlayback.parse(link.libraryRequest(peer, value: command))
        }
        return try await operate(source: "", id: id, action: action, seconds: seconds)
    }

    private func snapshot(_ player: CastController) -> LibraryPlayback {
        LibraryPlayback(active: player.active, paused: player.paused, elapsed: max(0, player.elapsed),
                        duration: max(0, player.duration))
    }

    private func operate(source: String, id: String, action: String, seconds: Int) async throws -> LibraryPlayback {
        guard let owner, let session = casting, session.source == source, session.id == id,
              owner.active, owner.librarySession == session.ticket else { return .ended }
        if action == "state" { return snapshot(owner) }
        guard !owner.busy, !owner.computers.updating else { throw LibraryError.busy }
        switch action {
        case "stop": await owner.perform(.stop)
        case "pause", "resume":
            guard owner.playing else { throw LibraryError.busy }
            if owner.paused != (action == "pause") { await owner.perform(.toggle) }
        case "seek":
            guard owner.playing, owner.duration > 0, seconds >= 0 else {
                throw PeerFailure("当前视频暂时无法跳转。")
            }
            await owner.perform(.seek(min(seconds, owner.duration - 1)))
        default: throw LibraryError.invalid
        }
        guard owner.active, owner.librarySession == session.ticket else { return .ended }
        if owner.warning != nil { throw PeerFailure("电视未确认播放操作，请稍后重试。") }
        return snapshot(owner)
    }
}
