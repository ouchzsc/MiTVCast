import CastCore
import SwiftUI

/// The original browser remains available for editing subscriptions, local
/// playlists, direct links, and site-specific features.
struct VodCinema: View {
    let model: OnlineLibraryModel
    let output: OnlineOutput
    let back: () -> Void
    @State private var collection = VodCollection()
    @State private var artwork = VodArtwork()
    @State private var managing = false
    @State private var sharing = false
    @State private var settings = false
    @State private var browser: VodBrowser?

    private var sources: [OnlineSource] { model.sources.filter(VodShare.eligible) }
    private var enabled: [OnlineSource] { sources.filter(collection.enabled) }

    var body: some View {
        ZStack {
            if let browser {
                VodCinemaPage(browser: browser, artwork: artwork, collection: collection, output: output,
                              sources: sources, manage: { managing = true }, share: { sharing = true },
                              settings: { settings = true }, back: back)
                    .id(ObjectIdentifier(browser))
                    .disabled(managing || sharing)
                    .accessibilityHidden(managing || sharing)
            }
            if managing {
                OnlineLibraryPage(model: model, output: output, back: { managing = false })
            } else if sharing {
                VodSharePanel(output: output, sources: sources) { sharing = false }
            }
        }
        .background(Color.base.ignoresSafeArea()).foregroundStyle(.white)
        .sheet(isPresented: $settings) { VodArtworkSettings(artwork: artwork) }
        .onChange(of: sources, initial: true) { _, list in collection.reconcile(list) }
        .onChange(of: enabled, initial: true) { _, list in
            browser?.cancel()
            browser = VodBrowser(sources: list)
        }
        .onChange(of: model.sources) { output.share.reloadSources() }
        .onDisappear { browser?.cancel() }
    }
}

struct VodCinemaPage: View {
    @Bindable var browser: VodBrowser
    let artwork: VodArtwork
    let collection: VodCollection
    let output: OnlineOutput
    let sources: [OnlineSource]
    let manage: () -> Void
    let share: () -> Void
    let settings: () -> Void
    let back: () -> Void

    var body: some View {
        ZStack {
            VStack(spacing: 0) {
                navigation
                if browser.sources.isEmpty {
                    ContentUnavailableView("尚未启用片源", systemImage: "film",
                                           description: Text("点右上角的齿轮，选择要在首页显示的来源。"))
                } else {
                    switch browser.tab {
                    case .home: home
                    case .category, .search: VodResults(browser: browser, collection: collection)
                    case .mine: mine
                    }
                }
            }
            .disabled(browser.detail != nil).accessibilityHidden(browser.detail != nil)
            if let item = browser.detail {
                VodDetailPage(item: item, browser: browser, artwork: artwork,
                              collection: collection, output: output)
                    .id(item.id)
            }
        }
        .safeAreaInset(edge: .bottom, spacing: 0) {
            if browser.detail == nil { OnlineCastBar(cast: output.cast) }
        }
        .environment(artwork)
        .onAppear { browser.home() }
    }

    private var navigation: some View {
        HStack(spacing: 14) {
            Button {
                if browser.tab == .home { back() } else { browser.change(.home) }
            } label: { InlineIcon(symbol: "chevron.left", color: .white) }
                .keyboardShortcut(.cancelAction)
                .accessibilityLabel(browser.tab == .home ? "返回选择设备" : "返回影视首页")
            tab("首页", .home)
            ForEach([VodSection.movie, .series, .anime, .variety, .short], id: \.self) { section in
                tab(section.rawValue, .category(section))
            }
            Menu {
                ForEach([VodSection.documentary, .sport], id: \.self) { section in
                    Button(section.rawValue) { browser.change(.category(section)) }
                }
            } label: {
                let active = [VodSection.documentary, .sport].first { browser.tab == .category($0) }
                Text(active?.rawValue ?? "更多").font(.system(size: 14, weight: .medium))
                    .foregroundStyle(active == nil ? Color.soft : .white)
            }
            .menuStyle(.borderlessButton).fixedSize()
            tab("我的", .mine)
            Spacer(minLength: 1)
            Button { browser.change(.search) } label: {
                InlineIcon(symbol: "magnifyingglass", color: browser.tab == .search ? .sea : .white)
            }.keyboardShortcut("f").help("搜索影片").accessibilityLabel("搜索影片")
            Button(action: share) {
                InlineIcon(symbol: output.share.online ? "tv.fill" : "tv",
                           color: output.share.enabled ? .sea : .white)
            }.help("电视选片").accessibilityLabel("电视选片")
            Menu {
                Button("管理来源与片单…", action: manage)
                Button("TMDB 高清图片与资料…", action: settings)
                Button("刷新首页") { browser.change(.home); browser.home(refresh: true) }
                Divider()
                Section("在片库中显示") {
                    ForEach(sources) { source in
                        Toggle(source.name, isOn: Binding(get: { collection.enabled(source) },
                                                         set: { _ in collection.toggle(source) }))
                    }
                }
            } label: { InlineIcon(symbol: "gearshape", color: artwork.warning == nil ? .white : .orange) }
            .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize()
            .help(artwork.warning ?? "来源和影视设置").accessibilityLabel("来源和影视设置")
        }
        .buttonStyle(.plain).lineLimit(1)
        .padding(.horizontal, 28).frame(height: 68)
    }

    private func tab(_ name: String, _ value: VodTab) -> some View {
        let selected = browser.tab == value
        return Button { if !selected { browser.change(value) } } label: {
            Text(name).font(.system(size: 15, weight: selected ? .bold : .medium))
                .foregroundStyle(selected ? Color.white : .soft).frame(height: 38)
                .overlay(alignment: .bottom) {
                    if selected { Capsule().fill(Color.sea).frame(width: 18, height: 3) }
                }.contentShape(Rectangle())
        }.accessibilityAddTraits(selected ? .isSelected : [])
    }

    @ViewBuilder private var home: some View {
        GeometryReader { geo in
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 22) {
                    if let item = browser.featured {
                        VodFeature(item: item, artwork: artwork) {
                            let resume = collection.position(item) != nil
                            Button { browser.show(item, play: item.movie || resume) } label: {
                                Label(resume ? "继续播放" : item.movie ? "播放" : "选集",
                                      systemImage: item.movie || resume ? "play.fill" : "list.bullet")
                            }.buttonStyle(KeyButton(primary: true, compact: true))
                            Button { browser.show(item) } label: {
                                Label("详情", systemImage: "info.circle")
                            }.buttonStyle(KeyButton(compact: true))
                            VodFavoriteButton(item: item, collection: collection)
                        }
                        .frame(height: max(195, min(geo.size.height * 0.44, geo.size.height - 312, 400))).id(item.id)
                    }
                    if !collection.history.isEmpty {
                        VodRow(heading: "继续观看", items: Array(collection.history.prefix(16)),
                               more: { browser.change(.mine) }) { entry in saved(entry) }
                    }
                    ForEach(VodBrowser.shelves, id: \.self) { section in
                        if let titles = browser.rows[section] {
                            VodRow(heading: "近期" + section.rawValue, items: titles,
                                   more: { browser.change(.category(section)) }) { item in
                                VodPoster(item: item, progress: collection.position(item),
                                          highlight: { browser.featured = $0 }) { browser.show(item) }
                            }
                        }
                    }
                    if browser.loadingHome {
                        ProgressView(browser.rows.isEmpty ? "正在读取片库…" : "正在加载更多栏目…")
                            .controlSize(.small).frame(maxWidth: .infinity)
                            .padding(.top, browser.rows.isEmpty ? 100 : 0)
                    } else if browser.rows.isEmpty || !browser.failed.isEmpty {
                        HStack {
                            Text(browser.rows.isEmpty ? "未能读取影视栏目" : "部分栏目或来源未能加载")
                                .foregroundStyle(Color.soft)
                            Button("重试") { browser.home(refresh: true) }
                            Button("管理来源", action: manage)
                        }
                        .buttonStyle(KeyButton(compact: true)).padding(.horizontal, 32)
                    }
                }.padding(.bottom, 30)
            }
        }
    }

    @ViewBuilder private var mine: some View {
        if collection.favorites.isEmpty && collection.history.isEmpty {
            ContentUnavailableView("还没有收藏和观看记录", systemImage: "bookmark",
                                   description: Text("在影片详情页点「收藏」，或在这台 Mac 上开始播放。"))
        } else {
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 26) {
                    if !collection.history.isEmpty {
                        VodRow(heading: "继续观看", items: collection.history) { saved($0) }
                    }
                    if !collection.favorites.isEmpty {
                        VodRow(heading: "我的收藏", items: collection.favorites) { saved($0) }
                    }
                }.padding(.vertical, 20)
            }
        }
    }

    private func saved(_ entry: VodBookmark) -> some View {
        VodSavedPoster(entry: entry, browser: browser)
            .contextMenu {
                Button(entry.progress == nil ? "取消收藏" : "移除观看记录") { collection.forget(entry) }
            }
    }
}

private struct VodSavedPoster: View {
    let entry: VodBookmark
    let browser: VodBrowser
    @State private var loaded: VodTitle?

    var body: some View {
        let variants = entry.variants.filter { record in browser.sources.contains { $0.id == record.sourceID } }
        let item = loaded ?? VodTitle(id: entry.id, title: entry.title, year: entry.year,
                                     section: entry.section, variants: variants)
        VodPoster(item: item, progress: entry.progress, highlight: browser.tab == .home ? { browser.featured = $0 } : nil) {
            browser.show(item, play: entry.progress != nil)
        }
        .task(id: entry.id) {
            guard loaded == nil else { return }
            let result = try? await browser.catalog.resolve(variants)
            if !Task.isCancelled { loaded = result }
        }
    }
}
