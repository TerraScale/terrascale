// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "TerraScale",
    platforms: [
        .iOS(.v15),
        .macOS(.v12),
        .tvOS(.v15),
        .watchOS(.v8),
    ],
    products: [
        .library(
            name: "TerraScale",
            targets: ["TerraScale"]
        ),
    ],
    targets: [
        .target(
            name: "TerraScale",
            path: "Sources/TerraScale"
        ),
        .testTarget(
            name: "TerraScaleTests",
            dependencies: ["TerraScale"],
            path: "Tests/TerraScaleTests"
        ),
    ]
)
