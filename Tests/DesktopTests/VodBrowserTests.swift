import CastCore
import Foundation
import Testing
@testable import MiTVCast

@MainActor struct VodBrowserTests {
    private let a = OnlineSource(id: UUID(), name: "源甲",
        url: URL(string: "https://a.example/api.php/provide/vod/?key=local-secret")!)
    private let b = OnlineSource(id: UUID(), name: "源乙", url: URL(string: "https://b.example/api.php/provide/vod/")!)
    private var first: VodVariant { VodVariant(sourceID: a.id, detailID: "120") }
    private var second: VodVariant { VodVariant(sourceID: b.id, detailID: "380") }
    private var title: VodTitle {
        VodTitle(id: "test", title: "样片", year: 2026, section: .series,
                 poster: URL(string: "https://thumb.example/a.jpg?key=cover-secret"),
                 variants: [first, second])
    }

    @Test func collectionDoesNotKeepExpiringURLsAndRejectsChangedSites() throws {
        let suite = UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = VodCollection(defaults: defaults)
        store.reconcile([a,b])
        store.toggleFavorite(title)
        store.update(title, variant: second, episode: "第 2 集", elapsed: 45, duration: 100)
        let saved = try #require(defaults.persistentDomain(forName: suite)?.values.first as? Data)
        let raw = String(decoding: saved, as: UTF8.self)
        #expect(!raw.contains("secret") && !raw.contains("https") && !raw.contains("example"))
        let restored = VodCollection(defaults: defaults)
        #expect(restored.isFavorite(title))
        #expect(restored.position(title)?.episode == "第 2 集")
        restored.toggle(a)
        restored.toggle(b)
        #expect(restored.favorites.isEmpty && restored.history.isEmpty)
        restored.toggle(a)
        #expect(restored.history.count == 1)
        let changed = OnlineSource(id: a.id, name: a.name, url: URL(string: "https://new.example/api.php/provide/vod/")!)
        restored.reconcile([changed])
        #expect(restored.favorites.isEmpty && restored.history.isEmpty)
    }

    @Test func progressIsScopedToTheChosenEpisodeAndFinishingClearsIt() throws {
        let suite = UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = VodCollection(defaults: defaults)
        store.reconcile([a,b])
        store.update(title, variant: first, episode: "第02集", elapsed: 12, duration: 60)
        store.update(title, variant: first, episode: "第02集", elapsed: .nan, duration: 60)
        store.update(title, variant: first, episode: "第02集", elapsed: 0, duration: 60)
        let position = try #require(store.position(title))
        let episodes = ["第01集", "第02集"].map { OnlineItem(id: $0, title: $0,
            url: URL(string: "https://cdn.example/" + $0 + ".mp4")) }
        let one = try #require(VodLine.lines(for: first, name: a.name, items: episodes).first)
        let two = try #require(VodLine.lines(for: second, name: b.name, items: episodes).first)
        #expect(one.resume(position, episode: episodes[0]) == 0)
        #expect(one.resume(position, episode: episodes[1]) == 12)
        #expect(two.resume(position, episode: episodes[1]) == 0)
        store.update(title, variant: first, episode: "第02集", elapsed: 60, duration: 60)
        #expect(store.history.isEmpty)
    }

    @Test func separateLinesDeduplicateEpisodesAndRetainOrder() async throws {
        let details = VodDetails(title)
        let previous = VodBookmark.Progress(episode: "第03集", variant: second, elapsed: 5, duration: 20)
        await details.load(sources: [a,b], progress: previous, enrich: { $0 }) { url in
            #expect(url.query?.contains("ac=detail") == true)
            let id = url.host == "a.example" ? "120" : "380"
            let raw = """
            {"list":[{"vod_id":\(id),"vod_name":"样片","vod_play_from":"线路一$$$线路二",
            "vod_play_url":"第01集$https://cdn.example/1.mp4#第01集$https://cdn.example/1.mp4#第02集$https://cdn.example/2.mp4$$$第01集$https://backup.example/1.mp4"}]}
            """
            return try OnlineCatalog.parse(Data(raw.utf8), source: url, kind: .vod)
        }
        #expect(details.lines.map(\.name) == ["源甲 · 线路一","源甲 · 线路二","源乙 · 线路一","源乙 · 线路二"])
        #expect(details.line?.id.variant == second)
        #expect(details.line?.episodes.map(\.title) == ["第01集", "第02集"])
        #expect(!details.loading && details.failed == 0)
    }

    @Test func survivingLineCanPlayWhenPreferredSiteFails() async {
        let details = VodDetails(title)
        await details.load(sources: [a,b], progress: nil, enrich: { $0 }) { url in
            if url.host == "a.example" { throw OnlineError.network }
            return OnlinePage(items: [OnlineItem(id: "item", title: "正片",
                                                url: URL(string: "https://media.example/a.m3u8"))])
        }
        #expect(details.line?.id.variant == second)
        #expect(details.lines.count == 1 && details.failed == 1)
        #expect(!details.loading)
    }
}
