import Foundation
import Network
import Testing
@testable import CastCore

@MainActor @Suite struct LibraryClientTests {
    @Test func sendsPagesAndSelectionsOnDedicatedConnection() async throws {
        let tv = try LibraryTV()
        let renderer = try await tv.start()
        let folder = UUID().uuidString
        let file = UUID().uuidString
        var selected = [String]()
        var confirmed = ""
        let task = Task {
            try await LibraryClient().run(tv: renderer, name: "家庭\n视频", onConnected: {
                confirmed = $0
            }, browse: { id, offset, includeTorrents in
                #expect(!includeTorrents)
                if id.isEmpty {
                    #expect(offset == 0)
                    let item = LibraryItem(id: folder, name: "旅行", folder: true, size: 0)
                    return LibraryPage(id: "", offset: 0, total: 1, items: [item])
                }
                #expect(id == folder)
                #expect(offset == 32)
                let item = LibraryItem(id: file, name: "片段\t一.mp4", folder: false, size: 8_000_000_000)
                return LibraryPage(id: id, offset: 0, total: 1, items: [item])
            }, select: { selected.append($0) })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        #expect(confirmed == tv.id)
        #expect(tv.messages[0].count == 2)
        #expect(tv.messages[0]["op"] as? String == "library")
        #expect(tv.messages[0]["name"] as? String == "家庭 视频")
        tv.send(#"{"op":"state","state":"PLAYING"}"#)
        tv.send(#"{"op":"browse","id":"","offset":0}"#)
        tv.send(#"{"op":"browse","id":"\#(folder)","offset":32}"#)
        tv.send(#"{"op":"select","id":"\#(file)"}"#)
        try await tv.wait { tv.messages.count == 3 && !selected.isEmpty }
        #expect(selected == [file])
        #expect(tv.messages[1]["op"] as? String == "page")
        let page = try JSONDecoder().decode(LibraryPage.self, from: JSONSerialization.data(withJSONObject: tv.messages[2]))
        #expect(page.id == folder)
        #expect(page.offset == 0)
        #expect(page.items == [LibraryItem(id: file, name: "片段 一.mp4", folder: false, size: 8_000_000_000)])
        task.cancel()
        await #expect(throws: CancellationError.self) { try await task.value }
    }

    @Test func tvReceivesTheSameYearOrderAcrossPageBoundaries() async throws {
        let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        // Alphabetical order is deliberately different from the expected chronology.
        let names = (1994...2026).reversed().map { "Film (\($0)).mp4" } + ["Archive.mp4"]
        for name in names { try Data([1]).write(to: root.appending(path: name)) }
        let library = try VideoLibrary(root: root)
        let tv = try LibraryTV()
        let renderer = try await tv.start()
        var selected: String?
        let task = Task {
            try await LibraryClient().run(tv: renderer, name: "电影", onConnected: { _ in },
                browse: { id, offset, _ in try await library.page(id: id, offset: offset) },
                select: { selected = $0 })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        var received = [LibraryItem]()
        for offset in [0, VideoLibrary.pageSize] {
            let previous = tv.messages.count
            tv.send(#"{"op":"browse","id":"","offset":\#(offset)}"#)
            try await tv.wait { tv.messages.count > previous }
            let data = try JSONSerialization.data(withJSONObject: tv.messages[previous])
            let page = try JSONDecoder().decode(LibraryPage.self, from: data)
            #expect(page.offset == offset && page.total == names.count)
            received += page.items
        }
        #expect(received.map(\.name) == names)
        #expect(Set(received.map(\.id)).count == names.count)
        let next = try #require(received.dropFirst(VideoLibrary.pageSize).first)
        tv.send(#"{"op":"select","id":"\#(next.id)"}"#)
        try await tv.wait { selected != nil }
        let id = try #require(selected)
        #expect(try await library.video(id: id).url.lastPathComponent == "Film (1994).mp4")
    }

    @Test func announcesStableInstallationAndForwardsOnlyValidSelectionRequests() async throws {
        let suite = "MiTVCast.Test.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        var previous: String?
        for folder in ["视频", "旅行"] {
            let tv = try LibraryTV()
            let hello = #"{"op":"hello","version":1,"receiverID":"\#(tv.id)","library":1,"libraries":1,"torrent":1}"#
            let renderer = try await tv.start(greeting: hello)
            let file = UUID().uuidString
            let request = UUID().uuidString.lowercased()
            let display = "客厅 Mac" + String(repeating: "🖥", count: 44) + "A"
            let computer = "客厅\nMac" + String(repeating: "🖥", count: 44) + "A🖥"
            let client = LibraryClient(defaults: defaults, deviceName: computer)
            var selections = [String?]()
            let task = Task {
                try await client.run(tv: renderer, name: folder, onConnected: { _ in },
                    browse: { id, offset, torrents in
                        #expect(id.isEmpty && offset == 0 && torrents)
                        let item = LibraryItem(id: file, name: "video.mp4", folder: false, size: 18)
                        return LibraryPage(id: "", offset: 0, total: 1, items: [item])
                    }, select: { id, requestID in
                        #expect(id == file)
                        selections.append(requestID)
                    })
            }
            defer { task.cancel(); tv.close() }
            try await tv.wait { !tv.messages.isEmpty }
            let announcement = try #require(tv.messages.first as? [String: String])
            let id = try #require(announcement["deviceId"])
            #expect(UUID(uuidString: id) != nil)
            if let previous { #expect(previous == id) }
            previous = id
            #expect(announcement == ["op": "library", "deviceId": id, "device": display,
                                     "name": folder, "platform": "macOS"])
            tv.send(#"{"op":"browse","id":"","offset":0}"#)
            tv.send(#"{"op":"select","id":"\#(file)"}"#)
            tv.send(#"{"op":"select","id":"\#(file)","requestId":"bad"}"#)
            tv.send(#"{"op":"select","id":"\#(file)","requestId":"\#(request)"}"#)
            try await tv.wait { tv.messages.count >= 4 && !selections.isEmpty }
            #expect(tv.messages.compactMap { $0["op"] as? String } == ["library", "page", "libraryError", "libraryError"])
            #expect(tv.messages.allSatisfy { $0["requestId"] == nil })
            #expect(selections == [request])
            task.cancel()
            await #expect(throws: CancellationError.self) { try await task.value }
        }
    }

    @Test(arguments: [true, false])
    func correlatesPagesTorrentChunksAndErrorsOnlyWhenNegotiated(libraries: Bool) async throws {
        let suite = "MiTVCast.Test.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let tv = try LibraryTV()
        let capability = libraries ? #","libraries":1"# : ""
        let hello = #"{"op":"hello","version":1,"receiverID":"\#(tv.id)","library":1,"torrent":1\#(capability)}"#
        let renderer = try await tv.start(greeting: hello)
        let id = UUID().uuidString
        let file = UUID().uuidString
        let tokens = (0..<6).map { _ in UUID().uuidString.lowercased() }
        let bytes = Data(repeating: 0xff, count: 24 * 1024 + 2)
        let client = LibraryClient(defaults: defaults, deviceName: "Mac")
        let task = Task {
            try await client.run(tv: renderer, name: "视频", onConnected: { _ in },
                browse: { folder, _, _ in
                    guard folder.isEmpty else { throw LibraryError.changed }
                    let item = LibraryItem(id: id, name: "demo.torrent", folder: false, size: Int64(bytes.count))
                    return LibraryPage(id: "", offset: 0, total: 1, items: [item])
                }, torrent: { _ in bytes }, select: { _, _ in throw LibraryError.busy })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { !tv.messages.isEmpty }
        tv.send(#"{"op":"browse","id":"","offset":0,"requestId":"\#(tokens[0])"}"#)
        for token in tokens[1...2] {
            tv.send(#"{"op":"torrent","id":"\#(id)","requestId":"\#(token)"}"#)
        }
        tv.send(#"{"op":"browse","id":"\#(file)","offset":0,"requestId":"\#(tokens[3])"}"#)
        tv.send(#"{"op":"torrent","id":"\#(file)","requestId":"\#(tokens[4])"}"#)
        tv.send(#"{"op":"select","id":"\#(file)","requestId":"\#(tokens[5])"}"#)
        try await tv.wait { tv.messages.count >= 9 }
        let replies = Array(tv.messages.dropFirst())
        #expect(replies.compactMap { $0["op"] as? String } ==
                ["page", "torrent", "torrent", "torrent", "torrent", "libraryError", "libraryError", "libraryError"])
        let expected = [0, 1, 1, 2, 2, 3, 4, 5].map { libraries ? tokens[$0] : nil }
        #expect(replies.map { $0["requestId"] as? String } == expected)
        #expect(replies.map(\.count) == [5, 5, 5, 5, 5, 2, 2, 2].map { $0 + (libraries ? 1 : 0) })
    }

    @Test func legacyLibraryDoesNotForwardAnUnnegotiatedRequestID() async throws {
        let tv = try LibraryTV()
        let renderer = try await tv.start()
        let file = UUID().uuidString
        var selected = false
        let task = Task {
            try await LibraryClient().run(tv: renderer, name: "视频", onConnected: { _ in },
                browse: { _, _, _ in throw LibraryError.invalid }, select: { id, requestID in
                    #expect(id == file && requestID == nil)
                    selected = true
                })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { !tv.messages.isEmpty }
        #expect(tv.messages.first as? [String: String] == ["op": "library", "name": "视频"])
        tv.send(#"{"op":"select","id":"\#(file)","requestId":"\#(UUID().uuidString)"}"#)
        try await tv.wait { selected }
    }

    @Test(arguments: [false, true])
    func thumbnailsAreOptInScopedToTheCurrentPageAndBounded(episodes: Bool) async throws {
        let suite = "MiTVCast.Test.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let tv = try LibraryTV()
        let feature = episodes ? #","episodes":1"# : ""
        let hello = #"{"op":"hello","version":1,"receiverID":"\#(tv.id)","library":1,"libraries":1,"torrent":1,"thumbnail":1\#(feature)}"#
        let renderer = try await tv.start(greeting: hello)
        let client = LibraryClient(defaults: defaults, deviceName: "Mac")
        let video = UUID().uuidString, torrent = UUID().uuidString, dir = UUID().uuidString
        let bytes = Data(repeating: 0xff, count: 24 * 1024)
        var reads = [String]()
        let task = Task {
            try await client.run(tv: renderer, name: "视频", onConnected: { _ in },
                browse: { id, _, _ in
                    let items = id.isEmpty ? [
                        LibraryItem(id: video, name: "v.mov", folder: false, size: 12345),
                        LibraryItem(id: torrent, name: "v.torrent", folder: false, size: 123),
                        LibraryItem(id: dir, name: "folder", folder: true, size: 0, episodes: 10)] : []
                    return LibraryPage(id: id, offset: 0, total: items.count, items: items)
                }, thumbnail: { id, profile in
                    #expect(profile == (episodes ? .television : .legacyTV))
                    reads.append(id)
                    return id != torrent ? bytes : bytes + Data([0])
                }, select: { _, _ in Issue.record() })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        #expect(tv.messages.first?["thumbnail"] as? Int == 1)
        #expect(tv.messages.first?["backdrop"] == nil)
        func ask(_ id: String, expecting result: Data? = nil) async throws {
            let token = UUID().uuidString.lowercased()
            let count = tv.messages.count
            tv.send(#"{"op":"thumbnail","id":"\#(id)","requestId":"\#(token)"}"#)
            try await tv.wait { tv.messages.count > count }
            let fields = try #require(tv.messages.last as? [String: String])
            #expect(fields == ["op": "thumbnail", "id": id, "requestId": token, "data": result?.base64EncodedString() ?? ""])
        }
        try await ask(video)
        tv.send(#"{"op":"browse","id":"","offset":0,"requestId":"\#(UUID().uuidString)"}"#)
        try await tv.wait { tv.messages.count == 3 }
        #expect(reads.isEmpty)
        let page = try #require(tv.messages.last?["items"] as? [[String: Any]])
        #expect(page.count == 3 && page.first?["episodes"] == nil)
        #expect((page.last?["episodes"] as? Int) == (episodes ? 10 : nil))
        try await ask(dir, expecting: episodes ? bytes : nil)
        try await ask(video, expecting: bytes)
        try await ask(torrent)
        tv.send(#"{"op":"browse","id":"\#(dir)","offset":0,"requestId":"\#(UUID().uuidString)"}"#)
        try await tv.wait { tv.messages.count == 7 }
        try await ask(video)
        try await ask(dir)
        #expect(reads == (episodes ? [dir, video, torrent] : [video, torrent]))
    }

    @Test func highDefinitionBackgroundChunksAreBoundedAndScopedToCurrentPage() async throws {
        let suite = "MiTVCast.Test.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let tv = try LibraryTV()
        let hello = #"{"op":"hello","version":1,"receiverID":"\#(tv.id)","library":1,"libraries":1,"thumbnail":1,"episodes":1,"backdrop":1}"#
        let renderer = try await tv.start(greeting: hello)
        let client = LibraryClient(defaults: defaults)
        let series = UUID().uuidString, invalid = UUID().uuidString, sized = UUID().uuidString
        let bytes = Data(repeating: 0xff, count: 320 * 1024)
        var reads = [String]()
        let task = Task {
            try await client.run(tv: renderer, name: "视频", onConnected: { _ in },
                browse: { id, _, _ in
                    let items = id.isEmpty ? [
                        LibraryItem(id: series, name: "剧集", folder: true, size: 0, episodes: 5),
                        LibraryItem(id: sized, name: "film.mp4", folder: false, size: 20),
                        LibraryItem(id: invalid, name: "空目录", folder: true, size: 0)] : []
                    return LibraryPage(id: id, offset: 0, total: items.count, items: items, backdrop: 1)
                }, thumbnail: { id, profile in
                    #expect(profile == .backdrop)
                    reads.append(id)
                    return id == series ? bytes : bytes + Data([0])
                }, select: { _, _ in Issue.record() })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        #expect(tv.messages[0]["backdrop"] as? Int == 1)
        func ask(_ id: String, size: Int = 0) async throws {
            let token = UUID().uuidString
            let before = tv.messages.count
            tv.send(#"{"op":"backdrop","id":"\#(id)","requestId":"\#(token)"}"#)
            let chunk = 24 * 1024, count = max(1, (size + chunk - 1) / chunk)
            try await tv.wait { tv.messages.count >= before + count }
            var received = Data()
            for message in tv.messages.dropFirst(before) {
                #expect(message.count == 6)
                #expect(message["op"] as? String == "backdrop" && message["id"] as? String == id)
                #expect(message["requestId"] as? String == token)
                #expect(message["total"] as? Int == size && message["offset"] as? Int == received.count)
                let encoded = try #require(message["data"] as? String)
                let data = try #require(Data(base64Encoded: encoded))
                #expect(data.count == min(chunk, size - received.count))
                received.append(data)
            }
            #expect(received == bytes.prefix(size))
        }
        try await ask(series)
        tv.send(#"{"op":"browse","id":"","offset":0}"#)
        try await tv.wait { tv.messages.count == 3 }
        #expect(tv.messages.last?["backdrop"] == nil)
        try await ask(invalid)
        try await ask(sized)
        try await ask(series, size: bytes.count)
        tv.send(#"{"op":"browse","id":"\#(series)","offset":0}"#)
        try await tv.wait { tv.messages.last?["op"] as? String == "page" }
        try await ask(series)
        #expect(reads == [sized, series])
    }

    @Test func changingFocusCancelsOnlyTheBackdropAndKeepsThumbnailsFlowing() async throws {
        let suite = "MiTVCast.Test.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let tv = try LibraryTV()
        let hello = #"{"op":"hello","version":1,"receiverID":"\#(tv.id)","library":1,"libraries":1,"thumbnail":1,"episodes":1,"backdrop":1}"#
        let renderer = try await tv.start(greeting: hello)
        let client = LibraryClient(defaults: defaults)
        let ids = (0...1).map { _ in UUID().uuidString }
        var started = false, cancelled = false
        let task = Task {
            try await client.run(tv: renderer, name: "视频", onConnected: { _ in },
                browse: { id, _, _ in
                    let items = ids.map { LibraryItem(id: $0, name: "v.mov", folder: false, size: 20) }
                    return LibraryPage(id: id, offset: 0, total: 2, items: items)
                }, thumbnail: { id, profile in
                    if profile == .backdrop && id == ids[0] {
                        started = true
                        do { try await Task.sleep(for: .seconds(10)) }
                        catch { cancelled = true }
                    }
                    return Data([0xff])
                }, select: { _, _ in Issue.record() })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        tv.send(#"{"op":"browse","id":"","offset":0}"#)
        try await tv.wait { tv.messages.count == 2 }
        tv.send(#"{"op":"backdrop","id":"\#(ids[0])","requestId":"\#(UUID().uuidString)"}"#)
        try await tv.wait { started }
        tv.send(#"{"op":"thumbnail","id":"\#(ids[0])","requestId":"\#(UUID().uuidString)"}"#)
        try await tv.wait { tv.messages.count == 3 }
        #expect(!cancelled && tv.messages.last?["op"] as? String == "thumbnail")
        tv.send(#"{"op":"backdrop","id":"\#(ids[1])","requestId":"\#(UUID().uuidString)"}"#)
        try await tv.wait { cancelled && tv.messages.count == 4 }
        #expect(tv.messages.last?["op"] as? String == "backdrop" && tv.messages.last?["id"] as? String == ids[1])
    }

    @Test(arguments: ["select", "browse"])
    func navigationAndPlaybackCancelActiveAndQueuedThumbnails(operation: String) async throws {
        let suite = "MiTVCast.Test.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let tv = try LibraryTV()
        let hello = #"{"op":"hello","version":1,"receiverID":"\#(tv.id)","library":1,"libraries":1,"thumbnail":1}"#
        let renderer = try await tv.start(greeting: hello)
        let client = LibraryClient(defaults: defaults, deviceName: "Mac")
        let file = UUID().uuidString
        var started = 0, browsing = 0
        var cancelled = false, selected = false
        let task = Task {
            try await client.run(tv: renderer, name: "视频", onConnected: { _ in },
                browse: { _, _, _ in
                    browsing += 1
                    let item = LibraryItem(id: file, name: "film.mkv", folder: false, size: 200)
                    return LibraryPage(id: "", offset: 0, total: 1, items: [item])
                }, thumbnail: { _ in
                    started += 1
                    do { try await Task.sleep(for: .seconds(10)) }
                    catch { cancelled = true }
                    return Data([1])
                }, select: { _, _ in selected = true })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        tv.send(#"{"op":"browse","id":"","offset":0}"#)
        try await tv.wait { tv.messages.count == 2 }
        for _ in 1...2 {
            tv.send(#"{"op":"thumbnail","id":"\#(file)","requestId":"\#(UUID().uuidString)"}"#)
        }
        try await tv.wait { started > 0 }
        if operation == "select" {
            tv.send(#"{"op":"select","id":"\#(file)","requestId":"\#(UUID().uuidString)"}"#)
        } else {
            tv.send(#"{"op":"browse","id":"","offset":0}"#)
        }
        try await tv.wait { cancelled && (operation == "select" ? selected : browsing == 2) }
        tv.send(#"{"op":"browse","id":"","offset":0}"#)
        try await tv.wait { tv.messages.count >= (operation == "select" ? 3 : 4) }
        #expect(started == 1)
        #expect(tv.messages.dropFirst().allSatisfy { $0["op"] as? String == "page" })
    }

    @Test func validatesIDsAndKeepsPathsPrivate() async throws {
        let tv = try LibraryTV()
        let renderer = try await tv.start()
        let file = UUID().uuidString
        let task = Task {
            try await LibraryClient().run(tv: renderer, name: "/Users/me/Movies", onConnected: { _ in },
                browse: { id, offset, _ in
                    #expect(id.isEmpty && offset == 0)
                    throw NSError(domain: "file", code: 2,
                                  userInfo: [NSLocalizedDescriptionKey: "/Users/me/Movies is missing"])
                }, select: { id in
                    #expect(id == file)
                    throw LibraryError.busy
                })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        tv.send(#"{"op":"browse","id":"../other","offset":0}"#)
        tv.send(#"{"op":"browse","id":"","offset":-1}"#)
        tv.send(#"{"op":"select","id":""}"#)
        tv.send(#"{"op":"browse","id":"","offset":0}"#)
        tv.send(#"{"op":"select","id":"\#(file)"}"#)
        try await tv.wait { tv.messages.count == 6 }
        #expect(tv.messages.dropFirst().allSatisfy { $0["op"] as? String == "libraryError" })
        #expect(tv.messages.last?["error"] as? String == LibraryError.busy.localizedDescription)
        #expect(!String(describing: tv.messages).contains("Users"))
    }

    @Test func sendsOnlyExplicitlyRequestedTorrentInBoundedChunks() async throws {
        let tv = try LibraryTV()
        let hello = #"{"op":"hello","version":1,"receiverID":"\#(tv.id)","library":1,"torrent":1}"#
        let renderer = try await tv.start(greeting: hello)
        let id = UUID().uuidString
        let video = UUID().uuidString
        // 0xff yields only slashes in base64. Escaping those doubles the wire size.
        let chunk = 24 * 1024
        let bytes = Data(repeating: 0xff, count: 2 * chunk) + Data([0, 1, 2, 3])
        var reads = 0
        let task = Task {
            try await LibraryClient().run(tv: renderer, name: "视频", onConnected: { _ in },
                browse: { _, _, allowed in
                    #expect(allowed)
                    let files = [LibraryItem(id: id, name: "示例.TORRENT", folder: false, size: Int64(bytes.count)),
                                 LibraryItem(id: video, name: "video.mp4", folder: false, size: 600)]
                    return LibraryPage(id: "", offset: 0, total: files.count, items: files)
                }, torrent: { requested in
                    #expect(requested == id)
                    reads += 1
                    return bytes
                }, select: { _ in Issue.record("Torrent selection must not trigger video playback") })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        let request = #"{"op":"torrent","id":"\#(id)"}"#
        tv.send(request)
        tv.send(#"{"op":"browse","id":"","offset":0}"#)
        tv.send(#"{"op":"torrent","id":"\#(video)"}"#)
        tv.send(#"{"op":"select","id":"\#(id)"}"#)
        try await tv.wait { tv.messages.count == 5 }
        #expect(tv.messages.dropFirst().compactMap { $0["op"] as? String } ==
                ["libraryError", "page", "libraryError", "libraryError"])
        #expect(reads == 0)
        tv.send(request)
        try await tv.wait { tv.messages.count == 8 }
        #expect(reads == 1)
        var result = Data()
        for message in tv.messages.suffix(3) {
            #expect(message.count == 5 && message["op"] as? String == "torrent")
            #expect(message["id"] as? String == id)
            #expect(message["offset"] as? Int == result.count)
            #expect(message["total"] as? Int == bytes.count)
            let text = try #require(message["data"] as? String)
            let part = try #require(Data(base64Encoded: text))
            #expect(part.count == min(bytes.count - result.count, chunk))
            result.append(part)
        }
        #expect(result == bytes)
    }

    @Test func legacyTVDoesNotReceiveTorrentData() async throws {
        let tv = try LibraryTV()
        let renderer = try await tv.start(greeting: #"{"op":"hello","version":1,"receiverID":"\#(tv.id)","library":1,"thumbnail":1}"#)
        let id = UUID().uuidString
        let task = Task {
            try await LibraryClient().run(tv: renderer, name: "Movies", onConnected: { _ in },
                browse: { _, _, allowed in
                    #expect(!allowed)
                    return LibraryPage(id: "", offset: 0, total: 0, items: [])
                }, torrent: { _ in Issue.record("Unexpected metadata read"); return Data([1]) },
                select: { _ in Issue.record() })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        #expect(tv.messages[0]["thumbnail"] == nil)
        tv.send(#"{"op":"browse","id":"","offset":0}"#)
        tv.send(#"{"op":"torrent","id":"\#(id)"}"#)
        tv.send(#"{"op":"thumbnail","id":"\#(id)","requestId":"\#(UUID().uuidString)"}"#)
        try await tv.wait { tv.messages.count == 4 }
        #expect(tv.messages[2]["op"] as? String == "libraryError")
        #expect(tv.messages.last?["op"] as? String == "libraryError")
    }

    @Test func verifiesIdentityBeforeRevealingAnything() async throws {
        for oldVersion in [true, false] {
            let tv = try LibraryTV()
            let renderer = try await tv.start(greeting: oldVersion ? #"{"op":"hello","version":1}"# : nil)
            defer { tv.close() }
            var checked = false
            do {
                try await LibraryClient().run(tv: renderer, name: "私密", onConnected: { id in
                    checked = true
                    #expect(id == tv.id)
                    throw LibraryError.differentTV
                }, browse: { _, _, _ in throw LibraryError.invalid }, select: { _ in })
                Issue.record("Expected handshake rejection")
            } catch {
                #expect(checked == !oldVersion)
                if !oldVersion { #expect(error as? LibraryError == .differentTV) }
            }
            #expect(tv.messages.isEmpty)
        }
    }

    @Test func cancellationDuringHandshake() async throws {
        let tv = try LibraryTV()
        let renderer = try await tv.start(greeting: "")
        let task = Task {
            try await LibraryClient().run(tv: renderer, name: "视频", onConnected: { _ in Issue.record() },
                browse: { _, _, _ in throw LibraryError.invalid }, select: { _ in })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.connected }
        task.cancel()
        await #expect(throws: CancellationError.self) { try await task.value }
        #expect(tv.messages.isEmpty)
    }
}

@MainActor private final class LibraryTV {
    let id = UUID().uuidString
    private let listener: NWListener
    private var connection: NWConnection?
    var connected: Bool { connection != nil }
    var messages = [[String: Any]]()

    init() throws {
        let params = NWParameters.tcp
        params.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
        let options = NWProtocolWebSocket.Options()
        options.autoReplyPing = true
        params.defaultProtocolStack.applicationProtocols.insert(options, at: 0)
        listener = try NWListener(using: params)
    }

    func start(greeting: String? = nil) async throws -> Renderer {
        let hello = greeting ?? #"{"op":"hello","version":1,"receiverID":"\#(id)","library":1}"#
        listener.newConnectionHandler = { [weak self] connection in
            Task { @MainActor in
                self?.connection = connection
                connection.start(queue: .main)
                if !hello.isEmpty { self?.send(hello) }
                self?.read()
            }
        }
        listener.start(queue: .main)
        try await wait { (listener.port?.rawValue ?? 0) > 0 }
        let port = try #require(listener.port)
        let url = URL(string: "ws://127.0.0.1:\(port.rawValue)/player")!
        return Renderer(name: "Test", manufacturer: "Test", model: "MiTVCast TV",
                        ip: "127.0.0.1", localIP: "127.0.0.1", controlURL: url, serviceType: "MiTVCast/1")
    }

    func wait(until done: () -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(3)
        while !done() {
            guard ContinuousClock.now < deadline else { throw URLError(.timedOut) }
            try await Task.sleep(for: .milliseconds(10))
        }
    }

    func send(_ message: String) {
        let metadata = NWProtocolWebSocket.Metadata(opcode: .text)
        let context = NWConnection.ContentContext(identifier: "browse", metadata: [metadata])
        connection?.send(content: Data(message.utf8), contentContext: context, completion: .idempotent)
    }

    private func read() {
        connection?.receiveMessage { [weak self] data, _, _, _ in
            guard let data else { return }
            Task { @MainActor in
                guard let message = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
                self?.messages.append(message)
                self?.read()
            }
        }
    }

    func close() {
        connection?.cancel()
        listener.cancel()
    }
}

extension LibraryClientTests {
    @Test func vodRequiresMatchingCapableReceiverBeforeOfferingAnything() async throws {
        let site = try #require(VodSite(name: "影视", url: URL(string: "https://catalog.example/api.php/provide/vod/")!))
        for capable in [true, false] {
            let tv = try LibraryTV()
            defer { tv.close() }
            let hello = #"{"op":"hello","version":1,"receiverID":"\#(tv.id)","vodCatalog":1}"#
            let renderer = try await tv.start(greeting: capable ? hello : nil)
            await #expect(throws: (any Error).self) {
                try await LibraryClient().runVod(tv: renderer, sites: [site],
                    expectedID: capable ? UUID().uuidString : tv.id,
                    onConnected: { _ in Issue.record("unexpected identity") })
            }
            #expect(tv.messages.isEmpty)
        }
    }

    @Test func vodSendsOnlyOpaqueIdsAndExplicitlyRequestedEpisodes() async throws {
        let suite = "MiTVCast.Test.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let tv = try LibraryTV()
        let hello = #"{"op":"hello","version":1,"receiverID":"\#(tv.id)","vodCatalog":1}"#
        let renderer = try await tv.start(greeting: hello)
        let api = URL(string: "https://catalog.example/api.php/provide/vod/?ac=list&pg=1")!
        let site = try #require(VodSite(name: "测试", url: api))
        let request = UUID().uuidString.lowercased()
        let movie = "https://video.example/play.m3u8?expires=123&token=A%2FB"
        let list = #"{"list":[{"vod_id":"private42","vod_name":"一部电影","type_name":"电影"}]}"#
        let detail = #"{"list":[{"vod_id":"private42","vod_play_url":"正片$\#(movie)#不安全$https://video.example/show.mp4?x=1;%55ser=test"}]}"#
        var loaded = [URL]()
        var confirmed: String?
        let task = Task {
            try await LibraryClient(defaults: defaults).runVod(tv: renderer, sites: [site],
                expectedID: tv.id.lowercased(), onConnected: { confirmed = $0 }, load: { url, kind in
                    loaded.append(url)
                    return try OnlineCatalog.parse(Data((url == api ? list : detail).utf8), source: url, kind: kind)
                })
        }
        defer { task.cancel(); tv.close() }
        try await tv.wait { tv.messages.count == 1 }
        #expect(confirmed == tv.id && loaded.isEmpty)
        let offer = tv.messages[0]
        #expect(offer.count == 4 && offer["op"] as? String == "vodOffer")
        #expect(offer["name"] as? String == "测试")
        #expect(offer["deviceId"] as? String == defaults.string(forKey: "MiTVCast.libraryDeviceID"))
        let hash = try #require(offer["source"] as? String)
        #expect(hash == "80865e302fe92d87b56121a3d945cb780c7bcf20cae9f98cf618cc390d711ff4")
        func browse(_ source: String, id: String) async throws -> [[String: String]] {
            let n = tv.messages.count
            tv.send(#"{"op":"vodBrowse","source":"\#(source)","id":"\#(id)","requestId":"\#(request)"}"#)
            try await tv.wait { tv.messages.count == n + 1 }
            let page = tv.messages[n]
            let rows = try #require(page["rows"] as? [[String: String]])
            #expect(page.count == 5 && page["op"] as? String == "vodPage")
            #expect(page["requestId"] as? String == request)
            #expect(page["offset"] as? Int == 0 && page["total"] as? Int == rows.count)
            return rows
        }
        tv.send(#"{"op":"state","state":"PLAYING"}"#)
        #expect(try await browse(api.absoluteString, id: "").isEmpty)
        #expect(try await browse(hash, id: "private42").isEmpty)
        #expect(loaded.isEmpty)
        let first = try await browse(hash, id: "")
        let id = try #require(first.first?["id"])
        #expect(UUID(uuidString: id) != nil)
        #expect(first == [["title": "一部电影", "group": "电影", "id": id]])
        #expect(loaded == [api])
        let rows = try await browse(hash, id: id)
        #expect(rows == [["title": "正片", "group": "线路 1", "url": movie]])
        #expect(loaded.last?.absoluteString == "https://catalog.example/api.php/provide/vod/?ac=detail&ids=private42")
        _ = try await browse(hash, id: "")
        #expect(try await browse(hash, id: id).isEmpty)
        #expect(loaded.count == 3)
    }
}

extension LibraryClientTests {
    @Test func vodLimitsBatchSizesAndDiscardsOversizedPages() async throws {
        let api = URL(string: "https://catalog.example/api.php/provide/vod/")!
        let site = try #require(VodSite(name: api.absoluteString, url: api))
        #expect(site.name == "影视订阅")
        let title = String(repeating: "影", count: 160)
        let series = OnlineItem(id: "vod-123", title: title, detailID: "123")
        let link = URL(string: "https://video.example/v.mp4?expires=" + String(repeating: "1", count: 4000))!
        let episode = OnlineItem(id: "episode-0-1", title: title, url: link)
        let catalog = VodCatalog(sites: [site]) { url, _ in
            OnlinePage(items: Array(repeating: url == api ? series : episode, count: 501))
        }
        let request = UUID().uuidString
        let chunks = try await catalog.page(source: site.source, id: "", requestID: request)
        #expect(chunks.count == 63)
        var keys = Set<String>()
        for chunk in chunks {
            let batch = try #require(JSONSerialization.jsonObject(with: chunk) as? [String: Any])
            let rows = try #require(batch["rows"] as? [[String: String]])
            #expect(batch["total"] as? Int == 500 && batch["offset"] as? Int == keys.count)
            #expect(rows.count <= 8 && chunk.count <= 65536)
            keys.formUnion(rows.compactMap { $0["id"] })
        }
        #expect(keys.count == 500)
        let id = try #require(keys.first)
        let result = try await catalog.page(source: site.source, id: id, requestID: request)
        #expect(result.count == 1)
        let failure = try #require(JSONSerialization.jsonObject(with: result[0]) as? [String: Any])
        #expect(failure["total"] as? Int == 0 && (failure["rows"] as? [[String: String]])?.isEmpty == true)
    }
}
