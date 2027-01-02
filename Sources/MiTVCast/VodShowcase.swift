import CastCore
import SwiftUI

extension VodTitle {
    var movie: Bool { section == .movie || section == .documentary }
    var badge: String { [year.map(String.init) ?? "", genre.isEmpty ? section.rawValue : genre, area, remarks]
        .filter { !$0.isEmpty }.joined(separator: "   ·   ") }
}

/// The source usually supplies just a small portrait poster. Keep it at its
/// natural aspect ratio over a soft wash until a real landscape image loads.
struct VodFeature<Actions: View>: View {
    let item: VodTitle
    let artwork: VodArtwork
    @ViewBuilder let actions: () -> Actions
    @State private var extra: VodEnrichment?
    @State private var backdropReady = false
    @State private var posterReady = false

    var body: some View {
        GeometryReader { geo in
            let w = geo.size.width, h = geo.size.height
            let compact = h < 240
            let blurb = item.overview.isEmpty ? extra?.overview ?? "" : item.overview
            ZStack(alignment: .leading) {
                Color.base
                if !backdropReady {
                    VodWash(poster: item.poster)
                }
                if let picture = extra?.backdrop {
                    VodRemoteImage(url: picture, maxPixels: 1920, fit: false, onLoaded: { backdropReady = $0 })
                        .frame(width: w * 0.78, height: h).clipped().frame(width: w, alignment: .trailing)
                }
                LinearGradient(stops: [
                    .init(color: .base, location: 0.22), .init(color: .base.opacity(0.85), location: 0.4),
                    .init(color: .base.opacity(0.08), location: 0.78)
                ], startPoint: .leading, endPoint: .trailing)
                LinearGradient(stops: [
                    .init(color: .base.opacity(0.5), location: 0), .init(color: .clear, location: 0.22),
                    .init(color: .clear, location: 0.68), .init(color: .base, location: 1)
                ], startPoint: .top, endPoint: .bottom)
                if !backdropReady {
                    ZStack {
                        Image(systemName: "film").font(.system(size: 48)).foregroundStyle(.white.opacity(0.16))
                        if !posterReady { VodRemoteImage(url: item.poster, maxPixels: 600, fit: true) }
                        if let url = extra?.poster {
                            VodRemoteImage(url: url, maxPixels: 800, fit: true, onLoaded: { posterReady = $0 })
                        }
                    }
                    .frame(width: w * 0.36, height: h * 0.91).shadow(color: .black.opacity(0.48), radius: 17, y: 5)
                    .frame(width: w * 0.94, alignment: .trailing)
                }
                VStack(alignment: .leading, spacing: compact ? 8 : 12) {
                    VodHeading(title: item.title, logo: extra?.logo, compact: compact, width: w)
                    HStack(spacing: 11) {
                        if let rating = item.rating ?? extra?.rating {
                            Label((item.rating == nil ? "TMDB " : "豆瓣 ") + String(format: "%.1f", rating),
                                  systemImage: "star.fill")
                                .fontWeight(.semibold).foregroundStyle(Color(red: 1, green: 0.8, blue: 0.42))
                        }
                        Text(verbatim: item.badge).lineLimit(1).foregroundStyle(.white.opacity(0.84))
                    }.font(.system(size: compact ? 12 : 13)).monospacedDigit()
                    if !blurb.isEmpty {
                        Text(verbatim: blurb)
                            .font(.system(size: compact ? 13 : 14)).lineSpacing(4).lineLimit(compact ? 2 : 3)
                            .foregroundStyle(.white.opacity(0.78))
                    }
                    HStack(spacing: 9) { actions() }
                        .padding(.top, compact ? 3 : 6)
                }.frame(width: w * 0.52, alignment: .leading).padding(.leading, 32)
            }
            .frame(width: w, height: h).clipped()
        }
        .task(id: artwork.revision) {
            extra = nil
            backdropReady = false
            posterReady = false
            guard artwork.configured, item.section != .sport else { return }
            let data = await artwork.lookup(title: item.title, year: item.year, movie: item.movie)
            if !Task.isCancelled { extra = data }
        }
    }
}

struct VodFavoriteButton: View {
    let item: VodTitle
    let collection: VodCollection
    var body: some View {
        let selected = collection.isFavorite(item)
        Button { collection.toggleFavorite(item) } label: {
            Label(selected ? "已收藏" : "收藏", systemImage: selected ? "checkmark" : "plus")
        }.buttonStyle(KeyButton(compact: true)).help(selected ? "取消收藏" : "加入我的收藏")
    }
}

struct VodPoster: View {
    let item: VodTitle
    let progress: VodBookmark.Progress?
    var highlight: ((VodTitle) -> Void)?
    let open: () -> Void
    @State private var hover = false
    @State private var enhanced = false
    @Environment(VodArtwork.self) private var artwork
    @FocusState private var focused: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    private var active: Bool { hover || focused }

    var body: some View {
        let text = progress?.episode ?? item.remarks
        Button(action: open) {
            VStack(alignment: .leading, spacing: 7) {
                Color.card.aspectRatio(0.69, contentMode: .fit)
                    .overlay {
                        Image(systemName: "film").font(.system(size: 25)).foregroundStyle(.white.opacity(0.18))
                        ZStack {
                            if !enhanced { VodRemoteImage(url: item.poster, maxPixels: 500, fit: false) }
                            VodRemoteImage(url: artwork.poster(for: item), maxPixels: 600, fit: false,
                                           onLoaded: { enhanced = $0 })
                        }.scaleEffect(active && !reduceMotion ? 1.045 : 1)
                    }
                    .overlay(alignment: .bottomTrailing) {
                        if !text.isEmpty {
                            Text(verbatim: text).font(.system(size: 11, weight: .medium))
                                .lineLimit(1).truncationMode(.middle)
                                .padding(.horizontal, 6).padding(.vertical, 3)
                                .background(.black.opacity(0.8), in: RoundedRectangle(cornerRadius: 4)).padding(6)
                        }
                    }
                    .overlay(alignment: .bottom) {
                        if let progress {
                            GeometryReader { geo in
                                Color.white.opacity(0.3)
                                Color.actionRed.frame(width: geo.size.width * progress.elapsed / progress.duration)
                            }.frame(height: 3).padding(.horizontal, 4)
                        }
                    }
                    .clipShape(RoundedRectangle(cornerRadius: 7))
                    .overlay(RoundedRectangle(cornerRadius: 7).strokeBorder(.white.opacity(active ? 1 : 0.1),
                                                                            lineWidth: active ? 2 : 1))
                Text(verbatim: item.title).font(.system(size: 14, weight: .medium)).lineLimit(1)
                Text(verbatim: [item.year.map(String.init), item.genre.isEmpty ? item.section.rawValue : item.genre]
                    .compactMap { $0 }.joined(separator: " · "))
                    .font(.system(size: 12)).foregroundStyle(Color.soft).lineLimit(1)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain).onHover { hover = $0 }.focused($focused)
        .animation(reduceMotion ? nil : .easeOut(duration: 0.16), value: active)
        .help(Text(verbatim: item.title))
        .task(id: active) {
            guard active else { return }
            try? await Task.sleep(for: .milliseconds(260))
            guard !Task.isCancelled else { return }
            if let highlight { highlight(item) }
            else if artwork.configured && item.section != .sport {
                _ = await artwork.lookup(title: item.title, year: item.year, movie: item.movie)
            }
        }
    }
}

/// Trackpads can scroll freely. Arrow buttons also work with a mouse.
struct VodRow<Item: Identifiable, Card: View>: View {
    let heading: String
    let items: [Item]
    var more: (() -> Void)?
    @ViewBuilder let card: (Item) -> Card
    @State private var first: Item.ID?

    var body: some View {
        VStack(alignment: .leading, spacing: 9) {
            HStack(spacing: 6) {
                Text(heading).font(.system(size: 18, weight: .semibold)).accessibilityAddTraits(.isHeader)
                if let more {
                    Button(action: more) {
                        Label("全部", systemImage: "chevron.right").labelStyle(.titleAndIcon)
                            .font(.system(size: 12)).foregroundStyle(Color.soft)
                    }.help("查看全部" + heading)
                }
                Spacer()
                if items.count > 4 {
                    arrow(-1)
                    arrow(1)
                }
            }.frame(height: 26).padding(.horizontal, 32).buttonStyle(.plain)
            ScrollView(.horizontal) {
                LazyHStack(alignment: .top, spacing: 14) {
                    ForEach(items) { item in card(item).frame(width: 135).id(item.id) }
                }.scrollTargetLayout()
            }
            .contentMargins(.horizontal, 32, for: .scrollContent)
            .scrollTargetBehavior(.viewAligned)
            .scrollIndicators(.hidden).scrollPosition(id: $first, anchor: .leading)
            .frame(height: 245)
        }
    }

    private func arrow(_ direction: Int) -> some View {
        Button {
            let index = items.firstIndex(where: { $0.id == first }) ?? 0
            let target = min(items.count - 1, max(0, index + direction * 4))
            withAnimation(.easeOut(duration: 0.24)) { first = items[target].id }
        } label: {
            InlineIcon(symbol: direction < 0 ? "chevron.left" : "chevron.right")
        }.accessibilityLabel(direction < 0 ? "向左浏览" : "向右浏览")
    }
}

private struct VodHeading: View {
    let title: String
    let logo: URL?
    let compact: Bool
    let width: CGFloat
    @State private var ready = false

    var body: some View {
        ZStack(alignment: .leading) {
            if !ready {
                Text(verbatim: title)
                    .font(.system(size: compact ? 28 : min(46, width * 0.04), weight: .bold))
                    .lineLimit(1).minimumScaleFactor(0.64).shadow(radius: 5)
            }
            if let logo {
                VodRemoteImage(url: logo, maxPixels: 550, fit: true, onLoaded: { ready = $0 })
                    .frame(width: ready ? min(width * 0.3, 270) : 0, height: ready ? (compact ? 42 : 56) : 0)
            }
        }.accessibilityElement(children: .ignore).accessibilityLabel(Text(verbatim: title))
    }
}

private struct VodWash: View {
    let poster: URL?
    @State private var tint = Color.card

    var body: some View {
        RadialGradient(colors: [tint, tint.opacity(0.45), Color.base],
                       center: UnitPoint(x: 0.77, y: 0.44), startRadius: 25, endRadius: 460)
            .task(id: poster) {
                guard let poster, let image = await VodArtworkImages.shared.image(poster, maxPixels: 32),
                      !Task.isCancelled else { return }
                // Sample the poster in sRGB instead of stretching a thumbnail
                // across the window when the provider has no backdrop.
                guard let space = CGColorSpace(name: CGColorSpace.sRGB),
                      let context = CGContext(data: nil, width: 1, height: 1, bitsPerComponent: 8, bytesPerRow: 4,
                                              space: space, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)
                else { return }
                context.interpolationQuality = .high
                context.draw(image, in: CGRect(x: 0, y: 0, width: 1, height: 1))
                guard let bytes = context.data?.assumingMemoryBound(to: UInt8.self) else { return }
                let scale = 0.62 / Double(max(64, bytes[0], bytes[1], bytes[2]))
                tint = Color(red: Double(bytes[0]) * scale, green: Double(bytes[1]) * scale,
                             blue: Double(bytes[2]) * scale)
            }
    }
}
