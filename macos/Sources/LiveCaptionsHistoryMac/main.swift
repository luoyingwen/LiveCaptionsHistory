import AppKit
import LiveCaptionsCore

let args = Set(CommandLine.arguments.dropFirst())

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    private var windowController: MainWindowController?

    func applicationDidFinishLaunching(_ notification: Notification) {
        let controller = MainWindowController()
        controller.showWindow(nil)
        controller.startEngine()
        NSApp.activate(ignoringOtherApps: true)
        windowController = controller
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        true
    }
}

MainActor.assumeIsolated {
    if args.contains("--self-test") {
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)

        let controller = MainWindowController(reader: CaptionReader(hostPath: "/nonexistent"))
        guard let win = controller.window else {
            fputs("FAIL: MainWindowController window is nil\n", stderr)
            exit(1)
        }
        precondition(win.sharingType == .none, "Window must exclude screen capture by default")
        controller.setCompactMode(true)
        precondition(win.sharingType == .none, "Compact window must preserve screen capture exclusion")
        controller.setCompactMode(false)
        print("LIVE_CAPTIONS_MAC_SELF_TEST_OK")
        exit(0)
    }

    let app = NSApplication.shared
    app.setActivationPolicy(.regular)
    let delegate = AppDelegate()
    app.delegate = delegate
    app.run()
}
