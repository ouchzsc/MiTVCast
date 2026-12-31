import SwiftUI
import CastCore

@main
struct MiTVCastApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @State private var model = CastController()

    var body: some Scene {
        Window("MiTVCast", id: "main") {
            CastView(model: model)
                .preferredColorScheme(.dark)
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
    }
}

private final class AppDelegate: NSObject, NSApplicationDelegate {
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }
}
