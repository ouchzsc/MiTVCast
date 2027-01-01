import AVFAudio
import DeviceArtwork
import SwiftUI

/// Owned by the application delegate, so reopening the window or receiving a
/// remote request cannot replay the introduction.
@MainActor @Observable
final class LaunchIntro {
    enum Phase: Equatable {
        case pending
        case playing(TimeInterval)
        case finished
    }

    static let duration: TimeInterval = 2.2
    private(set) var phase: Phase = .pending
    @ObservationIgnored private var stopSound: (() -> Void)?

    func begin(foreground: Bool, reduceMotion: Bool, hasMedia: Bool,
               sound: () -> (() -> Void)?) {
        guard phase == .pending else { return }
        guard foreground, !reduceMotion, !hasMedia else { finish(); return }
        stopSound = sound()
        phase = .playing(ProcessInfo.processInfo.systemUptime)
    }

    func finish() {
        guard phase != .finished else { return }
        phase = .finished
        stopSound?()
        stopSound = nil
    }

    static func playSound() -> (() -> Void)? {
        // Use the default output at the system's current level and mute state.
        guard let player = try? AVAudioPlayer(data: DeviceArtwork.startupSound),
              player.prepareToPlay(), player.play() else { return nil }
        return { player.stop() }
    }
}

struct LaunchOverlay: ViewModifier {
    let intro: LaunchIntro
    let hasMedia: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @FocusState private var focused: Bool

    func body(content: Content) -> some View {
        let showing = intro.phase != .finished
        content
            .allowsHitTesting(!showing)
            .accessibilityHidden(showing)
            .overlay {
                if showing {
                    ZStack {
                        switch intro.phase {
                        case .pending: Color.base
                        case .playing(let start):
                            TimelineView(.animation) { _ in
                                LaunchMark(elapsed: ProcessInfo.processInfo.systemUptime - start)
                            }
                        case .finished: EmptyView()
                        }
                    }
                    .ignoresSafeArea()
                    .contentShape(Rectangle())
                    .onTapGesture { intro.finish() }
                    .focusable()
                    .focusEffectDisabled()
                    .focused($focused)
                    .onKeyPress { _ in intro.finish(); return .handled }
                    .accessibilityElement(children: .ignore)
                    .accessibilityLabel("跳过片头")
                    .accessibilityAddTraits(.isButton)
                    .accessibilityAction { intro.finish() }
                    .onAppear { focused = true }
                    .onDisappear { intro.finish() }
                    .onReceive(NotificationCenter.default.publisher(for: NSApplication.willResignActiveNotification)) { _ in
                        intro.finish()
                    }
                    .onReceive(NotificationCenter.default.publisher(for: NSWindow.willMiniaturizeNotification)) { _ in
                        intro.finish()
                    }
                    .onChange(of: reduceMotion || hasMedia) { _, skip in if skip { intro.finish() } }
                    .task { await present() }
                }
            }
    }

    @MainActor private func present() async {
        // onAppear can precede the first window becoming key. Give AppKit a
        // short opportunity to activate, then permanently skip background starts.
        for _ in 0..<15 {
            guard !Task.isCancelled, intro.phase == .pending else { return }
            if reduceMotion || hasMedia || foreground { break }
            try? await Task.sleep(for: .milliseconds(20))
        }
        guard !Task.isCancelled, intro.phase == .pending else { return }
        intro.begin(foreground: foreground, reduceMotion: reduceMotion, hasMedia: hasMedia,
                    sound: LaunchIntro.playSound)
        guard case .playing = intro.phase else { return }
        focused = true
        try? await Task.sleep(for: .seconds(LaunchIntro.duration))
        intro.finish()
    }

    private var foreground: Bool {
        NSApp.isActive && NSApp.keyWindow?.isVisible == true && !NSApp.isHidden
    }
}
