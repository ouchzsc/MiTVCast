import CastCore
import SwiftUI
import UniformTypeIdentifiers

struct OnlineLibrary: View {
    let kind: OnlineKind
    let output: OnlineOutput
    let back: () -> Void
    @State private var model: OnlineLibraryModel?

    var body: some View {
        ZStack {
            if let model {
                if kind == .vod, model.sources.contains(where: VodShare.eligible) {
                    VodCinema(model: model, output: output, back: back)
                } else {
                    OnlineLibraryPage(model: model, output: output, back: back)
                }
            } else { ProgressView() }
        }
        .onAppear {
            if model == nil { model = OnlineLibraryModel(kind: kind) }
        }
    }
}

struct OnlineLibraryPage: View {
    private struct Editor: Identifiable {
        var source: OnlineSource?
        let id = UUID()
    }

    @Bindable var model: OnlineLibraryModel
    let output: OnlineOutput
    let back: () -> Void
    @State private var editor: Editor?
    @State private var removal: OnlineSource?
    @State private var problem: String?
    @State private var importing = false
    @State private var replace: OnlineSource?
    @State private var choice: OnlineSelection?
    @State private var shareOpen = false

    private var live: Bool { model.kind == .live }
    private var title: String { live ? "电视直播" : "在线影视" }
    private var remoteSearch: Bool { model.remoteSearch }
    private var canGoUp: Bool { !model.parents.isEmpty }
    private var switchChannel: ((Int) -> Void)? {
        guard live, model.visibleItems.count > 1 else { return nil }
        return { direction in model.switchChannel(direction) }
    }

    var body: some View {
        ZStack {
            if let item = model.playing, let url = item.url {
                OnlinePlayer(url: url, title: item.title, source: model.screen.title,
                             live: live, back: { model.playing = nil },
                             switchChannel: switchChannel)
            } else {
                VStack(spacing: 0) {
                    header
                    if model.storageError {
                        message(OnlineError.storage, retry: false)
                    } else if model.sources.isEmpty {
                        welcome
                    } else {
                        HStack(spacing: 0) {
                            sidebar
                            Rectangle().fill(Color.edge).frame(width: 1)
                            catalog
                        }
                    }
                }
                .padding(.horizontal, 32).padding(.bottom, 22)
                .background(Color.base.ignoresSafeArea())
                .foregroundStyle(.white)
                .safeAreaInset(edge: .bottom, spacing: 0) { OnlineCastBar(cast: output.cast) }
                .disabled(model.importing || choice != nil || shareOpen)
                .accessibilityHidden(choice != nil || shareOpen)
                .overlay {
                    if let choice {
                        OnlineCastPicker(choice: choice, output: output,
                                         send: { cast(choice.item, to: $0) }, close: { self.choice = nil })
                    } else if shareOpen {
                        VodSharePanel(output: output, sources: model.sources.filter(VodShare.eligible)) {
                            shareOpen = false
                        }
                    }
                }
                .fileImporter(isPresented: $importing,
                              allowedContentTypes: ["m3u", "m3u8"].compactMap { UTType(filenameExtension: $0) }) { result in
                    let original = replace
                    Task {
                        do { try await model.importPlaylist(result.get(), replacing: original) }
                        catch OnlineError.duplicate { problem = "已导入过这份片单。" }
                        catch let error as OnlineError { problem = error.localizedDescription }
                        catch { problem = "无法打开文件，请选择 UTF-8 编码的 M3U 片单。" }
                    }
                }
                .sheet(item: $editor) { editing in
                    OnlineSourceEditor(model: model, original: editing.source)
                }
                .alert("移除来源？", isPresented: Binding(get: { removal != nil }, set: { if !$0 { removal = nil } }),
                       presenting: removal) { source in
                    Button("取消", role: .cancel) {}
                    Button("移除", role: .destructive) {
                        do { try model.remove(source) } catch { problem = OnlineError.storage.localizedDescription }
                    }
                } message: { source in
                    Text(verbatim: source.isLocal ? "移除「\(source.name)」的本机副本，原文件会保留。" :
                                                  "从这台 Mac 移除「\(source.name)」及其订阅地址。")
                }
                .alert("操作未完成", isPresented: Binding(get: { problem != nil }, set: { if !$0 { problem = nil } })) {
                    Button("好") { problem = nil }
                } message: { Text(problem ?? "") }
            }
        }
        .onAppear { model.open() }
        .onChange(of: model.sources) { if !live { output.share.reloadSources() } }
        .onDisappear { model.cancel() }
    }

    private func cast(_ item: OnlineItem, to target: OnlineTarget) {
        choice = nil
        guard let selection = model.selection(for: item), output.notice == nil else {
            problem = output.notice ?? "节目列表已变化，请重新选择。"
            return
        }
        output.cast.start(selection, to: target, available: output.targets)
    }

    private var header: some View {
        HStack(spacing: 12) {
            Button { if canGoUp { model.back() } else { back() } } label: {
                InlineIcon(symbol: "chevron.left", color: .white)
            }
            .buttonStyle(.plain).keyboardShortcut(.cancelAction)
            .accessibilityLabel(canGoUp ? "上一级" : "返回选择设备")
            Text(title).font(.system(size: 23, weight: .bold))
            Spacer()
            if !live && (output.share.enabled || model.sources.contains(where: VodShare.eligible)) {
                Button { shareOpen = true } label: {
                    Label(output.share.online ? "电视选片已连接" : output.share.enabled ? "电视选片待连接" : "电视选片",
                          systemImage: "tv")
                }
                .buttonStyle(KeyButton(compact: true))
                .help(output.share.enabled ? output.share.status : "让电视通过这台 Mac 读取点播目录")
            }
            if !model.sources.isEmpty {
                importButton
                Button { editor = Editor() } label: { Label("添加来源", systemImage: "plus") }
                    .buttonStyle(KeyButton(primary: true, compact: true))
            }
        }
        .frame(height: 82)
    }

    private var importButton: some View {
        Button { replace = nil; importing = true } label: {
            Label(model.importing ? "正在导入…" : "导入 M3U", systemImage: "square.and.arrow.down")
        }
        .buttonStyle(KeyButton(compact: true))
        .help("将含公网 HTTPS 直链的片单复制到本机，原文件可以移走")
    }

    private var welcome: some View {
        VStack(spacing: 0) {
            HomeArtwork.image(model.kind.rawValue, fallback: live ? "tv" : "film")
                .resizable().scaledToFit().frame(width: 184, height: 115).accessibilityHidden(true)
            Text(live ? "添加第一个频道" : "添加第一部影片")
                .font(.system(size: 23, weight: .semibold)).padding(.top, 20)
            Text(live ? "添加 M3U 频道列表，也可以直接播放 M3U8 直播。" :
                        "添加 MP4、M3U8、M3U 片单或 TVBox 纯数据接口。")
                .font(.system(size: 14)).foregroundStyle(Color.soft).padding(.top, 10)
            HStack(spacing: 12) {
                importButton
                Button { editor = Editor() } label: { Label("添加来源", systemImage: "plus") }
                    .buttonStyle(KeyButton(primary: true, compact: true))
            }.padding(.top, 25)
        }
        .multilineTextAlignment(.center)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .padding(.bottom, 35)
    }

    private var sidebar: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("我的来源").font(.system(size: 13, weight: .medium)).foregroundStyle(Color.soft)
            ScrollView {
                VStack(spacing: 5) {
                    ForEach(model.sources) { source in
                        let active = model.selected == source
                        Button { model.select(source) } label: {
                            HStack(spacing: 10) {
                                Image(systemName: source.isLocal ? "list.bullet.rectangle" : live ? "antenna.radiowaves.left.and.right" : "film")
                                    .foregroundStyle(active ? Color.sea : Color.soft)
                                Text(verbatim: source.name).lineLimit(1).truncationMode(.middle)
                                Spacer(minLength: 0)
                            }
                            .padding(.horizontal, 12).frame(height: 43)
                            .background(active ? Color.card : .clear, in: RoundedRectangle(cornerRadius: 9))
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .accessibilityAddTraits(active ? .isSelected : [])
                    }
                }
            }
            Text("订阅地址保存在本机").font(.caption).foregroundStyle(Color.soft)
        }
        .padding(.trailing, 15).padding(.vertical, 9).frame(width: 176)
    }

    private var catalog: some View {
        VStack(alignment: .leading, spacing: 15) {
            HStack(spacing: 7) {
                Text(verbatim: model.screen.title).font(.system(size: 19, weight: .semibold)).lineLimit(1)
                Spacer(minLength: 4)
                if let source = model.selected {
                    if model.checkingTotal > 0 {
                        Text("检测中 \(model.screen.checkedCount)/\(model.checkingTotal)")
                            .monospacedDigit().font(.caption).foregroundStyle(Color.soft)
                    }
                    Button(action: model.reload) { InlineIcon(symbol: "arrow.clockwise") }
                        .help("刷新列表并检查当前页的直链").accessibilityLabel("刷新当前列表").disabled(model.loading)
                    Menu {
                        if source.isLocal {
                            Button("替换片单…") { replace = source; importing = true }
                        } else {
                            Button("更新来源") { model.select(source, refreshing: true) }
                            Button("编辑来源…") { editor = Editor(source: source) }
                        }
                        Divider()
                        Button("移除来源…", role: .destructive) { removal = source }
                    } label: { InlineIcon(symbol: "ellipsis") }
                        .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().accessibilityLabel("管理来源")
                }
            }
            .buttonStyle(.plain)
            if model.screen.page.items.count > 1 || remoteSearch || !model.screen.page.sites.isEmpty {
                filters
            }
            if model.screen.checkedCount > 0 &&
                (model.checkingTotal == 0 || !model.screen.unavailable.isEmpty || model.screen.uncheckedCount > 0) {
                checkSummary
            }
            if model.loading {
                ProgressView("正在读取…").controlSize(.small).frame(maxWidth: .infinity, maxHeight: .infinity)
            } else if let error = model.failure {
                message(error, retry: true)
            } else {
                results
            }
            if remoteSearch && model.screen.page.pages > 1 {
                HStack(spacing: 15) {
                    pageButton("上一页", delta: -1)
                    Text("\(model.screen.number) / \(model.screen.page.pages)").monospacedDigit()
                    pageButton("下一页", delta: 1)
                }
                .frame(maxWidth: .infinity)
            }
        }
        .padding(.leading, 24).padding(.top, 5).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    private var checkSummary: some View {
        let hidden = model.screen.unavailableCount
        let showing = model.screen.showsUnavailable
        return HStack(spacing: 10) {
            if hidden > 0 {
                Text(showing ? "含 \(hidden) 项失效内容" : "已隐藏 \(hidden) 项失效内容")
                Button(showing ? "重新隐藏" : "查看") { model.screen.showsUnavailable.toggle() }
                    .buttonStyle(.plain).foregroundStyle(Color.sea)
            } else if model.checkingTotal == 0 {
                Text("已检查 \(model.screen.checkedCount) 个地址")
            }
            if model.screen.uncheckedCount > 0 {
                Text("\(model.screen.uncheckedCount) 个地址暂时无法确认，已保留")
            }
        }.font(.caption).foregroundStyle(Color.soft)
    }

    private func pageButton(_ title: String, delta: Int) -> some View {
        let number = model.screen.number + delta
        return Button(title) { model.search(model.screen.query, page: number) }
            .buttonStyle(KeyButton(compact: true)).disabled(!(1...model.screen.page.pages).contains(number))
    }

    private var filters: some View {
        HStack(spacing: 10) {
            HStack(spacing: 9) {
                Image(systemName: "magnifyingglass").foregroundStyle(Color.soft)
                TextField(remoteSearch ? "输入片名，按回车搜索" : (live ? "搜索频道" : "搜索当前列表"), text: $model.screen.filter)
                    .textFieldStyle(.plain)
                    .onSubmit { if remoteSearch { model.search(model.screen.filter) } }
                if !model.screen.filter.isEmpty || !model.screen.query.isEmpty {
                    Button {
                        model.screen.filter = ""
                        if remoteSearch { model.search("") }
                    } label: { Image(systemName: "xmark.circle.fill") }
                        .buttonStyle(.plain).foregroundStyle(Color.soft).accessibilityLabel("清除搜索")
                }
            }
            .padding(.horizontal, 12).frame(height: 36).background(Color.card, in: RoundedRectangle(cornerRadius: 8))
            let groups = Set(model.screen.page.items.map(\.group).filter { !$0.isEmpty }).sorted()
            if !groups.isEmpty {
                Picker("分组", selection: $model.screen.group) {
                    Text("全部分组").tag("")
                    ForEach(groups, id: \.self) { group in Text(verbatim: group).tag(group) }
                }.labelsHidden().frame(width: 138)
            }
        }
    }

    @ViewBuilder private var results: some View {
        let term = remoteSearch ? "" : model.screen.filter.trimmingCharacters(in: .whitespacesAndNewlines)
        let items = model.visibleItems
        let sites = model.screen.page.sites.filter { term.isEmpty || $0.name.localizedCaseInsensitiveContains(term) }
        if sites.isEmpty && items.isEmpty {
            let allHidden = !model.screen.showsUnavailable && model.screen.unavailableCount > 0 &&
                model.screen.unavailableCount == model.screen.page.items.count
            Text(allHidden ? "当前列表已全部隐藏，可查看失效项或刷新重试。" : "没有匹配的结果")
                .foregroundStyle(Color.soft).frame(maxWidth: .infinity, maxHeight: .infinity)
        } else {
            ScrollView {
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 205), spacing: 12)], spacing: 12) {
                    ForEach(sites) { site in
                        OnlineCard(name: site.name, subtitle: "浏览片库", icon: "square.grid.2x2", opens: true) { model.enter(site) }
                    }
                    ForEach(items) { item in
                        let failed = model.screen.isUnavailable(item)
                        let subtitle = item.group.isEmpty ? (item.url == nil ? "选择剧集" : live ? "直播" : "在本机播放") : item.group
                        OnlineCard(name: item.title, subtitle: failed ? "已失效 · 点击重试" : subtitle,
                                   icon: failed ? "exclamationmark.triangle" : live ? "waveform" : "play.fill",
                                   opens: item.url == nil,
                                   cast: item.url == nil ? nil : { choice = model.selection(for: item) },
                                   casting: output.cast.pending != nil || output.cast.sending) { model.choose(item) }
                    }
                }.padding(.trailing, 4).padding(.bottom, 10)
            }
            .id("\(model.selected?.id.uuidString ?? "")-\(model.parents.count)-\(model.screen.number)-\(model.screen.group)")
        }
    }

    private func message(_ error: OnlineError, retry: Bool) -> some View {
        VStack(spacing: 16) {
            Image(systemName: "exclamationmark.circle").font(.largeTitle).foregroundStyle(Color.soft)
            Text(error.localizedDescription).multilineTextAlignment(.center).frame(maxWidth: 340)
            if retry { Button("重试", action: model.reload).buttonStyle(KeyButton(primary: true, compact: true)) }
        }.frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

private struct OnlineCard: View {
    let name: String
    let subtitle: String
    let icon: String
    let opens: Bool
    var cast: (() -> Void)? = nil
    var casting = false
    let choose: () -> Void
    @State private var hovered = false

    var body: some View {
        HStack(spacing: 0) {
            Button(action: choose) {
                HStack(spacing: 10) {
                    Image(systemName: icon).font(.system(size: 14)).frame(width: 34, height: 34)
                        .background(hovered ? Color.actionRed : Color.white.opacity(0.09), in: Circle())
                    VStack(alignment: .leading, spacing: 6) {
                        Text(verbatim: name).font(.system(size: 15, weight: .semibold))
                        Text(verbatim: subtitle).font(.caption).foregroundStyle(Color.soft)
                    }.lineLimit(1)
                    Spacer(minLength: 0)
                    if opens { Image(systemName: "chevron.right").foregroundStyle(Color.soft) }
                }
                .padding(.leading, 13).padding(.trailing, opens ? 14 : 6).frame(height: 76)
                .contentShape(Rectangle())
            }
            .onHover { hovered = $0 }.help(Text(verbatim: opens ? name : "在本机播放 · \(name)"))
            if let cast {
                Button(action: cast) {
                    VStack(spacing: 4) {
                        Image(systemName: "airplayvideo").font(.system(size: 15))
                        Text("投电视").font(.system(size: 11))
                    }
                    .frame(width: 51, height: 52)
                    .background(Color.white.opacity(0.065), in: RoundedRectangle(cornerRadius: 8))
                    .contentShape(Rectangle())
                }
                .disabled(casting).accessibilityLabel(Text(verbatim: "投电视 · \(name)"))
                .help("选择一台电视播放").padding(.trailing, 10)
            }
        }
        .buttonStyle(.plain)
        .background(Color.card, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(hovered ? Color.sea : Color.edge).allowsHitTesting(false))
    }
}

private struct OnlineSourceEditor: View {
    let model: OnlineLibraryModel
    let original: OnlineSource?
    @State private var name = ""
    @State private var address = ""
    @State private var error: String?
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(original == nil ? "添加来源" : "编辑来源").font(.title2.bold())
            Text(model.kind == .live ? "使用 HTTPS 的 M3U 频道列表或 M3U8 直播地址。" :
                 "使用 HTTPS 的 MP4、M3U8、M3U 片单或 TVBox Type 1 JSON 地址。")
                .foregroundStyle(Color.soft).fixedSize(horizontal: false, vertical: true)
            TextField("来源名称（可选）", text: $name)
            TextField("https://", text: $address)
                .autocorrectionDisabled().accessibilityLabel("来源地址")
            Text("请使用有权观看的来源。地址仅保存在本机，订阅中的插件不会运行。")
                .font(.caption).foregroundStyle(Color.soft).fixedSize(horizontal: false, vertical: true)
            if let error { Text(error).foregroundStyle(Color.sea) }
            HStack {
                Spacer()
                Button("取消") { dismiss() }.buttonStyle(KeyButton(compact: true)).keyboardShortcut(.cancelAction)
                Button(original == nil ? "添加" : "保存") {
                    do {
                        try model.save(id: original?.id, name: name, address: address)
                        dismiss()
                    } catch { self.error = error.localizedDescription }
                }
                .buttonStyle(KeyButton(primary: true, compact: true)).keyboardShortcut(.defaultAction)
                .disabled(address.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
        .controlSize(.large).textFieldStyle(.roundedBorder)
        .padding(28).frame(width: 475).background(Color.base)
        .onAppear {
            name = original?.name ?? ""
            address = original?.url.absoluteString ?? ""
        }
    }
}
