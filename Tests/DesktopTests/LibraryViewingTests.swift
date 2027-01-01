import Foundation
import Testing
@testable import CastCore
@testable import MiTVCast

@MainActor struct LibraryViewingTests {
    private let viewer = LibraryViewing()
    private let transport = SampleTransport()
    private let screen = HomeDevice(id: "tv:192.0.2.15", name: "电视", subtitle: "Android TV", kind: .tv)

    private func movie() throws -> MovieChoice {
        let device = HomeDevice(id: "peer:one", name: "电脑", subtitle: "Windows", kind: .windows)
        let peer = PeerComputer(id: "one", name: "电脑", platform: "Windows", address: "192.0.2.2",
                                allowsControl: true, allowsUpdates: false, canControl: true, canUpdate: false)
        return MovieChoice(source: try LibrarySource(device, peers: [peer]),
                           item: .init(id: "file", name: "video.mp4", folder: false, size: 1), preview: nil)
    }

    private func start() async throws {
        let renderer = Renderer(name: screen.name, manufacturer: "", model: "TV", ip: "192.0.2.15",
                                localIP: "192.0.2.3", controlURL: try #require(URL(string: "http://192.0.2.15/render")),
                                serviceType: "MiTVCast/1")
        await viewer.cast(try movie(), to: screen, renderer: renderer, on: transport)
        try #require(viewer.television != nil && viewer.showTV)
    }

    @Test func closingWhileOpeningReleasesSourceWithoutStartingPlayback() async throws {
        transport.onOpen = { [viewer, transport] in viewer.close(transport) }
        await viewer.play(try movie(), on: transport)
        #expect(viewer.local == nil && !viewer.opening)
        #expect(transport.actions == ["one/file/open", "one/file/close"])
    }

    @Test func returningFromTVKeepsTheSessionAndOnlyStopEndsIt() async throws {
        try await start()
        viewer.showTV = false
        await viewer.control("state", on: transport)
        #expect(viewer.television != nil && !viewer.showTV)
        viewer.showTV = true
        await viewer.control("pause", on: transport)
        #expect(viewer.television?.state.paused == true)
        await viewer.control("seek", seconds: 45, on: transport)
        #expect(viewer.television?.state.elapsed == 45)
        await viewer.control("stop", on: transport)
        #expect(viewer.television == nil && !viewer.showTV)
        #expect(transport.actions == ["one/file/cast", "one/file/state", "one/file/pause",
                                      "one/file/seek", "one/file/stop"])
    }

    @Test func confirmedReplacementRetainsControlsOnFailureAndIgnoresOldPoll() async throws {
        try await start()
        let old = try #require(viewer.television?.id)
        let selection = try movie()
        let renderer = Renderer(name: screen.name, manufacturer: "", model: "TV", ip: "192.0.2.15",
                                localIP: "192.0.2.3", controlURL: try #require(URL(string: "http://192.0.2.15/render")),
                                serviceType: "MiTVCast/1")
        viewer.showTV = false
        transport.offline = true
        await viewer.cast(selection, to: screen, renderer: renderer, on: transport)
        #expect(viewer.television?.id == old && !viewer.showTV && viewer.problem != nil)
        transport.offline = false
        let other = HomeDevice(id: "tv:192.0.2.18", name: "另一台电视", subtitle: "TV", kind: .tv)
        await viewer.cast(selection, to: other, renderer: renderer, on: transport)
        #expect(viewer.television?.id == old && transport.actions.count == 2)
        transport.onState = { [viewer, screen, transport] in
            await viewer.cast(selection, to: screen, renderer: renderer, on: transport)
            await viewer.control("seek", seconds: 6, on: transport)
        }
        await viewer.control("state", on: transport)
        #expect(viewer.television?.id != old && viewer.showTV)
        #expect(viewer.television?.state.elapsed == 6)
    }

    @Test func stopTakesPrecedenceDuringSlowPoll() async throws {
        try await start()
        transport.onState = { [viewer, transport] in
            await viewer.control("pause", on: transport)
            await viewer.control("stop", on: transport)
            await viewer.control("seek", seconds: 30, on: transport)
        }
        await viewer.control("state", on: transport)
        #expect(transport.actions == ["one/file/cast", "one/file/state", "one/file/stop"])
        #expect(viewer.television == nil)
    }

    @Test func transientNetworkFailureDoesNotLoseControls() async throws {
        try await start()
        transport.offline = true
        await viewer.control("state", on: transport)
        #expect(viewer.television != nil && viewer.problem == nil)
        transport.offline = false
        await viewer.control("state", on: transport)
        transport.offline = true
        for _ in 0..<3 { await viewer.control("state", on: transport) }
        #expect(viewer.television == nil && viewer.problem != nil)
        #expect(!transport.actions.contains("one/file/stop"))
    }
}

@MainActor private final class SampleTransport: LibraryTransport {
    var actions: [String] = []
    var offline = false
    var onState: (() async -> Void)?
    var onOpen: (() -> Void)?

    func playURL(_ peer: PeerComputer?, id: String) async throws -> URL {
        actions.append((peer?.id ?? "local") + "/" + id + "/open")
        let callback = onOpen
        onOpen = nil
        callback?()
        return URL(fileURLWithPath: "/tmp/fixture.mp4")
    }

    func close(_ peer: PeerComputer?, id: String) async {
        actions.append((peer?.id ?? "local") + "/" + id + "/close")
    }

    func cast(_ peer: PeerComputer?, id: String, to tv: Renderer) async throws -> LibraryPlayback {
        actions.append((peer?.id ?? "local") + "/" + id + "/cast")
        if offline { throw LibraryError.unavailable }
        return LibraryPlayback(active: true, paused: false, elapsed: 0, duration: 60)
    }

    func control(_ peer: PeerComputer?, id: String, action: String, seconds: Int) async throws -> LibraryPlayback {
        actions.append((peer?.id ?? "local") + "/" + id + "/" + action)
        if offline { throw LibraryError.unavailable }
        if action == "state" {
            let callback = onState
            onState = nil
            await callback?()
        }
        return LibraryPlayback(active: action != "stop", paused: action == "pause", elapsed: seconds, duration: 60)
    }
}
