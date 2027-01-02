import CastCore
import SwiftUI

struct VodDetailPage: View {
    let item: VodTitle
    let browser: VodBrowser
    let artwork: VodArtwork
    let collection: VodCollection
    let output: OnlineOutput

    @State private var details: VodDetails?
    @State private var retry = 0
    @State private var playing: OnlineItem?
    @State private var choice: OnlineSelection?
    @State private var problem: String?
    @State private var page = 0
    private let pageSize = 40

    private var title: VodTitle { details?.item ?? item }
    private var progress: VodBookmark.Progress? { collection.position(title) }
    private var line: VodLine? { details?.line }
    private var episodes: [OnlineItem] { line?.episodes ?? [] }
    private var next: OnlineItem? {
        if let progress, line?.id.variant == progress.variant,
           let match = episodes.first(where: { $0.title == progress.episode }) { return match }
        return episodes.first
    }

    var body: some View {
        ZStack {
            Color.base.ignoresSafeArea()
            content
                .safeAreaInset(edge: .bottom, spacing: 0) { OnlineCastBar(cast: output.cast) }
                .disabled(playing != nil || choice != nil)
                .accessibilityHidden(playing != nil || choice != nil)
            if let choice {
                OnlineCastPicker(choice: choice, output: output,
                                 send: { send(choice, to: $0) }, close: { self.choice = nil })
            }
            if let playing, let url = playing.url, let line {
                let record = title
                OnlinePlayer(url: url, title: playing.castTitle(kind: .vod, series: record.title),
                             source: line.name, live: false, back: { self.playing = nil },
                             startSeconds: line.resume(progress, episode: playing)) { elapsed, duration in
                    collection.update(record, variant: line.id.variant, episode: playing.title,
                                      elapsed: elapsed, duration: duration)
                }
            }
        }
        .task(id: retry) {
            let state = VodDetails(item)
            details = state
            let resume = progress
            await state.load(sources: browser.sources, progress: resume,
                             enrich: { await browser.catalog.alternatives(for: $0) })
            guard !Task.isCancelled else { return }
            if let next, let index = episodes.firstIndex(of: next) {
                page = index / pageSize
                if browser.autoplay && (resume == nil || line?.resume(resume, episode: next) != 0) {
                    playing = next
                }
            }
            browser.autoplay = false
        }
        .alert("无法投放", isPresented: Binding(get: { problem != nil }, set: { if !$0 { problem = nil } })) {
            Button("好") { problem = nil }
        } message: { Text(problem ?? "") }
    }

    private var content: some View {
        GeometryReader { geo in
            VStack(spacing: 0) {
                HStack {
                    Button { browser.detail = nil } label: {
                        Label("返回", systemImage: "chevron.left").fontWeight(.medium)
                    }.buttonStyle(.plain).keyboardShortcut(.cancelAction)
                    Spacer()
                    if let progress, let next, line?.resume(progress, episode: next) != 0 {
                        Text(verbatim: "上次看到 " + progress.episode + " · " + Self.time(progress.elapsed))
                            .font(.callout).foregroundStyle(Color.soft).lineLimit(1)
                    }
                }.padding(.horizontal, 32).frame(height: 58)
                ScrollView {
                    VStack(alignment: .leading, spacing: 20) {
                        VodFeature(item: title, artwork: artwork) {
                            let resume = next.map { line?.resume(progress, episode: $0) ?? 0 } ?? 0
                            Button { playing = next } label: {
                                Label(resume > 0 ? "继续播放" : "播放", systemImage: "play.fill")
                            }.buttonStyle(KeyButton(primary: true, compact: true)).disabled(next == nil)
                            if let next { castButton(next) }
                            VodFavoriteButton(item: title, collection: collection)
                        }.frame(height: min(385, max(218, geo.size.height * 0.45)))
                        VStack(alignment: .leading, spacing: 16) {
                            playbackOptions
                            info
                        }.padding(.horizontal, 32)
                    }.padding(.bottom, 28)
                }
            }
        }
    }

    @ViewBuilder private var playbackOptions: some View {
        if details?.loading != false {
            ProgressView("正在读取播放线路…").controlSize(.small)
        } else if let details, let line {
            HStack(spacing: 12) {
                Text(episodes.count > 1 ? "选集" : "播放线路").font(.system(size: 18, weight: .semibold))
                if episodes.count > 1 { Text("共 \(episodes.count) 集").foregroundStyle(Color.soft) }
                Spacer()
                if episodes.count > pageSize {
                    Picker("集数", selection: $page) {
                        ForEach(0..<((episodes.count + pageSize - 1) / pageSize), id: \.self) { index in
                            Text("\(index * pageSize + 1) – \(min((index + 1) * pageSize, episodes.count))").tag(index)
                        }
                    }.labelsHidden().frame(width: 122)
                }
                Menu {
                    ForEach(Array(details.lines.enumerated()), id: \.element.id) { i, option in
                        Button {
                            details.selection = option.id
                            page = 0
                        } label: {
                            let label = "\(i + 1) · " + option.name
                            if option.id == line.id { Label(label, systemImage: "checkmark") }
                            else { Text(verbatim: label) }
                        }
                    }
                } label: { Text(verbatim: line.name).lineLimit(1) }
                .frame(maxWidth: 198).accessibilityLabel("切换播放线路")
                Button { page = 0; retry += 1 } label: { InlineIcon(symbol: "arrow.clockwise") }
                    .buttonStyle(.plain).help("重新获取播放地址")
            }
            if details.failed > 0 { Text("部分线路暂时不可用").font(.callout).foregroundStyle(Color.soft) }
            if episodes.count > 1 {
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 153), spacing: 10)], spacing: 10) {
                    ForEach(Array(episodes.dropFirst(page * pageSize).prefix(pageSize))) { episode in
                        episodeButton(episode, line: line)
                    }
                }
            }
        } else {
            HStack {
                Text("暂时找不到可用的播放地址。").foregroundStyle(Color.soft)
                Button("重试") { retry += 1 }.buttonStyle(KeyButton(compact: true))
            }
        }
    }

    private func episodeButton(_ episode: OnlineItem, line: VodLine) -> some View {
        let saved = line.resume(progress, episode: episode) > 0
        return HStack(spacing: 0) {
            Button { playing = episode } label: {
                HStack(spacing: 7) {
                    Image(systemName: saved ? "play.circle.fill" : "play.fill").font(.caption)
                        .foregroundStyle(saved ? Color.sea : .soft)
                    Text(verbatim: episode.title).lineLimit(1).font(.system(size: 13, weight: .medium))
                    Spacer(minLength: 2)
                }.padding(.leading, 12).frame(height: 42).contentShape(Rectangle())
            }.help(Text(verbatim: episode.title))
            Button { choose(episode) } label: { InlineIcon(symbol: "airplayvideo") }
                .disabled(output.cast.sending || output.cast.pending != nil).help("投电视")
                .accessibilityLabel(Text(verbatim: "投电视 · " + episode.title)).padding(.trailing, 5)
        }
        .buttonStyle(.plain).background(Color.card, in: RoundedRectangle(cornerRadius: 7))
        .overlay(RoundedRectangle(cornerRadius: 7).stroke(saved ? Color.sea : .edge).allowsHitTesting(false))
    }

    private func castButton(_ episode: OnlineItem) -> some View {
        Button { choose(episode) } label: { Label("投电视", systemImage: "airplayvideo") }
            .buttonStyle(KeyButton(compact: true)).disabled(output.cast.sending || output.cast.pending != nil)
    }

    private func choose(_ episode: OnlineItem) {
        choice = OnlineSelection(item: episode, kind: .vod, series: title.title)
    }

    private func send(_ selected: OnlineSelection, to target: OnlineTarget) {
        choice = nil
        guard episodes.contains(selected.item), output.notice == nil else {
            problem = output.notice ?? "节目列表已变化，请重新选择。"
            return
        }
        output.cast.start(selected, to: target, available: output.targets)
    }

    private var info: some View {
        VStack(alignment: .leading, spacing: 10) {
            if !title.director.isEmpty { Text(verbatim: "导演   " + title.director) }
            if !title.actors.isEmpty { Text(verbatim: "主演   " + title.actors) }
            if !title.overview.isEmpty { Text(verbatim: title.overview).lineSpacing(5) }
        }
        .font(.system(size: 14)).foregroundStyle(Color.soft).textSelection(.enabled)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private static func time(_ seconds: Double) -> String {
        String(format: "%d:%02d", Int(seconds) / 60, Int(seconds) % 60)
    }
}
