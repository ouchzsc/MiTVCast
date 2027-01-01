import SwiftUI
import CastCore
import CoreServices

@main
struct MiTVCastApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @Environment(\.openWindow) private var openWindow
    @State private var model = CastController()

    var body: some Scene {
        Window("MiTVCast", id: "main") {
            CastView(model: model)
                .modifier(LaunchOverlay(intro: appDelegate.intro,
                                        hasMedia: model.active || model.busy || model.movie != nil))
                .preferredColorScheme(.dark)
                .onAppear {
                    let open = openWindow
                    appDelegate.control = model.computers
                    model.computers.revealWindow = { open(id: "main") }
                    model.computers.restore()
                }
                .task { await model.discoverContinuously() }
                .onOpenURL { appDelegate.intro.finish(); model.load($0) }
        }
        .windowStyle(.hiddenTitleBar)
        .windowResizability(.contentMinSize)
        .defaultSize(width: 936, height: 594)
        .commands {
            CommandGroup(replacing: .newItem) {
                Button("选择视频…") { appDelegate.intro.finish(); model.chooseMovie() }
                    .keyboardShortcut("o")
                    .disabled(model.active)
                Button("重新搜索设备") { appDelegate.intro.finish(); model.refreshDevices() }
                    .keyboardShortcut("r")
                    .disabled(model.searching && !model.computers.link.enabled)
            }
        }
        MenuBarExtra("MiTVCast", systemImage: "airplayvideo", isInserted: Binding(
            get: { model.computers.link.enabled }, set: { _ in }
        )) {
            Button("打开 MiTVCast") { model.computers.reveal() }
            Divider()
            Button("完全退出") { NSApp.terminate(nil) }
        }
    }
}

@MainActor private final class AppDelegate: NSObject, NSApplicationDelegate {
    weak var control: ComputerControl?
    let intro = LaunchIntro()

    func applicationDidFinishLaunching(_ notification: Notification) {
        let event = NSAppleEventManager.shared().currentAppleEvent
        let reason = event?.paramDescriptor(forKeyword: AEKeyword(keyAEPropData))?.enumCodeValue
        let automatic = [keyAELaunchedAsLogInItem, keyAELaunchedAsServiceItem].contains { key in
            reason == AEKeyword(key) || event?.paramDescriptor(forKeyword: AEKeyword(key)) != nil
        }
        // The updater briefly runs old and new instances side by side.
        let updating = Bundle.main.bundleIdentifier.map {
            NSRunningApplication.runningApplications(withBundleIdentifier: $0).count > 1
        } ?? false
        let openingFile = event?.eventID == AEEventID(kAEOpenDocuments) || event?.eventID == AEEventID(kAEGetURL)
        if automatic || updating || openingFile { intro.finish() }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        control?.link.enabled != true
    }
}
