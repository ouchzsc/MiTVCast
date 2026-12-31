import Foundation
import Testing
@testable import CastCore

private actor SOAPFixtures {
    private(set) var requests: [URLRequest] = []
    private var replies: [(String, Int)]

    init(_ replies: [(String, Int)]) { self.replies = replies }

    func receive(_ request: URLRequest) throws -> (Data, Int) {
        requests.append(request)
        guard !replies.isEmpty else { throw URLError(.badServerResponse) }
        let (message, status) = replies.removeFirst()
        let xml = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/">
        <s:Body>\(message)</s:Body></s:Envelope>
        """
        return (Data(xml.utf8), status)
    }
}

struct TransportTests {
    private let service = "urn:schemas-upnp-org:service:AVTransport:1"
    private let url = URL(string: "http://192.0.2.2:54321/random.mp4?a=1&b=2")!

    private func client(_ fixtures: SOAPFixtures, host: String = "192.0.2.3") -> Transport {
        let renderer = Renderer(name: "客厅", manufacturer: "Xiaomi", model: "hyperDLNA",
                                ip: "192.0.2.3", localIP: "192.0.2.2",
                                controlURL: URL(string: "http://\(host):33315/avtransport")!, serviceType: service)
        return Transport(renderer) { try await fixtures.receive($0) }
    }

    private func ok(_ action: String, _ details: String = "") -> (String, Int) {
        ("<u:\(action)Response xmlns:u=\"\(service)\">\(details)</u:\(action)Response>", 200)
    }

    private func fault(_ code: Int) -> (String, Int) {
        ("""
        <s:Fault><detail><UPnPError xmlns="urn:schemas-upnp-org:control-1-0">
        <errorCode>\(code)</errorCode></UPnPError></detail></s:Fault>
        """, 500)
    }

    private func element(_ name: String, in data: Data) throws -> XMLElement {
        let doc = try XMLDocument(data: data)
        let matches = try doc.nodes(forXPath: "//*[local-name()='\(name)']")
        return try #require(matches.first as? XMLElement)
    }

    @Test func castSendsEscapedDIDLThenPlay() async throws {
        let fixtures = SOAPFixtures([ok("SetAVTransportURI"), ok("Play")])
        let title = "旅行 <春天> & \"小狗\" 🐕"
        try await client(fixtures).cast(url: url, title: title, mime: "video/mp4", size: 5_123_456_789)
        let requests = await fixtures.requests
        let actions = requests.compactMap { $0.value(forHTTPHeaderField: "SOAPAction") }
        #expect(actions == ["\"\(service)#SetAVTransportURI\"", "\"\(service)#Play\""])
        let first = try #require(requests.first)
        #expect(first.httpMethod == "POST")
        #expect(first.url?.host == "192.0.2.3")
        let body = try #require(first.httpBody)
        #expect(try element("InstanceID", in: body).stringValue == "0")
        #expect(try element("CurrentURI", in: body).stringValue == url.absoluteString)
        let meta = try element("CurrentURIMetaData", in: body)
        let didl = try #require(meta.stringValue?.data(using: .utf8))
        #expect(try element("title", in: didl).stringValue == title)
        let resource = try element("res", in: didl)
        #expect(resource.stringValue == url.absoluteString)
        #expect(resource.attribute(forName: "size")?.stringValue == "5123456789")
        #expect(resource.attribute(forName: "protocolInfo")?.stringValue?.hasPrefix("http-get:*:video/mp4:") == true)
        let last = try #require(requests.last?.httpBody)
        #expect(try element("Speed", in: last).stringValue == "1")
    }

    @Test(arguments: [3723, 0, -1])
    func streamSendsDurationOnlyWhenKnownAndNeverSize(duration: Int) async throws {
        let fixtures = SOAPFixtures([ok("SetAVTransportURI"), ok("Play")])
        let stream = URL(string: "http://192.0.2.2:54321/random.ts")!
        try await client(fixtures).castStream(url: stream, title: "音频 & 视频", duration: duration)
        let requests = await fixtures.requests
        let actions = requests.compactMap { $0.value(forHTTPHeaderField: "SOAPAction") }
        #expect(actions == ["\"\(service)#SetAVTransportURI\"", "\"\(service)#Play\""])
        let body = try #require(requests.first?.httpBody)
        let meta = try element("CurrentURIMetaData", in: body)
        let didl = try #require(meta.stringValue?.data(using: .utf8))
        let resource = try element("res", in: didl)
        #expect(resource.stringValue == stream.absoluteString)
        #expect(resource.attribute(forName: "protocolInfo")?.stringValue == "http-get:*:video/mp2t:\(VideoServer.streamFeatures)")
        #expect(resource.attribute(forName: "size") == nil)
        let expectedDuration = duration > 0 ? "01:02:03.000" : nil
        #expect(resource.attribute(forName: "duration")?.stringValue == expectedDuration)
    }

    @Test func metadataFallbackAndAutoPlay() async throws {
        let fixtures = SOAPFixtures([fault(714), ok("SetAVTransportURI"), fault(701),
                                     ok("GetTransportInfo", "<CurrentTransportState>PLAYING</CurrentTransportState>")])
        try await client(fixtures).cast(url: url, title: "demo", mime: "video/mp4", size: 120)
        let requests = await fixtures.requests
        #expect(requests.count == 4)
        let second = try #require(requests.dropFirst().first?.httpBody)
        let metadata = try element("CurrentURIMetaData", in: second).stringValue ?? ""
        #expect(metadata.isEmpty)
    }

    @Test func unreachableResourceDoesNotTriggerMetadataRetry() async throws {
        let fixtures = SOAPFixtures([fault(716)])
        do {
            try await client(fixtures).cast(url: url, title: "demo", mime: "video/mp4", size: 120)
            Issue.record("Expected DLNA fault 716")
        } catch {
            #expect(error.localizedDescription.contains("防火墙"))
        }
        let requests = await fixtures.requests
        #expect(requests.count == 1)
    }

    @Test func seekPauseAndStop() async throws {
        let fixtures = SOAPFixtures([ok("Pause"), ok("Seek"), ok("Stop")])
        let player = client(fixtures)
        try await player.pause()
        try await player.seek(to: 3723)
        try await player.stop()
        let requests = await fixtures.requests
        let body = try #require(requests.dropFirst().first?.httpBody)
        #expect(try element("Unit", in: body).stringValue == "REL_TIME")
        #expect(try element("Target", in: body).stringValue == "01:02:03")
    }

    @Test func positionFractionalTimeAndMissingFields() async throws {
        let fixtures = SOAPFixtures([
            ok("GetPositionInfo", """
            <TrackDuration>01:23:45.678</TrackDuration><RelTime>0:02:03.500</RelTime>
            <TrackURI>http://192.0.2.2:54321/random.mp4?a=1&amp;b=2</TrackURI>
            """),
            ok("GetPositionInfo", """
            <TrackURI>NOT_IMPLEMENTED</TrackURI><RelTime>NOT_IMPLEMENTED</RelTime><AbsTime>00:01:06</AbsTime>
            """)
        ])
        let player = client(fixtures)
        let first = try await player.position()
        #expect(first.elapsed == 123)
        #expect(first.duration == 5025)
        #expect(first.uri == url.absoluteString)
        let second = try await player.position()
        #expect(second.elapsed == 66)
        #expect(second.duration == 0)
        #expect(second.uri == "")
    }

    @Test func refusesCrossHostAndUnexpectedResponse() async throws {
        let fixtures = SOAPFixtures([ok("Pause")])
        do {
            try await client(fixtures, host: "192.0.2.4").play()
            Issue.record("Expected invalid control URL")
        } catch {
            #expect(error.localizedDescription.contains("地址无效"))
        }
        do {
            try await client(fixtures).play()
            Issue.record("Expected unexpected action")
        } catch {
            #expect(error.localizedDescription.contains("无法识别"))
        }
        let requests = await fixtures.requests
        #expect(requests.count == 1)
    }
}
