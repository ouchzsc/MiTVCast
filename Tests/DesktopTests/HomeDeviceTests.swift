import AppKit
import DeviceArtwork
import Testing
@testable import CastCore
@testable import MiTVCast

struct HomeDeviceTests {
    private func peer(_ id: String, address: String?, platform: String = "Windows",
                      control: Bool = true) -> PeerComputer {
        PeerComputer(id: id, name: "书房电脑", platform: platform, address: address,
                     allowsControl: true, allowsUpdates: true, canControl: control, canUpdate: false)
    }

    private func renderer(_ ip: String, receiver: Bool = false) throws -> Renderer {
        let endpoint = receiver ? "18765/player" : "49152/avtransport"
        let url = try #require(URL(string: "http://\(ip):\(endpoint)"))
        return Renderer(name: receiver ? "MiTVCast" : "客厅电视", manufacturer: "Xiaomi",
                        model: receiver ? "Receiver" : "HyperDLNA", ip: ip, localIP: "192.168.1.10",
                        controlURL: url, serviceType: receiver ? "MiTVCast/1" : "urn:schemas-upnp-org:service:AVTransport:1")
    }

    @MainActor @Test func embeddedDeviceArtworkMatchesCommonPNGs() throws {
        let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent()
        for art in DeviceArtwork.allCases {
            let url = root.appending(path: "Resources/DeviceArt/" + art.rawValue + ".png")
            let data = art.data
            #expect(try Data(contentsOf: url) == data)
            #expect(NSImage(data: data)?.isValid == true)
        }
    }

    @Test func localMacIsAvailableWithoutDiscovery() throws {
        let devices = HomeDevice.list(localName: "随身电脑", peers: [], televisions: [])
        let local = try #require(devices.first)
        #expect(devices.count == 1)
        #expect(local.kind == .mac)
        #expect(local.name == "随身电脑")
        #expect(local.subtitle.contains("macOS") && local.subtitle.contains("本机"))
        #expect(local.destination(peers: [], televisions: []) == .local)
    }

    @MainActor @Test func groupedTelevisionIsAvailableForOutputButHiddenFromHome() throws {
        let pc = peer("one", address: "192.168.1.11")
        let dlna = try renderer("192.168.1.20")
        let receiver = try renderer(dlna.ip, receiver: true)
        let TVs = Television.group([dlna, receiver, dlna])
        let devices = HomeDevice.list(localName: "Mac", peers: [pc], televisions: TVs)
        try #require(devices.count == 3)
        #expect(devices.map(\.kind) == [.windows, .tv, .mac])
        #expect(devices.map(\.name) == ["书房电脑", "客厅电视", "Mac"])
        #expect(devices[0].subtitle == "Windows")
        #expect(devices[1].subtitle == "Android TV")
        #expect(devices[1].destination(peers: [pc], televisions: TVs) == .television(receiver))

        let cards = DeviceHome.cards(devices)
        try #require(cards.map(\.kind) == [.windows, .mac, .live, .vod])
        #expect(cards[0].destination(peers: [pc], televisions: TVs) == .peer(pc.id))
        #expect(cards[1].destination(peers: [pc], televisions: TVs) == .local)
    }

    @MainActor @Test func discoveringAndLosingTelevisionsLeavesStandaloneHomeUnchanged() throws {
        let local = HomeDevice.list(localName: "Mac", peers: [], televisions: [])
        let first = try renderer("192.168.1.20")
        let second = try renderer("192.168.1.21", receiver: true)
        let cards = DeviceHome.cards(local)
        #expect(cards.map(\.kind) == [.mac, .live, .vod])
        for renderers in [[first], [first, second], [second], []] {
            let devices = HomeDevice.list(localName: "Mac", peers: [], televisions: Television.group(renderers))
            #expect(DeviceHome.cards(devices) == cards)
            #expect(devices.filter { $0.kind == .tv }.count == renderers.count)
        }
    }

    @Test func sameNamePeersKeepTheirOwnIdentityWhenReorderedOrOffline() throws {
        let one = peer("one", address: "192.168.1.11")
        let two = peer("two", address: "192.168.1.12")
        let devices = HomeDevice.list(localName: one.name, peers: [one, two], televisions: [])
        try #require(devices.count == 3)
        #expect(Set(devices.map(\.id)).count == 3)
        #expect(devices[0].subtitle != devices[1].subtitle)
        #expect(devices[0].destination(peers: [two, one], televisions: []) == .peer(one.id))
        #expect(devices[1].destination(peers: [two, one], televisions: []) == .peer(two.id))
        let offline = peer(one.id, address: nil, control: false)
        let replacement = peer("three", address: one.address)
        let peers = [offline, replacement, two]
        #expect(devices[0].destination(peers: peers, televisions: []) == nil)
        #expect(devices[0].destination(peers: [], televisions: []) == nil)
        #expect(!HomeDevice.list(localName: one.name, peers: peers, televisions: []).contains(devices[0]))
    }

    @Test func restrictedMacStillOpensItsOwnDetailsWithoutALocalMarker() throws {
        let mac = peer("mac", address: "192.168.1.15", platform: "Mac", control: false)
        let entries = HomeDevice.list(localName: mac.name, peers: [mac], televisions: [])
        let remote = try #require(entries.first)
        #expect(remote.kind == .mac)
        #expect(remote.subtitle == "macOS")
        #expect(remote.destination(peers: [mac], televisions: []) == .peer(mac.id))
    }

    @Test func removedTelevisionNeverRedirectsToAnotherOneWithTheSameName() throws {
        let first = try renderer("192.168.1.20")
        let second = try renderer("192.168.1.21")
        let devices = HomeDevice.list(localName: "Mac", peers: [], televisions: Television.group([first]))
        let selected = try #require(devices.first)
        let both = HomeDevice.list(localName: "Mac", peers: [], televisions: Television.group([first, second]))
        #expect(both[0].subtitle != both[1].subtitle)
        #expect(selected.subtitle == "DLNA")
        #expect(selected.destination(peers: [], televisions: Television.group([second])) == nil)
        let refreshed = try renderer(first.ip, receiver: true)
        let current = Television.group([second, first, refreshed])
        #expect(selected.destination(peers: [], televisions: current) == .television(refreshed))
    }
}
