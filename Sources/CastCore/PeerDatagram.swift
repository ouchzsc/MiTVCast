import Darwin
import Foundation

/// One bidirectional discovery socket. Packets are untrusted even on a local subnet.
public final class PeerDatagram {
    private let port: UInt16
    private let receive: (Data, String) -> Void
    private let lock = NSLock()
    private var channel: Channel?

    public init(port: UInt16 = 18768, receive: @escaping (Data, String) -> Void) {
        self.port = port
        self.receive = receive
    }

    public func start() throws {
        try lock.withLock {
            if channel == nil { channel = try Channel(port: port, receive: receive) }
        }
    }

    public func stop() {
        lock.withLock {
            channel?.close()
            channel = nil
        }
    }

    deinit { stop() }

    /// A nil destination means a directed broadcast on each eligible LAN.
    public func send(_ data: Data, to address: String?) {
        guard (1...Self.limit).contains(data.count) else { return }
        lock.withLock { channel?.send(data, to: address) }
    }

    static let limit = 1200

    // All IPv4 numbers used in routing decisions are in host byte order.
    struct LAN {
        struct Network: Hashable {
            let index: UInt32
            let local, mask: UInt32
            var broadcast: UInt32 { local | ~mask }

            init?(index: UInt32, local: UInt32, mask: UInt32) {
                // Require the entire directed broadcast domain to be private.
                let minimum: Int
                switch local {
                case 0x0a000000...0x0affffff: minimum = 8
                case 0xac100000...0xac1fffff: minimum = 12
                case 0xc0a80000...0xc0a8ffff: minimum = 16
                default: return nil
                }
                guard index != 0, (minimum...30).contains(mask.nonzeroBitCount),
                      (~mask) & ((~mask) &+ 1) == 0, local & ~mask != 0, local | ~mask != local else { return nil }
                self.index = index
                self.local = local
                self.mask = mask
            }

            func contains(_ ip: UInt32) -> Bool {
                ip & mask == local & mask && ip & ~mask != 0 && ip != broadcast
            }
        }

        struct Target: Hashable {
            let index, address: UInt32
        }

        let networks: [Network]
        private let locals: Set<UInt32>

        init(_ networks: [Network], otherLocals: Set<UInt32> = []) {
            self.networks = networks
            locals = otherLocals.union(networks.map(\.local))
        }

        func accepts(_ source: UInt32, on index: UInt32, destination: UInt32,
                     count: Int, sourcePort: UInt16, port: UInt16) -> Bool {
            (1...limit).contains(count) && sourcePort == port && !locals.contains(source) && networks.contains {
                $0.index == index && $0.contains(source) && (destination == $0.local || destination == $0.broadcast)
            }
        }

        func targets(for address: String?) -> Set<Target> {
            guard let address else {
                return Set(networks.map { Target(index: $0.index, address: $0.broadcast) })
            }
            var addr = in_addr()
            guard address.utf8.count <= 15, inet_pton(AF_INET, address, &addr) == 1,
                  Self.string(addr) == address else { return [] }
            let ip = UInt32(bigEndian: addr.s_addr)
            guard !locals.contains(ip),
                  let route = networks.filter({ $0.contains(ip) }).max(by: { $0.mask < $1.mask }) else { return [] }
            return [Target(index: route.index, address: ip)]
        }

        static func string(_ ip: in_addr) -> String {
            var ip = ip
            var buffer = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            inet_ntop(AF_INET, &ip, &buffer, socklen_t(INET_ADDRSTRLEN))
            return String(cString: buffer)
        }

        static func current() -> LAN {
            var head: UnsafeMutablePointer<ifaddrs>?
            guard getifaddrs(&head) == 0 else { return LAN([]) }
            defer { freeifaddrs(head) }
            var networks = [Network]()
            var locals = Set<UInt32>()
            var cursor = head
            while let interface = cursor?.pointee {
                cursor = interface.ifa_next
                guard let addr = interface.ifa_addr, addr.pointee.sa_family == AF_INET else { continue }
                let local = addr.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
                locals.insert(UInt32(bigEndian: local))
                let flags = Int32(bitPattern: interface.ifa_flags)
                let required = IFF_UP | IFF_RUNNING | IFF_BROADCAST
                let name = String(cString: interface.ifa_name)
                guard flags & required == required, flags & (IFF_LOOPBACK | IFF_POINTOPOINT) == 0,
                      ["en", "bridge", "bond", "vlan"].contains(where: name.hasPrefix),
                      let mask = interface.ifa_netmask else { continue }
                let bits = mask.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
                if let network = Network(index: if_nametoindex(interface.ifa_name),
                                         local: UInt32(bigEndian: local), mask: UInt32(bigEndian: bits)) {
                    networks.append(network)
                }
            }
            return LAN(networks, otherLocals: locals)
        }
    }

    struct Budget {
        private var until = ContinuousClock.now
        private var count = 0
        private var hosts = [UInt32: Int]()

        mutating func allow(_ host: UInt32, now: ContinuousClock.Instant = .now) -> Bool {
            if now >= until {
                until = now + .seconds(1)
                count = 0
                hosts.removeAll(keepingCapacity: true)
            }
            guard count < 64, hosts[host, default: 0] < 12 else { return false }
            hosts[host, default: 0] += 1
            count += 1
            return true
        }
    }

    private final class Channel {
        private let queue = DispatchQueue(label: "MiTVCast.PeerDatagram")
        private let fd: Int32
        private let port: UInt16
        private let reader: DispatchSourceRead
        private let closed = DispatchSemaphore(value: 0)
        private let pending = DispatchSemaphore(value: 64)
        private let receive: (Data, String) -> Void
        private var lan = LAN([])
        private var refreshAt = ContinuousClock.now
        private var incoming = Budget()
        private var outgoing = Budget()

        init(port: UInt16, receive: @escaping (Data, String) -> Void) throws {
            guard port != 0 else { throw POSIXError(.EINVAL) }
            let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
            guard fd >= 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
            var address = sockaddr_in()
            address.sin_family = sa_family_t(AF_INET)
            address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            address.sin_port = port.bigEndian
            let size = socklen_t(address.sin_len)
            var one: Int32 = 1
            let length = socklen_t(MemoryLayout<Int32>.size)
            guard fcntl(fd, F_SETFD, FD_CLOEXEC) == 0, fcntl(fd, F_SETFL, O_NONBLOCK) == 0,
                  setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &one, length) == 0,
                  setsockopt(fd, IPPROTO_IP, IP_TTL, &one, length) == 0,
                  setsockopt(fd, IPPROTO_IP, IP_PKTINFO, &one, length) == 0,
                  withUnsafePointer(to: &address, { ptr in
                      ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, size) == 0 }
                  }) else {
                let error = POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
                Darwin.close(fd)
                throw error
            }
            self.fd = fd
            self.port = port
            self.receive = receive
            reader = DispatchSource.makeReadSource(fileDescriptor: fd, queue: queue)
            reader.setEventHandler { [weak self] in self?.drain() }
            reader.setCancelHandler { [closed] in Darwin.close(fd); closed.signal() }
            reader.activate()
        }

        func close() {
            reader.cancel()
            // Allow an immediate start on the same port. The I/O queue never waits on the main queue.
            closed.wait()
        }

        // A wildcard socket survives address changes. No polling is needed when idle.
        private func refresh() {
            let now = ContinuousClock.now
            if now >= refreshAt {
                lan = LAN.current()
                refreshAt = now + .seconds(1)
            }
        }

        func send(_ data: Data, to address: String?) {
            queue.sync {
                refresh()
                for target in lan.targets(for: address) where outgoing.allow(target.address) {
                    var remote = sockaddr_in()
                    remote.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
                    remote.sin_family = sa_family_t(AF_INET)
                    remote.sin_port = port.bigEndian
                    remote.sin_addr.s_addr = target.address.bigEndian
                    var info = Info()
                    info.packet.ipi_ifindex = target.index
                    data.withUnsafeBytes { bytes in
                        _ = message(&remote, &info, UnsafeMutableRawBufferPointer(mutating: bytes)) {
                            sendmsg(fd, &$0, MSG_DONTWAIT)
                        }
                    }
                }
            }
        }

        private func drain() {
            refresh()
            var buffer = [UInt8](repeating: 0, count: limit)
            for _ in 0..<32 {
                var remote = sockaddr_in()
                var info = Info()
                let count = buffer.withUnsafeMutableBytes { bytes in
                    message(&remote, &info, bytes) { msg in
                        let length = recvmsg(fd, &msg, MSG_DONTWAIT)
                        guard length > 0 else { return length }
                        guard msg.msg_flags & (MSG_TRUNC | MSG_CTRUNC) == 0,
                              msg.msg_controllen >= MemoryLayout<Info>.size else { return 0 }
                        return length
                    }
                }
                if count < 0 || reader.isCancelled { break }
                let ip = UInt32(bigEndian: remote.sin_addr.s_addr)
                guard remote.sin_family == AF_INET, info.header.cmsg_level == IPPROTO_IP,
                      info.header.cmsg_type == IP_PKTINFO, info.header.cmsg_len == MemoryLayout<Info>.size,
                      lan.accepts(ip, on: info.packet.ipi_ifindex,
                                  destination: UInt32(bigEndian: info.packet.ipi_addr.s_addr),
                                  count: count, sourcePort: UInt16(bigEndian: remote.sin_port), port: port),
                      incoming.allow(ip), pending.wait(timeout: .now()) == .success else { continue }
                let data = Data(buffer.prefix(count))
                let host = LAN.string(remote.sin_addr)
                DispatchQueue.main.async { [weak self, pending] in
                    defer { pending.signal() }
                    guard let self, !self.reader.isCancelled else { return }
                    self.receive(data, host)
                }
            }
        }

        // Darwin aligns ancillary data to 4 bytes. Both structs have 4-byte alignment.
        // IP_PKTINFO selects the outgoing LAN without changing the listener's interface.
        private struct Info {
            var header = cmsghdr(cmsg_len: socklen_t(MemoryLayout<cmsghdr>.size + MemoryLayout<in_pktinfo>.size),
                                 cmsg_level: IPPROTO_IP, cmsg_type: IP_PKTINFO)
            var packet = in_pktinfo()
        }

        private func message(_ address: inout sockaddr_in, _ info: inout Info, _ bytes: UnsafeMutableRawBufferPointer,
                             perform: (inout msghdr) -> Int) -> Int {
            var iov = iovec(iov_base: bytes.baseAddress, iov_len: bytes.count)
            return withUnsafeMutablePointer(to: &address) { addr in
                withUnsafeMutablePointer(to: &info) { control in
                    withUnsafeMutablePointer(to: &iov) { vector in
                        var msg = msghdr(msg_name: addr, msg_namelen: socklen_t(MemoryLayout<sockaddr_in>.size),
                                         msg_iov: vector, msg_iovlen: 1, msg_control: control,
                                         msg_controllen: socklen_t(MemoryLayout<Info>.size), msg_flags: 0)
                        return perform(&msg)
                    }
                }
            }
        }
    }
}
