import SwiftUI

struct OnlinePlayer: View {
    let url: URL
    let title: String
    let source: String
    let live: Bool
    let back: () -> Void
    var switchChannel: ((Int) -> Void)? = nil

    @State private var playback = OnlinePlayerSession()
    @State private var hidden = false
    @State private var hideTask: Task<Void, Never>?

    private struct Selection: Equatable {
        let url: URL
        let live: Bool
    }

    private var heading: String { Self.label(title, fallback: live ? "在线直播" : "在线视频") }
    private var provider: String { Self.label(source, fallback: "在线片库") }

    static func label(_ value: String, fallback: String) -> String {
        let text = value.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty, !text.contains("://"), !text.contains("?"),
              !text.hasPrefix("//"), !text.lowercased().hasPrefix("www."),
              text.rangeOfCharacter(from: .controlCharacters) == nil else { return fallback }
        return String(text.prefix(160))
    }

    var body: some View {
        ZStack {
            Color.black
            PlayerSurface(player: playback.player)
            Group {
                if live {
                    liveControls
                } else {
                    LibraryPlayerControls(title: heading, source: provider, output: "这台 Mac ",
                                          paused: playback.paused, elapsed: playback.elapsed,
                                          duration: playback.duration, local: true,
                                          back: close, toggle: toggle,
                                          seek: { playback.seek($0); reveal() }, end: close)
                }
            }
            .opacity(hidden ? 0 : 1)
            if let message = playback.failure {
                VStack(spacing: 14) {
                    Image(systemName: "exclamationmark.triangle").font(.title)
                    Text(verbatim: message).multilineTextAlignment(.center)
                    Button("重试", action: start)
                        .buttonStyle(KeyButton(primary: true, compact: true))
                        .keyboardShortcut(.defaultAction)
                }
                .padding(22).background(Color.card, in: RoundedRectangle(cornerRadius: 12))
            } else if playback.loading {
                ProgressView(live ? "正在连接直播…" : "正在加载视频…").controlSize(.small)
                    .allowsHitTesting(false)
            }
        }
        .foregroundStyle(.white)
        .contentShape(Rectangle())
        .onContinuousHover { phase in if case .active = phase { reveal() } }
        .onChange(of: playback.paused) { reveal() }
        .onChange(of: playback.loading) { reveal() }
        .onChange(of: Selection(url: url, live: live), initial: true) { start() }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in stop() }
        .onDisappear(perform: stop)
    }

    // A sliding live window has no dependable duration or seekable timeline.
    private var liveControls: some View {
        VStack(alignment: .leading, spacing: 20) {
            HStack(spacing: 12) {
                Button(action: close) {
                    Label("来自 \(provider)", systemImage: "chevron.left")
                        .truncationMode(.middle).padding(.vertical, 8).contentShape(Rectangle())
                }.keyboardShortcut(.cancelAction)
                Spacer(minLength: 10)
                Label("在这台 Mac 上播放", systemImage: "desktopcomputer").fixedSize()
            }
            Spacer()
            HStack(spacing: 12) {
                Text(playback.paused && playback.failure == nil ? "已暂停" : "直播")
                    .font(.system(size: 13, weight: .semibold))
                    .padding(.horizontal, 9).padding(.vertical, 5)
                    .background(Color.actionRed, in: RoundedRectangle(cornerRadius: 5))
                Text(verbatim: heading).font(.system(size: 28, weight: .semibold)).truncationMode(.middle)
            }
            HStack(spacing: 15) {
                Button(action: toggle) {
                    Image(systemName: playback.paused ? "play.fill" : "pause.fill")
                        .font(.system(size: 21)).foregroundStyle(.black)
                        .frame(width: 49, height: 49).background(.white, in: Circle())
                }
                .keyboardShortcut(.space, modifiers: [])
                .accessibilityLabel(playback.paused ? "重新连接直播" : "暂停直播")
                .help(playback.paused ? "重新连接直播" : "暂停直播")
                if let switchChannel {
                    Button { switchChannel(-1) } label: {
                        Label("上一台", systemImage: "backward.end.fill")
                    }.keyboardShortcut(.leftArrow, modifiers: [])
                    Button { switchChannel(1) } label: {
                        Label("下一台", systemImage: "forward.end.fill")
                    }.keyboardShortcut(.rightArrow, modifiers: [])
                }
                Spacer()
                Button(action: close) {
                    Label("结束播放", systemImage: "stop.fill")
                        .padding(.vertical, 8).contentShape(Rectangle())
                }
            }
        }
        .font(.system(size: 14, weight: .medium)).lineLimit(1).buttonStyle(.plain)
        .padding(.horizontal, 39).padding(.top, 27).padding(.bottom, 34)
        .background(LinearGradient(colors: [.black.opacity(0.8), .clear, .clear, .black.opacity(0.87)],
                                   startPoint: .top, endPoint: .bottom).allowsHitTesting(false))
    }

    private func start() {
        playback.start(url: url, live: live)
        reveal()
    }

    private func toggle() {
        // Resume live at the current edge, even after the old playlist expires.
        if playback.failure != nil || playback.finished || (live && playback.paused) { start() }
        else { playback.toggle(); reveal() }
    }

    private func stop() {
        hideTask?.cancel()
        playback.stop()
    }

    private func close() {
        stop()
        back()
    }

    private func reveal() {
        hideTask?.cancel()
        hidden = false
        guard !playback.paused, !playback.loading else { return }
        hideTask = Task { @MainActor in
            do { try await Task.sleep(for: .seconds(3)) } catch { return }
            withAnimation(.easeOut(duration: 0.2)) { hidden = true }
        }
    }
}
