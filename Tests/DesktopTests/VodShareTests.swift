import Foundation
import Testing
@testable import CastCore
@testable import MiTVCast

@MainActor struct VodShareTests {
    private func source(_ host: String, id: UUID = UUID()) -> OnlineSource {
        OnlineSource(id: id, name: "测试", url: URL(string: "https://\(host).example/api.php/provide/vod/?ac=list&pg=1")!)
    }

    private func target(_ id: String?, ip: String = "192.0.2.10", port: Int = 18765) -> OnlineTarget {
        let receiver = Renderer(name: "电视", manufacturer: "", model: "", ip: ip, localIP: "192.0.2.3",
                                controlURL: URL(string: "ws://\(ip):\(port)/player")!,
                                serviceType: "MiTVCast/1", receiverID: id)
        return OnlineTarget(name: receiver.name, receiver: receiver)
    }

    @Test func offersOnlyDirectDataAPIs() {
        let approved = source("cinema")
        #expect(VodShare.eligible(approved))
        let urls = ["https://cinema.example/test.mp4", "https://cinema.example/list.m3u",
                    "mitvcast-playlist://vod/test", "https://cinema.example/box.json",
                    "https://cinema.example/api.php/provide/vod/?ac=list&%70assword=secret",
                    "http://cinema.example/api.php/provide/vod/", "https://10.0.0.1/api.php/provide/vod/"]
        for url in urls {
            #expect(!VodShare.eligible(OnlineSource(id: UUID(), name: "测试", url: URL(string: url)!)))
        }
    }

    @Test func restoresOnlyOriginalGrantsAndFollowsOnlyThePairedReceiver() throws {
        let suite = "MiTVCast.Test.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        let directory = URL.temporaryDirectory.appending(path: UUID().uuidString, directoryHint: .isDirectory)
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: directory)
        }
        let store = OnlineSourceStore(kind: .vod, directory: directory)
        let first = source("first"), second = source("second"), third = source("third")
        try store.write([first, second, third])
        let share = VodShare(defaults: defaults, directory: directory)
        share.update([], lanEnabled: false)
        let key = "MiTVCast.vodShare"
        share.start(target(nil), sources: [first])
        #expect(defaults.data(forKey: key) == nil)
        let tv = UUID().uuidString
        share.start(target(tv), sources: [first, second])
        #expect(share.enabled && !share.online)
        let saved = try #require(defaults.data(forKey: key))
        #expect(!String(decoding: saved, as: UTF8.self).contains("example"))
        let renamed = OnlineSource(id: second.id, name: "新名称", url: second.url)
        try store.write([source("replacement", id: first.id), renamed, third, source("first")])
        let restored = VodShare(defaults: defaults, directory: directory)
        restored.update([target(UUID().uuidString), target(tv.lowercased(), ip: "192.0.2.17", port: 18888)],
                        lanEnabled: false)
        let pruned = try #require(defaults.data(forKey: key))
        let snapshot = try #require(JSONSerialization.jsonObject(with: pruned) as? [String: Any])
        #expect(snapshot["ip"] as? String == "192.0.2.17" && snapshot["port"] as? Int == 18888)
        #expect(snapshot["receiverID"] as? String == tv)
        let digest = try #require(VodSite(name: second.name, url: second.url)?.source)
        #expect(snapshot["grants"] as? [String: String] == [second.id.uuidString: digest])
        try store.write([first, source("second"), third])
        restored.reloadSources()
        #expect(!restored.enabled && !restored.online && defaults.data(forKey: key) == nil)
    }
}
