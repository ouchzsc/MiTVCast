import AVFoundation

/// One renderer per stream. Moonlight drives video and audio on independent
/// threads. Only the view hierarchy and the user's controls need the main actor.
final class DesktopMedia: @unchecked Sendable {
    @MainActor let layer: AVSampleBufferDisplayLayer
    private let renderer: AVSampleBufferVideoRenderer
    private let videoLock = NSLock()
    private var format: CMVideoFormatDescription?
    private var ended = false
    private let audio = DesktopAudio()

    @MainActor init() {
        let layer = AVSampleBufferDisplayLayer()
        layer.videoGravity = .resizeAspect
        layer.backgroundColor = CGColor(gray: 0, alpha: 1)
        self.layer = layer
        self.renderer = layer.sampleBufferRenderer
    }

    /// Missing any reference frame invalidates the subsequent P frames. Ask
    /// Moonlight for an IDR rather than displaying broken frames or building lag.
    func submitVideo(_ data: Data) -> Bool {
        videoLock.withLock {
            guard !ended else { return false }
            if renderer.requiresFlushToResumeDecoding || renderer.status == .failed {
                renderer.flush()
                format = nil
            }
            guard renderer.isReadyForMoreMediaData,
                  let frame = DesktopFrame(data),
                  let sample = try? frame.makeSample(format: &format) else {
                if format != nil { renderer.flush() }
                format = nil
                return false
            }
            renderer.enqueue(sample)
            return renderer.status != .failed
        }
    }

    func submitAudio(_ data: Data) { audio.submit(data) }
    @MainActor func setMuted(_ muted: Bool) { audio.mute(muted) }

    @MainActor func stop() {
        videoLock.withLock {
            ended = true
            format = nil
            renderer.flush(removingDisplayedImage: true)
        }
        audio.stop()
    }
}

/// Convert a complete H.264 Annex B access unit to the length-prefixed format
/// expected by Core Media. Ranges are offsets relative to the first byte, even
/// when the caller supplies a Data slice with a nonzero startIndex.
private struct DesktopFrame {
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

    func makeSample(format: inout CMVideoFormatDescription?) throws -> CMSampleBuffer? {
        if idr {
            guard let sps, let pps else { return nil }
            let next = try CMVideoFormatDescription(h264ParameterSets: [sps, pps])
            let size = next.dimensions
            guard (1...4096).contains(size.width), (1...4096).contains(size.height) else { return nil }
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

private final class DesktopAudio: @unchecked Sendable {
    private let queue = DispatchQueue(label: "MiTVCast.Desktop.audio", qos: .userInteractive)
    // Limit work before it reaches the serial queue as well as inside the player.
    private let slots = DispatchSemaphore(value: 8)
    private var player: AVAudioPlayerNode?
    private var engine: AVAudioEngine?
    private var muted = false
    private var stopped = false
    private var retryAt = ContinuousClock.now

    func submit(_ data: Data) {
        guard (4...3840).contains(data.count), data.count.isMultiple(of: 4),
              slots.wait(timeout: .now()) == .success else { return }
        queue.async { [self] in
            guard !stopped, !muted, let buffer = Self.pcm(data), let node = output(format: buffer.format) else {
                slots.signal()
                return
            }
            // Bluetooth output latency must not consume all the queue slots.
            node.scheduleBuffer(buffer, completionCallbackType: .dataRendered) { [slots] _ in slots.signal() }
            if !node.isPlaying { node.play() }
        }
    }

    func mute(_ value: Bool) {
        queue.async { [self] in
            muted = value
            if value { reset() }
        }
    }

    func stop() {
        queue.async { [self] in
            stopped = true
            reset()
        }
    }

    private func reset() {
        player?.stop()
        engine?.stop()
        player = nil
        engine = nil
    }

    private func output(format: AVAudioFormat) -> AVAudioPlayerNode? {
        if let player, engine?.isRunning == true { return player }
        guard ContinuousClock.now >= retryAt else { return nil }
        reset()
        let audio = AVAudioEngine()
        let device = audio.outputNode.outputFormat(forBus: 0)
        guard device.channelCount > 0, device.sampleRate > 0 else {
            retryAt = .now + .seconds(1)
            return nil
        }
        let node = AVAudioPlayerNode()
        audio.attach(node)
        audio.connect(node, to: audio.mainMixerNode, format: format)
        do { try audio.start() }
        catch { retryAt = .now + .seconds(1); return nil }
        engine = audio
        player = node
        return node
    }

    private static let stereo = AVAudioFormat(standardFormatWithSampleRate: 48_000, channels: 2)

    private static func pcm(_ data: Data) -> AVAudioPCMBuffer? {
        let frames = AVAudioFrameCount(data.count / 4)
        guard let format = stereo,
              let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: frames),
              let channels = buffer.floatChannelData else { return nil }
        buffer.frameLength = frames
        data.withUnsafeBytes { (samples: UnsafeRawBufferPointer) in
            for frame in 0..<Int(frames) {
                channels[0][frame] = Float(samples.loadUnaligned(fromByteOffset: frame * 4, as: Int16.self)) / 32768
                channels[1][frame] = Float(samples.loadUnaligned(fromByteOffset: frame * 4 + 2, as: Int16.self)) / 32768
            }
        }
        return buffer
    }
}
