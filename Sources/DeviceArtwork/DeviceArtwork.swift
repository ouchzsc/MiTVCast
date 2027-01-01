import Foundation

public enum DeviceArtwork: String, CaseIterable {
    case mac, win, tv, mark, live, vod

    public static var startupSound: Data { Data(PackageResources.mitv_start_wav) }

    public var data: Data {
        switch self {
        case .mac: return Data(PackageResources.mac_png)
        case .win: return Data(PackageResources.win_png)
        case .tv: return Data(PackageResources.tv_png)
        case .mark: return Data(PackageResources.mark_png)
        case .live: return Data(PackageResources.live_png)
        case .vod: return Data(PackageResources.vod_png)
        }
    }
}
