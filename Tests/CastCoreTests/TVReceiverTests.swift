import Foundation
import Network
import Testing
@testable import CastCore

@MainActor @Suite struct TVReceiverTests {
    @Test func validatesDirectLANHostsOnly() {
        for ip in ["127.0.0.1", "example.org", "10.0.0.1:18765", "8.8.8.8", "224.0.0.1", "10.0.0.1\0x"] {
            #expect(throws: Error.self) { try ReceiverBrowser.manual(ip: ip) }
        }
        #expect(throws: Error.self) { try ReceiverBrowser.manual(ip: "192.168.1.1", port: 65536) }
        func valid(_ ip: UInt32, _ local: UInt32 = 0xc0a80103) -> Bool {
            ReceiverBrowser.isLANHost(ip, local: local, mask: 0xffffff00)
        }
        #expect(valid(0xc0a80102))
        #expect(valid(0xac1f0002, 0xac1f0001))
        #expect(valid(0x0a000002, 0x0a000001))
        #expect(!valid(0xac200002, 0xac200001))
        #expect(!valid(0xc0a80202)) // different subnet
        #expect(!valid(0xc0a80103)) // self
        #expect(!valid(0xc0a80100)) // network
        #expect(!valid(0xc0a801ff)) // broadcast
    }

    @Test func ignoresOldStreamUntilNewLoadIsConfirmed() throws {
        var playback = ReceiverClient.Playback(uri: "current", duration: 400)
        func update(_ state: String, _ uri: String) throws {
            try playback.update(.init(op: "state", version: nil, state: state, url: uri,
                                      error: nil, elapsed: 5, duration: 401))
        }
        try update("STOPPED", "")
        try update("PLAYING", "previous")
        let pending = try playback.snapshot()
        #expect(pending.state == "TRANSITIONING")
        #expect(pending.elapsed == 0)
        #expect(pending.duration == 400)
        #expect(pending.uri == "current")
        try update("PLAYING", "current")
        let playing = try playback.snapshot()
        #expect(playing.state == "PLAYING")
        #expect(playing.elapsed == 5)
        #expect(playing.duration == 401)
        #expect(throws: Error.self) { try playback.snapshot(at: .now + .seconds(7)) }
        try update("PAUSED_PLAYBACK", "replaced")
        #expect(try playback.snapshot().uri == "replaced")
        #expect(throws: Error.self) { try update("UNKNOWN", "replaced") }
        #expect(throws: Error.self) { try update("ERROR", "replaced") }
    }

    @Test func incompatibleGreetingNeverReceivesAVideoURL() async throws {
        let tv = try LoopbackTV(version: 2)
        defer { tv.close() }
        let client = try await tv.connect()
        defer { client.disconnect() }
        let url = URL(string: "http://127.0.0.1:8080/\(UUID().uuidString)/video.mp4")!
        do {
            try await client.cast(url: url, title: "A", duration: 20, live: false, offset: 0)
            Issue.record("Expected an incompatible protocol error")
        } catch {
            #expect(error.localizedDescription.contains("协议不兼容"))
        }
        #expect(tv.commands.isEmpty)
    }

    @Test(arguments: [nil, 0, 1, 2] as [Int?])
    func onlineURLRequiresCapabilityAndMatchingReceiver(_ flag: Int?) async throws {
        let id = UUID().uuidString.lowercased()
        let tv = try LoopbackTV(onlineCast: flag, receiverID: id)
        defer { tv.close() }
        // Even a capable TV must not receive the URL if the selected IP has been reassigned.
        let client = try await tv.connect(receiverID: flag == 1 ? UUID().uuidString.lowercased() : id)
        defer { client.disconnect() }
        let item = OnlineItem(id: "live", title: "频道", url: URL(string: "https://8.8.8.8/live.m3u8"))
        await #expect(throws: Error.self) { try await client.castOnline(item: item, kind: .live) }
        #expect(tv.commands.isEmpty)
    }

    @Test func onlineCastRejectsPrivateSourcesAndNonPlayableItems() async throws {
        let tv = try LoopbackTV(onlineCast: 1, receiverID: UUID().uuidString.lowercased())
        defer { tv.close() }
        let client = try await tv.connect()
        defer { client.disconnect() }
        for address in ["https://192.168.1.20/live.m3u8", "http://8.8.8.8/live.m3u8",
                        "https://8.8.8.8/live.m3u8?pass%77ord=sample", "https://a:b@8.8.8.8/live.m3u8",
                        "https://8.8.8.8/list.m3u", "https://8.8.8.8/movie.mp4"] {
            let item = OnlineItem(id: "invalid", title: "频道", url: URL(string: address))
            await #expect(throws: Error.self) { try await client.castOnline(item: item, kind: .live) }
        }
        let series = OnlineItem(id: "vod", title: "剧名", detailID: "42")
        await #expect(throws: Error.self) { try await client.castOnline(item: series, kind: .vod) }
        #expect(tv.commands.isEmpty)
    }

    @Test func onlineEpisodeWaitsForMatchingStateAndTracksPlayback() async throws {
        let receiver = UUID().uuidString.lowercased()
        let tv = try LoopbackTV(onlineCast: 1, receiverID: receiver)
        defer { tv.close() }
        let client = try await tv.connect(receiverID: receiver)
        defer { client.disconnect() }
        let url = URL(string: "https://8.8.8.8/episode.m3u8?sig=a%2Bb")!
        let item = OnlineItem(id: UUID().uuidString, title: "第 2 集", group: "线路 A", url: url)
        try await client.castOnline(item: item, kind: .vod, series: "剧名")
        try await tv.wait { !tv.commands.isEmpty }
        let load = try #require(tv.commands.first)
        #expect(Set(load.keys) == ["op", "id", "url", "title", "live", "hls"])
        #expect(load["op"] as? String == "loadOnline")
        #expect(load["url"] as? String == url.absoluteString)
        #expect(load["title"] as? String == "剧名 · 第 2 集")
        #expect(load["live"] as? Bool == false)
        #expect(load["hls"] as? Bool == true)
        let id = try #require(load["id"] as? String)
        #expect(UUID(uuidString: id) != nil)
        #expect(UUID(uuidString: id) != UUID(uuidString: item.id))
        #expect(try client.onlineSnapshot()?.state == nil)
        // A matching report is a barrier for unrelated errors on this connection.
        tv.state(url, state: "ERROR", elapsed: 1)
        tv.onlineState(UUID().uuidString, "ERROR")
        for state in ["TRANSITIONING", "PLAYING", "PAUSED_PLAYBACK", "STOPPED"] {
            tv.onlineState(id, state)
            try await tv.wait { try client.onlineSnapshot()?.state == state }
            if state == "PLAYING" {
                #expect(try client.onlineSnapshot()?.elapsed == 1)
                #expect(try client.onlineSnapshot()?.duration == 3600)
            }
        }
        #expect(tv.commands.count == 1)
    }

    @Test func onlinePlaybackRejectsStaleOrInvalidProgress() {
        var session = ReceiverClient.OnlinePlayback(live: false)
        #expect(throws: Error.self) { try session.snapshot(at: .now + .seconds(7)) }
        let invalid = ReceiverClient.Message(op: "onlineState", version: nil, state: "PLAYING",
                                             url: nil, error: nil, elapsed: -1, duration: 400, id: session.id)
        #expect(throws: Error.self) { try session.update(invalid) }
    }

    @Test(arguments: [true, false])
    func onlineLiveAndMP4DoNotExposeReceiverErrors(_ live: Bool) async throws {
        let tv = try LoopbackTV(onlineCast: 1, receiverID: UUID().uuidString.lowercased())
        defer { tv.close() }
        let client = try await tv.connect()
        defer { client.disconnect() }
        let url = URL(string: "https://8.8.8.8/" + (live ? "live.m3u8" : "film.mp4"))!
        let item = OnlineItem(id: "item", title: "节目", url: url)
        try await client.castOnline(item: item, kind: live ? .live : .vod)
        try await tv.wait { !tv.commands.isEmpty }
        let load = try #require(tv.commands.first)
        #expect(load["live"] as? Bool == live)
        #expect(load["hls"] as? Bool == live)
        let id = try #require(load["id"] as? String)
        if live { await #expect(throws: Error.self) { try await client.seek(to: 10) } }
        tv.onlineState(id, "ERROR", error: "https://8.8.8.8/error?token=private")
        try await tv.wait {
            do { _ = try client.onlineSnapshot(); return false }
            catch {
                #expect(error.localizedDescription.contains("播放失败"))
                #expect(!error.localizedDescription.contains("8.8.8.8"))
                #expect(!error.localizedDescription.contains("private"))
                return true
            }
        }
    }

    @Test func sendsCommandsAndReadsPushedStateOnOneSocket() async throws {
        let tv = try LoopbackTV()
        defer { tv.close() }
        let client = try await tv.connect(mediaID: String(repeating: "a", count: 64))
        defer { client.disconnect() }
        #expect(throws: Error.self) { try client.snapshot() }
        #expect(try await client.liveOffset() == 0)
        #expect(!client.supportsSubtitleMKV)
        let url = URL(string: "http://127.0.0.1:8080/\(UUID().uuidString)/video.ts")!
        try await client.cast(url: url, title: "影片\nA", duration: 600, live: true, offset: 50)
        try await client.pause()
        try await client.play()
        try await client.seek(to: 15)
        try await client.stop()
        try await tv.wait { tv.commands.count == 5 }
        #expect(tv.commands.compactMap { $0["op"] as? String } == ["load", "pause", "play", "seek", "stop"])
        let first = tv.commands[0]
        #expect(first["url"] as? String == url.absoluteString)
        #expect(first["title"] as? String == "影片 A")
        #expect(first["duration"] as? Int == 600)
        #expect(first["live"] as? Bool == true)
        #expect(first["offset"] as? Int == 50)
        #expect(tv.commands[3]["seconds"] as? Int == 15)
        let next = url.deletingPathExtension().appendingPathExtension("mp4")
        try await client.cast(url: next, title: "B", duration: 12, live: false, offset: 0)
        try await tv.wait { tv.commands.count == 6 }
        #expect(tv.connections == 1)
        #expect(tv.commands.allSatisfy { $0["mediaId"] == nil })
        tv.send(#"{"op":"state","state":"PLAYING","url":"\#(next.absoluteString)","elapsed":3,"duration":12,"error":""}"#)
        try await tv.wait { try client.snapshot().state == "PLAYING" }
        #expect(try client.snapshot().elapsed == 3)
        tv.send(#"{"op":"state","state":"ERROR","url":"\#(next.absoluteString)","elapsed":3,"duration":12,"error":"解码失败"}"#)
        try await tv.wait {
            do { _ = try client.snapshot(); return false }
            catch { return error.localizedDescription.contains("解码失败") }
        }
        client.disconnect()
        #expect(throws: Error.self) { try client.snapshot() }
    }

    @Test(arguments: [0, 1, 2])
    func negotiatesLiveSubtitlesBeforeFirstSeekAndResetsOnDisconnect(capability: Int) async throws {
        let tv = try LoopbackTV(resume: true, subtitleMkv: capability)
        defer { tv.close() }
        let client = try await tv.connect(mediaID: String(repeating: "c", count: 64))
        defer { client.disconnect() }
        #expect(!client.supportsSubtitleMKV)
        #expect(try await client.liveOffset(seek: 7) == 7)
        #expect(client.supportsSubtitleMKV == (capability == 1))
        #expect(tv.commands.isEmpty)
        let ext = client.supportsSubtitleMKV ? "mkv" : "ts"
        let url = URL(string: "http://127.0.0.1:8080/video.\(ext)")!
        try await client.cast(url: url, title: "Test", duration: 10, live: true, offset: 7)
        try await tv.wait { tv.commands.count == 1 }
        let load = tv.commands[0]
        #expect(Set(load.keys) == ["op", "url", "title", "duration", "live", "offset", "mediaId"])
        #expect(load["url"] as? String == url.absoluteString)
        #expect(load["offset"] as? Int == 7)
        #expect(load["live"] as? Bool == true)
        #expect(try await client.liveOffset(seek: 2) == 2)
        #expect(tv.connections == 1)
        client.disconnect()
        #expect(!client.supportsSubtitleMKV)
    }

    @Test(arguments: [true, false])
    func liveSeekUsesOriginalTimelineAndCurrentLoadOnly(resume: Bool) async throws {
        let tv = try LoopbackTV(resume: resume, libraries: true, liveSeek: 1)
        defer { tv.close() }
        let id = String(repeating: "a1", count: 32)
        let client = try await tv.connect(mediaID: id)
        defer { client.disconnect() }
        var seeks = [Int]()
        client.onLiveSeek = { seeks.append($0) }
        let request = UUID().uuidString
        let first = URL(string: "http://127.0.0.1:8080/first/video.ts")!
        let next = URL(string: "http://127.0.0.1:8080/second/video.ts")!
        try await client.cast(url: first, title: "Test", duration: 80, live: true, offset: 20, requestID: request)
        try await tv.wait { tv.commands.count == 1 }
        let flag = try #require(tv.commands[0]["liveSeek"] as? NSNumber)
        #expect(CFGetTypeID(flag) == CFNumberGetTypeID())
        #expect(flag == 1)
        #expect(tv.commands[0]["mediaId"] as? String == id)
        #expect(tv.commands[0]["requestId"] as? String == request)
        tv.seek(first, seconds: "8") // The TV has not acknowledged this load.
        tv.state(first, elapsed: 1)
        try await tv.wait { try client.snapshot().state == "PLAYING" }
        for value in ["-1", "100", "101", "3.5", "true", #""7""#, "null", "[]", "{}"] {
            tv.seek(first, seconds: value)
        }
        tv.send(#"{"op":"liveSeek","url":"\#(first.absoluteString)"}"#)
        tv.send(#"{"op":"liveSeek","seconds":5}"#)
        tv.seek(next, seconds: "4")
        tv.seek(first, seconds: "99") // Offset + remaining duration, exclusive.
        try await tv.wait { seeks.contains(99) }
        #expect(seeks == [99])

        try await client.cast(url: next, title: "Test", duration: 1, live: true, offset: 99, requestID: request)
        try await tv.wait { tv.commands.count == 2 }
        #expect(tv.commands[1]["url"] as? String == next.absoluteString)
        #expect(tv.commands[1]["liveSeek"] as? Int == 1)
        #expect(tv.commands[1]["mediaId"] as? String == id)
        #expect(tv.commands[1]["offset"] as? Int == 99)
        #expect(tv.commands[1]["requestId"] == nil)
        tv.state(first, elapsed: 2)
        tv.seek(first, seconds: "9")
        tv.seek(next, seconds: "10")
        tv.state(next, state: "PAUSED_PLAYBACK", elapsed: 0)
        tv.seek(first, seconds: "11")
        tv.seek(next, seconds: "0")
        try await tv.wait { seeks.contains(0) }
        #expect(seeks == [99, 0])

        // A second heartbeat is a barrier for the ignored seek, without a sleep.
        tv.state(next, state: "STOPPED", elapsed: 0)
        tv.seek(next, seconds: "3")
        tv.state(next, state: "STOPPED", elapsed: 1)
        try await tv.wait { try client.snapshot().elapsed == 1 }
        #expect(try client.snapshot().state == "STOPPED")
        #expect(seeks == [99, 0])
        #expect(tv.connections == 1)
    }

    enum DisabledLiveSeek: CaseIterable {
        case absent, disabled, unsupported, noCallback, noID, shortID, malformedID, uppercaseID
        case direct, unknownDuration, exceedsInt32, overflow
    }

    @Test(arguments: DisabledLiveSeek.allCases)
    func doesNotEnableIneligibleLiveSeek(_ reason: DisabledLiveSeek) async throws {
        let capability: Int? = switch reason {
        case .absent: nil
        case .disabled: 0
        case .unsupported: 2
        default: 1
        }
        let id: String? = switch reason {
        case .noID: nil
        case .shortID: String(repeating: "a", count: 63)
        case .malformedID: String(repeating: "z", count: 64)
        case .uppercaseID: String(repeating: "A", count: 64)
        default: String(repeating: "a", count: 64)
        }
        let duration: Int = switch reason {
        case .unknownDuration: 0
        case .exceedsInt32: Int(Int32.max)
        case .overflow: Int.max
        default: 80
        }
        let tv = try LoopbackTV(resume: true, liveSeek: capability)
        defer { tv.close() }
        let client = try await tv.connect(mediaID: id)
        defer { client.disconnect() }
        var seeks = [Int]()
        if reason != .noCallback { client.onLiveSeek = { seeks.append($0) } }
        let url = URL(string: "http://127.0.0.1:8080/video.mp4")!
        try await client.cast(url: url, title: "Test", duration: duration, live: reason != .direct,
                              offset: reason == .direct ? 0 : 20)
        try await tv.wait { tv.commands.count == 1 }
        #expect(tv.commands[0]["liveSeek"] == nil)
        tv.state(url, elapsed: 1)
        tv.seek(url, seconds: "5")
        tv.state(url, elapsed: 2)
        try await tv.wait { try client.snapshot().elapsed == 2 }
        #expect(seeks.isEmpty)
        #expect(tv.connections == 1)
    }

    @Test func directVideoSendsIdentityWithoutQueryingPosition() async throws {
        let tv = try LoopbackTV(resume: true, libraries: true)
        defer { tv.close() }
        let id = String(repeating: "d", count: 64)
        let client = try await tv.connect(mediaID: id)
        defer { client.disconnect() }
        let url = URL(string: "http://127.0.0.1:8080/video.mp4")!
        try await client.cast(url: url, title: "A", duration: 600, live: false, offset: 0)
        try await tv.wait { !tv.commands.isEmpty }
        let load = try #require(tv.commands.first)
        #expect(load["op"] as? String == "load")
        #expect(load["requestId"] == nil)
        #expect(load["mediaId"] as? String == id)
        #expect(load["offset"] as? Int == 0)
        tv.send(#"{"op":"state","state":"PLAYING","url":"\#(url.absoluteString)","elapsed":110,"duration":600}"#)
        try await tv.wait { try client.snapshot().elapsed == 110 }
    }

    @Test(arguments: [true, false])
    func echoesLibrarySelectionOnlyWhenPlayerSupportsIt(libraries: Bool) async throws {
        let tv = try LoopbackTV(libraries: libraries)
        defer { tv.close() }
        let client = try await tv.connect()
        defer { client.disconnect() }
        let id = UUID().uuidString.lowercased()
        let url = URL(string: "http://127.0.0.1:8080/video.mp4")!
        try await client.cast(url: url, title: "片段", duration: 10, live: false, offset: 0, requestID: id)
        try await client.seek(to: 3)
        try await tv.wait { tv.commands.count == 2 }
        #expect(tv.commands[0]["requestId"] as? String == (libraries ? id : nil))
        #expect(tv.commands[1]["requestId"] == nil)
    }

    @Test(arguments: [0, 72, 604800])
    func resumesLiveOnceBeforeLoadAndHonorsExplicitSeeks(seconds: Int) async throws {
        let tv = try LoopbackTV(resume: true, libraries: true, subtitleMkv: 1)
        defer { tv.close() }
        let id = String(repeating: "e", count: 64)
        let client = try await tv.connect(mediaID: id)
        defer { client.disconnect() }
        let query = Task { try await client.liveOffset() }
        try await tv.wait { !tv.commands.isEmpty }
        let request = try #require(tv.commands.first)
        #expect(request as? [String: String] == ["op": "resume", "mediaId": id])
        tv.send(#"{"op":"state","state":"STOPPED","url":"","elapsed":0,"duration":0}"#)
        tv.send(#"{"op":"resume","mediaId":"\#(id)","seconds":\#(seconds)}"#)
        let position = try await query.value
        #expect(position == seconds)
        #expect(client.supportsSubtitleMKV)
        let restart = try await client.liveOffset(seek: 0)
        let seek = try await client.liveOffset(seek: 119)
        let requestID = UUID().uuidString
        for offset in [position, restart, seek] {
            let url = URL(string: "http://127.0.0.1:8080/\(UUID().uuidString)/video.ts")!
            try await client.cast(url: url, title: "B", duration: 605000 - offset, live: true, offset: offset,
                                  requestID: requestID)
        }
        try await tv.wait { tv.commands.count >= 4 }
        #expect(tv.connections == 1)
        #expect(tv.commands.compactMap { $0["op"] as? String } == ["resume", "load", "load", "load"])
        #expect(tv.commands.allSatisfy { $0["mediaId"] as? String == id })
        #expect(tv.commands.map { $0["requestId"] as? String } == [nil, requestID, nil, nil])
        #expect(tv.commands.compactMap { $0["offset"] as? Int } == [seconds, 0, 119])
    }

    @Test(arguments: [-1, 604801, 42])
    func rejectsInvalidOrMismatchedResumeReply(seconds: Int) async throws {
        let tv = try LoopbackTV(resume: true)
        defer { tv.close() }
        let id = String(repeating: "b", count: 64)
        let client = try await tv.connect(mediaID: id)
        defer { client.disconnect() }
        let query = Task { try await client.liveOffset() }
        try await tv.wait { !tv.commands.isEmpty }
        let responseID = seconds == 42 ? String(repeating: "c", count: 64) : id
        tv.send(#"{"op":"resume","mediaId":"\#(responseID)","seconds":\#(seconds)}"#)
        await #expect(throws: Error.self) { try await query.value }
        #expect(tv.commands.count == 1)
    }

    @Test func resumeRequiresReplyWithinHandshakeDeadline() async throws {
        let tv = try LoopbackTV(resume: true)
        defer { tv.close() }
        let client = try await tv.connect(mediaID: String(repeating: "a", count: 64))
        defer { client.disconnect() }
        do {
            _ = try await client.liveOffset()
            Issue.record("expected a timeout without a resume reply")
        } catch {
            #expect(error.localizedDescription.contains("超时"))
        }
        #expect(tv.commands.count == 1)
    }
}

/// Exercise URLSession's real WebSocket handshake on loopback only.
@MainActor private final class LoopbackTV {
    private let listener: NWListener
    private var connection: NWConnection?
    var connections = 0
    var commands = [[String: Any]]()

    init(version: Int = 1, resume: Bool = false, libraries: Bool = false, subtitleMkv: Int? = nil,
         liveSeek: Int? = nil, onlineCast: Int? = nil, receiverID: String? = nil) throws {
        let options = NWProtocolWebSocket.Options()
        options.setClientRequestHandler(.main) { _, headers in
            #expect(!headers.contains { $0.name.lowercased() == "origin" })
            return .init(status: .accept, subprotocol: nil)
        }
        let params = NWParameters.tcp
        params.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
        params.defaultProtocolStack.applicationProtocols.insert(options, at: 0)
        listener = try NWListener(using: params)
        listener.newConnectionHandler = { [weak self] connection in
            Task { @MainActor in
                self?.connection = connection
                self?.connections += 1
                connection.start(queue: .main)
                var capability = (resume ? #","resume":1"# : "") + (libraries ? #","libraries":1"# : "")
                if let subtitleMkv { capability += #","subtitleMkv":\#(subtitleMkv)"# }
                if let liveSeek { capability += #","liveSeek":\#(liveSeek)"# }
                if let onlineCast { capability += #","onlineCast":\#(onlineCast)"# }
                if let receiverID { capability += #","receiverID":"\#(receiverID)""# }
                self?.send(#"{"op":"hello","version":\#(version),"name":"测试"\#(capability)}"#)
                self?.read()
            }
        }
    }

    func connect(mediaID: String? = nil, receiverID: String? = nil) async throws -> ReceiverClient {
        listener.start(queue: .main)
        try await wait { (listener.port?.rawValue ?? 0) > 0 }
        let port = try #require(listener.port)
        let url = URL(string: "ws://127.0.0.1:\(port.rawValue)/player")!
        return ReceiverClient(Renderer(name: "Test", manufacturer: "Test", model: "MiTVCast TV",
                                       ip: "127.0.0.1", localIP: "127.0.0.1", controlURL: url,
                                       serviceType: "MiTVCast/1", receiverID: receiverID), mediaID: mediaID)
    }

    func wait(until done: () throws -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(3)
        while try !done() {
            guard ContinuousClock.now < deadline else { throw URLError(.timedOut) }
            try await Task.sleep(for: .milliseconds(10))
        }
    }

    func state(_ url: URL, state: String = "PLAYING", elapsed: Int) {
        send(#"{"op":"state","state":"\#(state)","url":"\#(url.absoluteString)","elapsed":\#(elapsed),"duration":800}"#)
    }

    func onlineState(_ id: String, _ state: String, error: String = "") {
        send(#"{"op":"onlineState","id":"\#(id)","state":"\#(state)","elapsed":1,"duration":3600,"error":"\#(error)"}"#)
    }

    func seek(_ url: URL, seconds: String) {
        send(#"{"op":"liveSeek","url":"\#(url.absoluteString)","seconds":\#(seconds)}"#)
    }

    func send(_ message: String) {
        let metadata = NWProtocolWebSocket.Metadata(opcode: .text)
        let context = NWConnection.ContentContext(identifier: "status", metadata: [metadata])
        connection?.send(content: Data(message.utf8), contentContext: context, completion: .idempotent)
    }

    private func read() {
        connection?.receiveMessage { [weak self] data, _, _, _ in
            guard let data else { return }
            Task { @MainActor in
                guard let command = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
                self?.commands.append(command)
                self?.read()
            }
        }
    }

    func close() {
        connection?.cancel()
        listener.cancel()
    }
}
