import CastCore
import Foundation
import Observation

/// Only user-selected titles and episode positions survive a relaunch. Re-fetch
/// metadata and temporary playback URLs from the original subscription on open.
struct VodBookmark: Codable, Identifiable {
    struct Progress: Codable {
        let episode: String
        let variant: VodVariant
        let elapsed: Double
        let duration: Double
    }

    let id: String
    let title: String
    let year: Int?
    let section: VodSection
    let variants: [VodVariant]
    let progress: Progress?

    func matches(_ item: VodTitle) -> Bool {
        id == item.id || variants.contains(where: item.variants.contains)
    }
}

@MainActor @Observable
final class VodCollection {
    private struct Records: Codable {
        var favorites = [VodBookmark]()
        var history = [VodBookmark]()
        var disabled = Set<UUID>()
        var addresses = [UUID: String]()
    }

    private let defaults: UserDefaults
    private let key = "MiTVCast.vodCollection.v1"
    private var records: Records

    init(defaults: UserDefaults = .standard) {
        self.defaults = defaults
        records = defaults.data(forKey: key).flatMap { try? JSONDecoder().decode(Records.self, from: $0) } ?? Records()
    }

    var favorites: [VodBookmark] { visible(records.favorites) }
    var history: [VodBookmark] { visible(records.history) }

    func enabled(_ source: OnlineSource) -> Bool { !records.disabled.contains(source.id) }

    func toggle(_ source: OnlineSource) {
        if enabled(source) { records.disabled.insert(source.id) }
        else { records.disabled.remove(source.id) }
        save()
    }

    func reconcile(_ sources: [OnlineSource]) {
        let addresses = sources.reduce(into: [UUID: String]()) { result, source in
            result[source.id] = VodSite(name: source.name, url: source.url)?.source
        }
        guard addresses != records.addresses else { return }
        let unchanged = Set(addresses.keys.filter { addresses[$0] == records.addresses[$0] })
        func prune(_ rows: [VodBookmark]) -> [VodBookmark] {
            rows.compactMap { row in
                let valid = row.variants.filter { unchanged.contains($0.sourceID) }
                guard !valid.isEmpty else { return nil }
                return VodBookmark(id: row.id, title: row.title, year: row.year, section: row.section,
                                   variants: valid, progress: row.progress)
            }
        }
        records.favorites = prune(records.favorites)
        records.history = prune(records.history)
        records.disabled.formIntersection(unchanged)
        records.addresses = addresses
        save()
    }

    func isFavorite(_ item: VodTitle) -> Bool { records.favorites.contains { $0.matches(item) } }

    func toggleFavorite(_ item: VodTitle) {
        if isFavorite(item) { records.favorites.removeAll { $0.matches(item) } }
        else { records.favorites.insert(bookmark(item, progress: nil), at: 0) }
        save()
    }

    func position(_ item: VodTitle) -> VodBookmark.Progress? {
        records.history.first { $0.matches(item) }?.progress
    }

    func update(_ item: VodTitle, variant: VodVariant, episode: String, elapsed: Double, duration: Double) {
        guard elapsed.isFinite, duration.isFinite, duration > 0, elapsed > 0,
              item.variants.contains(variant) else { return }
        let previous = records.history.first { $0.matches(item) }
        if elapsed >= duration, previous?.progress?.episode != episode { return }
        records.history.removeAll { $0.matches(item) }
        if elapsed < duration {
            let progress = VodBookmark.Progress(episode: OnlineItem.displayLabel(episode, fallback: ""),
                                                variant: variant, elapsed: elapsed, duration: duration)
            records.history.insert(bookmark(item, progress: progress), at: 0)
            if records.history.count > 100 { records.history.removeLast() }
        }
        save()
    }

    func forget(_ entry: VodBookmark) {
        if entry.progress == nil { records.favorites.removeAll { $0.id == entry.id } }
        else { records.history.removeAll { $0.id == entry.id } }
        save()
    }

    private func visible(_ rows: [VodBookmark]) -> [VodBookmark] {
        rows.filter { $0.variants.contains { !records.disabled.contains($0.sourceID) } }
    }

    private func bookmark(_ item: VodTitle, progress: VodBookmark.Progress?) -> VodBookmark {
        VodBookmark(id: item.id, title: OnlineItem.displayLabel(item.title, fallback: "在线视频"),
                    year: item.year, section: item.section, variants: item.variants, progress: progress)
    }

    private func save() {
        if let data = try? JSONEncoder().encode(records) { defaults.set(data, forKey: key) }
    }
}
