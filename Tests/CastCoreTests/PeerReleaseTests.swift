import Foundation
import Testing
@testable import CastCore

struct PeerReleaseTests {
    private let sha = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
    private func metadata(tag: String = "v1.10.0", number: String = "1.10", host: String = "github.com",
                          digest: String? = nil, size: Int = 3, duplicate: Bool = false, preview: Bool = false) -> Data {
        let file = "MiTVCast-Mac-\(number).zip"
        let asset = """
        {"name":"\(file)", "size":\(size), "digest":"sha256:\(digest ?? sha)",
         "browser_download_url":"https://\(host)/ouchzsc/MiTVCast/releases/download/\(tag)/\(file)"}
        """
        return Data("""
        {"tag_name":"\(tag)", "draft":false, "prerelease":\(preview), "assets":[\(asset)\(duplicate ? "," + asset : "")]}
        """.utf8)
    }

    @Test func onlyNewerNumericVersions() throws {
        let result = try #require(try PeerRelease.select(metadata(), current: "1.9"))
        #expect(result.version == "1.10")
        #expect(result.url.lastPathComponent == "MiTVCast-Mac-1.10.zip")
        #expect(try PeerRelease.select(metadata(), current: "1.10") == nil)
        #expect(try PeerRelease.select(metadata(), current: "1.10.1") == nil)
        #expect(try PeerRelease.select(metadata(), current: "2.0.0") == nil)
    }

    @Test func rejectsUnexpectedReleaseOrAsset() {
        for bad in [metadata(tag: "v1.10-beta"), metadata(tag: "v01.10"), metadata(number: "1.9"),
                    metadata(host: "github.com.example.org"), metadata(digest: String(repeating: "z", count: 64)),
                    metadata(size: 135_000_000), metadata(duplicate: true), metadata(preview: true)] {
            #expect(throws: (any Error).self) { try PeerRelease.select(bad, current: "1.9") }
        }
    }

    @Test func verifiesBytesBeforeExtraction() throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let release = try #require(try PeerRelease.select(metadata(), current: "1.0"))
        defer { try? FileManager.default.removeItem(at: url) }
        try Data("abc".utf8).write(to: url)
        try release.verify(url)
        try Data("abd".utf8).write(to: url)
        #expect(throws: (any Error).self) { try release.verify(url) }
        try Data("ab".utf8).write(to: url)
        #expect(throws: (any Error).self) { try release.verify(url) }
    }
}
