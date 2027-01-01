import AVFoundation
import Darwin

/// One display per session. Frame delivery and parsing run off the main actor.
final class DesktopMedia: @unchecked Sendable {
    @MainActor let layer: AVSampleBufferDisplayLayer
    private let renderer: AVSampleBufferVideoRenderer
    private let videoLock = NSLock()
    private var format: CMVideoFormatDescription?
    private var ended = false
    private var accepted = 0

    // The main actor only samples the counter once a second.
    var frames: Int { videoLock.withLock { accepted } }

    @MainActor init() {
        let layer = AVSampleBufferDisplayLayer()
        layer.videoGravity = .resizeAspect
        layer.backgroundColor = CGColor(gray: 0, alpha: 1)
        self.layer = layer
        self.renderer = layer.sampleBufferRenderer
    }

    // Keep the last displayed image while waiting for the new IDR. A same-size
    // acknowledgment has no new parameter sets and must keep the current decoder.
    func prepareForResize() {
        videoLock.withLock {
            guard !ended else { return }
            renderer.flush()
            format = nil
        }
    }

    /// After dropping a reference frame, skip dependent frames until the
    /// encoder supplies an IDR with a fresh set of SPS/PPS headers.
    @discardableResult func submitVideo(_ data: Data, size: CGSize) -> Bool {
        videoLock.withLock {
            guard !ended else { return false }
            if renderer.requiresFlushToResumeDecoding || renderer.status == .failed {
                renderer.flush()
                format = nil
            }
            guard renderer.isReadyForMoreMediaData,
                  let frame = DesktopFrame(data),
                  let sample = try? frame.makeSample(format: &format, size: size) else {
                if format != nil { renderer.flush() }
                format = nil
                return false
            }
            renderer.enqueue(sample)
            guard renderer.status != .failed else { return false }
            accepted += 1
            return true
        }
    }

    @MainActor func stop() {
        videoLock.withLock {
            ended = true
            format = nil
            renderer.flush(removingDisplayedImage: true)
        }
    }
}

/// Convert a complete H.264 Annex B access unit to the length-prefixed format
/// expected by Core Media. Ranges are offsets relative to the first byte, even
/// when the caller supplies a Data slice with a nonzero startIndex.
struct DesktopFrame {
    let data: Data
    private var slices = [Range<Int>]()
    private var sps: Data?
    private var pps: Data?
    private var idr = false

    init?(_ data: Data) {
        guard (5...8_388_608).contains(data.count) else { return nil }
        self.data = data
        let valid = data.withUnsafeBytes { (bytes: UnsafeRawBufferPointer) -> Bool in
            guard let base = bytes.baseAddress else { return false }
            var i = 0
            while i < bytes.count, bytes[i] == 0 { i += 1 }
            guard i >= 2, i < bytes.count, bytes[i] == 1 else { return false }
            var start = i + 1
            // Scan large slices in bulk. A 0x01 is a delimiter only after
            // at least two zeros (not after the 00 00 03 escape sequence).
            i = start
            while i < bytes.count, let hit = memchr(base + i, 1, bytes.count - i) {
                let index = UnsafeRawPointer(hit) - base
                i = index + 1
                guard index >= start + 2, bytes[index - 1] == 0, bytes[index - 2] == 0 else { continue }
                var end = index - 2
                while end > start, bytes[end - 1] == 0 { end -= 1 }
                guard append(bytes, start..<end) else { return false }
                start = i
            }
            var end = bytes.count
            while end > start, bytes[end - 1] == 0 { end -= 1 }
            return append(bytes, start..<end)
        }
        guard valid, !slices.isEmpty, idr || (sps == nil && pps == nil) else { return nil }
    }

    private mutating func append(_ bytes: UnsafeRawBufferPointer, _ range: Range<Int>) -> Bool {
        guard range.count >= 2, bytes[range.lowerBound] & 0x80 == 0 else { return false }
        switch bytes[range.lowerBound] & 31 {
        case 7, 8:
            guard range.count < 65_536 else { return false }
            if bytes[range.lowerBound] & 31 == 7 { sps = Data(bytes[range]) }
            else { pps = Data(bytes[range]) }
        case 1, 5:
            let key = bytes[range.lowerBound] & 31 == 5
            guard slices.count < 1024, slices.isEmpty || key == idr else { return false }
            idr = key
            slices.append(range)
        case 6, 9, 10, 11, 12: break // SEI, delimiters and filler
        default: return false
        }
        return true
    }

    func makeSample(format: inout CMVideoFormatDescription?, size: CGSize) throws -> CMSampleBuffer? {
        if idr {
            guard let sps, let pps else { return nil }
            let next = try CMVideoFormatDescription(h264ParameterSets: [sps, pps])
            // The canvas and pointer mapping use the negotiated pixel dimensions.
            let pixels = next.dimensions
            guard CGFloat(pixels.width) == size.width, CGFloat(pixels.height) == size.height else { return nil }
            format = next
        }
        guard let format else { return nil }
        let length = slices.reduce(0) { $0 + 4 + $1.count }
        let block = try CMBlockBuffer(length: length, flags: .assureMemoryNow)
        try block.withUnsafeMutableBytes { output in
            data.withUnsafeBytes { (input: UnsafeRawBufferPointer) in
                var offset = 0
                for slice in slices {
                    output.storeBytes(of: UInt32(slice.count).bigEndian, toByteOffset: offset, as: UInt32.self)
                    offset += 4
                    output[offset..<(offset + slice.count)].copyBytes(from: input[slice])
                    offset += slice.count
                }
            }
        }
        let timing = CMSampleTimingInfo(duration: .invalid,
                                        presentationTimeStamp: CMClockGetTime(CMClockGetHostTimeClock()),
                                        decodeTimeStamp: .invalid)
        let sample = try CMSampleBuffer(dataBuffer: block, formatDescription: format,
                                        numSamples: 1, sampleTimings: [timing], sampleSizes: [length])
        sample.sampleAttachments[0][.displayImmediately] = true
        sample.sampleAttachments[0][.notSync] = !idr
        return sample
    }
}
