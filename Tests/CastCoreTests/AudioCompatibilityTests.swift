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
        #expect(live.format == .mpegTS)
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

    @Test(arguments: [-1, 256, Int.max])
    func rejectsSubtitleIndicesOutsideProbeBounds(index: Int) throws {
        try Data([1]).write(to: source)
        #expect(throws: (any Error).self) {
            _ = try AACStream(file: self.source, executable: URL(fileURLWithPath: "/usr/bin/false"),
                              subtitleIndex: index)
        }
    }

    @Test(.enabled(if: AudioCompatibilityTests.ffmpeg != nil, "Set MITVCAST_FFMPEG to test subtitle streaming"))
    func streamsOnlySelectedTextInMatroskaAndRebasesCuesOnSeek() async throws {
        let tool = try #require(Self.ffmpeg)
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: folder) }
        let mp4 = folder.appendingPathComponent("input.mp4")
        let other = folder.appendingPathComponent("other.srt")
        let chosen = folder.appendingPathComponent("chosen.srt")
        try "1\n00:00:00,200 --> 00:00:06,500\nOTHER-TRACK\n".write(to: other, atomically: true, encoding: .utf8)
        try """
        1
        00:00:00,200 --> 00:00:02,500
        简中字幕测试

        2
        00:00:04,500 --> 00:00:06,500
        简中第二段

        """.write(to: chosen, atomically: true, encoding: .utf8)
        func run(_ arguments: [String]) throws -> String {
            let job = Process(), pipe = Pipe()
            job.executableURL = tool
            job.arguments = ["-hide_banner", "-nostdin", "-nostats"] + arguments
            job.standardOutput = pipe
            job.standardError = pipe
            try job.run()
            let text = String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
            job.waitUntilExit()
            try #require(job.terminationStatus == 0, "\(text)")
            return text
        }
        _ = try run(["-f", "lavfi", "-i", "color=black:s=160x90:r=24:d=7",
                     "-f", "lavfi", "-i", "anullsrc=cl=5.1:d=7:r=48000", "-i", other.path, "-i", chosen.path,
                     "-map", "0:v", "-map", "1:a", "-map", "2:s", "-map", "3:s",
                     "-c:v", "libx264", "-bf", "0", "-g", "24", "-c:a", "eac3", "-c:s", "mov_text",
                     "-metadata", "title=OMIT-METADATA", "-metadata:s:s:1", "handler_name=OMIT-HANDLER", mp4.path])
        func videoHash(_ path: URL) throws -> String {
            try run(["-loglevel", "error", "-i", path.path, "-map", "0:v:0", "-c", "copy",
                     "-f", "hash", "-hash", "SHA256", "-"])
        }
        let server = VideoServer()
        let config = URLSessionConfiguration.ephemeral
        config.connectionProxyDictionary = [:]
        config.timeoutIntervalForRequest = 10
        let session = URLSession(configuration: config)
        defer { server.stop(); session.invalidateAndCancel() }
        for offset in [0, 2, 3] {
            let stream = try AACStream(file: mp4, offset: offset, executable: tool, subtitleIndex: 3)
            let url = try await server.startStream(file: mp4, localIP: "127.0.0.1", tvIP: "127.0.0.1", source: stream)
            let (data, response) = try await session.data(from: url)
            #expect(url.lastPathComponent == "video.mkv")
            #expect(response.mimeType == "video/x-matroska")
            #expect(data.starts(with: [0x1a, 0x45, 0xdf, 0xa3]))
            #expect(!stream.hasFailed)
            let mkv = folder.appendingPathComponent("live.mkv")
            try data.write(to: mkv)
            let info = try run(["-i", mkv.path, "-f", "null", "-"]).components(separatedBy: "Stream mapping:")[0]
            #expect(info.contains("Video: h264"))
            #expect(info.contains("Audio: aac (LC), 48000 Hz, stereo"))
            #expect(info.contains("Subtitle: subrip (srt) (default)"))
            #expect(info.components(separatedBy: "Stream #0:").count == 4)
            #expect(!info.contains("OMIT-"))
            let cues = try run(["-loglevel", "error", "-i", mkv.path, "-map", "0:s:0", "-f", "srt", "-"])
            #expect(cues.contains("简中第二段"))
            #expect(!cues.contains("OTHER-TRACK"))
            #expect(cues.contains("简中字幕测试") == (offset < 3))
            if offset == 0 {
                let original = try videoHash(mp4)
                #expect(try videoHash(mkv) == original)
                #expect(cues.contains("00:00:04,5"))
            } else if offset == 2 {
                // A seek in the first cue retains only the last half second.
                #expect(cues.contains("00:00:00,0") && cues.contains("--> 00:00:00,5"))
                #expect(cues.contains("00:00:02,5"))
            } else {
                #expect(cues.contains("00:00:01,5"))
            }
        }

        // The same file still uses TS for a receiver that did not opt in.
        let legacy = try AACStream(file: mp4, offset: 2, executable: tool)
        let url = try await server.startStream(file: mp4, localIP: "127.0.0.1", tvIP: "127.0.0.1", source: legacy)
        let (data, response) = try await session.data(from: url)
        #expect(url.lastPathComponent == "video.ts")
        #expect(response.mimeType == "video/mp2t")
        #expect(data.first == 0x47)
        try data.write(to: destination)
        let info = try run(["-i", destination.path, "-f", "null", "-"])
        #expect(info.contains("Input #0, mpegts"))
        #expect(!info.contains("Subtitle:"))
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
