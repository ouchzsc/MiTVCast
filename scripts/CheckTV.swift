// Build with scripts/check-tv.sh. With no arguments this only discovers renderers.
import AVFoundation
import Foundation

@main
struct CheckTV {
    static func main() async {
        do { try await run() }
        catch {
            print("检查失败：\(error.localizedDescription)")
            exit(1)
        }
    }

    static func run() async throws {
        let list = try await Discovery.search()
        for tv in list { print("\(tv.ip)  \(tv.name)  \(tv.model)  \(tv.localIP)") }
        if list.isEmpty { print("未发现投屏设备。"); exit(2) }
        guard CommandLine.arguments.count > 1 else { return }
        guard CommandLine.arguments.count == 3, CommandLine.arguments[1] == "--play-sample",
              let tv = list.first(where: { $0.ip == CommandLine.arguments[2] && $0.isXiaomi && $0.model.lowercased() == "hyperdlna" }) else {
            print("需指定本次发现的小米原生服务的 IP。"); exit(3)
        }

        let file = URL(fileURLWithPath: ".build/MiTVCast-Test.mp4")
        let asset = AVURLAsset(url: file)
        let duration = try await asset.load(.duration).seconds
        let audio = try await asset.loadTracks(withMediaType: .audio)
        guard abs(duration - 5) < 0.05, audio.isEmpty else { print("测试片格式错误。"); exit(4) }
        let size = try file.resourceValues(forKeys: [.fileSizeKey]).fileSize!
        let server = VideoServer()
        let remote = Transport(tv)
        let url = try await server.start(file: file, localIP: tv.localIP, tvIP: tv.ip)
        defer { server.stop() }
        print("试播 \(duration) 秒，无音轨，\(size) 字节。")
        try await remote.cast(url: url, title: "MiTVCast 投屏测试", mime: "video/mp4", size: Int64(size))
        let begin = ContinuousClock.now
        var playing = false
        for _ in 0..<18 {
            try await Task.sleep(for: .milliseconds(500))
            let status = try? await remote.state()
            let position = try? await remote.position()
            let same = position.map { $0.uri == url.absoluteString } ?? false
            print("\(begin.duration(to: .now)): \(status ?? "unknown")  \(position?.elapsed ?? 0)/\(position?.duration ?? 0)  URI match=\(same)  bytes=\(server.bytesSent)")
            if status == "PLAYING" && server.bytesSent > 0 { playing = true }
            if playing && (status == "STOPPED" || status == "NO_MEDIA_PRESENT") { break }
            if begin.duration(to: .now) >= .seconds(10) { break }
        }
        let received = server.bytesSent
        server.stop()
        print("已关闭本地视频服务，发送 \(received) 字节。")
        if received == 0 { exit(5) }
    }
}
