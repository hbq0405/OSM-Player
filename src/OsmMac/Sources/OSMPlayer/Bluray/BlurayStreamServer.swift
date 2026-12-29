import Foundation

/// Serves the selected Blu-ray title to mpv as a seekable M2TS over HTTP on a random 127.0.0.1 port.
/// mpv runs as a separate process, so it cannot read the disc through a stream callback like on Windows.
final class BlurayStreamServer {
    private let listener: Int32
    private let port: UInt16
    private let lock = NSLock()
    private var path = ""
    private var title: BlurayTitleStream?

    init() throws {
        let listener = socket(AF_INET, SOCK_STREAM, 0)
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let ok = withUnsafeMutablePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(listener, $0, length) == 0 && listen(listener, 8) == 0 && getsockname(listener, $0, &length) == 0
            }
        }
        guard ok else {
            Darwin.close(listener)
            throw DiscError("无法启动本机原盘流服务")
        }
        self.listener = listener
        port = UInt16(bigEndian: addr.sin_port)
        Thread.detachNewThread { [weak self] in
            while true {
                let client = accept(listener, nil, nil)
                if client < 0 {
                    if errno == EINTR || errno == ECONNABORTED { continue }
                    return
                }
                Thread.detachNewThread {
                    self?.serve(client)
                    Darwin.close(client)
                }
            }
        }
    }

    /// Replaces the served title. The random path keeps other local programs from reading the disc.
    func publish(_ title: BlurayTitleStream) -> String {
        lock.withLock {
            self.title = title
            path = "/\(UUID().uuidString).m2ts"
            return "http://127.0.0.1:\(port)\(path)"
        }
    }

    func unpublish() {
        lock.withLock { title = nil; path = "" }
    }

    private func serve(_ client: Int32) {
        var one: Int32 = 1
        setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))
        guard let request = readRequest(client) else { return }
        let lines = request.components(separatedBy: "\r\n")
        let parts = lines[0].split(separator: " ")
        guard parts.count >= 2, parts[0] == "GET",
              let title = lock.withLock({ self.path == parts[1] ? self.title : nil }) else {
            _ = send(client, Array("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".utf8))
            return
        }

        // Range: bytes=start-[end]
        let range = lines.first { $0.lowercased().hasPrefix("range:") }?.split(separator: "=").last?.split(separator: "-", omittingEmptySubsequences: false)
        let start = range?.first.flatMap { Int($0) } ?? 0
        let end = min(title.length, (range?.last.flatMap { Int($0) } ?? title.length - 1) + 1)
        guard start >= 0, start < end else {
            _ = send(client, Array("HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */\(title.length)\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".utf8))
            return
        }
        var head = range == nil ? "HTTP/1.1 200 OK\r\n" : "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes \(start)-\(end - 1)/\(title.length)\r\n"
        head += "Content-Type: video/mp2t\r\nAccept-Ranges: bytes\r\nContent-Length: \(end - start)\r\nConnection: close\r\n\r\n"
        guard send(client, Array(head.utf8)) else { return }

        let reader = TitleReader(title, from: start)
        defer { reader.close() }
        var left = end - start
        do {
            while left > 0 {
                let data = try reader.next()
                guard send(client, data.prefix(left)) else { return }   // mpv seeked or stopped
                left -= min(left, data.count)
            }
        } catch {
            Log.write("bluray read failed: \(error.localizedDescription)")
        }
    }

    private func readRequest(_ client: Int32) -> String? {
        var data = Data()
        var chunk = [UInt8](repeating: 0, count: 4096)
        while data.count < 64 * 1024 {
            let n = recv(client, &chunk, chunk.count, 0)
            guard n > 0 else { return nil }
            data.append(contentsOf: chunk[0..<n])
            if data.range(of: Data("\r\n\r\n".utf8)) != nil { return String(decoding: data, as: UTF8.self) }
        }
        return nil
    }

    private func send<Bytes: Collection>(_ client: Int32, _ bytes: Bytes) -> Bool where Bytes.Element == UInt8 {
        bytes.withContiguousStorageIfAvailable { raw in
            var offset = 0
            while offset < raw.count {
                let n = Darwin.send(client, raw.baseAddress! + offset, raw.count - offset, 0)
                if n < 0 && errno == EINTR { continue }
                if n <= 0 { return false }
                offset += n
            }
            return true
        } ?? send(client, Array(bytes))
    }
}

/// Sequential reader over a title: whole 192-byte packets from the ISO, timestamps shifted per clip.
private final class TitleReader {
    private let title: BlurayTitleStream
    private var position: Int       // Next byte to fetch; packet-aligned except inside `partial`.
    private var skip: Int           // Bytes before the requested offset in the first packet.
    private var partial: [UInt8] = []
    private var reader: RangeReader?
    private var readerOffset = -1   // ISO offset of the reader's next byte.
    private var readerEnd = -1
    /// Upper bound for what a paused movie keeps in memory.
    private static let chunkSize = 32 * 1024 * 1024

    init(_ title: BlurayTitleStream, from offset: Int) {
        self.title = title
        position = offset / 192 * 192
        skip = offset % 192
    }

    func close() { reader?.cancel() }

    func next() throws -> ArraySlice<UInt8> {
        while true {
            let first = position - partial.count
            var data = partial
            data += try fetch()
            let whole = data.count / 192 * 192
            partial = Array(data[whole...])
            guard whole > 0 else { continue }
            data.removeLast(data.count - whole)
            shiftTimestamps(&data, first)
            defer { skip = 0 }
            return data[skip...]
        }
    }

    /// Continues the current chunk, requests the next one, or reconnects after a break.
    private func fetch() throws -> Data {
        guard let span = ByteSpan.map(title.spans, start: position, length: title.length - position).first else {
            throw DiscError("读取越过标题末尾")
        }
        var failure: Error = DiscError("原盘连接中断")
        for attempt in 0..<3 {
            if attempt > 0 { Thread.sleep(forTimeInterval: Double(attempt) * 0.5) }
            do {
                if reader == nil || readerOffset != span.offset || readerOffset == readerEnd {
                    reader?.cancel()
                    reader = nil
                    readerOffset = span.offset
                    readerEnd = span.offset + min(span.length, Self.chunkSize)
                    reader = try title.source.open(readerOffset, end: readerEnd)
                }
                let data = try reader!.read(max: min(span.length, 256 * 1024))
                if !data.isEmpty {
                    readerOffset += data.count
                    position += data.count
                    return data
                }
            } catch {
                failure = error
            }
            reader?.cancel()
            reader = nil
        }
        throw failure
    }

    private func shiftTimestamps(_ data: inout [UInt8], _ first: Int) {
        guard title.clips.count > 1 else { return }
        var clip = title.clips.lastIndex { $0.start <= first }!
        data.withUnsafeMutableBufferPointer { raw in
            for offset in stride(from: 0, to: raw.count, by: 192) {
                while clip + 1 < title.clips.count, title.clips[clip + 1].start <= first + offset { clip += 1 }
                MpegTimestamps.shift(raw.baseAddress! + offset + 4, by: title.clips[clip].shift)
            }
        }
    }
}

enum MpegTimestamps {
    private static let mask = (1 << 33) - 1

    /// Adds `delta` (90 kHz) to the PCR, PTS and DTS of one 188-byte transport packet.
    static func shift(_ p: UnsafeMutablePointer<UInt8>, by delta: Int) {
        guard p[0] == 0x47 else { return }
        var payload = 4
        if p[3] & 0x20 != 0 {
            let length = Int(p[4])
            if length >= 7, p[5] & 0x10 != 0 {
                let pcr = Int(p[6]) << 25 | Int(p[7]) << 17 | Int(p[8]) << 9 | Int(p[9]) << 1 | Int(p[10]) >> 7
                let value = (pcr + delta) & mask
                p[6] = UInt8(value >> 25)
                p[7] = UInt8(value >> 17 & 0xFF)
                p[8] = UInt8(value >> 9 & 0xFF)
                p[9] = UInt8(value >> 1 & 0xFF)
                p[10] = UInt8(value & 1) << 7 | p[10] & 0x7F
            }
            payload += 1 + length
        }
        // PES header: only at a payload unit start, and only for stream ids that carry timestamps.
        guard p[3] & 0x10 != 0, p[1] & 0x40 != 0, payload + 14 <= 188,
              p[payload] == 0, p[payload + 1] == 0, p[payload + 2] == 1 else { return }
        let id = p[payload + 3]
        guard id == 0xBD || id == 0xFD || (0xC0...0xEF).contains(id), p[payload + 6] & 0xC0 == 0x80 else { return }
        let flags = p[payload + 7] >> 6
        if flags & 2 != 0 { shiftField(p + payload + 9, delta) }
        if flags == 3, payload + 19 <= 188 { shiftField(p + payload + 14, delta) }
    }

    private static func shiftField(_ p: UnsafeMutablePointer<UInt8>, _ delta: Int) {
        let old = Int(p[0] >> 1 & 7) << 30 | Int(p[1]) << 22 | Int(p[2] >> 1) << 15 | Int(p[3]) << 7 | Int(p[4] >> 1)
        let value = (old + delta) & mask
        p[0] = p[0] & 0xF1 | UInt8(value >> 30) << 1
        p[1] = UInt8(value >> 22 & 0xFF)
        p[2] = UInt8(value >> 15 & 0x7F) << 1 | 1
        p[3] = UInt8(value >> 7 & 0xFF)
        p[4] = UInt8(value & 0x7F) << 1 | 1
    }
}
