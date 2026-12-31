import Foundation
import Testing
import DesktopKit
@testable import CastCore

@MainActor @Suite struct PeerControlTests {
    @Test func desktopRequiresTheSameFreshWindowsPeer() throws {
        let lab = PeerLab()
        defer { lab.close() }
        let route = try #require(PeerDatagram.LAN.Network(index: 1, local: 0xc0a80113, mask: 0xffffff00))
        let lan = PeerDatagram.LAN([route])
        let mac = try #require(lab.a.computers.first)
        #expect(lab.a.desktopDestination(for: mac, on: lan) == nil)
        lab.relay = false
        let windows = PeerIdentity()
        func reply(_ address: String, access: Int = 2) throws -> PeerComputer {
            lab.a.discover()
            let probe = try #require(lab.lastA)
            let find = try #require(PeerMessage(probe, now: lab.clock.time))
            let message = PeerMessage.encode(from: windows, to: lab.a.localID, at: lab.clock.time, nonce: find.nonce,
                                             op: "here", name: "Bedroom", value: "Windows," + String(access))
            lab.a.receive(message, from: address)
            return try #require(lab.a.computers.first { $0.id == windows.id })
        }
        let first = try reply("192.168.1.30")
        #expect(lab.a.desktopDestination(for: first, on: lan)?.address == "192.168.1.30")
        #expect(lab.a.desktopDestination(for: first, on: .init([])) == nil)
        let second = try reply("192.168.1.31")
        #expect(lab.a.desktopDestination(for: first, on: lan) == nil)
        #expect(lab.a.desktopDestination(for: second, on: lan)?.address == "192.168.1.31")
        _ = try reply("192.168.1.31", access: 0)
        #expect(lab.a.desktopDestination(for: second, on: lan) == nil)
        _ = try reply("192.168.1.31", access: 1)
        lab.clock.time += 16
        #expect(lab.a.desktopDestination(for: second, on: lan) == nil)
        for host in [lab.ipA, "192.168.1.255", "192.168.2.22", "127.0.0.1", "1.2.3.4", "192.168.1.2:80"] {
            #expect(DesktopDestination(platform: "Windows", address: host, on: lan) == nil)
        }
    }

    @Test func desktopHasNoPeerCommandOrUnpairedInput() throws {
        for name in ["desktop", "mouse", "key", "install", "pin", "stream"] {
            #expect(PeerCommand(rawValue: name) == nil)
        }
        let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        #expect(mt_create("127.0.0.1", root.path, nil, nil, nil) == nil)
        let created = mt_create("192.168.1.18", root.path, nil, { _, _, _ in false }, { _, _, _ in })
        let transport = try #require(created)
        defer { mt_close(transport) }
        #expect(mt_start(transport, 1920, 1080, 60) == -1)
        #expect(mt_pair(transport, "1234") == -1)
        #expect(mt_rtt() == -1)
        #expect(mt_frame_count(transport) == 0)
        mt_interrupt(transport)
        #expect(mt_prepare(transport) == -1)
        #expect(try FileManager.default.contentsOfDirectory(atPath: root.path).isEmpty)
    }

    @Test func autoDiscoveryImmediatelyEnablesMutualControlAndUpdates() async throws {
        let lab = PeerLab()
        defer { lab.close() }
        let a = lab.a, b = lab.b
        #expect(a.computers.first?.name == "书房")
        #expect(b.computers.first?.name == "客厅")
        #expect(a.computers.first?.canControl == true)
        #expect(b.computers.first?.allowsControl == true)
        #expect(a.computers.first?.canUpdate == true)
        #expect(b.computers.first?.canUpdate == true)
        for command in PeerCommand.allCases {
            try await lab.request(command, from: a, to: b)
            #expect(lab.onB.last == command)
            try await lab.request(command, from: b, to: a)
            #expect(lab.onA.last == command)
        }
    }

    @Test func limitsAreDirectionalAndReenablingControlDoesNotRestoreUpdates() async throws {
        let lab = PeerLab()
        defer { lab.close() }
        let a = lab.a, b = lab.b
        b.setControl(false, for: a.localID)
        a.discover()
        #expect(a.computers.first?.canControl == false)
        #expect(b.computers.first?.canControl == true)
        #expect(b.computers.first?.allowsUpdates == false)
        b.setUpdates(true, for: a.localID)
        #expect(!b.allowsUpdate(from: a.localID))
        a.request(.show, from: b.localID)
        #expect(!a.waiting(b.localID))
        try await lab.request(.show, from: b, to: a)
        b.setControl(true, for: a.localID)
        a.discover()
        #expect(a.computers.first?.canControl == true)
        #expect(a.computers.first?.canUpdate == false)
        try await lab.request(.stop, from: a, to: b)
        a.request(.update, from: b.localID)
        #expect(!a.waiting(b.localID))
        b.setUpdates(true, for: a.localID)
        a.discover()
        try await lab.request(.update, from: a, to: b)
        #expect(lab.onB == [.stop, .update])
    }

    @Test func signedButUndiscoveredMessagesNeverControlOrUpdate() async throws {
        let lab = PeerLab()
        defer { lab.close() }
        let outsider = PeerIdentity()
        for op in PeerCommand.allCases {
            let data = PeerMessage.encode(from: outsider, to: lab.b.localID, at: lab.clock.time,
                                          nonce: PeerMessage.randomID(), op: op.rawValue, name: lab.a.name)
            lab.b.receive(data, from: lab.ipA)
        }
        lab.b.setControl(true, for: outsider.id)
        #expect(!lab.b.computers.contains { $0.id == outsider.id })
        lab.b.receive(PeerMessage.encode(from: outsider, to: lab.b.localID, at: lab.clock.time,
                     nonce: PeerMessage.randomID(), op: "update", name: lab.a.name), from: lab.ipA)
        try await Task.sleep(for: .milliseconds(10))
        #expect(lab.onB.isEmpty)
    }

    @Test func identityAndRestrictionsSurviveRestartAndChangedAddress() async throws {
        let lab = PeerLab()
        defer { lab.close() }
        let id = lab.b.localID
        lab.restartB()
        lab.ipB = "192.168.1.61"
        lab.b.discover()
        lab.a.discover()
        #expect(lab.b.localID == id)
        #expect(lab.b.allowsUpdate(from: lab.a.localID))
        #expect(lab.a.computers.count == 1)
        #expect(lab.a.computers.first?.address == lab.ipB)
        try await lab.request(.update, from: lab.a, to: lab.b)
        #expect(lab.onB == [.update])
        lab.b.setControl(false, for: lab.a.localID)
        lab.restartB()
        lab.a.discover()
        #expect(!lab.b.allowsUpdate(from: lab.a.localID))
        #expect(lab.a.computers.first?.canControl == false)
        #expect(lab.a.computers.first?.canUpdate == false)
    }

    @Test func receiverRechecksAuthorizationEvenWhenDiscoveryIsStale() async throws {
        let lab = PeerLab()
        defer { lab.close() }
        let a = lab.a, b = lab.b
        a.discover()
        b.setUpdates(false, for: a.localID)
        a.request(.update, from: b.localID)
        #expect(!a.waiting(b.localID))
        #expect(a.messages[b.localID]?.contains("停用") == true)
        #expect(lab.onB.isEmpty)
        b.setControl(false, for: a.localID)
        a.request(.show, from: b.localID)
        lab.clock.time += 10
        a.tick()
        #expect(!a.waiting(b.localID))
        #expect(lab.onB.isEmpty)
        #expect(a.computers.first?.canControl == false)
    }

    @Test func retriesDoNotRepeatActionsEvenAcrossRestart() async throws {
        let lab = PeerLab()
        defer { lab.close() }
        let a = lab.a, b = lab.b
        a.discover()
        lab.relay = false
        a.request(.play, from: b.localID)
        let wire = try #require(lab.lastA)
        b.receive(wire, from: lab.ipA)
        b.receive(wire, from: lab.ipA)
        try await lab.wait { lab.onB == [.play] }
        let reply = try #require(lab.lastB)
        lab.lastB = nil
        b.receive(wire, from: lab.ipA)
        #expect(lab.lastB == reply)
        a.receive(reply, from: lab.ipB)
        #expect(!a.waiting(b.localID))
        lab.restartB()
        lab.relay = true
        lab.b.discover()
        #expect(lab.b.computers.first?.address == lab.ipA)
        lab.relay = false
        lab.b.receive(wire, from: lab.ipA)
        try await Task.sleep(for: .milliseconds(10))
        #expect(lab.onB == [.play])
    }

    @Test func oldDiscoveriesCannotRestoreRevokedPermissionsOrAnOldAddress() throws {
        let lab = PeerLab()
        defer { lab.close() }
        let a = lab.a, b = lab.b
        b.setControl(true, for: a.localID)
        a.discover()
        let old = try #require(lab.lastB)
        b.setControl(false, for: a.localID)
        lab.ipB = "192.168.1.74"
        a.discover()
        a.receive(old, from: "192.168.1.18")
        #expect(a.computers.first?.address == lab.ipB)
        #expect(a.computers.first?.canControl == false)
        lab.relay = false
        lab.clock.time += 16
        a.tick()
        a.receive(old, from: lab.ipB)
        #expect(a.computers.isEmpty)
    }

    @Test func unexpectedOrLateRepliesAreIgnored() async throws {
        let lab = PeerLab()
        defer { lab.close() }
        let a = lab.a, b = lab.b
        a.discover()
        lab.relay = false
        a.request(.status, from: b.localID)
        let original = try #require(lab.lastA)
        let nonce = try #require(PeerMessage(original, now: lab.clock.time)).nonce
        let forged = PeerMessage.encode(from: PeerIdentity(), to: a.localID, at: lab.clock.time,
                                        nonce: nonce, op: "ok", name: b.name, value: "forged")
        a.receive(forged, from: lab.ipB)
        #expect(a.waiting(b.localID))
        b.receive(original, from: lab.ipA)
        try await lab.wait { lab.onB == [.status] }
        let valid = try #require(lab.lastB)
        a.receive(valid, from: "192.168.1.42")
        #expect(a.waiting(b.localID))
        lab.clock.time += 11
        a.receive(valid, from: lab.ipB)
        a.tick()
        #expect(!a.waiting(b.localID))
        #expect(a.messages[b.localID]?.contains("未收到") == true)
    }

    @Test func hidingStopsAllActivityAndRediscoveryIsAutomatic() throws {
        let lab = PeerLab()
        defer { lab.close() }
        let a = lab.a, b = lab.b
        b.stop()
        lab.lastB = nil
        a.discover()
        #expect(lab.lastB == nil)
        #expect(!b.allowsUpdate(from: a.localID))
        #expect(b.computers.isEmpty)
        lab.clock.time += 18
        a.tick()
        #expect(a.computers.isEmpty)
        b.start()
        a.discover()
        #expect(a.computers.first?.canUpdate == true)
    }

    @Test func discoveryMustBeRecentAndMatchTheSendersAddress() async throws {
        let lab = PeerLab()
        defer { lab.close() }
        lab.relay = false
        lab.a.request(.show, from: lab.b.localID)
        let data = try #require(lab.lastA)
        lab.b.receive(data, from: "192.168.1.61")
        lab.clock.time += 16
        lab.b.receive(data, from: lab.ipA)
        try await Task.sleep(for: .milliseconds(10))
        #expect(lab.onB.isEmpty)
        #expect(!lab.b.allowsUpdate(from: lab.a.localID))
        lab.clock.time -= 30
        lab.b.receive(data, from: lab.ipA)
        try await Task.sleep(for: .milliseconds(10))
        #expect(lab.onB.isEmpty)
    }

    @Test func unreadableTrustRecordDoesNotResetIdentitySilently() throws {
        let folder = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: folder) }
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false)
        let file = folder.appending(path: "trust.json")
        let damaged = Data("broken".utf8)
        try damaged.write(to: file)
        let peer = PeerControl(file: file, name: "测试")
        peer.transmit = { _, _ in Issue.record("Unexpected network activity") }
        peer.start()
        defer { peer.stop() }
        #expect(!peer.enabled)
        #expect(peer.error != nil)
        #expect(try Data(contentsOf: file) == damaged)
    }
}

/// Two peers with independent trust records, a shared virtual clock, and an in-memory LAN.
@MainActor private final class PeerLab {
    final class Clock { var time: Int64 = 1_800_000_000 }
    let clock = Clock()
    let ipA = "192.168.1.19"
    var ipB = "192.168.1.18"
    let a: PeerControl
    private(set) var b: PeerControl
    private let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
    var relay = true
    var lastA, lastB: Data?
    var onA = [PeerCommand](), onB = [PeerCommand]()

    init() {
        a = PeerControl(file: root.appending(path: "A/trust.json"), name: "客厅", now: { [clock] in clock.time })
        b = PeerControl(file: root.appending(path: "B/trust.json"), name: "书房", now: { [clock] in clock.time })
        a.transmit = { [weak self] data, ip in
            guard let self else { return }
            self.lastA = data
            if self.relay, ip == nil || ip == self.ipB { self.b.receive(data, from: self.ipA) }
        }
        a.handler = { [weak self] command, _ in self?.onA.append(command); return command.rawValue }
        a.start()
        startB()
        a.discover()
    }

    private func startB() {
        b.transmit = { [weak self] data, ip in
            guard let self else { return }
            self.lastB = data
            if self.relay, ip == nil || ip == self.ipA { self.a.receive(data, from: self.ipB) }
        }
        b.handler = { [weak self] command, _ in self?.onB.append(command); return command.rawValue }
        b.start()
    }

    func restartB() {
        b.stop()
        b = PeerControl(file: root.appending(path: "B/trust.json"), name: "书房", now: { [clock] in clock.time })
        // Simulate bringing the network up after loading the saved state.
        let previous = relay
        relay = false
        startB()
        relay = previous
    }

    func close() {
        a.stop()
        b.stop()
        try? FileManager.default.removeItem(at: root)
    }

    func request(_ command: PeerCommand, from sender: PeerControl, to receiver: PeerControl) async throws {
        sender.request(command, from: receiver.localID)
        try #require(sender.waiting(receiver.localID))
        try await wait { !sender.waiting(receiver.localID) }
    }

    func wait(_ condition: () -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(2)
        while !condition(), ContinuousClock.now < deadline { try await Task.sleep(for: .milliseconds(1)) }
        try #require(condition())
    }
}
