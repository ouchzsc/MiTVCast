import Foundation
import Testing
@testable import CastCore

@MainActor @Suite struct PeerLibraryTests {
    private let id = "5D593BDF-AF31-41AC-94E3-3DF276ADB801"
    private let time: Int64 = 1_800_000_000

    @Test func signedLibraryCommandsHaveStrictFields() throws {
        // A .NET PeerPacket, using a disposable test identity.
        let sample = "MC2|7c11ffd857a81d3df0cea8b9653d1545|22222222222222222222222222222222|1800000000|" +
            "33333333333333333333333333333333|lib1|V2luZG93cw==|YXJ0LDVkNTkzYmRmLWFmMzEtNDFhYy05NGUzLTNkZjI3NmFkYjgwMQ==|" +
            "BB2Kghr1eJEhx20zdexKI6r6CxmOK3HAG3wrNU4N+XaSb/yshaPjcz71SagiQkWkuTYVchEbICjHKsg4tChE3zk=." +
            "zHiDsgMmYsG408jilk9WbpZy6fDmbtGO8tBqK1odcbTsUpWUyuxRtREltnXdt5to9Dtd8RjwVIQf2ydVTVh+oQ=="
        #expect(PeerMessage(Data(sample.utf8), now: time)?.value == "art," + id.lowercased())
        let sender = PeerIdentity(), target = PeerIdentity()
        func wire(_ value: String) -> Data {
            PeerMessage.encode(from: sender, to: target.id, at: time, nonce: PeerMessage.randomID(),
                               op: "lib1", name: "Mac", value: value)
        }
        let reads = ["list,-,0", "list,\(id),10000000", "art,\(id)", "backdrop,\(id)", "open,\(id)", "close,\(id)", "state,\(id)"]
        let writes = ["cast,\(id),10.0.0.1", "cast,\(id),172.31.255.1", "cast,\(id),192.168.1.10",
                      "seek,\(id),8640000", "pause,\(id)", "resume,\(id)", "stop,\(id)"]
        for value in reads + writes {
            let decoded = try #require(PeerMessage(wire(value), now: time))
            #expect(decoded.value == value)
            #expect(decoded.transientLibraryRequest == reads.contains(value))
        }
        for bad in ["list,,0", "list,-,-32", "list,-,000", "list,-,33", "list,-,10000032", "list,-,0,",
                    "open,../film.mp4", "open,http://example.org", "art,-", "art,{\(id)}", "stop,\(id),1",
                    "backdrop,-", "backdrop,../film.jpg", "backdrop,\(id),1",
                    "open,00000000-0000-0000-0000-000000000000",
                    "pause, \(id)", "seek,\(id),+1", "seek,\(id),8640001", "seek,\(id),１", "play,\(id)",
                    "cast,\(id),10.1", "cast,\(id),10.0.01.1", "cast,\(id),172.32.1.2", "cast,\(id),127.0.0.1",
                    "cast,\(id),192.168.1.1:80", "cast,\(id),192.168.1.1/"] {
            #expect(wire(bad).isEmpty)
        }
    }

    @Test func concurrentRequestsMatchTheirNonceAndPeer() async throws {
        let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        let mac = PeerControl(file: root.appending(path: "state"), name: "Mac", now: { time })
        defer { mac.stop(); mac.transmit = nil; try? FileManager.default.removeItem(at: root) }
        let pc = PeerIdentity(), ip = "192.168.2.20"
        var requests = [PeerMessage]()
        func answer(_ message: PeerMessage, _ op: String, _ value: String, from address: String) {
            mac.receive(PeerMessage.encode(from: pc, to: mac.localID, at: time, nonce: message.nonce,
                                           op: op, name: "Windows", value: value), from: address)
        }
        mac.transmit = { data, _ in
            guard let request = PeerMessage(data, now: time) else { return }
            switch request.op {
            case "find": answer(request, "here", "Windows,1", from: ip)
            case "status": answer(request, "ok", "ready", from: ip)
            case "lib1":
                requests.append(request)
                answer(request, "ok", "wrong address", from: "192.168.2.21")
                if requests.count == 3 {
                    mac.request(.status, from: pc.id)
                    for query in requests.reversed() { answer(query, "ok", query.value, from: ip) }
                }
            default: Issue.record("Unexpected command")
            }
        }
        mac.start()
        let device = try #require(mac.computers.first)
        let values = (1...3).map { _ in "art," + UUID().uuidString }
        let jobs = values.map { value in Task { try await mac.libraryRequest(device, value: value) } }
        for (job, expected) in zip(jobs, values) { #expect(try await job.value == expected) }
        #expect(mac.messages[pc.id] == "ready")
        #expect(requests.count == 3)
        await #expect(throws: PeerFailure.self) { try await mac.libraryRequest(device, value: "open,-") }
        mac.stop()
        await #expect(throws: CancellationError.self) { try await mac.libraryRequest(device, value: "list,-,0") }
    }

    @Test func onlyAuthorizedDiscoveredRequestsDispatchAndMutationsSurviveRestart() async throws {
        let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let file = root.appending(path: "state")
        let pc = PeerIdentity(), ip = "192.168.2.20"
        var calls = [String](), replies = [PeerMessage]()
        func waitForReplies(_ count: Int) async throws {
            let deadline = ContinuousClock.now + .seconds(2)
            while replies.count < count, ContinuousClock.now < deadline { try await Task.sleep(for: .milliseconds(1)) }
            try #require(replies.count == count)
        }
        func start() -> PeerControl {
            let host = PeerControl(file: file, name: "Mac", now: { time })
            host.transmit = { [weak host] wire, _ in
                guard let host, let packet = PeerMessage(wire, now: time) else { return }
                if packet.op == "find" {
                    host.receive(PeerMessage.encode(from: pc, to: host.localID, at: time, nonce: packet.nonce,
                                                   op: "here", name: "PC", value: "Windows,1"), from: ip)
                } else { replies.append(packet) }
            }
            host.libraryHandler = { sender, address, value in
                #expect(sender == pc.id && address == ip)
                calls.append(value)
                return "ok"
            }
            host.start()
            return host
        }
        let first = start()
        defer { first.stop() }
        let values = ["list,-,0", "cast,\(id),192.168.2.30"]
        let wires = values.map { PeerMessage.encode(from: pc, to: first.localID, at: time,
            nonce: PeerMessage.randomID(), op: "lib1", name: "PC", value: $0) }
        for wire in wires {
            first.receive(wire, from: "192.168.2.21")
            first.receive(wire, from: ip)
            first.receive(wire, from: ip)
        }
        try await waitForReplies(2)
        #expect(calls.sorted() == values.sorted())
        first.receive(wires[1], from: ip)
        #expect(replies.count == 3 && replies.last?.op == "ok")
        first.stop()
        let second = start()
        defer { second.stop() }
        for wire in wires { second.receive(wire, from: ip) }
        try await waitForReplies(4)
        #expect(calls.count == 3 && calls.last == values[0])
        second.setControl(false, for: pc.id)
        #expect(!second.allowsLibrary(from: pc.id, address: ip))
        second.receive(wires[0], from: ip)
        #expect(replies.last?.op == "err")
    }
}
