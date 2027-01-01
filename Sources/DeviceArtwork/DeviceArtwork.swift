import Foundation

public enum DeviceArtwork: String, CaseIterable {
    case mac, win, tv, mark

    public static var startupSound: Data { Data(PackageResources.mitv_start_wav) }

    public var data: Data {
        switch self {
        case .mac: return Data(PackageResources.mac_png)
        case .win: return Data(PackageResources.win_png)
        case .tv: return Data(PackageResources.tv_png)
        case .mark: return Data(PackageResources.mark_png)
        }
    }
}
