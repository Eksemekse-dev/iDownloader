import Foundation
import Compression
import Darwin

struct ReceivedFile: Identifiable {
    let id = UUID()
    let name: String
    let size: Int64
}

/// Jeden trwający transfer.
final class Session {
    let id: Data
    let name: String
    let size: UInt64
    let chunkSize: Int
    let chunkCount: UInt32
    let fileFD: Int32
    let url: URL
    let controlFD: Int32

    // zmieniane wyłącznie pod blokadą Receiver.lock
    var received: UInt64 = 0
    var wire: UInt64 = 0
    var finished = false
    let startTime = Date()
    var lastUI = Date.distantPast
    var lastBytes: UInt64 = 0
    var lastTime = Date()
    var smoothSpeed: Double = 0

    init(id: Data, name: String, size: UInt64, chunkSize: Int, chunkCount: UInt32,
         fileFD: Int32, url: URL, controlFD: Int32) {
        self.id = id
        self.name = name
        self.size = size
        self.chunkSize = chunkSize
        self.chunkCount = chunkCount
        self.fileFD = fileFD
        self.url = url
        self.controlFD = controlFD
    }

    func write(_ p: UnsafePointer<UInt8>, _ n: Int, offset: Int64) -> Bool {
        var done = 0
        while done < n {
            let r = pwrite(fileFD, p + done, n - done, off_t(offset) + off_t(done))
            if r < 0 {
                if errno == EINTR { continue }
                return false
            }
            done += r
        }
        return true
    }
}

/// Odbiornik: nasłuchuje na porcie TCP i przyjmuje plik od komputera
/// (przez tunel usbmuxd na kablu USB — albo zwykłym TCP).
final class Receiver: ObservableObject {
    @Published var status = "Czekam na komputer…"
    @Published var progress = 0.0
    @Published var speedText = ""
    @Published var files: [ReceivedFile] = []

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
        guard readExact(fd, &hello, 21),
              hello[0] == 0x49, hello[1] == 0x44, hello[2] == 0x4C, hello[3] == 0x31 else {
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
        var lenBytes = [UInt8](repeating: 0, count: 2)
        guard readExact(fd, &lenBytes, 2) else { close(fd); return }
        let nameLen = Int(lenBytes[0]) | (Int(lenBytes[1]) << 8)
        guard nameLen > 0, nameLen < 1024 else { reply(fd, 3); close(fd); return }

        var meta = [UInt8](repeating: 0, count: nameLen + 16)
        guard readExact(fd, &meta, nameLen + 16) else { close(fd); return }
        let rawName = String(decoding: meta[0..<nameLen], as: UTF8.self)
        let size = readU64(meta, nameLen)
        let chunkSize = Int(readU32(meta, nameLen + 8))
        let chunkCount = readU32(meta, nameLen + 12)

        guard size > 0, chunkSize >= 65536, chunkSize <= 64 << 20,
              UInt64(chunkCount) == (size + UInt64(chunkSize) - 1) / UInt64(chunkSize) else {
            reply(fd, 3); close(fd); return
        }

        lock.lock()
        let busy = session != nil
        lock.unlock()
        if busy { reply(fd, 1); close(fd); return }

        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
        let free = (try? docs.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]))?
            .volumeAvailableCapacityForImportantUsage ?? Int64.max
        if free < Int64(clamping: size) + 50_000_000 { reply(fd, 2); close(fd); return }

        let url = uniqueURL(in: docs, name: sanitize(rawName))
        let ffd = open(url.path, O_WRONLY | O_CREAT | O_TRUNC, 0o644)
        if ffd < 0 { reply(fd, 3); close(fd); return }
        ftruncate(ffd, off_t(size))

        let s = Session(id: sid, name: url.lastPathComponent, size: size, chunkSize: chunkSize,
                        chunkCount: chunkCount, fileFD: ffd, url: url, controlFD: fd)
        lock.lock()
        if session != nil {
            lock.unlock()
            close(ffd)
            try? FileManager.default.removeItem(at: url)
            reply(fd, 1); close(fd); return
        }
        session = s
        lock.unlock()

        reply(fd, 0)
        ui {
            self.progress = 0
            self.speedText = ""
            self.status = "Odbieram: \(s.name)"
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
            close(s.fileFD)
            try? FileManager.default.removeItem(at: s.url)
            ui { self.status = "Przerwano — plik nie został odebrany w całości."; self.speedText = "" }
        }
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
            guard index < s.chunkCount, rawLen > 0, rawLen <= cs, payLen > 0, payLen <= cs else {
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

            let offset = Int64(index) * Int64(cs)
            guard s.write(source, rawLen, offset: offset) else {
                fail(s, "Nie mogę zapisać pliku (brak miejsca?)."); return
            }
            note(s, raw: rawLen, wire: payLen + 13)
        }
    }

    // MARK: - postęp i zakończenie

    private func note(_ s: Session, raw: Int, wire: Int) {
        let now = Date()
        var finishNow = false
        var pct = 0.0
        var speed = 0.0
        var pushUI = false

        lock.lock()
        s.received += UInt64(raw)
        s.wire += UInt64(wire)
        if s.received >= s.size && !s.finished {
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
            pct = Double(s.received) / Double(s.size)
            speed = s.smoothSpeed
            pushUI = true
        }
        lock.unlock()

        if pushUI {
            ui {
                self.progress = min(pct, 1)
                self.speedText = String(format: "%.1f MB/s", speed / 1_048_576)
            }
        }
        if finishNow { finish(s) }
    }

    private func finish(_ s: Session) {
        fsync(s.fileFD)
        close(s.fileFD)
        var done = [UInt8](repeating: 0, count: 9)
        done[0] = 1
        for i in 0..<8 { done[1 + i] = UInt8((s.size >> UInt64(8 * i)) & 0xFF) }
        _ = writeAll(s.controlFD, done)

        lock.lock()
        if session === s { session = nil }
        lock.unlock()

        let elapsed = Date().timeIntervalSince(s.startTime)
        let avg = Double(s.size) / max(elapsed, 0.001) / 1_048_576
        ui {
            self.progress = 1
            self.status = "Gotowe: \(s.name)"
            self.speedText = String(format: "średnio %.1f MB/s, %d s", avg, Int(elapsed))
            self.files.insert(ReceivedFile(name: s.name, size: Int64(clamping: s.size)), at: 0)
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
        close(s.fileFD)
        try? FileManager.default.removeItem(at: s.url)
        shutdown(s.controlFD, SHUT_RDWR)
        ui { self.status = message; self.speedText = "" }
    }

    // MARK: - pomocnicze

    private func ui(_ block: @escaping () -> Void) {
        DispatchQueue.main.async(execute: block)
    }

    private func reply(_ fd: Int32, _ code: UInt8) {
        _ = writeAll(fd, [code])
    }

    private func sanitize(_ name: String) -> String {
        var n = (name as NSString).lastPathComponent
        for bad in ["/", ":", "\\", "\0"] { n = n.replacingOccurrences(of: bad, with: "_") }
        n = n.trimmingCharacters(in: .whitespaces)
        return n.isEmpty || n.hasPrefix(".") ? "plik" : n
    }

    private func uniqueURL(in dir: URL, name: String) -> URL {
        var url = dir.appendingPathComponent(name)
        let base = (name as NSString).deletingPathExtension
        let ext = (name as NSString).pathExtension
        var i = 1
        while FileManager.default.fileExists(atPath: url.path) {
            let candidate = ext.isEmpty ? "\(base) (\(i))" : "\(base) (\(i)).\(ext)"
            url = dir.appendingPathComponent(candidate)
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
