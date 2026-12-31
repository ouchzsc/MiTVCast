import Foundation
import Testing
@testable import CastCore

struct TelevisionTests {
    private let media = URL(string: "http://192.0.2.1:8123/token/movie.mp4")!

    private func service(_ model: String, ip: String = "192.0.2.2", maker: String = "Xiaomi") -> Renderer {
        Renderer(name: model, manufacturer: maker, model: model, ip: ip, localIP: "192.0.2.1",
                 controlURL: URL(string: "http://\(ip):8181/\(model)/control")!,
                 serviceType: "urn:schemas-upnp-org:service:AVTransport:1")
    }

    @Test func groupsByAddressAndPrefersNativePlayer() throws {
        let native = service("hyperDLNA")
        let tencent = service("QQLiveTV", maker: "Tencent")
        let cctv = service("MiTV-MFTP0")
        let groups = Television.group([tencent, cctv, native, native])
        #expect(groups.count == 1)
        let tv = try #require(groups.first)
        #expect(tv.id == native.ip)
        #expect(tv.primary == native)
        #expect(tv.services.count == 3)
        #expect(Set(tv.services) == [native, tencent, cctv])
    }

    @Test func receiverTakesPriorityOnlyOnSameTVUnlessServicePinned() throws {
        let dlna = service("hyperDLNA")
        let receiver = Renderer(name: "MiTVCast TV", manufacturer: "MiTVCast", model: "MiTVCast TV",
                                ip: dlna.ip, localIP: dlna.localIP,
                                controlURL: URL(string: "ws://\(dlna.ip):18765/player")!, serviceType: "MiTVCast/1")
        let both = Television.group([dlna, receiver, receiver])
        #expect(both.count == 1)
        #expect(both.first?.services == [receiver, dlna])
        #expect(Television.preferred(in: both, previous: nil) == receiver)
        #expect(Television.preferred(in: both, previous: dlna) == receiver)
        #expect(Television.preferred(in: both, previous: dlna, pinned: true) == dlna)
        #expect(Television.preferred(in: Television.group([dlna]), previous: receiver) == dlna)
        #expect(Television.preferred(in: Television.group([dlna]), previous: receiver, pinned: true) == nil)
        #expect(Television.preferred(in: both, previous: service("MiTV", ip: "192.0.2.9")) == nil)
    }

    @Test func prioritizesXiaomiIndependentOfDiscoveryOrder() {
        let xiaomi = service("MiTV")
        let other = service("AndroidTV", ip: "192.0.2.3", maker: "Other")
        let groups = Television.group([other, xiaomi])
        #expect(Television.group([]).isEmpty)
        #expect(groups == Television.group([xiaomi, other]))
        #expect(groups.map(\.primary) == [xiaomi, other])
    }

    @Test func refreshDoesNotMoveTheCastToAnotherTelevision() {
        let first = service("hyperDLNA")
        let second = service("hyperDLNA", ip: "192.0.2.3")
        let other = service("Projector", ip: "192.0.2.5", maker: "Other")
        let groups = Television.group([second, other])
        #expect(Television.preferred(in: groups, previous: first) == nil)
        #expect(Television.preferred(in: groups, previous: nil) == second)
        #expect(Television.preferred(in: groups, previous: other) == other)
        #expect(Television.preferred(in: Television.group([other]), previous: nil) == nil)
    }

    @Test func loadingPlaybackPauseResumeAndEnd() {
        var monitor = PlaybackMonitor(mediaURL: media)
        let uri = media.absoluteString
        #expect(monitor.observe(state: "STOPPED", uri: uri, uptime: 1, bytes: 0) == .loading)
        #expect(monitor.observe(state: "STOPPED", uri: uri, uptime: 2, bytes: 32) == .loading)
        #expect(monitor.observe(state: "PLAYING", uri: uri, uptime: 3, bytes: 100) == .playing)
        #expect(monitor.observe(state: "PAUSED_PLAYBACK", uri: uri, uptime: 4, bytes: 128) == .paused)
        #expect(monitor.observe(state: "PLAYING", uri: uri, uptime: 5, bytes: 256) == .playing)
        #expect(monitor.observe(state: "STOPPED", uri: nil, uptime: 6, bytes: 512) == .finished)
    }

    @Test func reportsNoDataEvenIfReceiverClaimsToBePlaying() {
        var monitor = PlaybackMonitor(mediaURL: media)
        #expect(monitor.observe(state: "PLAYING", uri: media.absoluteString, uptime: 1, bytes: 0) == .loading)
        #expect(monitor.observe(state: "PLAYING", uri: media.absoluteString, uptime: 20, bytes: 0) == .noData)
    }

    @Test func timeoutRequiresContinuousLossOfContact() {
        var monitor = PlaybackMonitor(mediaURL: media)
        #expect(monitor.observe(state: nil, uri: nil, uptime: 1, bytes: 100) == .playing)
        #expect(monitor.observe(state: "PLAYING", uri: nil, uptime: 22, bytes: 100) == .playing)
        _ = monitor.observe(state: nil, uri: nil, uptime: 30, bytes: 100)
        #expect(monitor.observe(state: nil, uri: nil, uptime: 45, bytes: 100) != .unreachable)
        #expect(monitor.observe(state: nil, uri: nil, uptime: 62, bytes: 100) == .unreachable)
    }

    @Test func toleratesStaleStartupURIThenDetectsSourceChange() {
        let other = "http://192.0.2.9/another.mp4"
        var monitor = PlaybackMonitor(mediaURL: media)
        #expect(monitor.observe(state: "TRANSITIONING", uri: other, uptime: 1, bytes: 0) == .loading)
        #expect(monitor.observe(state: "PLAYING", uri: other, uptime: 2, bytes: 100) == .loading)
        #expect(monitor.observe(state: "PLAYING", uri: media.absoluteString, uptime: 3, bytes: 128) == .playing)
        #expect(monitor.observe(state: "PLAYING", uri: "", uptime: 5, bytes: 256) == .playing)
        #expect(monitor.observe(state: "PLAYING", uri: other, uptime: 6, bytes: 256) == .replaced)
    }

    @Test func byteProgressKeepsSessionAliveWhenPollingFails() {
        var monitor = PlaybackMonitor(mediaURL: media)
        _ = monitor.observe(state: nil, uri: nil, uptime: 0, bytes: 0)
        _ = monitor.observe(state: nil, uri: nil, uptime: 5, bytes: 1024)
        _ = monitor.observe(state: nil, uri: nil, uptime: 7, bytes: 1024)
        #expect(monitor.observe(state: nil, uri: nil, uptime: 40, bytes: 8192) != .unreachable)
    }
}
