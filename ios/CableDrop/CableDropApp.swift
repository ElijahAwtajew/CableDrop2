import SwiftUI

@main
struct CableDropApp: App {
    @StateObject private var server = CableDropServer()
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup {
            ContentView(server: server)
        }
        .onChange(of: scenePhase) { _, newPhase in
            if newPhase == .active {
                server.ensureListenerRunning()
                server.refreshReceivedFiles()
            }
        }
    }
}