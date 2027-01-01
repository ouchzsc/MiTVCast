// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "MiTVCast",
    platforms: [.macOS(.v14)],
    products: [.executable(name: "MiTVCast", targets: ["MiTVCast"])],
    targets: [
        .target(name: "CastCore"),
        // Older Mac updaters extract only the original signed bundle files.
        // Keep the four shared PNGs inside the executable, in a separate target
        // so that rebuilding a SwiftUI view doesn't recompile the image data.
        .target(name: "DeviceArtwork", resources: ["mac", "win", "tv", "mark"].map {
            .embedInCode("../../Resources/DeviceArt/" + $0 + ".png")
        }),
        .executableTarget(name: "MiTVCast", dependencies: ["CastCore", "DeviceArtwork"]),
        .testTarget(name: "CastCoreTests", dependencies: ["CastCore"]),
        .testTarget(name: "DesktopTests", dependencies: ["CastCore", "MiTVCast", "DeviceArtwork"])
    ],
    swiftLanguageModes: [.v5]
)
