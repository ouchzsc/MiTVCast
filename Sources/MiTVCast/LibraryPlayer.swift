import AVFoundation
import CastCore
import SwiftUI

/// The Windows and local libraries use the same transport controls. A TV cast
/// has its own controller; this view owns playback only on the Mac.
struct LibraryPlayer: View {
    let url: URL
    let title: String
    let source: String
    var poster: NSImage? = nil
    var duration = 0
    let back: () -> Void
    let end: () -> Void
    @State private var playback = LibraryPlayerSession()
    @State private var hidden = false
    @State private var hideTask: Task<Void, Never>?

    var body: some View {
        ZStack {
            Color.black
            PlayerSurface(player: playback.player)
            if playback.loading || playback.failure != nil {
                if let poster {
                    Color.black.overlay {
                        Image(nsImage: poster).resizable().scaledToFill().opacity(0.55)
                    }.clipped()
                }
                if let failure = playback.failure {
                    VStack(spacing: 14) {
                        Image(systemName: "exclamationmark.triangle").font(.title)
                        Text(failure).multilineTextAlignment(.center)
                        Button("重新播放") { start() }.buttonStyle(KeyButton(primary: true, compact: true))
                    }
                    .foregroundStyle(.white).padding(22)
                    .background(.black.opacity(0.72), in: RoundedRectangle(cornerRadius: 12))
                } else {
                    ProgressView().controlSize(.large)
                }
            }
            LibraryPlayerControls(title: title, source: source, output: "这台 Mac ",
                                  paused: playback.paused, elapsed: playback.elapsed,
                                  duration: playback.duration, local: true,
                                  back: { playback.stop(); back() },
                                  toggle: {
                                      if playback.failure != nil { start() }
                                      else { playback.toggle() }
                                      reveal()
                                  },
                                  seek: { playback.seek($0); reveal() },
                                  end: { playback.stop(); end() })
                .opacity(hidden ? 0 : 1)
        }
        .contentShape(Rectangle())
        .onContinuousHover { phase in if case .active = phase { reveal() } }
        .onChange(of: playback.paused) { reveal() }
        .onChange(of: playback.loading) { reveal() }
        .onChange(of: url, initial: true) { start() }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in
            playback.stop()
        }
        .onDisappear {
            hideTask?.cancel()
            playback.stop()
        }
    }

    private func start() {
        playback.start(url: url, duration: duration)
        reveal()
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

private struct PlayerSurface: NSViewRepresentable {
    let player: AVPlayer

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        let layer = AVPlayerLayer(player: player)
        layer.videoGravity = .resizeAspect
        view.layer = layer
        view.wantsLayer = true
        return view
    }

    func updateNSView(_ view: NSView, context: Context) {
        (view.layer as? AVPlayerLayer)?.player = player
    }

    static func dismantleNSView(_ view: NSView, coordinator: Void) {
        (view.layer as? AVPlayerLayer)?.player = nil
    }
}

struct LibraryPlayerControls: View {
    let title: String
    let source: String
    let output: String
    let paused: Bool
    let elapsed: Double
    let duration: Double
    var local = false
    let back: () -> Void
    let toggle: () -> Void
    let seek: (Double) -> Void
    let end: () -> Void
    @GestureState private var preview: Double?
    @FocusState private var focused: Bool

    private var canSeek: Bool { duration.isFinite && duration > 0 }
    private var current: Double { preview ?? (elapsed.isFinite ? max(0, elapsed) : 0) }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 11) {
                Button(action: back) {
                    HStack(spacing: 5) {
                        Image(systemName: "chevron.left")
                        Text("来自 \(source)").truncationMode(.middle)
                    }
                    .padding(.horizontal, 8).frame(height: 32)
                }
                .buttonStyle(PlayerButton()).keyboardShortcut(.cancelAction)
                Spacer(minLength: 10)
                Image(systemName: local ? "desktopcomputer" : "tv").font(.system(size: 18))
                Text("在\(output)上播放").truncationMode(.middle)
            }
            .padding(.horizontal, 32).padding(.top, 27)
            Spacer()
            VStack(alignment: .leading, spacing: 23) {
                Text(verbatim: Self.displayTitle(title)).font(.system(size: 28, weight: .semibold))
                    .truncationMode(.middle).help(title)
                HStack(spacing: 19) {
                    Button(action: toggle) {
                        Image(systemName: paused ? "play.fill" : "pause.fill")
                            .font(.system(size: 21)).foregroundStyle(.black)
                            .offset(x: paused ? 1 : 0).frame(width: 49, height: 49)
                            .background(.white, in: Circle())
                    }
                    .buttonStyle(.plain).keyboardShortcut(.space, modifiers: [])
                    .accessibilityLabel(paused ? "播放" : "暂停").help(paused ? "播放" : "暂停")
                    Text(Self.clock(current)).monospacedDigit()
                    scrubber
                    Text(canSeek ? Self.clock(duration) : "--:--").monospacedDigit()
                    Button(action: end) {
                        HStack(spacing: 8) {
                            Image(systemName: "stop.fill")
                            Text("结束播放")
                        }
                        .frame(height: 36).padding(.horizontal, 9)
                    }
                    .buttonStyle(PlayerButton())
                }
            }
            .padding(.horizontal, 39).padding(.bottom, 34)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .lineLimit(1).foregroundStyle(.white).font(.system(size: 14, weight: .medium))
        .background(LinearGradient(stops: [
            .init(color: .black.opacity(0.8), location: 0),
            .init(color: .clear, location: 0.28), .init(color: .clear, location: 0.46),
            .init(color: .black.opacity(0.87), location: 0.94)
        ], startPoint: .top, endPoint: .bottom).allowsHitTesting(false))
    }

    private var scrubber: some View {
        GeometryReader { proxy in
            let width = max(1, proxy.size.width)
            let filled = canSeek ? width * min(1, current / duration) : 0
            ZStack(alignment: .leading) {
                Capsule().fill(.white.opacity(0.38)).frame(height: 5)
                Capsule().fill(Color(red: 0.98, green: 0.06, blue: 0.13)).frame(width: filled, height: 5)
                if canSeek {
                    Circle().fill(Color.sea).frame(width: 13, height: 13).offset(x: filled - 6.5)
                }
            }
            .frame(width: width, height: 28).contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0)
                .updating($preview) { value, state, _ in
                    if canSeek { state = duration * min(1, max(0, value.location.x / width)) }
                }
                .onEnded { value in
                    if canSeek { seek(duration * min(1, max(0, value.location.x / width))) }
                })
        }
        .frame(minWidth: 40, maxWidth: .infinity).frame(height: 28)
        .focusable().focused($focused).focusEffectDisabled()
        .onAppear { focused = true }
        .onMoveCommand { direction in
            if direction == .left { jump(-10) }
            if direction == .right { jump(10) }
        }
        .accessibilityElement().accessibilityLabel("播放进度")
        .accessibilityValue(Self.clock(current))
        .accessibilityAdjustableAction { jump($0 == .increment ? 10 : -10) }
    }

    private func jump(_ delta: Double) {
        if canSeek { seek(max(0, min(duration, current + delta))) }
    }

    static func displayTitle(_ name: String) -> String {
        let file = URL(fileURLWithPath: name)
        return VideoServer.mimeType(for: file).hasPrefix("video/") ? (name as NSString).deletingPathExtension : name
    }

    static func clock(_ seconds: Double) -> String {
        guard seconds.isFinite, seconds >= 0, seconds <= Double(Int32.max) else { return "--:--" }
        let time = Int(seconds)
        return time < 3600 ? String(format: "%02d:%02d", time / 60, time % 60)
            : String(format: "%d:%02d:%02d", time / 3600, time / 60 % 60, time % 60)
    }
}

private struct PlayerButton: ButtonStyle {
    @State private var hover = false
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .background(.white.opacity(hover ? 0.08 : 0), in: RoundedRectangle(cornerRadius: 7))
            .opacity(configuration.isPressed ? 0.65 : 1)
            .onHover { hover = $0 }
    }
}
