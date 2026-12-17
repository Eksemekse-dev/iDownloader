import SwiftUI

@main
struct iDownloaderApp: App {
    @StateObject private var receiver = Receiver()
    @Environment(\.scenePhase) private var phase

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(receiver)
                .onAppear {
                    receiver.start()
                    UIApplication.shared.isIdleTimerDisabled = true
                }
                .onChange(of: phase) { newPhase in
                    if newPhase == .active { receiver.restartIfIdle() }
                }
        }
    }
}
