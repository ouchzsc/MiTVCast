import Foundation
import Testing
@testable import CastCore

@MainActor @Suite struct DesktopHostVersionTests {
    @Test func onlyCanonicalInstalledWindowsVersionsAreReturned() async throws {
        let lab = try VersionLab()
        defer { lab.close() }
        let pc = try #require(lab.link.computers.first)
        for version in ["1.9.4", "1.9.5", "1.10.0", "65535.0.42"] {
            lab.onRequest = { lab.reply($0, "Windows \(version) · 未投屏 · 可更新至 2.0.1") }
            #expect(try await lab.version(pc) == version)
        }
        for text in ["", "Windows 1.9.5", "Mac 1.9.5 · 未投屏", "旧版 · Windows 1.9.5 · 未投屏",
                     "Windows 1.9 · 未投屏", "Windows 1.9.5.0 · 未投屏", "Windows 1.09.5 · 未投屏",
                     "Windows 1.9.65536 · 未投屏", "Windows 1.9.+5 · 未投屏", "Windows 1..5 · 未投屏",
                     "Windows 1.9.5-beta · 未投屏", "Windows 1.9.5x · 未投屏", "Windows v1.9.5 · 未投屏"] {
            lab.onRequest = { lab.reply($0, text) }
            #expect(try await lab.version(pc) == nil)
        }
        #expect(lab.link.messages.isEmpty)
        #expect(!lab.link.waiting(pc.id))
    }

    @Test func onlyTheSelectedPeerCanAnswerAndUIStatusIsIndependent() async throws {
        let lab = try VersionLab()
        defer { lab.close() }
        let pc = try #require(lab.link.computers.first)
        var manual: PeerMessage?
        lab.onRequest = { manual = $0 }
        lab.link.request(.status, from: pc.id)
        let ui = try #require(manual)
        lab.onRequest = { request in
            #expect(request.nonce != ui.nonce)
            lab.reply(ui, "Windows 1.9.2 · 已暂停")
            let forged = "Windows 2.0.0 · 未投屏"
            lab.reply(request, forged, sender: PeerIdentity())
            lab.reply(request, forged, recipient: PeerIdentity().id)
            lab.reply(request, forged, address: "192.168.1.19")
            lab.reply(request, forged, age: 121)
            lab.reply(request, forged, corruptSignature: true)
            lab.reply(request, "Windows 1.9.5 · 未投屏")
        }
        #expect(try await lab.version(pc) == "1.9.5")
        #expect(lab.link.messages[pc.id] == "Windows 1.9.2 · 已暂停")
        #expect(!lab.link.waiting(pc.id))
    }

    @Test func rejectionAndDiscoveryChangesMustNotFallBackToLegacyMode() async throws {
        let lab = try VersionLab()
        defer { lab.close() }
        let pc = try #require(lab.link.computers.first)
        lab.onRequest = { request in
            lab.reply(request, "已关闭控制", op: "err")
            lab.reply(request, "Windows 1.9.5 · 未投屏")
        }
        await #expect(throws: PeerFailure.self) { try await lab.version(pc) }
        lab.onRequest = { lab.reply($0, "Windows 1.9.5 · 未投屏", name: "Renamed") }
        await #expect(throws: PeerFailure.self) { try await lab.version(pc) }
        lab.onRequest = { request in
            let old = lab.ip
            lab.ip = "192.168.1.67"
            lab.link.discover()
            lab.reply(request, "Windows 1.9.5 · 未投屏", address: old)
        }
        await #expect(throws: PeerFailure.self) { try await lab.version(pc) }
        let moved = try #require(lab.link.computers.first)
        lab.onRequest = { request in
            lab.access = 0
            lab.link.discover()
            lab.reply(request, "unsupported")
        }
        await #expect(throws: PeerFailure.self) { try await lab.version(moved) }
        lab.onRequest = { _ in Issue.record("Sent a probe after permission was revoked") }
        await #expect(throws: PeerFailure.self) { try await lab.version(moved) }
    }

    @Test func missingReplyRetriesOnceAndCannotSatisfyAnotherRequest() async throws {
        let lab = try VersionLab()
        defer { lab.close() }
        let pc = try #require(lab.link.computers.first)
        var attempts = [PeerMessage]()
        lab.onRequest = { attempts.append($0) }
        #expect(try await lab.version(pc) == nil)
        #expect(attempts.count == 2)
        #expect(Set(attempts.map(\.nonce)).count == 1)
        let previous = try #require(attempts.first)
        lab.onRequest = { request in
            lab.reply(previous, "Windows 2.0.0 · 已暂停")
            lab.reply(request, "Windows 1.9.4 · 未投屏")
        }
        #expect(try await lab.version(pc) == "1.9.4")
    }

    @Test func cancellationReleasesTheSlotAndAnUpdateExcludesProbes() async throws {
        let lab = try VersionLab()
        defer { lab.close() }
        let pc = try #require(lab.link.computers.first)
        lab.onRequest = { _ in withUnsafeCurrentTask { $0?.cancel() } }
        let task = Task { try await lab.version(pc) }
        await #expect(throws: CancellationError.self) { try await task.value }
        lab.onRequest = { lab.reply($0, "Windows 1.9.5 · 未投屏") }
        #expect(try await lab.version(pc) == "1.9.5")
        for report in ["正在检查并下载更新", "正在从 Mac 接收局域网更新 1.9.6 · 20%",
                       "正在校验局域网更新 1.9.6", "正在准备重启至 MiTVCast 1.9.6"] {
            lab.onRequest = { lab.reply($0, "Windows 1.9.5 · 未投屏 · \(report)") }
            await #expect(throws: PeerFailure.self) { try await lab.version(pc) }
        }
        lab.expectedCommand = .update
        lab.onRequest = nil
        lab.link.request(.update, from: pc.id)
        #expect(lab.link.waiting(pc.id))
        await #expect(throws: PeerFailure.self) { try await lab.version(pc) }
    }
}

/// Both discovery and subsequent requests use an in-memory signed transport.
@MainActor private final class VersionLab {
    let link: PeerControl
    let host = PeerIdentity()
    let network: PeerDatagram.LAN
    let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
    var ip = "192.168.1.18"
    var access = 2
    var expectedCommand: PeerCommand = .status
    var onRequest: ((PeerMessage) -> Void)?

    init() throws {
        let route = try #require(PeerDatagram.LAN.Network(index: 1, local: 0xc0a80113, mask: 0xffffff00))
        network = PeerDatagram.LAN([route])
        link = PeerControl(file: root.appending(path: "devices.json"), name: "Mac", now: { 1_800_000_000 })
        link.transmit = { [weak self] wire, target in
            guard let self, let request = PeerMessage(wire, now: 1_800_000_000) else {
                Issue.record("Malformed request")
                return
            }
            if request.op == "find" {
                reply(request, "Windows,\(access)", op: "here")
                return
            }
            #expect(request.sender == link.localID)
            #expect(request.recipient == host.id)
            #expect(request.value.isEmpty)
            #expect(request.op == expectedCommand.rawValue)
            #expect(target == ip)
            onRequest?(request)
        }
        link.start()
    }

    func version(_ pc: PeerComputer) async throws -> String? {
        try await link.desktopHostVersion(pc, networks: { network })
    }

    func reply(_ request: PeerMessage, _ text: String, op: String = "ok", name: String = "Windows",
               sender: PeerIdentity? = nil, recipient: String? = nil, address: String? = nil,
               age: Int64 = 0, corruptSignature: Bool = false) {
        var wire = PeerMessage.encode(from: sender ?? host, to: recipient ?? link.localID, at: request.time - age,
                                      nonce: request.nonce, op: op, name: name, value: text)
        if corruptSignature { wire[wire.count - 6] = wire[wire.count - 6] == 65 ? 66 : 65 }
        link.receive(wire, from: address ?? ip)
    }

    func close() {
        onRequest = nil
        link.stop()
        try? FileManager.default.removeItem(at: root)
    }
}
