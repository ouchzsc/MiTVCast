import AVFoundation

/// One display per session. Frame delivery and parsing run off the main actor.
final class DesktopMedia: @unchecked Sendable {
    @MainActor let layer: AVSampleBufferDisplayLayer
    private let renderer: AVSampleBufferVideoRenderer
    private let videoLock = NSLock()
    private var format: CMVideoFormatDescription?
    private var ended = false

    @MainActor init() {
        let layer = AVSampleBufferDisplayLayer()
        layer.videoGravity = .resizeAspect
        layer.backgroundColor = CGColor(gray: 0, alpha: 1)
        self.layer = layer
        self.renderer = layer.sampleBufferRenderer
    }

    /// After dropping a reference frame, skip dependent frames until the
    /// encoder supplies an IDR with a fresh set of SPS/PPS headers.
    func submitVideo(_ data: Data, size: CGSize) -> Bool {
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
            return renderer.status != .failed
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
            var start: Int?
            var zeros = 0
            for i in bytes.indices {
                let b = bytes[i]
                if b == 0 { zeros += 1; continue }
                if b == 1 && zeros >= 2 {
                    if let start, !append(bytes, start..<(i - zeros)) { return false }
                    start = i + 1
                } else if start == nil {
                    return false
                }
                zeros = 0
            }
            guard let start else { return false }
            return append(bytes, start..<(bytes.count - zeros))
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
