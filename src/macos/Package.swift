// swift-tools-version: 5.8
import PackageDescription

let package = Package(
    name: "SideSpan",
    platforms: [
        .macOS(.v13)
    ],
    products: [
        .library(name: "SideSpanCore", targets: ["SideSpanCore"])
    ],
    targets: [
        .target(
            name: "CMoonlightBridge",
            path: "Sources/CMoonlightBridge",
            publicHeadersPath: "include"
        ),
        .target(
            name: "SideSpanCore",
            dependencies: ["CMoonlightBridge"],
            path: "Sources/SideSpanCore"
        ),
        .executableTarget(
            name: "SideSpanCoreTests",
            dependencies: ["SideSpanCore", "CMoonlightBridge"],
            path: "Tests/SideSpanCoreTests"
        )
    ]
)
