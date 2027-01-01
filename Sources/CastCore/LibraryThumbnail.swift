import Darwin
import Foundation
import ImageIO
import UniformTypeIdentifiers

/// Grid thumbnails stay small. Only the featured image uses a segmented
/// transfer to the TV or a signed binary transfer to a desktop.
public enum LibraryThumbnailProfile: Sendable {
    case legacyTV, television, desktop, backdrop

    public var width: Int {
        switch self {
        case .legacyTV: return 384
        case .television, .desktop: return 768
        case .backdrop: return 1920
        }
    }
    public var height: Int { width * 9 / 16 }
    public var byteLimit: Int {
        switch self {
        case .legacyTV, .television: return 24 * 1024
        case .desktop: return 64 * 1024
        case .backdrop: return 320 * 1024
        }
    }
}

/// One low-priority job at a time, including across socket reconnects. No
/// decoder ever receives a path, network URL or untrusted playback command.
final class LibraryThumbnail: @unchecked Sendable {
    private let profile: LibraryThumbnailProfile
    private static let queue = DispatchQueue(label: "MiTVCast.Thumbnail", qos: .utility)
    private let lock = NSLock()
    private var cancelled = false
    private var process: Process?

    init(profile: LibraryThumbnailProfile) {
        self.profile = profile
    }

    private func cancel() {
        lock.withLock {
            cancelled = true
            if let job = process, job.isRunning { kill(job.processIdentifier, SIGKILL) }
        }
    }

    func make(_ url: URL, video: Bool, executable: URL?,
              validate: @escaping @Sendable (Int32?) -> Bool) async -> Data? {
        await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                Self.queue.async { [self] in
                    let data: Data? = autoreleasepool {
                        guard !lock.withLock({ cancelled }), validate(nil) else { return nil }
                        let stem = url.deletingPathExtension()
                        for ext in ["jpg", "jpeg", "png", "JPG", "JPEG", "PNG"] {
                            guard !lock.withLock({ cancelled }) else { return nil }
                            if let cover = cover(stem.appendingPathExtension(ext)) {
                                return validate(nil) ? cover : nil
                            }
                        }
                        guard video, let executable else { return nil }
                        return frame(url, executable: executable, validate: validate)
                    }
                    continuation.resume(returning: data)
                }
            }
        } onCancel: { self.cancel() }
    }

    private func cover(_ url: URL) -> Data? {
        var before = stat()
        guard !url.lastPathComponent.hasPrefix("."),
              fstatat(AT_FDCWD, url.path, &before, AT_SYMLINK_NOFOLLOW_ANY) == 0,
              before.st_mode & S_IFMT == S_IFREG, before.st_nlink == 1,
              before.st_flags & UInt32(UF_HIDDEN) == 0, (1...8*1024*1024).contains(before.st_size),
              let flags = try? url.resourceValues(forKeys: [.isHiddenKey, .isAliasFileKey, .isSymbolicLinkKey]),
              flags.isHidden != true, flags.isAliasFile != true, flags.isSymbolicLink != true else { return nil }
        let fd = open(url.path, O_RDONLY | O_NOFOLLOW_ANY | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else { return nil }
        let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? handle.close() }
        func matches(_ info: stat) -> Bool {
            before.st_dev == info.st_dev && before.st_ino == info.st_ino &&
                before.st_size == info.st_size && before.st_flags == info.st_flags && info.st_nlink == 1 &&
                before.st_mtimespec.tv_sec == info.st_mtimespec.tv_sec &&
                before.st_mtimespec.tv_nsec == info.st_mtimespec.tv_nsec
        }
        var current = stat()
        guard fstat(fd, &current) == 0, matches(current),
              let bytes = try? handle.read(upToCount: Int(before.st_size)), bytes.count == before.st_size,
              let result = jpeg(bytes), fstat(fd, &current) == 0, matches(current),
              fstatat(AT_FDCWD, url.path, &current, AT_SYMLINK_NOFOLLOW_ANY) == 0, matches(current) else { return nil }
        return result
    }

    private func frame(_ url: URL, executable: URL, validate: (Int32?) -> Bool) -> Data? {
        let format: String
        switch url.pathExtension.lowercased() {
        case "mp4", "m4v", "mov", "3gp": format = "mov"
        case "mkv", "webm": format = "matroska"
        case "ts", "mts", "m2ts": format = "mpegts"
        case "mpeg", "mpg", "vob": format = "mpeg"
        case "avi", "flv": format = url.pathExtension.lowercased()
        case "wmv": format = "asf"
        case "ogv": format = "ogg"
        case "rmvb": format = "rm"
        default: return nil
        }
        let fd = open(url.path, O_RDONLY | O_NOFOLLOW_ANY | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else { return nil }
        let input = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? input.close() }
        guard validate(fd) else { return nil }
        let job = Process()
        let pipe = Pipe()
        job.executableURL = executable
        job.standardInput = input
        job.standardOutput = pipe
        job.standardError = FileHandle.nullDevice
        job.qualityOfService = .utility
        job.arguments = ["-nostdin", "-v", "error", "-protocol_whitelist", "fd", "-f", format,
                         "-threads", "1", "-max_pixels", "33554432", "-probesize", "2097152",
                         "-analyzeduration", "1000000", "-ss", "1", "-noaccurate_seek", "-i", "fd:",
                         "-map", "0:V:0", "-frames:v", "1", "-map_metadata", "-1", "-filter_threads", "1",
                         "-vf", "scale='min(iw,\(profile.width))':'min(ih,\(profile.height))':force_original_aspect_ratio=decrease",
                         "-threads", "1", "-c:v", "mjpeg", "-q:v", "3", "-f", "image2pipe", "pipe:1"]
        do {
            try lock.withLock {
                guard !cancelled else { throw CancellationError() }
                try job.run()
                process = job
            }
            DispatchQueue.global().asyncAfter(deadline: .now() + 3) { [weak self] in self?.cancel() }
            defer {
                if job.isRunning { cancel() }
                job.waitUntilExit()
                try? pipe.fileHandleForReading.close()
            }
            var bytes = Data()
            while let part = try pipe.fileHandleForReading.read(upToCount: 64 << 10), !part.isEmpty {
                // Preserve detail in the intermediate FFmpeg frame; enforce the
                // smaller wire budget after stripping metadata and re-encoding.
                guard bytes.count + part.count <= (profile == .backdrop ? 4 << 20 : 512 << 10) else { return nil }
                bytes.append(part)
            }
            job.waitUntilExit()
            guard job.terminationStatus == 0, !lock.withLock({ cancelled }), validate(fd) else { return nil }
            return jpeg(bytes)
        } catch { return nil }
    }

    // Decode only JPEG/PNG bytes, never a URL. Draw a clean raster so EXIF,
    // GPS data and embedded previews from a sidecar cannot reach the TV.
    private func jpeg(_ bytes: Data) -> Data? {
        guard bytes.starts(with: [0xff, 0xd8, 0xff]) || bytes.starts(with: [137, 80, 78, 71, 13, 10, 26, 10]),
              let source = CGImageSourceCreateWithData(bytes as CFData, nil),
              let type = CGImageSourceGetType(source) as String?,
              [UTType.jpeg.identifier, UTType.png.identifier].contains(type),
              let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = props[kCGImagePropertyPixelWidth] as? Int,
              let height = props[kCGImagePropertyPixelHeight] as? Int,
              (1...32768).contains(width), (1...32768).contains(height), width * height <= 32 << 20 else { return nil }
        let options: [CFString: Any] = [kCGImageSourceCreateThumbnailFromImageAlways: true,
                                       kCGImageSourceCreateThumbnailWithTransform: true,
                                       kCGImageSourceThumbnailMaxPixelSize: min(profile.width, max(width, height))]
        guard let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary) else { return nil }
        // Keep high-contrast detail at native resolution when possible. For
        // noisy footage step down gradually before resorting to grid size.
        if profile == .backdrop {
            for w in [profile.width, 1600, 1280, 960] {
                if let data = encode(image, width: w, height: w * 9 / 16, qualities: [0.91, 0.81, 0.71, 0.58]) {
                    return data
                }
            }
        }
        // On detailed scenes prefer a clean smaller image to an overcompressed backdrop.
        if profile != .legacyTV, image.width > 384 || image.height > 216,
           let data = encode(image, width: 768, height: 432, qualities: [0.88, 0.70, 0.54, 0.40]) {
            return data
        }
        return encode(image, width: 384, height: 216, qualities: [0.84, 0.65, 0.48, 0.32, 0.16])
            ?? encode(image, width: 256, height: 144, qualities: [0.46, 0.24])
    }

    private func encode(_ image: CGImage, width: Int, height: Int, qualities: [Double]) -> Data? {
        let scale = min(1.0, Double(width) / Double(image.width), Double(height) / Double(image.height))
        let w = max(1, Int((Double(image.width) * scale).rounded()))
        let h = max(1, Int((Double(image.height) * scale).rounded()))
        guard let context = CGContext(data: nil, width: w, height: h, bitsPerComponent: 8, bytesPerRow: 0,
                                      space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)
        else { return nil }
        context.interpolationQuality = .high
        context.draw(image, in: CGRect(x: 0, y: 0, width: w, height: h))
        guard let pixels = context.makeImage() else { return nil }
        for quality in qualities {
            guard !lock.withLock({ cancelled }) else { return nil }
            let output = NSMutableData()
            guard let dest = CGImageDestinationCreateWithData(output, UTType.jpeg.identifier as CFString, 1, nil)
            else { return nil }
            CGImageDestinationAddImage(dest, pixels, [kCGImageDestinationLossyCompressionQuality: quality] as CFDictionary)
            if CGImageDestinationFinalize(dest), output.length <= profile.byteLimit { return output as Data }
        }
        return nil
    }
}
