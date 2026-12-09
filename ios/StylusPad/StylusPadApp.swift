import SwiftUI

@main
struct StylusPadApp: App {
    var body: some Scene {
        WindowGroup {
            ContentView()
                .preferredColorScheme(.dark)
        }
    }
}

struct ContentView: View {
    @StateObject private var sender = PenSender()
    @AppStorage("host") private var host = ""
    @AppStorage("port") private var port = 4545
    @State private var showSettings = false
    @State private var eraser = false

    var body: some View {
        PadRepresentable(sender: sender, targetAspect: aspect, eraser: $eraser)
            .ignoresSafeArea()
            .overlay(alignment: .topTrailing) {
                HStack(spacing: 14) {
                    if eraser {
                        Label("Eraser", systemImage: "eraser")
                            .font(.caption.weight(.semibold))
                            .foregroundStyle(.orange)
                    }
                    Circle()
                        .fill(sender.connected ? Color.green : Color.red)
                        .frame(width: 8, height: 8)
                    Button { showSettings = true } label: {
                        Image(systemName: "gearshape").font(.title3)
                    }
                    .foregroundStyle(.secondary)
                }
                .padding(.horizontal, 16)
                .padding(.vertical, 12)
            }
            .statusBarHidden()
            .persistentSystemOverlays(.hidden)
            .defersSystemGestures(on: .all)
            .sheet(isPresented: $showSettings) {
                SettingsView(host: $host, port: $port, connected: sender.connected) {
                    showSettings = false
                    sender.connect(host: host, port: UInt16(clamping: port))
                }
            }
            .onAppear {
                UIApplication.shared.isIdleTimerDisabled = true
                if host.isEmpty {
                    showSettings = true
                } else {
                    sender.connect(host: host, port: UInt16(clamping: port))
                }
            }
    }

    private var aspect: CGFloat? {
        guard let s = sender.monitorSize, s.height > 0 else { return nil }
        return s.width / s.height
    }
}

struct SettingsView: View {
    @Binding var host: String
    @Binding var port: Int
    let connected: Bool
    let onConnect: () -> Void

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    TextField("PC address, e.g. 192.168.1.20", text: $host)
                        .keyboardType(.numbersAndPunctuation)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                    TextField("Port", value: $port, format: .number.grouping(.never))
                        .keyboardType(.numberPad)
                } header: {
                    Text("StylusHost on your PC")
                } footer: {
                    Text("Run StylusHost.exe on the PC; it prints the address to use. Both devices must be on the same Wi-Fi.")
                }
                Section {
                    HStack {
                        Text("Status")
                        Spacer()
                        Text(connected ? "Connected" : "Not connected")
                            .foregroundStyle(connected ? .green : .secondary)
                    }
                } footer: {
                    Text("Double-tap Apple Pencil 2 or Pro to switch between pen and eraser.")
                }
            }
            .navigationTitle("StylusPad")
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("Connect", action: onConnect).disabled(host.isEmpty)
                }
            }
        }
    }
}
