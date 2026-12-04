// swift-tools-version: 5.10
import PackageDescription

let package = Package(
    name: "LiveCaptionsHistoryMac",
    platforms: [.macOS(.v13)],
    products: [
        .library(name: "LiveCaptionsCore", targets: ["LiveCaptionsCore"]),
        .executable(name: "SpeechBackendHost", targets: ["SpeechBackendHost"]),
        .executable(name: "LiveCaptionsHistoryMac", targets: ["LiveCaptionsHistoryMac"])
    ],
    targets: [
        .target(
            name: "LiveCaptionsCore",
            path: "Sources/LiveCaptionsCore"
        ),
        .executableTarget(
            name: "SpeechBackendHost",
            dependencies: ["LiveCaptionsCore"],
            path: "Sources/SpeechBackendHost",
            linkerSettings: [
                .linkedFramework("Speech"),
                .linkedFramework("ScreenCaptureKit"),
                .linkedFramework("AVFoundation"),
                .linkedFramework("CoreMedia")
            ]
        ),
        .executableTarget(
            name: "LiveCaptionsHistoryMac",
            dependencies: ["LiveCaptionsCore"],
            path: "Sources/LiveCaptionsHistoryMac",
            linkerSettings: [
                .linkedFramework("AppKit")
            ]
        ),
        .executableTarget(
            name: "LiveCaptionsTests",
            dependencies: ["LiveCaptionsCore"],
            path: "Tests/LiveCaptionsTests"
        )
    ]
)
