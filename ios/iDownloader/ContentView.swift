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
                    Text("Podłącz iPhone'a kablem do komputera, odblokuj ekran i zaufaj komputerowi. Uruchom iDownloader na Windowsie, dodaj foldery lub pliki i kliknij „Wyślij”. Zostaw tę aplikację otwartą na pierwszym planie do końca transferu. Każda wysyłka trafia do nowego folderu z datą i godziną.")
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }

                if !rx.batches.isEmpty {
                    Section("Odebrane w tej sesji") {
                        ForEach(rx.batches) { b in
                            VStack(alignment: .leading, spacing: 2) {
                                Text(b.folder)
                                Text("\(b.fileCount) plików · \(ByteCountFormatter.string(fromByteCount: b.size, countStyle: .file))")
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
