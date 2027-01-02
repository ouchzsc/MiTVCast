import Darwin
import Foundation
import Testing
@testable import CastCore

struct PinnedCatalogTests {
    private func v6(_ value: String) throws -> in6_addr {
        var bytes = in6_addr()
        try #require(inet_pton(AF_INET6, value, &bytes) == 1)
        return bytes
    }

    @Test func onlyASeparatePublicAddressCanBePinned() throws {
        var answers = OnlineAddress.Answers()
        try answers.add(v6("2001::6ca0:a366"))
        #expect(throws: OnlineError.invalidURL) { try answers.pin(allowed: true) }
        let ip = in_addr(s_addr: inet_addr("1.1.1.1"))
        try answers.add(ip)
        #expect(throws: OnlineError.invalidURL) { try answers.pin(allowed: false) }
        #expect(try answers.pin(allowed: true) == ip.s_addr)
        #expect(throws: OnlineError.invalidURL) { try answers.add(in_addr(s_addr: inet_addr("192.168.1.4"))) }
        for address in ["::1", "fc00::1", "::ffff:127.0.0.1", "2001:db8::1", "2002::1"] {
            #expect(throws: OnlineError.invalidURL) { try answers.add(v6(address)) }
        }
    }

    @Test func ordinaryPublicAnswersKeepTheNormalTransport() throws {
        var answers = OnlineAddress.Answers()
        try answers.add(in_addr(s_addr: inet_addr("1.1.1.1")))
        try answers.add(v6("2606:4700:4700::1111"))
        #expect(try answers.pin(allowed: true) == nil)
    }

    @Test func pinningIsLimitedToHTTPSListAndDetail() throws {
        let endpoint = "https://catalog.example.org/api.php/provide/vod/"
        for suffix in ["", "?ac=list&pg=2", "?ac=detail&ids=7"] {
            let url = try #require(URL(string: endpoint + suffix))
            #expect(OnlineRequest.canPinCatalog(url))
        }
        for value in [endpoint + "?ac=other", endpoint + "?ac=list&ac=other", endpoint + "live.m3u8",
                      "https://example.org:444/api.php/provide/vod/", "https://127.0.0.1/api.php/provide/vod/",
                      "http://example.org/api.php/provide/vod/", "https://example.org/cover.jpg"] {
            let url = try #require(URL(string: value))
            #expect(!OnlineRequest.canPinCatalog(url))
        }
    }
}
