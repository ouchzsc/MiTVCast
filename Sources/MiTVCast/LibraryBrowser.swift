import SwiftUI
import CastCore

/// A source with an offline peer must never fall through to the local share.
struct LibrarySource: Equatable {
    let device: HomeDevice
    let peer: PeerComputer?

    init(_ device: HomeDevice, peers: [PeerComputer]) throws {
        self.device = device
        if device.id == "local" {
            peer = nil
        } else {
            guard let match = peers.first(where: { "peer:" + $0.id == device.id && $0.address != nil }) else {
                throw PeerFailure("片源电脑已离线，请重新搜索。")
            }
            peer = match
        }
    }
}

struct LibraryPath: Equatable {
    struct Folder: Hashable {
        let id: String
        let name: String
        var offset = 0
    }

    private(set) var parents: [Folder] = []
    private(set) var current = Folder(id: "", name: "共享视频")
    var refresh = UUID()

    mutating func enter(_ item: CastCore.LibraryItem) {
        guard item.folder, !item.id.isEmpty else { return }
        parents.append(current)
        current = Folder(id: item.id, name: item.name)
    }

    mutating func up() {
        if let parent = parents.popLast() { current = parent }
    }

    mutating func go(to offset: Int) {
        guard offset >= 0, offset.isMultiple(of: VideoLibrary.pageSize) else { return }
        current.offset = offset
    }
}

struct MoviePreview {
    let image: NSImage?
    let duration: Int
}

extension CastCore.LibraryItem {
    var displayTitle: String {
        let title = (name as NSString).deletingPathExtension
        return folder || title.isEmpty ? name : title
    }
}

@MainActor @Observable
final class LibraryBrowser {
    struct Query: Equatable {
        let source: LibrarySource
        let path: LibraryPath
        let localRoot: URL?
    }

    var path = LibraryPath()
    private(set) var page: LibraryPage?
    private(set) var previews: [String: MoviePreview] = [:]
    private(set) var problem: String?
    private(set) var loaded: Query?
    private var generation = UUID()

    func reset() {
        generation = UUID()
        path = LibraryPath()
        loaded = nil
        clear()
    }

    private func clear() {
        page = nil
        problem = nil
        previews.removeAll()
    }

    // The sender issues thumbnail grants only for the latest page. Fetch previews
    // serially and discard late replies after navigation, refresh or source changes.
    func read(_ query: Query, page fetch: () async throws -> LibraryPage,
              preview: (String) async throws -> (image: Data?, duration: Int)) async {
        let request = UUID()
        generation = request
        if loaded != query || page == nil {
            clear()
            loaded = query
            do {
                let next = try await fetch()
                guard !Task.isCancelled, generation == request, path == query.path else { return }
                guard next.id == query.path.current.id, next.items.count <= VideoLibrary.pageSize,
                      Set(next.items.map(\.id)).count == next.items.count, next.offset >= 0,
                      next.offset <= next.total, next.offset.isMultiple(of: VideoLibrary.pageSize),
                      next.items.count <= next.total - next.offset else { throw LibraryError.invalid }
                page = next
            } catch {
                guard generation == request, !Task.isCancelled else { return }
                problem = error.localizedDescription
                return
            }
        }
        for item in page?.items ?? [] where !item.folder && previews[item.id] == nil {
            guard generation == request, path == query.path, !Task.isCancelled else { return }
            guard let result = try? await preview(item.id) else { continue }
            guard generation == request, path == query.path, !Task.isCancelled else { return }
            previews[item.id] = MoviePreview(image: result.image.flatMap(NSImage.init(data:)),
                                            duration: max(0, result.duration))
        }
    }
}

struct MovieGrid: View {
    let page: LibraryPage
    let previews: [String: MoviePreview]
    let choose: (CastCore.LibraryItem) -> Void
    let go: (Int) -> Void

    var body: some View {
        VStack(spacing: 20) {
            LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 16, alignment: .top),
                                     count: 3), spacing: 22) {
                ForEach(page.items, id: \.id) { item in
                    MovieTile(item: item, preview: previews[item.id]) { choose(item) }
                }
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
            }
        }.padding(.bottom, 28)
    }
}

private struct MovieTile: View {
    let item: CastCore.LibraryItem
    let preview: MoviePreview?
    let choose: () -> Void
    @FocusState private var focused: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var hover = false
    private var active: Bool { focused || hover }

    var body: some View {
        Button(action: choose) {
            VStack(alignment: .leading, spacing: 12) {
                Color(white: 0.145)
                    .aspectRatio(16.0 / 9, contentMode: .fit)
                    .overlay {
                        if let image = preview?.image {
                            GeometryReader { frame in
                                Image(nsImage: image).resizable().scaledToFill()
                                    .frame(width: frame.size.width, height: frame.size.height)
                                    .scaleEffect(active && !reduceMotion ? 1.035 : 1)
                            }
                        } else {
                            Image(systemName: item.folder ? "folder.fill" : "film")
                                .font(.system(size: 42)).foregroundStyle(Color.soft)
                        }
                    }
                    .overlay {
                        if active {
                            Color.black.opacity(0.18)
                            Image(systemName: item.folder ? "chevron.right.circle" : "play.circle.fill")
                                .font(.system(size: 39)).shadow(radius: 4)
                        }
                    }
                    .overlay(alignment: .bottomTrailing) {
                        if let duration = preview?.duration, duration > 0 {
                            Text(CastController.clock(duration)).monospacedDigit()
                                .font(.system(size: 12, weight: .medium))
                                .padding(.horizontal, 6).padding(.vertical, 3)
                                .background(.black.opacity(0.72), in: RoundedRectangle(cornerRadius: 5))
                                .padding(9)
                        }
                    }
                    .clipShape(RoundedRectangle(cornerRadius: 6))
                    .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(.white.opacity(active ? 1 : 0), lineWidth: 2))
                Text(verbatim: item.displayTitle).font(.system(size: 15, weight: .medium))
                    .lineLimit(2).truncationMode(.middle).padding(.horizontal, 2)
            }.contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }.focused($focused)
        .animation(reduceMotion ? nil : .easeOut(duration: 0.18), value: active)
        .help(Text(verbatim: item.name))
        .accessibilityLabel(Text(verbatim: (item.folder ? "打开文件夹 " : "播放 ") + item.displayTitle))
    }
}
