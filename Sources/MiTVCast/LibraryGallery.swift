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

    // Keep the season when there may be several. Only shorten a repeated show
    // name and an unambiguous SxxExx token, never alter names passed to playback.
    private static func episodeTitles(in page: LibraryPage, folder: String) -> [String: String] {
        let separators = CharacterSet(charactersIn: " ._-·–—")
        let series = folder.replacingOccurrences(of: #"(?i)[ ._·-]+(s(eason)?[ ._-]*[0-9]+|第[一二三四五六七八九十百0-9]+季)$"#,
                                                 with: "", options: .regularExpression)
        let parts = page.visibleItems.compactMap { item -> (id: String, season: Int, episode: Int, suffix: String)? in
            let title = item.displayTitle
            guard !item.folder, let range = title.range(of: #"(?i)S[0-9]{1,3}E[0-9]{1,4}(?=$|[ ._·–—-])"#,
                                                       options: .regularExpression) else { return nil }
            let prefix = title[..<range.lowerBound].trimmingCharacters(in: separators)
            guard prefix.isEmpty || prefix == series || prefix == folder else { return nil }
            let numbers = title[range].uppercased().dropFirst().split(separator: "E")
            guard numbers.count == 2, let season = Int(numbers[0]), let episode = Int(numbers[1]) else { return nil }
            let suffix = title[range.upperBound...].drop(while: { " ._-·–—".contains($0) })
            return (item.id, season, episode, String(suffix))
        }
        let keepSeason = page.total > page.items.count || Set(parts.map(\.season)).count > 1
        return Dictionary(uniqueKeysWithValues: parts.map { entry in
            let number = keepSeason ? String(format: "S%02dE%02d", entry.season, entry.episode) : "第 \(entry.episode) 集"
            return (entry.id, number + (entry.suffix.isEmpty ? "" : " · " + entry.suffix))
        })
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
                        Text(content.selectingEpisodes ? "选集" : (content.feature == nil ? "共享视频" : "更多视频"))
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
        .accessibilityLabel(Text(verbatim: item.spokenLabel(preview)))
    }
}

private extension CastCore.LibraryItem {
    var actionIcon: String {
        if !folder { return "play.fill" }
        return (episodes ?? 0) > 0 ? "list.bullet" : "chevron.right"
    }

    @MainActor func spokenLabel(_ preview: MoviePreview?) -> String {
        [browseAction, displayTitle, badge(duration: preview?.duration ?? 0)].compactMap { $0 }.joined(separator: "，")
    }
}
