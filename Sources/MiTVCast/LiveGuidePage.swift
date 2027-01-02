import SwiftUI
import WebKit

struct LiveGuidePage: View {
    let output: OnlineOutput
    let back: () -> Void
    let subscriptions: () -> Void
    @State private var programs: [String: LiveProgram] = [:]
    @State private var previews: [LivePreview] = []
    @State private var reading = true
    @State private var failed = false
    @State private var previewFailed = false
    @State private var readingPreviews = true
    @State private var revision = 0
    @State private var selected: LiveChannel?

    private var channels: [LiveChannel] {
        OfficialLive.channels.filter { programs[$0.id] != nil }
    }

    private var games: [LiveChannel] {
        channels.filter { ["cctv5", "cctv5plus", "cctv16"].contains($0.id) &&
            OfficialLive.isNBAGame(programs[$0.id]?.title ?? "") }
    }

    var body: some View {
        Group {
            if let selected {
                LivePlayerPage(channel: selected, close: { self.selected = nil })
            } else {
                VStack(spacing: 0) {
                    HStack(spacing: 12) {
                        Button(action: back) { InlineIcon(symbol: "chevron.left", color: .white) }
                            .buttonStyle(.plain).keyboardShortcut(.cancelAction).accessibilityLabel("返回选择设备")
                        Text("电视直播").font(.system(size: 23, weight: .bold))
                        Spacer()
                        if reading { ProgressView().controlSize(.small) }
                        Button { revision += 1 } label: { InlineIcon(symbol: "arrow.clockwise") }
                            .buttonStyle(.plain).accessibilityLabel("刷新节目单").disabled(reading)
                        Button(action: subscriptions) { Label("我的订阅", systemImage: "list.bullet.rectangle") }
                            .buttonStyle(KeyButton(compact: true))
                    }.frame(height: 80)
                    ScrollView {
                        VStack(alignment: .leading, spacing: 14) {
                            nba
                            HStack {
                                Text("CCTV 频道").font(.system(size: 18, weight: .semibold))
                                Spacer()
                                Text("央视网  ·  \(channels.count) 个频道").font(.callout).foregroundStyle(Color.soft)
                            }.padding(.top, 6)
                            if channels.isEmpty {
                                Text(reading ? "正在读取央视节目单…" : failed ?
                                     "暂时无法读取央视节目单，请检查网络后刷新。" : "暂无标明免会员的频道，请稍后刷新。")
                                    .foregroundStyle(Color.soft).padding(.vertical, 26)
                                    .frame(maxWidth: .infinity)
                            } else {
                                LazyVGrid(columns: [GridItem(.adaptive(minimum: 240), spacing: 12)], spacing: 12) {
                                    ForEach(channels) { channel in
                                        LiveTile(channel: channel, program: programs[channel.id]?.title ?? "",
                                                 watch: { watch(channel) })
                                    }
                                }
                            }
                        }.padding(.bottom, 24).padding(.horizontal, 2)
                    }
                }
                .padding(.horizontal, 32)
                .safeAreaInset(edge: .bottom, spacing: 0) { OnlineCastBar(cast: output.cast) }
            }
        }
        .background(Color.base.ignoresSafeArea())
        .foregroundStyle(.white)
        .task(id: revision) { await updatePrograms() }
        .task(id: revision) { await updatePreviews() }
    }

    @ViewBuilder private var nba: some View {
        HStack(spacing: 8) {
            Image(systemName: "basketball.fill").foregroundStyle(Color.sea)
            Text("NBA 转播").font(.system(size: 18, weight: .semibold))
            Spacer()
            Text("央视体育  ·  北京时间").font(.callout).foregroundStyle(Color.soft)
        }
        ForEach(games) { channel in
            LiveTile(channel: channel, program: OfficialLive.matchup(programs[channel.id]?.title ?? ""),
                     watch: { watch(channel) })
        }
        if !previews.isEmpty {
            VStack(spacing: 10) {
                ForEach(previews) { game in
                    HStack(spacing: 14) {
                        Text("预告").foregroundStyle(Color.soft)
                        Text(Self.time.string(from: game.start)).monospacedDigit()
                        Text(verbatim: OfficialLive.matchup(game.title)).lineLimit(1).truncationMode(.middle)
                        Spacer()
                        Text(verbatim: game.channel.title).foregroundStyle(Color.soft)
                    }.font(.system(size: 14, weight: .medium)).help(Text(verbatim: game.title))
                }
            }
            .padding(16).background(Color.card, in: RoundedRectangle(cornerRadius: 12))
        } else if games.isEmpty {
            Text(readingPreviews ? "正在读取转播预告…" : previewFailed ? "暂时无法读取转播预告" : "今明两天暂无已排定的 NBA 转播")
                .foregroundStyle(Color.soft)
        }
    }

    private static let time: DateFormatter = {
        let format = DateFormatter()
        format.locale = Locale(identifier: "zh_CN")
        format.timeZone = TimeZone(identifier: "Asia/Shanghai")
        format.dateFormat = "M 月 d 日 HH:mm"
        return format
    }()

    private func watch(_ channel: LiveChannel) {
        guard let show = programs[channel.id], show.end > Date() else { revision += 1; return }
        selected = channel
    }

    private func updatePrograms() async {
        while !Task.isCancelled {
            reading = true
            let started = Date()
            programs = programs.filter { $0.value.end > started }
            if let selected, programs[selected.id] == nil { self.selected = nil }
            let result = try? await OfficialLive.programs()
            guard !Task.isCancelled else { return }
            reading = false
            failed = result == nil
            let now = Date()
            programs = (result ?? programs).filter { $0.value.end > now }
            if let selected, programs[selected.id] == nil { self.selected = nil }
            let next = programs.values.map(\.end).min()?.timeIntervalSince(now) ?? 60
            try? await Task.sleep(for: .seconds(min(60, max(2, next + 0.1))))
        }
    }

    private func updatePreviews() async {
        while !Task.isCancelled {
            readingPreviews = true
            let result = try? await OfficialLive.previews()
            guard !Task.isCancelled else { return }
            readingPreviews = false
            previews = result ?? []
            previewFailed = result == nil
            let next = previews.first?.start.timeIntervalSinceNow ?? (previewFailed ? 60 : 900)
            try? await Task.sleep(for: .seconds(min(900, max(2, next + 0.1))))
        }
    }
}

private struct LiveTile: View {
    let channel: LiveChannel
    let program: String
    let watch: () -> Void
    @State private var hover = false

    var body: some View {
        Button(action: watch) {
            HStack(spacing: 12) {
                VStack(alignment: .leading, spacing: 7) {
                    Text(verbatim: channel.title).font(.system(size: 16, weight: .semibold))
                    Text(verbatim: program).font(.system(size: 13)).foregroundStyle(Color.soft)
                }.lineLimit(1)
                Spacer(minLength: 0)
                Image(systemName: "play.fill").font(.system(size: 12))
                    .frame(width: 30, height: 30).background(hover ? Color.actionRed : Color.edge, in: Circle())
            }.frame(height: 72).padding(.horizontal, 15)
                .background(Color.card, in: RoundedRectangle(cornerRadius: 12))
                .overlay(RoundedRectangle(cornerRadius: 12).stroke(hover ? Color.sea : Color.edge))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain).onHover { hover = $0 }
        .help(Text(verbatim: "在本机观看 · \(program)"))
    }
}

private struct LivePlayerPage: View {
    let channel: LiveChannel
    let close: () -> Void
    @State private var failed = false
    @State private var revision = 0

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 12) {
                Button(action: close) { InlineIcon(symbol: "chevron.left", color: .white) }
                    .keyboardShortcut(.cancelAction).accessibilityLabel("返回直播频道")
                Text(verbatim: channel.title).font(.headline)
                Spacer()
                Button { failed = false; revision += 1 } label: { InlineIcon(symbol: "arrow.clockwise") }
                    .accessibilityLabel("重新加载直播")
                Link("在浏览器打开", destination: channel.url)
            }
            .buttonStyle(.plain).padding(.horizontal, 24).frame(height: 52)
            if failed {
                Text("无法加载央视直播，请重试或在浏览器打开。")
                    .foregroundStyle(Color.soft).frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                CCTVPlayer(channel: channel, failure: { failed = true }).id(revision)
            }
        }
    }
}

// Only a bundled channel can be opened. No subscriptions, web credentials or script bridges.
private struct CCTVPlayer: NSViewRepresentable {
    let channel: LiveChannel
    let failure: () -> Void

    func makeCoordinator() -> Coordinator { Coordinator(channel.url, failure: failure) }

    func makeNSView(context: Context) -> WKWebView {
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        config.mediaTypesRequiringUserActionForPlayback = []
        config.preferences.isElementFullscreenEnabled = true
        let style = String(decoding: PackageResources.player_js, as: UTF8.self)
        config.userContentController.addUserScript(WKUserScript(source: style, injectionTime: .atDocumentEnd,
                                                              forMainFrameOnly: true))
        let web = WKWebView(frame: .zero, configuration: config)
        web.underPageBackgroundColor = .black
        web.navigationDelegate = context.coordinator
        web.load(URLRequest(url: channel.url))
        return web
    }

    func updateNSView(_ web: WKWebView, context: Context) {}

    static func dismantleNSView(_ web: WKWebView, coordinator: Coordinator) {
        web.navigationDelegate = nil
        web.stopLoading()
        web.pauseAllMediaPlayback()
    }

    final class Coordinator: NSObject, WKNavigationDelegate {
        let destination: URL
        let failure: () -> Void
        init(_ destination: URL, failure: @escaping () -> Void) {
            self.destination = destination
            self.failure = failure
        }

        func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction,
                     decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
            let allowed = action.targetFrame?.isMainFrame == false || action.request.url == destination
            decisionHandler(allowed ? .allow : .cancel)
        }

        func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
            if (error as? URLError)?.code != .cancelled { failure() }
        }

        func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
            if (error as? URLError)?.code != .cancelled { failure() }
        }

        func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { failure() }
    }
}
