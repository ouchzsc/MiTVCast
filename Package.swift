// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "MiTVCast",
    platforms: [.macOS(.v14)],
    products: [.executable(name: "MiTVCast", targets: ["MiTVCast"])],
    targets: [
        .target(name: "PinnedCatalog", linkerSettings: [.linkedLibrary("curl", .when(platforms: [.macOS]))]),
        .target(name: "CastCore", dependencies: [.target(name: "PinnedCatalog", condition: .when(platforms: [.macOS]))]),
        // Older Mac updaters extract only the original signed bundle files.
        // Keep the artwork and startup effect in the executable using a separate target
        // so that rebuilding a SwiftUI view doesn't recompile the image data.
        .target(name: "DeviceArtwork", resources: ["mac", "win", "tv", "mark", "live", "vod"].map {
            .embedInCode("../../Resources/DeviceArt/" + $0 + ".png")
        } + [.embedInCode("../../Resources/Startup/mitv_start.wav")]),
        .executableTarget(name: "MiTVCast", dependencies: ["CastCore", "DeviceArtwork"],
            resources: [.embedInCode("../../Resources/Live/official.json"),
                        .embedInCode("../../Resources/Live/player.js")]),
        .testTarget(name: "CastCoreTests", dependencies: ["CastCore"]),
        .testTarget(name: "DesktopTests", dependencies: ["CastCore", "MiTVCast", "DeviceArtwork"])
    ],
    swiftLanguageModes: [.v5]
)
