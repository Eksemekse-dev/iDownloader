import Foundation
import Compression
import Darwin

/// Jedna odebrana paczka (folder z datą).
struct ReceivedBatch: Identifiable {
    let id = UUID()
    let folder: String
    let fileCount: Int
    let size: Int64
}

/// Plik, który jest właśnie odbierany jako część paczki.
final class RxFile {
    let url: URL
    let size: UInt64
    let firstChunk: UInt32      // numer pierwszego kawałka (tylko dla plików niepustych)
    var remaining: UInt64       // ile bajtów jeszcze brakuje
    var fd: Int32 = -1          // otwierany leniwie przy pierwszym kawałku
    var done: Bool

    init(url: URL, size: UInt64, firstChunk: UInt32) {
        self.url = url
        self.size = size
        self.firstChunk = firstChunk
        self.remaining = size
        self.done = (size == 0)
    }
}

/// Jeden trwający transfer (paczka plików).
final class Session {
    let id: Data
    let chunkSize: Int
    let chunkCount: UInt32
    let totalBytes: UInt64
    let folder: URL
    let files: [RxFile]
    let dataFiles: [RxFile]     // tylko niepuste, w kolejności numerów kawałków
    let starts: [UInt32]        // firstChunk każdego z dataFiles
    let controlFD: Int32

    // zmieniane wyłącznie pod blokadą Receiver.lock
    var received: UInt64 = 0
    var wire: UInt64 = 0
    var filesDone = 0
    var finished = false
    let startTime = Date()
    var lastUI = Date.distantPast
    var lastBytes: UInt64 = 0
    var lastTime = Date()
    var smoothSpeed: Double = 0

    init(id: Data, chunkSize: Int, chunkCount: UInt32, totalBytes: UInt64,
         folder: URL, files: [RxFile], controlFD: Int32) {
        self.id = id
        self.chunkSize = chunkSize
        self.chunkCount = chunkCount
        self.totalBytes = totalBytes
        self.folder = folder
        self.files = files
        let withData = files.filter { $0.size > 0 }
        self.dataFiles = withData
        self.starts = withData.map { $0.firstChunk }
        self.controlFD = controlFD
        self.filesDone = files.count - withData.count   // puste pliki są gotowe od razu
    }

    /// Plik, do którego należy kawałek o danym numerze (wyszukiwanie binarne).
    func file(forChunk idx: UInt32) -> RxFile? {
        var lo = 0
        var hi = starts.count - 1
        var ans = -1
        while lo <= hi {
            let mid = (lo + hi) / 2
            if starts[mid] <= idx {
                ans = mid
                lo = mid + 1
            } else {
                hi = mid - 1
            }
        }
        return ans >= 0 ? dataFiles[ans] : nil
    }
}

/// Odbiornik: nasłuchuje na porcie TCP i przyjmuje paczkę plików od komputera
/// (przez tunel usbmuxd na kablu USB). Wszystko trafia do nowego folderu z datą i godziną.
final class Receiver: ObservableObject {
    @Published var status = "Czekam na komputer…"
    @Published var progress = 0.0
    @Published var speedText = ""
    @Published var batches: [ReceivedBatch] = []

    static let port: UInt16 = 52001

    private let lock = NSLock()
    private var session: Session?
    private var listenFD: Int32 = -1

    // MARK: - nasłuchiwanie

    func start() {
        lock.lock()
        defer { lock.unlock() }
        if listenFD >= 0 { return }
        let fd = makeListener()
        if fd < 0 {
            ui { self.status = "Nie mogę otworzyć portu \(Receiver.port)." }
            return
        }
        listenFD = fd
        Thread.detachNewThread { [weak self] in self?.acceptLoop(fd) }
    }

    /// iOS zamyka gniazda nasłuchujące, gdy aplikacja jest w tle — po powrocie otwieramy je ponownie.
    func restartIfIdle() {
        lock.lock()
        let busy = session != nil
        let old = listenFD
        if !busy && old >= 0 {
            listenFD = -1
            shutdown(old, SHUT_RDWR)
            close(old)
        }
        lock.unlock()
        if !busy { start() }
    }

    private func makeListener() -> Int32 {
        let fd = socket(AF_INET6, SOCK_STREAM, 0)
        if fd < 0 { return -1 }
        var yes: Int32 = 1
        var no: Int32 = 0
        let intSize = socklen_t(MemoryLayout<Int32>.size)
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, intSize)
        setsockopt(fd, IPPROTO_IPV6, IPV6_V6ONLY, &no, intSize)

        var addr = sockaddr_in6()
        addr.sin6_len = UInt8(MemoryLayout<sockaddr_in6>.size)
        addr.sin6_family = sa_family_t(AF_INET6)
        addr.sin6_port = Receiver.port.bigEndian
        addr.sin6_addr = in6addr_any

        let bound = withUnsafePointer(to: &addr) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in6>.size))
            }
        }
        if bound != 0 || listen(fd, 16) != 0 {
            close(fd)
            return -1
        }
        return fd
    }

    private func acceptLoop(_ fd: Int32) {
        while true {
            var addr = sockaddr_storage()
            var len = socklen_t(MemoryLayout<sockaddr_storage>.size)
            let c = withUnsafeMutablePointer(to: &addr) { p in
                p.withMemoryRebound(to: sockaddr.self, capacity: 1) { accept(fd, $0, &len) }
            }
            if c < 0 {
                if errno == EINTR { continue }
                break
            }
            var one: Int32 = 1
            let intSize = socklen_t(MemoryLayout<Int32>.size)
            setsockopt(c, IPPROTO_TCP, TCP_NODELAY, &one, intSize)
            setsockopt(c, SOL_SOCKET, SO_NOSIGPIPE, &one, intSize)
            var buf: Int32 = 1 << 20
            setsockopt(c, SOL_SOCKET, SO_RCVBUF, &buf, intSize)
            Thread.detachNewThread { [weak self] in self?.handle(c) }
        }
    }

    // MARK: - obsługa połączenia

    private func handle(_ fd: Int32) {
        var hello = [UInt8](repeating: 0, count: 21)
        // "IDL2"
        guard readExact(fd, &hello, 21),
              hello[0] == 0x49, hello[1] == 0x44, hello[2] == 0x4C, hello[3] == 0x32 else {
            close(fd)
            return
        }
        let role = hello[4]
        let sid = Data(hello[5..<21])
        if role == 0 {
            runControl(fd, sid)
        } else {
            runData(fd, sid)
        }
    }

    private func runControl(_ fd: Int32, _ sid: Data) {
        // u32 liczba plików | u32 rozmiar kawałka | u32 liczba kawałków | u64 suma bajtów | u32 długość manifestu
        var head = [UInt8](repeating: 0, count: 24)
        guard readExact(fd, &head, 24) else { close(fd); return }
        let fileCount = Int(readU32(head, 0))
        let chunkSize = Int(readU32(head, 4))
        let chunkCount = readU32(head, 8)
        let totalBytes = readU64(head, 12)
        let manifestLen = Int(readU32(head, 20))

        guard fileCount > 0, fileCount <= 500_000,
              chunkSize >= 65536, chunkSize <= 64 << 20,
              manifestLen > 0, manifestLen <= 64 << 20 else {
            reply(fd, 3); close(fd); return
        }

        var manifest = [UInt8](repeating: 0, count: manifestLen)
        guard readExact(fd, &manifest, manifestLen) else { close(fd); return }

        lock.lock()
        let busy = session != nil
        lock.unlock()
        if busy { reply(fd, 1); close(fd); return }

        let (built, code) = buildSession(sid: sid, controlFD: fd, manifest: manifest, fileCount: fileCount,
                                         chunkSize: chunkSize, chunkCount: chunkCount, totalBytes: totalBytes)
        guard let s = built else { reply(fd, code); close(fd); return }

        lock.lock()
        if session != nil {
            lock.unlock()
            try? FileManager.default.removeItem(at: s.folder)
            reply(fd, 1); close(fd); return
        }
        session = s
        lock.unlock()

        reply(fd, 0)
        ui {
            self.progress = 0
            self.speedText = ""
            self.status = "Odbieram: \(s.files.count) plików"
        }

        if s.totalBytes == 0 {
            lock.lock()
            s.finished = true
            lock.unlock()
            finish(s)
        }

        // czekamy aż komputer zamknie połączenie kontrolne
        var b: UInt8 = 0
        while true {
            let r = recv(fd, &b, 1, 0)
            if r > 0 { continue }
            if r < 0 && errno == EINTR { continue }
            break
        }
        close(fd)

        lock.lock()
        let aborted = (session === s) && !s.finished
        if aborted {
            s.finished = true
            session = nil
        }
        lock.unlock()
        if aborted {
            cleanupIncomplete(s)
            ui {
                self.status = "Przerwano — zostały tylko pliki odebrane w całości."
                self.speedText = ""
            }
        }
    }

    /// Parsuje manifest, tworzy folder z datą, podfoldery i puste pliki. Zwraca sesję albo kod błędu (2 = brak miejsca, 3 = błędne dane).
    private func buildSession(sid: Data, controlFD: Int32, manifest: [UInt8], fileCount: Int,
                              chunkSize: Int, chunkCount: UInt32, totalBytes: UInt64) -> (Session?, UInt8) {
        let fm = FileManager.default
        let docs = fm.urls(for: .documentDirectory, in: .userDomainMask)[0]

        let free = (try? docs.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]))?
            .volumeAvailableCapacityForImportantUsage ?? Int64.max
        if free < Int64(clamping: totalBytes) + 50_000_000 { return (nil, 2) }

        let stamp = DateFormatter()
        stamp.locale = Locale(identifier: "en_US_POSIX")
        stamp.dateFormat = "yyyy-MM-dd HH-mm-ss"
        let folder = uniqueURL(in: docs, name: stamp.string(from: Date()))
        do {
            try fm.createDirectory(at: folder, withIntermediateDirectories: true)
        } catch {
            return (nil, 3)
        }

        func bad() -> (Session?, UInt8) {
            try? fm.removeItem(at: folder)
            return (nil, 3)
        }

        var used = Set<String>()
        var madeDirs = Set<String>()
        var files: [RxFile] = []
        files.reserveCapacity(fileCount)
        var off = 0
        var running: UInt32 = 0
        var sum: UInt64 = 0

        for _ in 0..<fileCount {
            guard off + 2 <= manifest.count else { return bad() }
            let pathLen = Int(readU16(manifest, off))
            off += 2
            guard pathLen > 0, off + pathLen + 8 <= manifest.count else { return bad() }
            let rawPath = String(decoding: manifest[off..<(off + pathLen)], as: UTF8.self)
            off += pathLen
            let size = readU64(manifest, off)
            off += 8

            let (newSum, overflow) = sum.addingReportingOverflow(size)
            guard !overflow else { return bad() }
            sum = newSum

            // bezpieczna ścieżka względna wewnątrz folderu z datą
            var comps = rawPath.split(separator: "/", omittingEmptySubsequences: true).map { cleanComponent(String($0)) }
            if comps.isEmpty { comps = ["plik"] }
            guard comps.count <= 128 else { return bad() }

            var rel = comps.joined(separator: "/")
            var n = 1
            while used.contains(rel.lowercased()) {
                let last = comps[comps.count - 1]
                let base = (last as NSString).deletingPathExtension
                let ext = (last as NSString).pathExtension
                let candidate = ext.isEmpty ? "\(base) (\(n))" : "\(base) (\(n)).\(ext)"
                rel = (Array(comps.dropLast()) + [candidate]).joined(separator: "/")
                n += 1
            }
            used.insert(rel.lowercased())

            let url = folder.appendingPathComponent(rel)
            let parent = url.deletingLastPathComponent()
            if !madeDirs.contains(parent.path) {
                do {
                    try fm.createDirectory(at: parent, withIntermediateDirectories: true)
                } catch {
                    return bad()
                }
                madeDirs.insert(parent.path)
            }

            if size == 0 {
                guard fm.createFile(atPath: url.path, contents: nil) else { return bad() }
                files.append(RxFile(url: url, size: 0, firstChunk: 0))
            } else {
                let chunks = (size + UInt64(chunkSize) - 1) / UInt64(chunkSize)
                guard UInt64(running) + chunks <= UInt64(chunkCount) else { return bad() }
                files.append(RxFile(url: url, size: size, firstChunk: running))
                running += UInt32(chunks)
            }
        }

        guard off == manifest.count, running == chunkCount, sum == totalBytes else { return bad() }

        let s = Session(id: sid, chunkSize: chunkSize, chunkCount: chunkCount, totalBytes: totalBytes,
                        folder: folder, files: files, controlFD: controlFD)
        return (s, 0)
    }

    private func runData(_ fd: Int32, _ sid: Data) {
        defer { close(fd) }

        lock.lock()
        let current = session
        lock.unlock()
        guard let s = current, s.id == sid else { return }

        let cs = s.chunkSize
        let payload = UnsafeMutablePointer<UInt8>.allocate(capacity: cs)
        let out = UnsafeMutablePointer<UInt8>.allocate(capacity: cs)
        defer { payload.deallocate(); out.deallocate() }
        var header = [UInt8](repeating: 0, count: 13)

        while true {
            guard readExact(fd, &header, 13) else { return }
            let index = readU32(header, 0)
            if index == 0xFFFF_FFFF { return }
            let flags = header[4]
            let rawLen = Int(readU32(header, 5))
            let payLen = Int(readU32(header, 9))
            guard index < s.chunkCount, rawLen > 0, rawLen <= cs, payLen > 0, payLen <= cs,
                  let f = s.file(forChunk: index) else {
                fail(s, "Odebrano uszkodzone dane."); return
            }

            // oczekiwana długość tego kawałka wynika z rozmiaru pliku
            let offset = UInt64(index - f.firstChunk) * UInt64(cs)
            guard offset < f.size, rawLen == Int(min(UInt64(cs), f.size - offset)) else {
                fail(s, "Odebrano uszkodzone dane."); return
            }

            guard readExact(fd, payload, payLen) else { return }

            var source = UnsafePointer<UInt8>(payload)
            if flags & 1 != 0 {
                let n = compression_decode_buffer(out, cs, payload, payLen, nil, COMPRESSION_ZLIB)
                guard n == rawLen else { fail(s, "Błąd rozpakowywania danych."); return }
                source = UnsafePointer<UInt8>(out)
            } else if payLen != rawLen {
                fail(s, "Odebrano uszkodzone dane."); return
            }

            let ffd = descriptor(for: f)
            guard ffd >= 0, writeAt(ffd, source, rawLen, offset) else {
                fail(s, "Nie mogę zapisać pliku (brak miejsca?)."); return
            }
            note(s, f, raw: rawLen, wire: payLen + 13)
        }
    }

    /// Deskryptor pliku — otwierany przy pierwszym kawałku. Naraz otwartych jest tylko kilka plików,
    /// bo kawałki są rozdawane po kolei.
    private func descriptor(for f: RxFile) -> Int32 {
        lock.lock()
        defer { lock.unlock() }
        if f.fd >= 0 { return f.fd }
        let fd = open(f.url.path, O_WRONLY | O_CREAT, 0o644)
        if fd >= 0 {
            ftruncate(fd, off_t(f.size))
            f.fd = fd
        }
        return fd
    }

    private func writeAt(_ fd: Int32, _ p: UnsafePointer<UInt8>, _ n: Int, _ offset: UInt64) -> Bool {
        var done = 0
        while done < n {
            let r = pwrite(fd, p + done, n - done, off_t(offset) + off_t(done))
            if r < 0 {
                if errno == EINTR { continue }
                return false
            }
            done += r
        }
        return true
    }

    // MARK: - postęp i zakończenie

    private func note(_ s: Session, _ f: RxFile, raw: Int, wire: Int) {
        let now = Date()
        var finishNow = false
        var fdToClose: Int32 = -1
        var big = false
        var pct = 0.0
        var speed = 0.0
        var filesDone = 0
        var pushUI = false

        lock.lock()
        s.received += UInt64(raw)
        s.wire += UInt64(wire)
        f.remaining = f.remaining >= UInt64(raw) ? f.remaining - UInt64(raw) : 0
        if f.remaining == 0 && !f.done {
            f.done = true
            s.filesDone += 1
            fdToClose = f.fd
            f.fd = -1
            big = f.size >= 32 << 20
        }
        if s.received >= s.totalBytes && !s.finished {
            s.finished = true
            finishNow = true
        }
        if finishNow || now.timeIntervalSince(s.lastUI) > 0.25 {
            let dt = max(now.timeIntervalSince(s.lastTime), 0.001)
            let inst = Double(s.received - s.lastBytes) / dt
            s.smoothSpeed = s.smoothSpeed == 0 ? inst : s.smoothSpeed * 0.7 + inst * 0.3
            s.lastBytes = s.received
            s.lastTime = now
            s.lastUI = now
            pct = Double(s.received) / Double(max(s.totalBytes, 1))
            speed = s.smoothSpeed
            filesDone = s.filesDone
            pushUI = true
        }
        lock.unlock()

        if fdToClose >= 0 {
            if big { fsync(fdToClose) }
            close(fdToClose)
        }

        if pushUI {
            let total = s.files.count
            ui {
                self.progress = min(pct, 1)
                self.speedText = String(format: "%.1f MB/s", speed / 1_048_576)
                self.status = "Odbieram: \(filesDone) z \(total) plików"
            }
        }
        if finishNow { finish(s) }
    }

    private func finish(_ s: Session) {
        // potwierdzenie dla komputera: 0x01 | u64 suma bajtów | u16 długość nazwy | nazwa folderu
        var ack: [UInt8] = [1]
        for i in 0..<8 { ack.append(UInt8((s.totalBytes >> UInt64(8 * i)) & 0xFF)) }
        let name = Array(s.folder.lastPathComponent.utf8)
        ack.append(UInt8(name.count & 0xFF))
        ack.append(UInt8((name.count >> 8) & 0xFF))
        ack.append(contentsOf: name)
        _ = writeAll(s.controlFD, ack)

        lock.lock()
        if session === s { session = nil }
        lock.unlock()

        let elapsed = Date().timeIntervalSince(s.startTime)
        let avg = Double(s.totalBytes) / max(elapsed, 0.001) / 1_048_576
        let batch = ReceivedBatch(folder: s.folder.lastPathComponent, fileCount: s.files.count,
                                  size: Int64(clamping: s.totalBytes))
        ui {
            self.progress = 1
            self.status = "Gotowe: \(s.files.count) plików → \(batch.folder)"
            self.speedText = String(format: "średnio %.1f MB/s, %d s", avg, Int(elapsed))
            self.batches.insert(batch, at: 0)
        }
    }

    private func fail(_ s: Session, _ message: String) {
        lock.lock()
        let first = !s.finished
        if first {
            s.finished = true
            if session === s { session = nil }
        }
        lock.unlock()
        guard first else { return }
        cleanupIncomplete(s)
        shutdown(s.controlFD, SHUT_RDWR)
        ui { self.status = message; self.speedText = "" }
    }

    /// Po przerwaniu usuwa pliki odebrane tylko częściowo (byłyby uszkodzone). Pliki gotowe zostają.
    private func cleanupIncomplete(_ s: Session) {
        var toClose: [Int32] = []
        lock.lock()
        for f in s.files where !f.done {
            if f.fd >= 0 {
                toClose.append(f.fd)
                f.fd = -1
            }
        }
        let anyDone = s.filesDone > 0
        lock.unlock()

        for fd in toClose { close(fd) }
        let fm = FileManager.default
        for f in s.files where !f.done { try? fm.removeItem(at: f.url) }
        if !anyDone { try? fm.removeItem(at: s.folder) }
    }

    // MARK: - pomocnicze

    private func ui(_ block: @escaping () -> Void) {
        DispatchQueue.main.async(execute: block)
    }

    private func reply(_ fd: Int32, _ code: UInt8) {
        _ = writeAll(fd, [code])
    }

    /// Jeden element ścieżki: bez separatorów i znaków specjalnych, nigdy "." ani "..".
    private func cleanComponent(_ c: String) -> String {
        var n = c
        for bad in ["/", ":", "\\", "\0"] { n = n.replacingOccurrences(of: bad, with: "_") }
        n = n.trimmingCharacters(in: .whitespaces)
        return (n.isEmpty || n == "." || n == "..") ? "_" : n
    }

    private func uniqueURL(in dir: URL, name: String) -> URL {
        var url = dir.appendingPathComponent(name)
        var i = 1
        while FileManager.default.fileExists(atPath: url.path) {
            url = dir.appendingPathComponent("\(name) (\(i))")
            i += 1
        }
        return url
    }
}

// MARK: - niskopoziomowe funkcje gniazd

func readExact(_ fd: Int32, _ buf: UnsafeMutableRawPointer, _ n: Int) -> Bool {
    var got = 0
    while got < n {
        let r = recv(fd, buf + got, n - got, 0)
        if r > 0 {
            got += r
        } else if r < 0 && errno == EINTR {
            continue
        } else {
            return false
        }
    }
    return true
}

@discardableResult
func writeAll(_ fd: Int32, _ bytes: [UInt8]) -> Bool {
    var sent = 0
    return bytes.withUnsafeBytes { raw -> Bool in
        guard let base = raw.baseAddress else { return true }
        while sent < bytes.count {
            let r = send(fd, base + sent, bytes.count - sent, 0)
            if r < 0 {
                if errno == EINTR { continue }
                return false
            }
            sent += r
        }
        return true
    }
}

func readU16(_ b: [UInt8], _ o: Int) -> UInt16 {
    return UInt16(b[o]) | (UInt16(b[o + 1]) << 8)
}

func readU32(_ b: [UInt8], _ o: Int) -> UInt32 {
    var v: UInt32 = 0
    for i in 0..<4 { v |= UInt32(b[o + i]) << UInt32(8 * i) }
    return v
}

func readU64(_ b: [UInt8], _ o: Int) -> UInt64 {
    var v: UInt64 = 0
    for i in 0..<8 { v |= UInt64(b[o + i]) << UInt64(8 * i) }
    return v
}
