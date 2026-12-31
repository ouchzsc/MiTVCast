import Darwin
import Foundation
import Testing
@testable import CastCore

struct PeerDatagramTests {
    private typealias LAN = PeerDatagram.LAN
    private let local: UInt32 = 0xc0a80113
    private let remote: UInt32 = 0xc0a80112

    @Test func routesUsePrivateBroadcastDomainsAndCanonicalAddresses() throws {
        let wifi = try #require(LAN.Network(index: 4, local: local, mask: 0xffffff00))
        let wired = try #require(LAN.Network(index: 5, local: 0x0a000181, mask: 0xffffff80))
        let lan = LAN([wifi, wifi, wired], otherLocals: [0xc0a80114])
        #expect(lan.targets(for: nil) == [LAN.Target(index: 4, address: 0xc0a801ff),
                                           LAN.Target(index: 5, address: 0x0a0001ff)])
        #expect(lan.targets(for: "192.168.1.18") == [LAN.Target(index: 4, address: remote)])
        #expect(lan.targets(for: "10.0.1.130") == [LAN.Target(index: 5, address: 0x0a000182)])
        for address in ["", "192.168.1.18\0a", "192.168.1.018", "192.168.1.18 ", "192.168.1.19",
                        "192.168.1.20", "192.168.1.255", "192.168.1.0", "192.168.0.18", "10.0.1.2",
                        "10.0.1.128", "1.1.1.1", "255.255.255.255", "localhost", "::1"] {
            #expect(lan.targets(for: address).isEmpty)
        }
        #expect(LAN([]).targets(for: nil).isEmpty)
        #expect(LAN([wired]).targets(for: "192.168.1.18").isEmpty)
    }

    @Test func rejectsNonPrivateAndInvalidSubnets() {
        #expect(LAN.Network(index: 1, local: 0xac100001, mask: 0xfff00000) != nil)
        for ip: UInt32 in [0xac0f0001, 0xac200001, 0x7f000001, 0xa9fe0001, 0xc0a80100, 0xc0a801ff] {
            #expect(LAN.Network(index: 1, local: ip, mask: 0xffffff00) == nil)
        }
        for mask: UInt32 in [0, 0xff000000, 0xfffe0000, 0xfff0ff00, 0xfffffffe, 0xffffffff] {
            #expect(LAN.Network(index: 1, local: local, mask: mask) == nil)
        }
        #expect(LAN.Network(index: 0, local: local, mask: 0xffffff00) == nil)
    }

    @Test func onlyAcceptsSamePortOnActualReceivingLAN() throws {
        let network = try #require(LAN.Network(index: 4, local: local, mask: 0xffffff00))
        let lan = LAN([network], otherLocals: [0xc0a80114])
        func accepts(_ ip: UInt32, index: UInt32 = 4, destination: UInt32 = 0xc0a80113,
                     count: Int = 1200, port: UInt16 = 18768) -> Bool {
            lan.accepts(ip, on: index, destination: destination, count: count, sourcePort: port, port: 18768)
        }
        #expect(accepts(remote))
        #expect(accepts(remote, destination: network.broadcast, count: 1))
        #expect(!accepts(remote, index: 5))
        #expect(!accepts(remote, destination: 0xffffffff))
        #expect(!accepts(remote, destination: remote))
        #expect(!accepts(remote, port: 18769))
        #expect(!accepts(remote, count: 0))
        #expect(!accepts(remote, count: 1201))
        for ip in [local, 0xc0a80114, 0xc0a80100, network.broadcast, 0xc0a80012, 0x0a000001] {
            #expect(!accepts(ip))
        }
    }

    @Test func boundsTrafficPerAddressAndAcrossAddresses() {
        var budget = PeerDatagram.Budget()
        var now = ContinuousClock.now
        func allow(_ ip: UInt32) -> Bool { budget.allow(ip, now: now) }
        for _ in 0..<12 { #expect(allow(remote)) }
        #expect(!allow(remote))
        for host: UInt32 in 1...52 { #expect(allow(host)) }
        #expect(!allow(53))
        now += .seconds(1)
        #expect(allow(remote))
    }

    @Test func releasesExclusivePortImmediatelyWithoutSendingTraffic() throws {
        // Reserve an ephemeral port locally rather than using the app's well-known port.
        let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        try #require(fd >= 0)
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        var length = socklen_t(addr.sin_len)
        let bound = withUnsafeMutablePointer(to: &addr) { value in
            value.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(fd, $0, length) == 0 && getsockname(fd, $0, &length) == 0
            }
        }
        close(fd)
        try #require(bound)
        let port = UInt16(bigEndian: addr.sin_port)
        let first = PeerDatagram(port: port) { _, _ in }
        let second = PeerDatagram(port: port) { _, _ in }
        try first.start()
        try first.start()
        #expect(throws: POSIXError.self) { try second.start() }
        first.stop()
        first.stop()
        try second.start()
        second.stop()
        try first.start()
        first.stop()
    }
}
