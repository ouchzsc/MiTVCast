import Foundation
import Testing
@testable import CastCore
@testable import MiTVCast

@MainActor struct OnlineCastingTests {
    private let episode = OnlineItem(id: "2", title: "第 2 集", url: URL(string: "https://cdn.example/2.m3u8"))
    private var choice: OnlineSelection { OnlineSelection(item: episode, kind: .vod, series: "剧名") }

    private func target(_ id: String = "one", ip: String = "192.0.2.1", dlna: Bool = false) -> OnlineTarget {
        let receiver = Renderer(name: "电视", manufacturer: "", model: "", ip: ip, localIP: "192.0.2.3",
                                controlURL: URL(string: dlna ? "http://\(ip)/control" : "ws://\(ip):18765/player")!,
                                serviceType: dlna ? "DLNA" : "MiTVCast/1", receiverID: dlna ? nil : id)
        return OnlineTarget(name: receiver.name, receiver: receiver)
    }

    private func wait(_ ready: () -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(3)
        while !ready() {
            try #require(ContinuousClock.now < deadline)
            try await Task.sleep(for: .milliseconds(10))
        }
    }

    @Test func requiresExplicitCurrentReceiverAndExcludesDLNA() {
        let tv = target(), replacement = target("two"), dlna = target(dlna: true)
        let services = [dlna.receiver, tv.receiver, target(ip: "192.0.2.2", dlna: true).receiver]
        #expect(OnlineTarget.list(Television.group(services)) == [tv])
        #expect(tv.id != replacement.id)
        let cast = OnlineCasting { _ in
            Issue.record("Must not open a connection to another receiver")
            return FakeOnlineTransport()
        }
        cast.start(choice, to: dlna, available: [dlna])
        #expect(cast.problem != nil && cast.pending == nil)
        cast.problem = nil
        cast.start(choice, to: tv, available: [replacement])
        #expect(cast.problem != nil && cast.pending == nil)
    }

    @Test func onlyVisibleDirectEpisodesCanBeSelectedAndTitlesStayPrivate() throws {
        let model = OnlineLibraryModel(kind: .vod, directory: URL.temporaryDirectory.appending(path: UUID().uuidString))
        let series = OnlineItem(id: "show", title: "剧名", detailID: "42")
        let invalid = OnlineItem(id: "list", title: "片单", url: URL(string: "https://cdn.example/list.m3u"))
        model.screen.page = OnlinePage(items: [series, invalid, episode])
        model.screen.detail = series
        #expect(model.selection(for: series) == nil)
        #expect(model.selection(for: invalid) == nil)
        let selection = try #require(model.selection(for: episode))
        #expect(selection.title == "剧名 · 第 2 集" && selection.item == episode)
        #expect(model.playing == nil)
        model.screen.filter = "第 3 集"
        #expect(model.selection(for: episode) == nil)
        model.screen.filter = ""
        model.screen.unavailable = [try #require(episode.url)]
        #expect(model.selection(for: episode) == nil)
        let unsafe = OnlineItem(id: "unsafe", title: "https://cdn.example/a?token=secret", url: episode.url)
        #expect(unsafe.castTitle(kind: .vod, series: "剧\n名") == "在线视频")
        #expect(unsafe.castTitle(kind: .live, series: nil) == "在线直播")
    }

    @Test func onlyReceiverReportsConfirmPlaybackAndControls() async throws {
        let tv = target(), channel = FakeOnlineTransport()
        let cast = OnlineCasting { _ in channel }
        defer { cast.disconnect() }
        cast.start(choice, to: tv, available: [tv])
        try await wait { !channel.actions.isEmpty }
        let id = try #require(cast.pending?.id)
        #expect(cast.pending?.title == choice.title && cast.active == nil)
        await cast.control(.toggle, id: id)
        channel.state = "TRANSITIONING"
        try await wait { cast.active?.state == "TRANSITIONING" }
        #expect(cast.pending == nil && cast.active?.status == "正在缓冲")
        channel.state = "PLAYING"
        try await wait { cast.active?.state == "PLAYING" }
        await cast.control(.toggle, id: id)
        #expect(cast.active?.state == "PLAYING")
        channel.state = "PAUSED_PLAYBACK"
        try await wait { cast.active?.state == "PAUSED_PLAYBACK" }
        await cast.control(.toggle, id: id)
        #expect(cast.active?.state == "PAUSED_PLAYBACK")
        channel.state = "PLAYING"
        try await wait { cast.active?.state == "PLAYING" }
        await cast.control(.stop, id: UUID()) // A stale button cannot stop the current title.
        await cast.control(.backward, id: id)
        await cast.control(.forward, id: id)
        await cast.control(.stop, id: id)
        #expect(cast.active != nil)
        channel.state = "STOPPED"
        try await wait { cast.active == nil }
        #expect(channel.actions == ["剧名 · 第 2 集", "pause", "play", "seek:0", "seek:15", "stop", "disconnect"])
    }

    @Test func failedReplacementRetainsPriorControlsAndDetachDoesNotStop() async throws {
        let tv = target(), original = FakeOnlineTransport(), failed = FakeOnlineTransport()
        original.state = "PLAYING"
        failed.reject = true
        let cast = OnlineCasting { _ in original.actions.isEmpty ? original : failed }
        defer { cast.disconnect() }
        cast.start(choice, to: tv, available: [tv])
        try await wait { cast.active != nil }
        let id = try #require(cast.active?.id)
        let next = OnlineSelection(item: episode, kind: .vod, series: "另一部")
        let other = target("two", ip: "192.0.2.2")
        cast.start(next, to: other, available: [tv, other])
        #expect(cast.problem != nil && cast.pending == nil && cast.active?.target == tv)
        cast.start(next, to: tv, available: [tv])
        #expect(cast.pending?.title == next.title && cast.active?.title == choice.title)
        await cast.control(.seek(41), id: id)
        try await wait { cast.pending == nil }
        #expect(cast.problem != nil && cast.active?.title == choice.title)
        #expect(failed.actions == [next.title, "disconnect"])
        await cast.control(.toggle, id: id)
        cast.disconnect()
        #expect(cast.active == nil && original.actions == [choice.title, "pause", "disconnect"])
    }

    @Test func absoluteSeekUsesCurrentSeekableSessionAndWaitsForReportedPosition() async throws {
        let tv = target(), channel = FakeOnlineTransport()
        channel.state = "PLAYING"
        channel.duration = 0
        let cast = OnlineCasting { _ in channel }
        defer { cast.disconnect() }
        cast.start(choice, to: tv, available: [tv])
        try await wait { cast.active != nil }
        let id = try #require(cast.active?.id)
        #expect(cast.active?.hasTimeline == false)
        await cast.control(.seek(23), id: id)
        channel.duration = 120
        channel.state = "TRANSITIONING"
        try await wait { cast.active?.duration == 120 }
        #expect(cast.active?.hasTimeline == true && cast.active?.canSeek == false)
        await cast.control(.seek(23), id: id)
        channel.state = "PAUSED_PLAYBACK"
        try await wait { cast.active?.canSeek == true }
        await cast.control(.seek(23), id: UUID())
        #expect(channel.actions == [choice.title])
        await cast.control(.seek(53), id: id)
        #expect(cast.active?.elapsed == 0)
        channel.elapsed = 53
        channel.state = "PLAYING"
        try await wait { cast.active?.elapsed == 53 }
        await cast.control(.seek(-1), id: id)
        await cast.control(.seek(120), id: id)
        channel.duration = 700_000
        try await wait { cast.active?.duration == 700_000 }
        await cast.control(.seek(650_000), id: id)
        #expect(channel.actions == [choice.title, "seek:53", "seek:0", "seek:119", "seek:604800"])
    }

    @Test func liveNeverOffersSeekingEvenWithADuration() async throws {
        let tv = target(), channel = FakeOnlineTransport()
        channel.state = "PLAYING"
        let cast = OnlineCasting { _ in channel }
        defer { cast.disconnect() }
        cast.start(OnlineSelection(item: episode, kind: .live, series: nil), to: tv, available: [tv])
        try await wait { cast.active != nil }
        let active = try #require(cast.active)
        #expect(!active.hasTimeline && !active.canSeek)
        await cast.control(.backward, id: active.id)
        await cast.control(.forward, id: active.id)
        await cast.control(.seek(20), id: active.id)
        #expect(channel.actions == [episode.title])
    }

    @Test func lateLoadCannotTakeOverAfterCancellation() async throws {
        let old = target(), next = target("two", ip: "192.0.2.2")
        let delayed = FakeOnlineTransport(), current = FakeOnlineTransport()
        delayed.state = "PLAYING"
        current.state = "PAUSED_PLAYBACK"
        let cast = OnlineCasting { $0 == old.receiver ? delayed : current }
        defer { cast.disconnect() }
        delayed.onLoad = {
            cast.cancelPending()
            cast.start(self.choice, to: next, available: [next])
        }
        cast.start(choice, to: old, available: [old, next])
        try await wait { cast.active?.target == next }
        #expect(cast.active?.state == "PAUSED_PLAYBACK" && cast.problem == nil)
        #expect(delayed.actions == [choice.title, "disconnect"])
    }
}

@MainActor private final class FakeOnlineTransport: OnlineTransport {
    var actions: [String] = []
    var state: String?
    var elapsed = 0
    var duration = 60
    var reject = false
    var onLoad: (() -> Void)?

    func castOnline(item: OnlineItem, kind: OnlineKind, series: String?) async throws {
        actions.append(item.castTitle(kind: kind, series: series))
        let callback = onLoad
        onLoad = nil
        callback?()
        if reject { throw OnlineError.network }
    }

    func onlineSnapshot() throws -> ReceiverClient.OnlineSnapshot? { state.map { ($0, elapsed, duration) } }
    func play() async throws { actions.append("play") }
    func pause() async throws { actions.append("pause") }
    func seek(to seconds: Int) async throws { actions.append("seek:\(seconds)") }
    func stop() async throws { actions.append("stop") }
    func disconnect() { actions.append("disconnect") }
}
