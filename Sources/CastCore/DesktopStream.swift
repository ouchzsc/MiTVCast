import Foundation
import Network
import Security

/// One TLS stream, no redirects, proxy, fallback address or plaintext mode.
/// Video flows to the Mac. Fixed-size events travel in the other direction.
@MainActor public final class DesktopStream {
    private let connection: NWConnection
    private let offer: DesktopInvitation
    private let queue = DispatchQueue(label: "MiTVCast.DesktopStream", qos: .userInteractive)
    private var pendingWrites = 0
    private var ready = false
    private var closed = false
    private var timeout: Task<Void, Never>?
    private var error = "桌面连接中断，请检查 Windows 的网络、共享状态和防火墙。"
    private var heartbeat: (number: UInt32, time: TimeInterval)?
    private var sequence: UInt32 = 0
    public private(set) var rtt: Int?
    public private(set) var encoderLabel: String?
    private var firstFrame = true

    // The first access unit may carry a user_data_unregistered SEI after
    // the AUD. Older hosts omit it. Never display arbitrary peer text.
    nonisolated static func encoderName(in frame: Data) -> String? {
        let marker = [UInt8]([0, 0, 0, 1, 6, 5, 18]) + Array("MiTVCastEncoder1".utf8)
        let prefix = Array(frame.prefix(32))
        let start: Int
        if prefix.starts(with: [0, 0, 0, 1, 9]) { start = 6 }
        else if prefix.starts(with: [0, 0, 1, 9]) { start = 5 }
        else { return nil }
        let pos = start + marker.count
        guard prefix.count >= pos + 3, prefix[start..<pos].elementsEqual(marker), prefix[pos + 2] == 0x80,
              let source = [1: "DXGI", 2: "GDI"][Int(prefix[pos])],
              let codec = [1: "NVENC", 2: "QSV", 3: "AMF", 4: "x264"][Int(prefix[pos + 1])] else { return nil }
        return source + " · " + codec
    }

    public init(_ invitation: DesktopInvitation) {
        offer = invitation
        let tls = NWProtocolTLS.Options()
        sec_protocol_options_set_min_tls_protocol_version(tls.securityProtocolOptions, .TLSv12)
        sec_protocol_options_set_verify_block(tls.securityProtocolOptions, { _, trust, complete in
            let peer = sec_trust_copy_ref(trust).takeRetainedValue()
            guard let chain = SecTrustCopyCertificateChain(peer) as? [SecCertificate], let leaf = chain.first
            else { complete(false); return }
            complete(invitation.matches(SecCertificateCopyData(leaf) as Data))
        }, queue)
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        let parameters = NWParameters(tls: tls, tcp: tcp)
        parameters.preferNoProxies = true
        connection = NWConnection(host: NWEndpoint.Host(invitation.address), port: 18769, using: parameters)
    }

    public func connect(width: Int, height: Int, fps: Int) async throws -> CGSize {
        guard !closed, timeout == nil else { throw CancellationError() }
        let mode: UInt8
        switch (width, height, fps) {
        case (1280, 720, 30): mode = 0
        case (1920, 1080, 30): mode = 1
        case (1920, 1080, 60): mode = 2
        default: throw PeerFailure("画质设置无效。")
        }
        timeout = Task { [weak self] in
            do { try await Task.sleep(for: .seconds(11)) } catch { return }
            self?.close()
        }
        connection.start(queue: queue)
        do {
            let challenge = try await read(32)
            let answer = try offer.answer(challenge, mode: mode)
            send(answer)
            let header = try await read(4)
            let w = Int(header[0]) * 256 + Int(header[1])
            let h = Int(header[2]) * 256 + Int(header[3])
            guard (2...width).contains(w), (2...height).contains(h), w % 2 == 0, h % 2 == 0
            else { throw PeerFailure("无法启动 Windows 画面，请检查主显示器和完整安装包。") }
            ready = true
            timeout?.cancel()
            timeout = Task { [weak self] in
                while !Task.isCancelled {
                    do { try await Task.sleep(for: .seconds(1)) } catch { return }
                    guard let self, !self.closed else { return }
                    self.ping()
                }
            }
            return CGSize(width: w, height: h)
        } catch {
            close()
            throw error
        }
    }

    // Receive may split at any byte, including in a TLS record header.
    private func read(_ count: Int) async throws -> Data {
        var data = Data()
        while data.count < count {
            guard !closed else { throw PeerFailure(error) }
            let remaining = count - data.count
            let chunk: Data? = await withCheckedContinuation { resume in
                connection.receive(minimumIncompleteLength: min(remaining, 16384),
                                   maximumLength: remaining) { data, _, _, _ in
                    resume.resume(returning: data)
                }
            }
            guard !closed, let chunk, !chunk.isEmpty else { throw PeerFailure(error) }
            if data.isEmpty { data = chunk } else { data.append(chunk) }
        }
        return data
    }

    public func nextFrame() async throws -> Data {
        guard ready else { throw PeerFailure(error) }
        while true {
            let length = try await read(4).reduce(0) { ($0 << 8) | Int($1) }
            if length == 0 {
                let number = try await read(4).reduce(UInt32(0)) { ($0 << 8) | UInt32($1) }
                guard let sent = heartbeat, sent.number == number else { throw PeerFailure("桌面心跳无效。") }
                rtt = Int(((ProcessInfo.processInfo.systemUptime - sent.time) * 1000).rounded())
                heartbeat = nil
                continue
            }
            guard (5...8_388_608).contains(length) else { throw PeerFailure("桌面帧长度无效。") }
            let frame = try await read(length)
            if firstFrame {
                firstFrame = false
                encoderLabel = Self.encoderName(in: frame)
            }
            return frame
        }
    }

    private func ping() {
        let now = ProcessInfo.processInfo.systemUptime
        if let heartbeat {
            if now - heartbeat.time > 6 { close() }
            return
        }
        sequence &+= 1
        heartbeat = (sequence, now)
        var number = sequence.bigEndian
        send(Data([0]) + withUnsafeBytes(of: &number) { Data($0) })
    }

    private func send(_ data: Data) {
        guard !closed else { return }
        guard pendingWrites < 128 else { close(); return }
        pendingWrites += 1
        connection.send(content: data, completion: .contentProcessed { [weak self] err in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.pendingWrites -= 1
                if err != nil { self.close() }
            }
        })
    }

    public func pointer(_ x: Int16, _ y: Int16, wheel: Bool = false) {
        guard ready else { return }
        send(Data([wheel ? 3 : 1, UInt8(truncatingIfNeeded: x >> 8), UInt8(truncatingIfNeeded: x),
                   UInt8(truncatingIfNeeded: y >> 8), UInt8(truncatingIfNeeded: y)]))
    }

    public func button(_ button: Int32, _ down: Bool) {
        guard ready, (1...3).contains(button) else { return }
        send(Data([2, UInt8(button), down ? 1 : 0, 0, 0]))
    }

    public func key(_ vk: UInt8, _ down: Bool, _ flags: UInt8) {
        guard ready else { return }
        send(Data([4, vk, down ? 1 : 0, flags & 16, 0]))
    }

    public func close() {
        closed = true
        ready = false
        timeout?.cancel()
        timeout = nil
        connection.cancel()
    }
}
