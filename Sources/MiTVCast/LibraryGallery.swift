import SwiftUI
import CastCore

/// Pick a single stable feature before artwork arrives. Do not reorder cards
/// as previews load, or push episode selection and later pages below a banner.
struct GalleryContents {
    let feature: CastCore.LibraryItem?
    let tiles: [CastCore.LibraryItem]
    let selectingEpisodes: Bool
    private let captions: [String: String]

    func title(for item: CastCore.LibraryItem) -> String {
        captions[item.id] ?? item.displayTitle
    }

    init(page: LibraryPage, folder: LibraryPath.Folder) {
        selectingEpisodes = (folder.episodes ?? 0) > 0
        var items = page.visibleItems
        if page.offset == 0, !selectingEpisodes, let index = items.firstIndex(where: \.offersPreview) {
            feature = items.remove(at: index)
        } else {
            feature = nil
        }
        tiles = items
        captions = selectingEpisodes ? Self.episodeTitles(in: page, folder: folder.name) : [:]
    }

    // Shorten only the card and its spoken label. Playback and the full name
    // on hover still use the original LibraryItem.
    private struct Episode {
        let item: CastCore.LibraryItem
        let season: Int?
        let number: Int
        let suffix: String
    }

    private static let marker = try! NSRegularExpression(pattern:
        #"(?i)(?<![a-z0-9])(?:(?:s(?:eason)?[ ._-]*([0-9]{1,3})[ ._-]*)?(?:episode|ep|e)[ ._-]*|([0-9]{1,2})x)([0-9]{1,4})(?![a-z0-9])"# +
        #"|(?:第\s*([0-9]{1,3})\s*季\s*)?第\s*([0-9]{1,4})\s*[集话話]|^([0-9]{1,3})$"#)
    private static let extra = try! NSRegularExpression(pattern:
        #"(?i)花絮|预告|預告|特辑|特輯|样片|樣片|(?<![a-z0-9])(?:trailer|extras?|sample|ncop|nced)(?![a-z0-9])"#)
    private static let separators = CharacterSet(charactersIn: " ._-·–—")

    private static func episodeTitles(in page: LibraryPage, folder: String) -> [String: String] {
        let series = folder.replacingOccurrences(
            of: #"(?i)(?:^|[ ._·–—-]+)(?:s(?:eason)?[ ._-]*[0-9]+|第\s*[零〇一二三四五六七八九十百两0-9]+\s*季)(?:\s*[(（\[【［]\s*(?:19|20)[0-9]{2}\s*[)）\]】］])?$"#,
            with: "", options: .regularExpression)
        let entries = page.visibleItems.compactMap { item -> Episode? in
            guard !item.folder else { return nil }
            let title = item.displayTitle
            let range = NSRange(title.startIndex..., in: title)
            let marks = marker.matches(in: title, range: range)
            guard marks.count == 1, let match = marks.first,
                  let token = Range(match.range, in: title) else { return nil }
            let prefix = title[..<token.lowerBound].trimmingCharacters(in: separators)
            guard prefix.isEmpty || prefix.caseInsensitiveCompare(series) == .orderedSame ||
                    prefix.caseInsensitiveCompare(folder) == .orderedSame else { return nil }
            let tail = String(title[token.upperBound...])
            let suffix = tail.trimmingCharacters(in: separators)
            // A tight range (E03-04) is different from a numeric title (E03 - 123).
            guard extra.firstMatch(in: suffix, range: NSRange(suffix.startIndex..., in: suffix)) == nil,
                  tail.range(of: #"(?i)^(?:-|\s*[–—+~～至到]\s*)e?[0-9]{1,3}(?![0-9a-z])"#,
                             options: .regularExpression) == nil else { return nil }
            func value(_ index: Int) -> Int? {
                Range(match.range(at: index), in: title).flatMap { Int(title[$0]) }
            }
            guard let number = value(3) ?? value(5) ?? value(6) else { return nil }
            return Episode(item: item, season: value(1) ?? value(2) ?? value(4), number: number, suffix: suffix)
        }
        let byNumber = Dictionary(grouping: entries, by: \.number)
        // Other pages may contain the same episode number from another season.
        let paged = page.total > page.items.count
        let repeated = byNumber.mapValues { Set($0.compactMap(\.season)).count > 1 }
        let editions = Dictionary(grouping: entries) { entry in
            let keepSeason = paged || repeated[entry.number] == true
            let season = keepSeason ? entry.season.map { "第 \($0) 季 · " } : nil
            return (season ?? "") + "第 \(entry.number) 集"
        }
        var captions = [String: String]()
        for (label, versions) in editions {
            let suffixes = Set(versions.map { $0.suffix.lowercased() })
            for version in versions {
                if versions.count == 1 || suffixes.count == versions.count {
                    let detail = versions.count > 1 && !version.suffix.isEmpty ? " · " + version.suffix : ""
                    captions[version.item.id] = label + detail
                } else {
                    // Two cuts may differ only in the container extension.
                    captions[version.item.id] = version.item.name
                }
            }
        }
        return captions
    }
}

struct MovieGrid: View {
    let page: LibraryPage
    let folder: LibraryPath.Folder
    let viewport: CGSize
    let previews: [String: MoviePreview]
    let backdrop: NSImage?
    let choose: (CastCore.LibraryItem) -> Void
    let go: (Int) -> Void

    private func columns(for total: Int) -> [GridItem] {
        let count = min(7, max(3, total), max(3, Int((viewport.width - 54) / 206)))
        return Array(repeating: GridItem(.flexible(), spacing: 14, alignment: .top), count: count)
    }

    var body: some View {
        let content = GalleryContents(page: page, folder: folder)
        VStack(alignment: .leading, spacing: 0) {
            if let item = content.feature {
                FeaturedMovie(item: item, preview: previews[item.id], backdrop: backdrop, choose: { choose(item) })
                    .frame(height: bannerHeight(solo: content.tiles.isEmpty))
            }
            if !content.tiles.isEmpty {
                VStack(alignment: .leading, spacing: 14) {
                    HStack(spacing: 10) {
                        Text(content.selectingEpisodes ? "选集" : (content.feature == nil ? "全部视频" : "更多视频"))
                            .font(.system(size: 19, weight: .semibold))
                            .accessibilityAddTraits(.isHeader)
                        if let episodes = folder.episodes, episodes > 0 {
                            Text("共 \(episodes) 集").font(.system(size: 13)).foregroundStyle(Color.soft)
                        }
                    }
                    LazyVGrid(columns: columns(for: content.tiles.count), spacing: 19) {
                        ForEach(content.tiles, id: \.id) { item in
                            MovieTile(item: item, title: content.title(for: item), preview: previews[item.id]) { choose(item) }
                        }
                    }
                }
                .padding(.horizontal, 36)
                .padding(.top, content.feature == nil ? 19 : 8)
            } else if content.feature == nil {
                Text("这一页没有可播放的视频。")
                    .foregroundStyle(Color.soft).frame(maxWidth: .infinity).padding(.vertical, 50)
            }
            if page.total > VideoLibrary.pageSize {
                let size = VideoLibrary.pageSize
                HStack(spacing: 18) {
                    Button("上一页") { go(page.offset - size) }.disabled(page.offset == 0)
                    Text("\(page.offset / size + 1) / \((page.total - 1) / size + 1)")
                        .monospacedDigit().foregroundStyle(Color.soft)
                    Button("下一页") { go(page.offset + size) }
                        .disabled(page.total - page.offset <= size)
                }.buttonStyle(KeyButton(compact: true))
                    .frame(maxWidth: .infinity).padding(.top, 27)
            }
        }.padding(.bottom, 32)
    }

    private func bannerHeight(solo: Bool) -> CGFloat {
        let height = solo ? viewport.height - 32 : viewport.height * (viewport.height < 440 ? 0.47 : 0.55)
        return max(183, min(viewport.width * 0.48, height, solo ? 600 : 425))
    }
}

private struct MovieArtwork: View {
    let item: CastCore.LibraryItem
    let image: NSImage?

    var body: some View {
        GeometryReader { area in
            if let image {
                Image(nsImage: image).resizable().interpolation(.high).scaledToFill()
                    .frame(width: area.size.width, height: area.size.height)
            } else {
                LinearGradient(colors: [Color(white: 0.19), Color.card], startPoint: .topLeading, endPoint: .bottomTrailing)
                    .overlay {
                        Image(systemName: symbol)
                            .font(.system(size: min(62, area.size.height * 0.29), weight: .light))
                            .foregroundStyle(.white.opacity(0.48))
                    }
            }
        }.clipped().accessibilityHidden(true)
    }

    private var symbol: String {
        if !item.folder { return "film" }
        return item.episodes == nil ? "folder" : "rectangle.stack"
    }
}

private struct FeaturedMovie: View {
    let item: CastCore.LibraryItem
    let preview: MoviePreview?
    let backdrop: NSImage?
    let choose: () -> Void
    @FocusState private var focused: Bool
    @State private var hover = false

    var body: some View {
        GeometryReader { area in
            let compact = area.size.height < 240
            Button(action: choose) {
                ZStack(alignment: .bottomLeading) {
                    Color.base
                    MovieArtwork(item: item, image: backdrop ?? preview?.image)
                        .frame(width: area.size.width * 0.79)
                        .frame(maxWidth: .infinity, alignment: .trailing)
                    LinearGradient(stops: [
                        .init(color: .base, location: 0.21),
                        .init(color: .base.opacity(0.82), location: 0.34),
                        .init(color: .base.opacity(0.28), location: 0.55),
                        .init(color: .clear, location: 0.8)
                    ], startPoint: .leading, endPoint: .trailing)
                    LinearGradient(stops: [
                        .init(color: .base.opacity(0.2), location: 0),
                        .init(color: .clear, location: 0.35),
                        .init(color: .base.opacity(0.18), location: 0.7),
                        .init(color: .base, location: 1)
                    ], startPoint: .top, endPoint: .bottom)
                    VStack(alignment: .leading, spacing: compact ? 10 : 14) {
                        if let badge = item.badge(duration: preview?.duration ?? 0) {
                            HStack(spacing: 8) {
                                Rectangle().fill(Color.actionRed).frame(width: 3, height: 13)
                                Text(verbatim: badge).font(.system(size: 13, weight: .semibold)).monospacedDigit()
                            }.foregroundStyle(.white.opacity(0.85))
                        }
                        Text(verbatim: item.displayTitle)
                            .font(.system(size: compact ? 30 : min(48, area.size.width * 0.041), weight: .bold))
                            .lineLimit(2).truncationMode(.middle).minimumScaleFactor(0.78)
                            .multilineTextAlignment(.leading).shadow(color: .black.opacity(0.5), radius: 8)
                        Label(item.browseAction, systemImage: item.actionIcon)
                            .font(.system(size: 15, weight: .semibold))
                            .padding(.horizontal, 24).frame(height: compact ? 36 : 40)
                            .background(Color.actionRed, in: RoundedRectangle(cornerRadius: 6))
                            .brightness(hover ? 0.08 : 0)
                            .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(.white.opacity(focused ? 1 : 0), lineWidth: 2))
                            .padding(.top, 3)
                    }
                    .frame(width: area.size.width * 0.52, alignment: .leading)
                    .padding(.leading, 36).padding(.bottom, compact ? 23 : 35)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain).focused($focused).onHover { hover = $0 }
            .help(Text(verbatim: item.name))
            .accessibilityLabel(Text(verbatim: item.spokenLabel(preview)))
        }
    }
}

private struct MovieTile: View {
    let item: CastCore.LibraryItem
    let title: String
    let preview: MoviePreview?
    let choose: () -> Void
    @FocusState private var focused: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var hover = false
    private var active: Bool { focused || hover }

    var body: some View {
        Button(action: choose) {
            VStack(alignment: .leading, spacing: 9) {
                Color.card.aspectRatio(16.0 / 9, contentMode: .fit)
                    .overlay {
                        MovieArtwork(item: item, image: preview?.image)
                            .scaleEffect(active && !reduceMotion ? 1.06 : 1)
                        if active {
                            Color.black.opacity(0.26)
                            Image(systemName: item.actionIcon)
                                .font(.system(size: 25, weight: .semibold)).shadow(radius: 5)
                        }
                    }
                    .overlay(alignment: .bottomTrailing) {
                        if let badge = item.badge(duration: preview?.duration ?? 0) {
                            Text(verbatim: badge).monospacedDigit()
                                .font(.system(size: 12, weight: .semibold))
                                .padding(.horizontal, 6).padding(.vertical, 3)
                                .background(.black.opacity(0.76), in: RoundedRectangle(cornerRadius: 4))
                                .padding(8)
                        }
                    }
                    .clipShape(RoundedRectangle(cornerRadius: 6))
                    .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(.white.opacity(active ? 1 : 0), lineWidth: 2))
                Text(verbatim: title).font(.system(size: 14, weight: .medium))
                    .multilineTextAlignment(.leading).lineLimit(2).truncationMode(.middle).padding(.horizontal, 1)
            }.contentShape(Rectangle())
        }
        .buttonStyle(.plain).onHover { hover = $0 }.focused($focused)
        .animation(reduceMotion ? nil : .easeOut(duration: 0.18), value: active)
        .help(Text(verbatim: item.name))
        .accessibilityLabel(Text(verbatim: item.spokenLabel(preview, title: title)))
    }
}

private extension CastCore.LibraryItem {
    var actionIcon: String {
        if !folder { return "play.fill" }
        return (episodes ?? 0) > 0 ? "list.bullet" : "chevron.right"
    }

    @MainActor func spokenLabel(_ preview: MoviePreview?, title: String? = nil) -> String {
        [browseAction, title ?? displayTitle, badge(duration: preview?.duration ?? 0)].compactMap { $0 }.joined(separator: "，")
    }
}
