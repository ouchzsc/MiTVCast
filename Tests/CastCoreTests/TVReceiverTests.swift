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

    @Test func sendsCommandsAndReadsPushedStateOnOneSocket() async throws {
        let tv = try LoopbackTV()
        defer { tv.close() }
        let client = try await tv.connect()
        defer { client.disconnect() }
        #expect(throws: Error.self) { try client.snapshot() }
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
}

/// Exercise URLSession's real WebSocket handshake on loopback only.
@MainActor private final class LoopbackTV {
    private let listener: NWListener
    private var connection: NWConnection?
    var connections = 0
    var commands = [[String: Any]]()

    init(version: Int = 1) throws {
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
                self?.send(#"{"op":"hello","version":\#(version),"name":"测试"}"#)
                self?.read()
            }
        }
    }

    func connect() async throws -> ReceiverClient {
        listener.start(queue: .main)
        try await wait { (listener.port?.rawValue ?? 0) > 0 }
        let port = try #require(listener.port)
        let url = URL(string: "ws://127.0.0.1:\(port.rawValue)/player")!
        return ReceiverClient(Renderer(name: "Test", manufacturer: "Test", model: "MiTVCast TV",
                                       ip: "127.0.0.1", localIP: "127.0.0.1", controlURL: url,
                                       serviceType: "MiTVCast/1"))
    }

    func wait(until done: () throws -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(3)
        while try !done() {
            guard ContinuousClock.now < deadline else { throw URLError(.timedOut) }
            try await Task.sleep(for: .milliseconds(10))
        }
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
