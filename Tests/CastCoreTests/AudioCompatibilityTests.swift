import AVFoundation
import Testing
@testable import CastCore

@Suite(.serialized) final class AudioCompatibilityTests {
    private let source = FileManager.default.temporaryDirectory.appendingPathComponent("\(UUID()).mov")
    private let destination = FileManager.default.temporaryDirectory.appendingPathComponent("\(UUID()).ts")

    deinit {
        try? FileManager.default.removeItem(at: source)
        try? FileManager.default.removeItem(at: destination)
    }

    private static var ffmpeg: URL? {
        if let path = ProcessInfo.processInfo.environment["MITVCAST_FFMPEG"],
           FileManager.default.isExecutableFile(atPath: path) { return URL(fileURLWithPath: path) }
        return AACStream.executable
    }

    @Test(.enabled(if: AudioCompatibilityTests.ffmpeg != nil, "Set MITVCAST_FFMPEG to run the live encoder test"))
    func producesMPEGTSWithH264AndStereoAACOnDemand() async throws {
        let tool = try #require(Self.ffmpeg)
        try await writeMovie(withAudio: true)
        let input = try #require(await AudioCompatibility.inspect(source))
        #expect(input.codec == "PCM")
        #expect(!input.recommended)
        let live = try AACStream(file: source, executable: tool)
        defer { live.stop() }
        try #require(FileManager.default.createFile(atPath: destination.path, contents: nil))
        let output = try FileHandle(forWritingTo: destination)
        try live.stream { bytes in
            do { try output.write(contentsOf: bytes); return true }
            catch { Issue.record(error); return false }
        }
        try output.close()
        #expect(!live.hasFailed)

        // Decode the actual stream and examine only the input descriptors, not FFmpeg's output settings.
        let probe = Process()
        let messages = Pipe()
        probe.executableURL = tool
        probe.arguments = ["-hide_banner", "-nostdin", "-i", destination.path, "-f", "null", "-"]
        probe.standardOutput = FileHandle.nullDevice
        probe.standardError = messages
        try probe.run()
        let log = String(decoding: messages.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
        probe.waitUntilExit()
        try #require(probe.terminationStatus == 0, "\(log)")
        let info = log.components(separatedBy: "Output #0")[0]
        #expect(info.contains("Input #0, mpegts"))
        #expect(info.contains("Video: h264"))
        #expect(info.split(separator: "\n").contains {
            $0.contains("Audio: aac") && $0.contains("48000 Hz") && $0.contains("stereo")
        })
    }

    @Test func ignoresSilentVideoAndMissingFile() async throws {
        #expect(await AudioCompatibility.inspect(source) == nil)
        #expect(throws: (any Error).self) {
            _ = try AACStream(file: self.source, executable: URL(fileURLWithPath: "/usr/bin/false"))
        }
        try await writeMovie(withAudio: false)
        #expect(await AudioCompatibility.inspect(source) == nil)
        #expect(throws: (any Error).self) { _ = try AACStream(file: self.source, executable: nil) }
    }

    @Test func stoppedStreamNeverStartsAnEncoder() throws {
        try Data([1, 2, 3]).write(to: source)
        let live = try AACStream(file: source, executable: URL(fileURLWithPath: "/usr/bin/false"))
        live.stop()
        live.stop()
        #expect(throws: CancellationError.self) {
            try live.stream { _ in Issue.record("Unexpected data after stop"); return false }
        }
        #expect(!live.hasFailed)
    }

    // Half a second of grayscale frames and an optional mono 44.1 kHz test signal.
    private func writeMovie(withAudio: Bool) async throws {
        let writer = try AVAssetWriter(outputURL: source, fileType: .mov)
        let video = AVAssetWriterInput(mediaType: .video, outputSettings: [
            AVVideoCodecKey: AVVideoCodecType.h264, AVVideoWidthKey: 160, AVVideoHeightKey: 96,
            AVVideoCompressionPropertiesKey: [AVVideoAllowFrameReorderingKey: false]
        ])
        let adaptor = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: video, sourcePixelBufferAttributes: [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA,
            kCVPixelBufferWidthKey as String: 160, kCVPixelBufferHeightKey as String: 96
        ])
        let pcm = try #require(AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 44_100,
                                              channels: 1, interleaved: true))
        let audio = AVAssetWriterInput(mediaType: .audio, outputSettings: nil, sourceFormatHint: pcm.formatDescription)
        writer.add(video)
        if withAudio { writer.add(audio) }
        try #require(writer.startWriting())
        writer.startSession(atSourceTime: .zero)
        if withAudio {
            let samples = (0..<22_050).map { Int16(4096 * sin(2 * Double.pi * 440 * Double($0) / 44_100)) }
            let data = try CMBlockBuffer(length: samples.count * 2)
            try samples.withUnsafeBytes { try data.replaceDataBytes(with: $0) }
            let timing = CMSampleTimingInfo(duration: CMTime(value: 1, timescale: 44_100),
                                            presentationTimeStamp: .zero, decodeTimeStamp: .invalid)
            let sample = try CMSampleBuffer(dataBuffer: data, formatDescription: pcm.formatDescription,
                                            numSamples: samples.count, sampleTimings: [timing], sampleSizes: [2])
            try #require(audio.append(sample))
            audio.markAsFinished()
        }
        let pool = try #require(adaptor.pixelBufferPool)
        let deadline = ContinuousClock.now + .seconds(5)
        for i in 0..<12 {
            while !video.isReadyForMoreMediaData && writer.status == .writing && ContinuousClock.now < deadline {
                try await Task.sleep(for: .milliseconds(2))
            }
            try #require(video.isReadyForMoreMediaData)
            var buffer: CVPixelBuffer?
            CVPixelBufferPoolCreatePixelBuffer(nil, pool, &buffer)
            let frame = try #require(buffer)
            CVPixelBufferLockBaseAddress(frame, [])
            memset(CVPixelBufferGetBaseAddress(frame), Int32(i * 20), CVPixelBufferGetDataSize(frame))
            CVPixelBufferUnlockBaseAddress(frame, [])
            try #require(adaptor.append(frame, withPresentationTime: CMTime(value: Int64(i), timescale: 24)))
        }
        writer.endSession(atSourceTime: CMTime(value: 1, timescale: 2))
        video.markAsFinished()
        await writer.finishWriting()
        try #require(writer.status == .completed)
    }
}

@Test func streamClockExcludesStartupAndPausedTimeAndUsesDevicePosition() {
    var clock = StreamClock(offset: 90)
    #expect(clock.update(uptime: 3, playing: false, reported: 0) == 90)
    #expect(clock.update(uptime: 6, playing: true, reported: 0) == 90)
    #expect(clock.update(uptime: 9, playing: true, reported: 0) == 93)
    #expect(clock.estimated)
    #expect(clock.update(uptime: 10, playing: false, reported: 0) == 94)
    #expect(clock.update(uptime: 40, playing: true, reported: nil) == 94)
    #expect(clock.update(uptime: 42, playing: true, reported: nil) == 96)
    #expect(clock.update(uptime: 44, playing: true, reported: 7) == 97)
    #expect(!clock.estimated)
}
