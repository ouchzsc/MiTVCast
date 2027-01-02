import CastCore
import CryptoKit
import ImageIO
import SwiftUI
import UniformTypeIdentifiers

/// Original bytes are shared by all thumbnail sizes. Hash request URLs so
/// expiring query strings and subscription tokens never reach disk.
private struct VodArtworkDisk {
    private let directory: URL
    private let files = FileManager.default
    private var space = 0
    private var slots = 0

    init(directory: URL) {
        self.directory = directory.standardizedFileURL
    }

    private var entries: [URL] {
        let keys: [URLResourceKey] = [.contentModificationDateKey, .fileSizeKey, .isRegularFileKey]
        guard directory.path == directory.resolvingSymlinksInPath().path,
              let children = try? files.contentsOfDirectory(at: directory, includingPropertiesForKeys: keys)
        else { return [] }
        return children.filter { $0.pathExtension == "art" && $0.lastPathComponent.utf8.count == 68 &&
            (try? $0.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true }
    }

    mutating func clear() {
        for entry in entries { try? files.removeItem(at: entry) }
        space = 0
        slots = 0
    }

    private func file(_ url: URL) -> URL {
        let key = SHA256.hash(data: Data(url.absoluteString.utf8)).map { String(format: "%02x", $0) }.joined()
        return directory.appendingPathComponent(key + ".art")
    }

    func read(_ url: URL) -> Data? {
        let entry = file(url)
        guard entry.path == entry.resolvingSymlinksInPath().path,
              let info = try? entry.resourceValues(forKeys: [.contentModificationDateKey, .fileSizeKey, .isRegularFileKey]),
              info.isRegularFile == true, let size = info.fileSize, (1...(4 << 20)).contains(size),
              let date = info.contentModificationDate, Date().timeIntervalSince(date) < 7 * 86400,
              let input = try? FileHandle(forReadingFrom: entry) else { return nil }
        defer { try? input.close() }
        return try? input.read(upToCount: size)
    }

    mutating func store(_ data: Data, url: URL) {
        guard directory.path == directory.resolvingSymlinksInPath().path else { return }
        if space < data.count || slots == 0 {
            try? files.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            // Trim to a lower watermark, then account for new writes without
            // rescanning the directory every time a poster is downloaded.
            space = 128 << 20
            slots = 2048
            let keys: Set<URLResourceKey> = [.contentModificationDateKey, .fileSizeKey, .isRegularFileKey]
            let items = entries.compactMap { file -> (URL, Date, Int)? in
                guard let info = try? file.resourceValues(forKeys: keys), info.isRegularFile == true,
                      let date = info.contentModificationDate, let size = info.fileSize else { return nil }
                return (file, date, size)
            }
            for (entry, date, size) in items.sorted(by: { $0.1 > $1.1 }) {
                if slots <= 256 || size > space - (32 << 20) || Date().timeIntervalSince(date) >= 7 * 86400 {
                    try? files.removeItem(at: entry)
                } else {
                    slots -= 1
                    space -= size
                }
            }
        }
        let destination = file(url)
        guard destination.path == destination.resolvingSymlinksInPath().path else { return }
        if files.createFile(atPath: destination.path, contents: data, attributes: [.posixPermissions: 0o600]) {
            slots -= 1
            space -= data.count
        }
    }
}

actor VodArtworkImages {
    static let shared = VodArtworkImages()
    private var files: VodArtworkDisk
    private let decoded = NSCache<NSString, CGImage>()
    private let load: @Sendable (URL) async throws -> Data
    private var active = Set<URL>()
    private var waiting = [CheckedContinuation<Void, Never>]()
    private var generation = 0

    init(directory: URL = URL.cachesDirectory.appending(path: "MiTVCast/VodArtwork"),
         load: @escaping @Sendable (URL) async throws -> Data = { try await OnlineRequest.catalogData($0).data }) {
        files = VodArtworkDisk(directory: directory)
        decoded.totalCostLimit = 48 << 20
        decoded.countLimit = 160
        self.load = load
    }

    func clear() {
        generation += 1
        decoded.removeAllObjects()
        files.clear()
    }

    func image(_ url: URL, maxPixels: Int) async -> CGImage? {
        guard OnlineAddress.resolve(url.absoluteString) == url, !OnlineAddress.isMedia(url, kind: .vod) else { return nil }
        let pixels = min(2560, max(1, maxPixels))
        let key = "\(pixels):\(url.absoluteString)" as NSString
        let token = generation
        while !Task.isCancelled && token == generation {
            if let cached = decoded.object(forKey: key) { return cached }
            if active.count < 4 && !active.contains(url) { break }
            await withCheckedContinuation { waiting.append($0) }
        }
        guard !Task.isCancelled, token == generation else { return nil }
        active.insert(url)
        defer {
            active.remove(url)
            let ready = waiting
            waiting.removeAll()
            for request in ready { request.resume() }
        }
        let image: CGImage
        if let data = files.read(url), let stored = Self.decode(data, pixels: pixels) {
            image = stored
        } else {
            guard let data = try? await load(url), !Task.isCancelled, generation == token,
                  let downloaded = Self.decode(data, pixels: pixels) else { return nil }
            files.store(data, url: url)
            image = downloaded
        }
        decoded.setObject(image, forKey: key, cost: image.bytesPerRow * image.height)
        return image
    }

    static func decode(_ data: Data, pixels: Int) -> CGImage? {
        guard data.count <= 4 << 20, let source = CGImageSourceCreateWithData(data as CFData, nil),
              let type = CGImageSourceGetType(source) as String?,
              [UTType.jpeg, .png, .webP, .heic, .gif].contains(where: { $0.identifier == type }),
              let info = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = info[kCGImagePropertyPixelWidth] as? Int,
              let height = info[kCGImagePropertyPixelHeight] as? Int,
              (1...8192).contains(width), (1...8192).contains(height), width * height <= 36_000_000 else { return nil }
        return CGImageSourceCreateThumbnailAtIndex(source, 0, [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceShouldCacheImmediately: true,
            kCGImageSourceThumbnailMaxPixelSize: min(pixels, max(width, height))
        ] as CFDictionary)
    }
}

struct VodRemoteImage: View {
    let url: URL?
    let maxPixels: Int
    let fit: Bool
    var onLoaded: ((Bool) -> Void)? = nil

    private struct Request: Equatable {
        let url: URL?
        let pixels: Int
    }

    @State private var loaded: (Request, CGImage)?

    var body: some View {
        let request = Request(url: url, pixels: maxPixels)
        Color.clear.overlay {
            if let (source, image) = loaded, request == source {
                Image(decorative: image, scale: 1).resizable().interpolation(.high)
                    .aspectRatio(contentMode: fit ? .fit : .fill)
            }
        }
        .clipped()
        .accessibilityHidden(true)
        .task(id: request) { @MainActor in
            guard !Task.isCancelled else { return }
            guard loaded?.0 != request else { onLoaded?(true); return }
            loaded = nil
            onLoaded?(false)
            guard let url, let image = await VodArtworkImages.shared.image(url, maxPixels: maxPixels),
                  !Task.isCancelled else { return }
            loaded = (request, image)
            onLoaded?(true)
        }
    }
}
