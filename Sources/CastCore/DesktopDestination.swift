import Foundation

/// Never construct a host from a display name or from text inside a peer reply.
public struct DesktopDestination: Equatable, Sendable {
    public let address: String

    init?(platform: String, address: String, on lan: PeerDatagram.LAN) {
        guard platform == "Windows", !lan.targets(for: address).isEmpty else { return nil }
        self.address = address
    }
}
