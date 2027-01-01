import Darwin
import Foundation
import ImageIO
import Testing
import UniformTypeIdentifiers
@testable import CastCore

struct LibraryThumbnailTests {
    private let fm = FileManager.default
    private static let ffmpeg = ProcessInfo.processInfo.environment["MITVCAST_FFMPEG"].map(URL.init(fileURLWithPath:))
        ?? AACStream.executable

    private func folder() throws -> URL {
        let dir = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try fm.createDirectory(at: dir, withIntermediateDirectories: false)
        return dir
    }

    private func image(_ type: UTType, width: Int = 1200, height: Int = 800, noise: Bool = false) throws -> Data {
        let context = try #require(CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: 0,
                                            space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue))
        context.setFillColor(red: 0.8, green: 0.7, blue: 0.3, alpha: 1)
        context.fill(CGRect(x: 0, y: 0, width: width, height: height))
        if noise {
            var state: UInt32 = 123
            let pixels = try #require(context.data).assumingMemoryBound(to: UInt32.self)
            for i in 0..<(context.bytesPerRow * height / 4) {
                state = 1664525 &* state &+ 1013904223
                pixels[i] = state
            }
        }
        let data = NSMutableData()
        let writer = try #require(CGImageDestinationCreateWithData(data, type.identifier as CFString, 1, nil))
        let exif = [kCGImagePropertyExifDictionary: [kCGImagePropertyExifUserComment: "private-comment"]]
        CGImageDestinationAddImage(writer, try #require(context.makeImage()), exif as CFDictionary)
        try #require(CGImageDestinationFinalize(writer))
        return data as Data
    }

    private func checkJPEG(_ data: Data?, profile: LibraryThumbnailProfile = .legacyTV,
                           size: (Int, Int)? = nil) throws {
        let bytes = try #require(data)
        #expect(bytes.count <= profile.byteLimit)
        let source = try #require(CGImageSourceCreateWithData(bytes as CFData, nil))
        #expect(CGImageSourceGetType(source) as String? == UTType.jpeg.identifier)
        let pixels = try #require(CGImageSourceCreateImageAtIndex(source, 0, nil))
        #expect((1...profile.width).contains(pixels.width) && (1...profile.height).contains(pixels.height))
        if let size {
            #expect(pixels.width == size.0 && pixels.height == size.1)
        }
        let props = try #require(CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any])
        #expect(!String(describing: props).contains("private-comment"))
        #expect(props[kCGImagePropertyGPSDictionary] == nil)
    }

    @Test func backdropProfilesLimitBytesPreserveAspectAndDoNotUpscale() async throws {
        let root = try folder()
        defer { try? fm.removeItem(at: root) }
        let video = root.appendingPathComponent("电影.mp4")
        let cover = root.appendingPathComponent("电影.png")
        try Data([1]).write(to: video)
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0)
        let id = try #require(page.items.first?.id)
        try image(.png, width: 1280, height: 720).write(to: cover)
        try checkJPEG(await library.thumbnail(id: id, executable: nil), size: (384, 216))
        for profile in [LibraryThumbnailProfile.desktop, .television] {
            try checkJPEG(await library.thumbnail(id: id, executable: nil, profile: profile),
                          profile: profile, size: (768, 432))
        }
        try image(.png, width: 128, height: 72).write(to: cover)
        for profile in [LibraryThumbnailProfile.legacyTV, .desktop, .television, .backdrop] {
            try checkJPEG(await library.thumbnail(id: id, executable: nil, profile: profile),
                          profile: profile, size: (128, 72))
        }
        try image(.png, width: 768, height: 432, noise: true).write(to: cover)
        let fallback = await library.thumbnail(id: id, executable: nil, profile: .television)
        try checkJPEG(fallback)
        try checkJPEG(await library.thumbnail(id: id, executable: nil, profile: .desktop), profile: .desktop)
    }

    @Test func highDefinitionBackdropsPreserveDetailWithinBothLimits() async throws {
        let root = try folder()
        defer { try? fm.removeItem(at: root) }
        try Data([1]).write(to: root.appendingPathComponent("电影.mp4"))
        let cover = root.appendingPathComponent("电影.png")
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0)
        #expect(page.backdrop == 1)
        let id = try #require(page.items.first?.id)
        #expect(LibraryThumbnailProfile.backdrop.byteLimit == 320 * 1024)
        for (width, height, w, h) in [(3840, 2160, 1920, 1080), (1920, 800, 1920, 800),
                                      (800, 1600, 540, 1080), (1280, 720, 1280, 720)] {
            try image(.png, width: width, height: height).write(to: cover)
            try checkJPEG(await library.thumbnail(id: id, executable: nil, profile: .backdrop),
                          profile: .backdrop, size: (w, h))
        }
        try image(.png, width: 1920, height: 1080, noise: true).write(to: cover)
        let noisy = try #require(await library.thumbnail(id: id, executable: nil, profile: .backdrop))
        try checkJPEG(noisy, profile: .backdrop)
        let source = try #require(CGImageSourceCreateWithData(noisy as CFData, nil))
        let pixels = try #require(CGImageSourceCreateImageAtIndex(source, 0, nil))
        #expect(pixels.width >= 960 && pixels.width * 9 == pixels.height * 16)
    }

    @Test(arguments: ["jpg", "jpeg", "png"])
    func reencodesSameNamedCoversWithoutMetadata(ext: String) async throws {
        let root = try folder()
        defer { try? fm.removeItem(at: root) }
        let original = try image(ext == "png" ? .png : .jpeg)
        try original.write(to: root.appendingPathComponent("旅行.2026.\(ext)"))
        for ext in ["mp4", "torrent"] {
            try Data([1]).write(to: root.appendingPathComponent("旅行.2026.\(ext)"))
        }
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0, includeTorrents: true)
        #expect(page.items.count == 2)
        for item in page.items {
            let jpeg = await library.thumbnail(id: item.id, executable: nil)
            try checkJPEG(jpeg)
            #expect(jpeg != original)
        }
    }

    @Test func refusesHiddenLinkedUnrelatedAndSwappedCoversAndMedia() async throws {
        let root = try folder()
        let other = try folder()
        defer { try? fm.removeItem(at: root); try? fm.removeItem(at: other) }
        let file = root.appendingPathComponent("movie.torrent")
        let cover = root.appendingPathComponent("movie.jpg")
        let outside = other.appendingPathComponent("movie.jpg")
        let bytes = try image(.jpeg)
        try Data([1]).write(to: file)
        try bytes.write(to: outside)
        try bytes.write(to: root.appendingPathComponent("poster.jpg"))
        try bytes.write(to: root.appendingPathComponent(".movie.jpg"))
        try bytes.write(to: root.appendingPathComponent("movie.torrent.jpg"))
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0, includeTorrents: true)
        let id = try #require(page.items.first?.id)
        #expect(await library.thumbnail(id: id) == nil)
        try fm.createSymbolicLink(at: cover, withDestinationURL: outside)
        #expect(await library.thumbnail(id: id) == nil)
        try fm.removeItem(at: cover)
        try fm.linkItem(at: outside, to: cover)
        #expect(await library.thumbnail(id: id) == nil)
        try fm.removeItem(at: cover)
        try bytes.write(to: cover)
        try #require(chflags(cover.path, UInt32(UF_HIDDEN)) == 0)
        #expect(await library.thumbnail(id: id) == nil)
        try #require(chflags(cover.path, 0) == 0)
        try checkJPEG(await library.thumbnail(id: id))
        try fm.moveItem(at: file, to: root.appendingPathComponent("moved.torrent"))
        try Data([2]).write(to: file)
        #expect(await library.thumbnail(id: id) == nil)
    }

    @Test func validatesCurrentPageAndAllDirectoryComponents() async throws {
        let root = try folder()
        defer { try? fm.removeItem(at: root) }
        let dir = root.appendingPathComponent("episodes")
        let moved = root.appendingPathComponent("moved")
        try fm.createDirectory(at: dir, withIntermediateDirectories: false)
        try image(.png).write(to: dir.appendingPathComponent("v0.png"))
        for i in 0...32 { try Data([1]).write(to: dir.appendingPathComponent("v\(i).mp4")) }
        let library = try VideoLibrary(root: root)
        let first = try await library.page(id: "", offset: 0)
        let parentID = try #require(first.items.first?.id)
        #expect(first.items.first?.episodes == 0)
        try checkJPEG(await library.thumbnail(id: parentID, executable: nil))
        let page = try await library.page(id: parentID, offset: 0)
        #expect(await library.thumbnail(id: parentID) == nil)
        #expect(await library.thumbnail(id: parentID, profile: .backdrop) == nil)
        let id = try #require(page.items.first?.id)
        try checkJPEG(await library.thumbnail(id: id, executable: nil))
        _ = try await library.page(id: parentID, offset: 32)
        #expect(await library.thumbnail(id: id) == nil)
        _ = try await library.page(id: parentID, offset: 0)
        try fm.moveItem(at: dir, to: moved)
        try fm.createSymbolicLink(at: dir, withDestinationURL: moved)
        #expect(await library.thumbnail(id: id) == nil)
    }

    @Test func seriesArtworkUsesFirstNumberedEpisodeAndExpiresOnReplacement() async throws {
        let root = try folder()
        defer { try? fm.removeItem(at: root) }
        let season = root.appendingPathComponent("剧集/Season 1")
        try fm.createDirectory(at: season, withIntermediateDirectories: true)
        for name in ["A-花絮", "S01E10", "S01E2"] {
            try Data([1]).write(to: season.appendingPathComponent(name + ".mkv"))
        }
        try image(.jpeg).write(to: season.appendingPathComponent("S01E2.jpg"))
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0)
        let series = try #require(page.items.first)
        #expect(series.episodes == 2)
        try checkJPEG(await library.thumbnail(id: series.id, executable: nil))
        let moved = root.appendingPathComponent(".old")
        try fm.moveItem(at: season, to: moved)
        try fm.createSymbolicLink(at: season, withDestinationURL: moved)
        #expect(await library.thumbnail(id: series.id, executable: nil) == nil)
        let updated = try await library.page(id: "", offset: 0)
        #expect(updated.items.first?.episodes == nil)
    }

    @Test(.enabled(if: LibraryThumbnailTests.ffmpeg != nil), arguments: ["mp4", "mkv"])
    func generatesVideoFrameFromPinnedDescriptorOnly(ext: String) async throws {
        let root = try folder()
        defer { try? fm.removeItem(at: root) }
        let file = root.appendingPathComponent("test.\(ext)")
        let tool = try #require(Self.ffmpeg)
        let job = Process()
        job.executableURL = tool
        job.arguments = ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=red:s=1920x1080:r=5:d=2",
                         "-c:v", "mpeg4", "-threads", "1", file.path]
        try job.run()
        job.waitUntilExit()
        try #require(job.terminationStatus == 0)
        // Even a video disguised as a torrent must never be decoded as a movie.
        try fm.copyItem(at: file, to: root.appendingPathComponent("seed.torrent"))
        let library = try VideoLibrary(root: root)
        let page = try await library.page(id: "", offset: 0, includeTorrents: true)
        let id = try #require(page.items.first { $0.name == file.lastPathComponent }?.id)
        let seed = try #require(page.items.first { $0.name == "seed.torrent" }?.id)
        #expect(await library.thumbnail(id: seed, executable: tool) == nil)
        try checkJPEG(await library.thumbnail(id: id, executable: tool), size: (384, 216))
        try checkJPEG(await library.thumbnail(id: id, executable: tool, profile: .desktop),
                      profile: .desktop, size: (768, 432))
        try checkJPEG(await library.thumbnail(id: id, executable: tool, profile: .backdrop),
                      profile: .backdrop, size: (1920, 1080))
        try image(.jpeg).write(to: root.appendingPathComponent("test.jpg"))
        try checkJPEG(await library.thumbnail(id: id, executable: nil))
        try Data([4, 5, 6]).write(to: file)
        #expect(await library.thumbnail(id: id, executable: tool) == nil)
    }
}
