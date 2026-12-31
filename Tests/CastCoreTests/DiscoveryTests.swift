import Foundation
import Testing
@testable import CastCore

struct DiscoveryTests {
    private let host = "192.0.2.20"
    private let localIP = "192.0.2.19"
    private let location = URL(string: "http://192.0.2.20:8181/upnp/description.xml")!

    @Test func testSSDPReplyRequiresResponderAddress() {
        func parse(_ address: String, status: String = "200 OK") -> URL? {
            let text = "HTTP/1.1 \(status)\r\nServer: DLNA\r\nlOcAtIoN:  \(address) \r\n\r\n"
            return Discovery.location(in: text, sender: host)
        }
        #expect(parse(location.absoluteString) == location)
        #expect(parse(location.absoluteString, status: "302 Found") == nil)
        for invalid in ["file:///etc/hosts", "http://127.0.0.1/", "http://192.0.2.20.example/",
                        "http://user@192.0.2.20/", "http://192.0.2.20:65536/test", "/test"] {
            #expect(parse(invalid) == nil, "Invalid LOCATION \(invalid)")
        }
    }

    @Test func testDescriptionAndRelativeURL() throws {
        let renderer = try #require(parse(device("客厅小米电视", "hyperDLNA", "control")).first)
        #expect(renderer.name == "客厅小米电视")
        #expect(renderer.manufacturer == "Xiaomi")
        #expect(renderer.model == "hyperDLNA")
        #expect(renderer.ip == host)
        #expect(renderer.localIP == localIP)
        #expect(renderer.controlURL.absoluteString == "http://192.0.2.20:8181/upnp/control")
        #expect(renderer.serviceType == "urn:schemas-upnp-org:service:AVTransport:1")
        #expect(renderer.isXiaomi)
    }

    @Test func testEmbeddedRendererAndBaseURL() throws {
        let xml = """
        <URLBase>http://192.0.2.20:8000/player/</URLBase>
        <device><deviceType>urn:schemas-upnp-org:device:MediaServer:1</deviceType>
          <deviceList>\(device(" TV &amp; 4K ", "Xiaomi", "control?a=b&amp;c=d"))</deviceList>
        </device>
        """
        let renderer = try #require(parse(xml).first)
        #expect(renderer.name == "TV & 4K")
        #expect(renderer.controlURL.absoluteString == "http://192.0.2.20:8000/player/control?a=b&c=d")
    }

    @Test func testRejectForeignOrUnrelatedServices() {
        let valid = device("TV", "Xiaomi", "control")
        #expect(parse("<URLBase>http://example.com/</URLBase>" + valid).isEmpty)
        #expect(parse(device("TV", "Xiaomi", "//192.0.2.21:8080/remote")).isEmpty)
        #expect(parse(device("TV", "Xiaomi", "http://127.0.0.1/")).isEmpty)
        #expect(parse(valid.replacingOccurrences(of: "AVTransport", with: "ConnectionManager")).isEmpty)
        #expect(parse(valid.replacingOccurrences(of: "MediaRenderer", with: "MediaServer")).isEmpty)
        #expect(parse(valid, prefix: "<!DOCTYPE root [<!ENTITY a 'no'>]>").isEmpty)
    }

    @Test func testMultipleAppsOnOneTVRemainSelectable() {
        let xml = device("客厅极光TV(dlna)", "QQLiveTV Render", "/qq")
                + device("央视频电视投屏助手", "MiTV-MFTP0", "/cctv")
                + device("小米电视", "hyperDLNA", "/tv")
                + device("卧室电视", "MiTV", "/tv2")
        let list = parse(xml)
        let sorted = Discovery.preferredOrder(list + list)
        #expect(sorted.map(\.model).prefix(2) == ["hyperDLNA", "MiTV"])
        #expect(Set(sorted.map { $0.controlURL.path }) == ["/tv", "/tv2", "/qq", "/cctv"])
        #expect(sorted.count == 4)
    }

    private func parse(_ content: String, prefix: String = "") -> [Renderer] {
        let xml = "\(prefix)<root xmlns=\"urn:schemas-upnp-org:device-1-0\">\(content)</root>"
        return Discovery.renderers(in: Data(xml.utf8), location: location, localIP: localIP)
    }

    private func device(_ name: String, _ model: String, _ path: String) -> String {
        """
        <device>
          <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
          <friendlyName>\(name)</friendlyName><manufacturer>Xiaomi</manufacturer>
          <modelName>\(model)</modelName>
          <serviceList>
            <service>
              <serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType>
              <controlURL>/volume</controlURL>
            </service>
            <service>
              <serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>
              <controlURL>\(path)</controlURL>
            </service>
          </serviceList>
        </device>
        """
    }
}
