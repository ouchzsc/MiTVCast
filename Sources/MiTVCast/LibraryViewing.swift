import SwiftUI
import CastCore

@MainActor protocol LibraryTransport: AnyObject {
    func playURL(_ peer: PeerComputer?, id: String) async throws -> URL
    func close(_ peer: PeerComputer?, id: String) async
    func cast(_ peer: PeerComputer?, id: String, to tv: Renderer) async throws -> LibraryPlayback
    func control(_ peer: PeerComputer?, id: String, action: String, seconds: Int) async throws -> LibraryPlayback
}

extension DesktopLibrary: LibraryTransport {}

struct MovieChoice {
    let source: LibrarySource
    let item: CastCore.LibraryItem
    let preview: MoviePreview?
}

/// The source owns the stream. Closing the Mac player releases its URL. Back
/// from the TV controls keeps the TV playing, while End sends an explicit stop.
@MainActor @Observable
final class LibraryViewing {
    struct OnMac {
        let movie: MovieChoice
        let url: URL
    }

    struct OnTV: Identifiable {
        let id = UUID()
        let movie: MovieChoice
        let device: HomeDevice
        var state: LibraryPlayback
    }

    private(set) var local: OnMac?
    private(set) var television: OnTV?
    private(set) var opening = false
    var showTV = false
    var problem: String?
    private var revision = UUID()
    private var sending: UUID?
    private var missedPolls = 0
    private var pending: (action: String, seconds: Int)?

    func forgetTV() {
        pending = nil
        missedPolls = 0
        television = nil
        showTV = false
    }

    func play(_ movie: MovieChoice, on library: LibraryTransport) async {
        guard !opening, local == nil else { return }
        let token = UUID()
        revision = token
        opening = true
        defer { opening = false }
        do {
            let url = try await library.playURL(movie.source.peer, id: movie.item.id)
            guard revision == token, !Task.isCancelled else {
                await library.close(movie.source.peer, id: movie.item.id)
                return
            }
            local = OnMac(movie: movie, url: url)
        } catch {
            if revision == token { problem = error.localizedDescription }
        }
    }

    func close(_ library: LibraryTransport) {
        revision = UUID()
        guard let movie = local?.movie else { return }
        local = nil
        opening = true
        Task {
            await library.close(movie.source.peer, id: movie.item.id)
            opening = false
        }
    }

    func cast(_ movie: MovieChoice, to device: HomeDevice, renderer: Renderer, on library: LibraryTransport) async {
        guard !opening else { return }
        if let previous = television, previous.device.id != device.id {
            problem = "请先结束另一台电视上的投屏，再切换电视。"
            return
        }
        opening = true
        defer { opening = false }
        do {
            let result = try await library.cast(movie.source.peer, id: movie.item.id, to: renderer)
            guard result.active else { throw LibraryError.playback }
            // Keep the old controls until the target accepts this replacement.
            pending = nil
            missedPolls = 0
            sending = nil
            television = OnTV(movie: movie, device: device, state: result)
            showTV = true
        } catch {
            problem = error.localizedDescription
        }
    }

    func control(_ action: String, seconds: Int = 0, on library: LibraryTransport) async {
        guard let current = television else { return }
        // A user action arriving during a status poll must not be dropped.
        // Coalesce repeated seeks and never let a pending Stop be replaced.
        guard sending != current.id else {
            if action != "state", pending?.action != "stop" { pending = (action, seconds) }
            return
        }
        sending = current.id
        defer { if sending == current.id { sending = nil } }
        var next = (action: action, seconds: seconds)
        repeat {
            pending = nil
            do {
                let state = try await library.control(current.movie.source.peer, id: current.movie.item.id,
                                                      action: next.action, seconds: next.seconds)
                guard current.id == television?.id else { return }
                guard state.active else { forgetTV(); return }
                missedPolls = 0
                television?.state = state
            } catch {
                guard current.id == television?.id else { return }
                if next.action == "state" {
                    if !Task.isCancelled { missedPolls += 1 }
                    if missedPolls >= 3 {
                        forgetTV()
                        problem = "无法再读取电视播放状态。请检查片源电脑和电视的连接。"
                        return
                    }
                } else if !Task.isCancelled {
                    problem = error.localizedDescription
                }
            }
            guard let pending else { return }
            next = pending
        } while current.id == television?.id
    }

    func poll(on library: LibraryTransport) async {
        guard let token = television?.id else { return }
        while !Task.isCancelled, television?.id == token {
            do { try await Task.sleep(for: .seconds(1)) } catch { return }
            await control("state", on: library)
        }
    }
}

struct TelevisionControls: View {
    let session: LibraryViewing.OnTV
    let back: () -> Void
    let send: (String, Int) -> Void

    var body: some View {
        let movie = session.movie
        let state = session.state
        Color.card.overlay {
            if let image = movie.preview?.image {
                Image(nsImage: image).resizable().scaledToFill()
            } else {
                Image(systemName: "airplayvideo").font(.system(size: 75)).foregroundStyle(Color.soft)
            }
        }.clipped()
        .overlay {
            LibraryPlayerControls(title: movie.item.name, source: movie.source.device.name,
                                  output: session.device.name, paused: state.paused,
                                  elapsed: Double(state.elapsed),
                                  duration: Double(state.duration > 0 ? state.duration : movie.preview?.duration ?? 0),
                                  back: back, toggle: { send(state.paused ? "resume" : "pause", 0) },
                                  seek: { send("seek", Int($0)) }, end: { send("stop", 0) })
        }
    }
}
