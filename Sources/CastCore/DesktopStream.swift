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
    private var wire: DesktopWire?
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

    public func connect(quality: DesktopQuality, viewport: DesktopViewport? = nil) async throws -> CGSize {
        guard !closed, timeout == nil else { throw CancellationError() }
        var session = try DesktopWire(quality: quality, viewport: viewport)
        timeout = Task { [weak self] in
            do { try await Task.sleep(for: .seconds(11)) } catch { return }
            self?.close()
        }
        connection.start(queue: queue)
        do {
            let challenge = try await read(32)
            send(try session.answer(challenge, using: offer))
            let header: Data
            do { header = try await read(4) }
            catch {
                // Legacy hosts close after receiving an unknown signed mode.
                guard let version = quality.minimumHostVersion else { throw error }
                if quality == .automatic {
                    throw PeerFailure("Windows 未确认自动画质。请升级 Windows 版至 \(version) 或更高版本，或手动选择分辨率。")
                }
                let alternative = quality.fps == 60 ? "30 FPS 或 1080p" : "1080p"
                throw PeerFailure("Windows 未确认所选画质。请升级 Windows 版至 \(version) 或更高版本，或改用 \(alternative)。")
            }
            let size = try session.acceptSize(header)
            wire = session
            timeout?.cancel()
            timeout = Task { [weak self] in
                while !Task.isCancelled {
                    do { try await Task.sleep(for: .seconds(1)) } catch { return }
                    guard let self, !self.closed else { return }
                    self.ping()
                }
            }
            return size
        } catch {
            close()
            throw error
        }
    }

    private func read(_ count: Int) async throws -> Data {
        guard !closed, let data = await Self.readExactly(count, from: connection), !closed else {
            throw PeerFailure(error)
        }
        return data
    }

    // Receive may split at any byte. Assemble fragments off the main actor,
    // so a large keyframe doesn't schedule a UI turn per TLS record.
    nonisolated static func readExactly(_ count: Int, from connection: NWConnection) async -> Data? {
        guard (1...8_388_608).contains(count) else { return nil }
        var data = Data()
        while data.count < count {
            guard !Task.isCancelled else { return nil }
            let remaining = count - data.count
            let chunk: Data? = await withCheckedContinuation { resume in
                connection.receive(minimumIncompleteLength: min(remaining, 65_536),
                                   maximumLength: remaining) { data, _, done, err in
                    let truncated = (done || err != nil) && data?.count != remaining
                    resume.resume(returning: truncated ? nil : data)
                }
            }
            guard let chunk, !chunk.isEmpty else { return nil }
            if chunk.count == count { return chunk }
            if data.isEmpty { data.reserveCapacity(count) }
            data.append(chunk)
        }
        return data
    }

    public func requestResize(_ viewport: DesktopViewport) throws {
        guard let request = try wire?.requestResize(viewport) else { throw PeerFailure(error) }
        send(request)
        if closed { throw PeerFailure(error) }
    }

    public enum Packet: Sendable {
        case frame(Data)
        case resized(CGSize)
    }

    public func nextPacket() async throws -> Packet {
        guard wire != nil else { throw PeerFailure(error) }
        while true {
            let length = try await read(4).reduce(UInt32(0)) { ($0 << 8) | UInt32($1) }
            guard let header = try wire?.packetHeader(length) else { throw PeerFailure(error) }
            switch header {
            case .heartbeat:
                let number = try await read(4).reduce(UInt32(0)) { ($0 << 8) | UInt32($1) }
                guard let sent = heartbeat, sent.number == number else { throw PeerFailure("桌面心跳无效。") }
                rtt = Int(((ProcessInfo.processInfo.systemUptime - sent.time) * 1000).rounded())
                heartbeat = nil
            case .resized:
                let dimensions = try await read(4)
                let previous = wire?.size
                guard let size = try wire?.acceptSize(dimensions) else { throw PeerFailure(error) }
                if size != previous {
                    firstFrame = true
                    encoderLabel = nil
                }
                return .resized(size)
            case .frame(let count):
                let frame = try await read(count)
                if firstFrame {
                    firstFrame = false
                    encoderLabel = Self.encoderName(in: frame)
                }
                return .frame(frame)
            }
        }
    }

    /// Compatibility for clients using a fixed quality with a single size.
    public func nextFrame() async throws -> Data {
        guard case .frame(let data) = try await nextPacket() else {
            throw PeerFailure("桌面尺寸已更改，请使用支持调整尺寸的播放器。")
        }
        return data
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
        guard wire != nil else { return }
        send(Data([wheel ? 3 : 1, UInt8(truncatingIfNeeded: x >> 8), UInt8(truncatingIfNeeded: x),
                   UInt8(truncatingIfNeeded: y >> 8), UInt8(truncatingIfNeeded: y)]))
    }

    public func button(_ button: Int32, _ down: Bool) {
        guard wire != nil, (1...3).contains(button) else { return }
        send(Data([2, UInt8(button), down ? 1 : 0, 0, 0]))
    }

    public func key(_ vk: UInt8, _ down: Bool, _ flags: UInt8) {
        guard wire != nil else { return }
        send(Data([4, vk, down ? 1 : 0, flags & 16, 0]))
    }

    public func close() {
        closed = true
        wire = nil
        timeout?.cancel()
        timeout = nil
        connection.cancel()
    }
}
