import SwiftUI

struct ContentView: View {
    @EnvironmentObject var rx: Receiver

    var body: some View {
        NavigationStack {
            List {
                Section {
                    VStack(alignment: .leading, spacing: 10) {
                        Text(rx.status)
                            .font(.headline)
                        ProgressView(value: rx.progress)
                        if !rx.speedText.isEmpty {
                            Text(rx.speedText)
                                .font(.subheadline.monospacedDigit())
                                .foregroundStyle(.secondary)
                        }
                    }
                    .padding(.vertical, 6)
                }

                Section("Jak używać") {
                    Text("Podłącz iPhone'a kablem do komputera, odblokuj ekran i zaufaj komputerowi. Uruchom iDownloader na Windowsie, wybierz plik i kliknij „Wyślij”. Zostaw tę aplikację otwartą na pierwszym planie do końca transferu.")
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }

                if !rx.files.isEmpty {
                    Section("Odebrane w tej sesji") {
                        ForEach(rx.files) { f in
                            VStack(alignment: .leading) {
                                Text(f.name)
                                Text(ByteCountFormatter.string(fromByteCount: f.size, countStyle: .file))
                                    .font(.footnote)
                                    .foregroundStyle(.secondary)
                            }
                        }
                    }
                }

                Section {
                    Button("Otwórz aplikację Pliki") {
                        if let url = URL(string: "shareddocuments://") {
                            UIApplication.shared.open(url)
                        }
                    }
                }
            }
            .navigationTitle("iDownloader")
        }
    }
}
