import CastCore

extension Television {
    var displayName: String {
        services.first { $0.model.lowercased() == "hyperdlna" }?.name ?? primary.name
    }
}

extension HomeDevice {
    enum Destination: Equatable {
        case local
        case peer(String)
        case television(Renderer)
    }

    static func list(localName: String, peers: [PeerComputer], televisions: [Television]) -> [HomeDevice] {
        let online = peers.filter { $0.address != nil }
        let computerNames = Dictionary(grouping: online, by: \.name)
        var entries = online.map { peer in
            var subtitle = peer.platform == "Mac" ? "macOS" : peer.platform
            if (computerNames[peer.name]?.count ?? 0) > 1 {
                subtitle += " · " + peer.id.prefix(8).uppercased()
            }
            return HomeDevice(id: "peer:" + peer.id, name: peer.name, subtitle: subtitle,
                              kind: peer.platform == "Mac" ? .mac : .windows)
        }
        let tvNames = Dictionary(grouping: televisions, by: \.displayName)
        entries += televisions.map { tv in
            var subtitle = tv.services.contains(where: \.isReceiver) ? "Android TV" : "DLNA"
            if (tvNames[tv.displayName]?.count ?? 0) > 1 { subtitle += " · " + tv.id }
            return HomeDevice(id: "tv:" + tv.id, name: tv.displayName, subtitle: subtitle, kind: .tv)
        }
        entries.append(HomeDevice(id: "local", name: localName, subtitle: "macOS   ·   本机", kind: .mac))
        return entries
    }

    // Resolve by the original device's stable identity, never its display name or position.
    func destination(peers: [PeerComputer], televisions: [Television]) -> Destination? {
        if id == "local" { return .local }
        if let peer = peers.first(where: { "peer:" + $0.id == id && $0.address != nil }) { return .peer(peer.id) }
        if let tv = televisions.first(where: { "tv:" + $0.id == id }) { return .television(tv.primary) }
        return nil
    }
}
