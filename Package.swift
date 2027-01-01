// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "MiTVCast",
    platforms: [.macOS(.v14)],
    products: [.executable(name: "MiTVCast", targets: ["MiTVCast"])],
    targets: [
        .target(name: "CastCore"),
        .executableTarget(name: "MiTVCast", dependencies: ["CastCore"]),
        .testTarget(name: "CastCoreTests", dependencies: ["CastCore"]),
        .testTarget(name: "DesktopTests", dependencies: ["CastCore", "MiTVCast"])
    ],
    swiftLanguageModes: [.v5]
)
