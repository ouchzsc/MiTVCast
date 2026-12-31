import SwiftUI
import CastCore

@main
struct MiTVCastApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @Environment(\.openWindow) private var openWindow
    @State private var model = CastController()

    var body: some Scene {
        Window("MiTVCast", id: "main") {
            CastView(model: model)
                .preferredColorScheme(.dark)
                .onAppear {
                    let open = openWindow
                    appDelegate.control = model.computers
                    model.computers.revealWindow = { open(id: "main") }
                    model.computers.restore()
                }
                .task { await model.discoverContinuously() }
                .onOpenURL { model.load($0) }
        }
        .windowStyle(.hiddenTitleBar)
        .windowResizability(.contentMinSize)
        .defaultSize(width: 824, height: 536)
        .commands {
            CommandGroup(replacing: .newItem) {
                Button("选择视频…") { model.chooseMovie() }
                    .keyboardShortcut("o")
                    .disabled(model.active)
                Button("重新搜索电视") { Task { await model.refresh() } }
                    .keyboardShortcut("r")
                    .disabled(model.searching || model.active)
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
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        control?.link.enabled != true
    }
}
