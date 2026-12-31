import Foundation

/// A single television may announce several players on the same LAN address.
public struct Television: Identifiable, Equatable {
    public let services: [Renderer]
    public var primary: Renderer { services[0] }
    public var id: String { primary.ip }

    private init(services: [Renderer]) { self.services = services }

    public static func group(_ renderers: [Renderer]) -> [Television] {
        let ordered = Discovery.preferredOrder(renderers)
        let groups = Dictionary(grouping: ordered, by: \.ip)
        return ordered.compactMap { renderer in
            guard let services = groups[renderer.ip], services.first == renderer else { return nil }
            return Television(services: services)
        }
    }

    /// Never silently switch to a different television when a discovery response is missed.
    public static func preferred(in groups: [Television], previous: Renderer?, pinned: Bool = false) -> Renderer? {
        guard let previous else {
            return groups.first { $0.primary.isReceiver || $0.primary.isXiaomi }?.primary
        }
        guard let tv = groups.first(where: { $0.id == previous.ip }) else { return nil }
        if !pinned && (tv.primary.isReceiver || previous.isReceiver) { return tv.primary }
        return tv.services.first {
            $0.id == previous.id || ($0.name == previous.name && $0.model == previous.model &&
                $0.manufacturer == previous.manufacturer && $0.isReceiver == previous.isReceiver)
        }
    }
}

/// Some renderers report STOPPED while they are still opening the HTTP stream.
public struct PlaybackMonitor {
    public enum Event: Equatable { case loading, playing, paused, finished, replaced, noData, unreachable }
    private var didPlay = false
    private var disconnectedSince: TimeInterval?
    private var previousBytes: Int64 = 0
    private let mediaURL: String

    public init(mediaURL: URL) { self.mediaURL = mediaURL.absoluteString }

    public mutating func observe(state: String?, uri: String?, uptime: TimeInterval, bytes: Int64) -> Event {
        defer { previousBytes = bytes }
        if state == "STOPPED" || state == "NO_MEDIA_PRESENT" {
            if didPlay || (bytes > 0 && uptime >= 4) { return .finished }
        }
        if let uri, !uri.isEmpty, uri != mediaURL {
            return didPlay || uptime >= 4 ? .replaced : .loading
        }
        if bytes == 0 && uptime > 18 { return .noData }
        if state == nil && uri == nil && bytes <= previousBytes {
            if disconnectedSince == nil { disconnectedSince = uptime }
            if let since = disconnectedSince, uptime - since > 30 { return .unreachable }
        } else {
            disconnectedSince = nil
        }
        if bytes > 0 {
            if state == "PAUSED_PLAYBACK" || state == "PAUSED" { didPlay = true; return .paused }
            if state == "PLAYING" || (state == nil && !didPlay) { didPlay = true; return .playing }
        }
        return .loading
    }
}
