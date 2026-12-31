import Foundation
import Network
import Testing
@testable import CastCore

@MainActor @Suite struct LibraryClientTests {
    @Test func sendsPagesAndSelectionsOnDedicatedConnection() async throws {
        let tv = try LibraryTV()
        let renderer = try await tv.start()
        let folder = UUID().uuidString
        let file = UUID().uuidString
        var selected = [String]()
        var confirmed = ""
        let task = Task {
            try await LibraryClient().run(tv: renderer, name: "家庭\n视频", onConnected: {
                confirmed = $0
            }, browse: { id, offset in
                if id.isEmpty {
                    #expect(offset == 0)
                    let item = LibraryItem(id: folder, name: "旅行", folder: true, size: 0)
                    return LibraryPage(id: "", offset: 0, total: 1, items: [item])
                }
                #expect(id == folder)
                #expect(offset == 32)
                let item = LibraryItem(id: file, name: "片段\t一.mp4", folder: false, size: 8_000_000_000)
                return LibraryPage(id: id, offset: 0, total: 1, items: [item])
            }, select: { selected.append($0) })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        #expect(confirmed == tv.id)
        #expect(tv.messages[0]["op"] as? String == "library")
        #expect(tv.messages[0]["name"] as? String == "家庭 视频")
        tv.send(#"{"op":"state","state":"PLAYING"}"#)
        tv.send(#"{"op":"browse","id":"","offset":0}"#)
        tv.send(#"{"op":"browse","id":"\#(folder)","offset":32}"#)
        tv.send(#"{"op":"select","id":"\#(file)"}"#)
        try await tv.wait { tv.messages.count == 3 && !selected.isEmpty }
        #expect(selected == [file])
        #expect(tv.messages[1]["op"] as? String == "page")
        let page = try JSONDecoder().decode(LibraryPage.self, from: JSONSerialization.data(withJSONObject: tv.messages[2]))
        #expect(page.id == folder)
        #expect(page.offset == 0)
        #expect(page.items == [LibraryItem(id: file, name: "片段 一.mp4", folder: false, size: 8_000_000_000)])
        task.cancel()
        await #expect(throws: CancellationError.self) { try await task.value }
    }

    @Test func validatesIDsAndKeepsPathsPrivate() async throws {
        let tv = try LibraryTV()
        let renderer = try await tv.start()
        let file = UUID().uuidString
        let task = Task {
            try await LibraryClient().run(tv: renderer, name: "/Users/me/Movies", onConnected: { _ in },
                browse: { id, offset in
                    #expect(id.isEmpty && offset == 0)
                    throw NSError(domain: "file", code: 2,
                                  userInfo: [NSLocalizedDescriptionKey: "/Users/me/Movies is missing"])
                }, select: { id in
                    #expect(id == file)
                    throw LibraryError.busy
                })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        tv.send(#"{"op":"browse","id":"../other","offset":0}"#)
        tv.send(#"{"op":"browse","id":"","offset":-1}"#)
        tv.send(#"{"op":"select","id":""}"#)
        tv.send(#"{"op":"browse","id":"","offset":0}"#)
        tv.send(#"{"op":"select","id":"\#(file)"}"#)
        try await tv.wait { tv.messages.count == 6 }
        #expect(tv.messages.dropFirst().allSatisfy { $0["op"] as? String == "libraryError" })
        #expect(tv.messages.last?["error"] as? String == LibraryError.busy.localizedDescription)
        #expect(!String(describing: tv.messages).contains("Users"))
    }

    @Test func verifiesIdentityBeforeRevealingAnything() async throws {
        for oldVersion in [true, false] {
            let tv = try LibraryTV()
            let renderer = try await tv.start(greeting: oldVersion ? #"{"op":"hello","version":1}"# : nil)
            defer { tv.close() }
            var checked = false
            do {
                try await LibraryClient().run(tv: renderer, name: "私密", onConnected: { id in
                    checked = true
                    #expect(id == tv.id)
                    throw LibraryError.differentTV
                }, browse: { _, _ in throw LibraryError.invalid }, select: { _ in })
                Issue.record("Expected handshake rejection")
            } catch {
                #expect(checked == !oldVersion)
                if !oldVersion { #expect(error as? LibraryError == .differentTV) }
            }
            #expect(tv.messages.isEmpty)
        }
    }

    @Test func cancellationDuringHandshake() async throws {
        let tv = try LibraryTV()
        let renderer = try await tv.start(greeting: "")
        let task = Task {
            try await LibraryClient().run(tv: renderer, name: "视频", onConnected: { _ in Issue.record() },
                browse: { _, _ in throw LibraryError.invalid }, select: { _ in })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.connected }
        task.cancel()
        await #expect(throws: CancellationError.self) { try await task.value }
        #expect(tv.messages.isEmpty)
    }
}

@MainActor private final class LibraryTV {
    let id = UUID().uuidString
    private let listener: NWListener
    private var connection: NWConnection?
    var connected: Bool { connection != nil }
    var messages = [[String: Any]]()

    init() throws {
        let params = NWParameters.tcp
        params.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
        let options = NWProtocolWebSocket.Options()
        options.autoReplyPing = true
        params.defaultProtocolStack.applicationProtocols.insert(options, at: 0)
        listener = try NWListener(using: params)
    }

    func start(greeting: String? = nil) async throws -> Renderer {
        let hello = greeting ?? #"{"op":"hello","version":1,"receiverID":"\#(id)","library":1}"#
        listener.newConnectionHandler = { [weak self] connection in
            Task { @MainActor in
                self?.connection = connection
                connection.start(queue: .main)
                if !hello.isEmpty { self?.send(hello) }
                self?.read()
            }
        }
        listener.start(queue: .main)
        try await wait { (listener.port?.rawValue ?? 0) > 0 }
        let port = try #require(listener.port)
        let url = URL(string: "ws://127.0.0.1:\(port.rawValue)/player")!
        return Renderer(name: "Test", manufacturer: "Test", model: "MiTVCast TV",
                        ip: "127.0.0.1", localIP: "127.0.0.1", controlURL: url, serviceType: "MiTVCast/1")
    }

    func wait(until done: () -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(3)
        while !done() {
            guard ContinuousClock.now < deadline else { throw URLError(.timedOut) }
            try await Task.sleep(for: .milliseconds(10))
        }
    }

    func send(_ message: String) {
        let metadata = NWProtocolWebSocket.Metadata(opcode: .text)
        let context = NWConnection.ContentContext(identifier: "browse", metadata: [metadata])
        connection?.send(content: Data(message.utf8), contentContext: context, completion: .idempotent)
    }

    private func read() {
        connection?.receiveMessage { [weak self] data, _, _, _ in
            guard let data else { return }
            Task { @MainActor in
                guard let message = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
                self?.messages.append(message)
                self?.read()
            }
        }
    }

    func close() {
        connection?.cancel()
        listener.cancel()
    }
}
