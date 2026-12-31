// swift-tools-version: 6.0
import PackageDescription
import Foundation

let desktop = URL(fileURLWithPath: #filePath).deletingLastPathComponent().appendingPathComponent(".build/desktop-mac").path

let package = Package(
    name: "MiTVCast",
    platforms: [.macOS(.v14)],
    products: [.executable(name: "MiTVCast", targets: ["MiTVCast"])],
    targets: [
        .target(name: "CastCore"),
        .target(name: "DesktopKit", path: "Native",
                sources: ["StreamBridge.c", "StreamControl/StreamControl.c"],
                publicHeadersPath: "include",
                cSettings: [.unsafeFlags(["-I" + desktop + "/common/src", "-I" + desktop + "/prefix/include"])],
                linkerSettings: [.unsafeFlags([desktop + "/prefix/lib/libdesktop.a"]), .linkedLibrary("expat"),
                                 .linkedFramework("SystemConfiguration"), .linkedFramework("CoreServices")]),
        .executableTarget(name: "MiTVCast", dependencies: ["CastCore", "DesktopKit"]),
        .testTarget(name: "CastCoreTests", dependencies: ["CastCore", "DesktopKit"])
    ],
    swiftLanguageModes: [.v5]
)
