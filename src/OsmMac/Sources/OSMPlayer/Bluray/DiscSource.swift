import Foundation

struct ByteSpan: Equatable {
    var offset: Int
    var length: Int

    /// Translates `length` bytes at `start` of a file stored in `container` into the spans that hold them.
    static func map(_ container: [ByteSpan], start: Int, length: Int) -> [ByteSpan] {
        var result: [ByteSpan] = []
        var cursor = 0, target = start, remaining = length
        for span in container where remaining > 0 {
            let end = cursor + span.length
            if end > target {
                let skip = target - cursor
                let take = min(remaining, span.length - skip)
                result.append(ByteSpan(offset: span.offset + skip, length: take))
                target += take
                remaining -= take
            }
            cursor = end
        }
        return result
    }
}

struct DiscError: LocalizedError {
    let message: String
    /// The image was readable but is no Blu-ray (a DVD, for example).
    let notBluray: Bool
    init(_ message: String, notBluray: Bool = false) {
        self.message = message
        self.notBluray = notBluray
    }
    var errorDescription: String? { message }
}

/// Random access to a remote ISO over HTTP Range. OSM auth headers stay on the origin server and never
/// reach the CDN behind a 302; the resolved CDN link is reused until it expires (401/403/410).
final class DiscSource: NSObject, URLSessionDataDelegate {
    private static let blockSize = 256 * 1024
    private static let maxCachedBlocks = 128   // 32 MiB of UDF / MPLS / CLPI metadata

    private let origin: URL
    private let headers: [String: String]
    private let userAgent: String
    private var session: URLSession!

    private let lock = NSLock()
    private var resolved: URL?
    private var size = 0
    private var closed = false
    private var readers: [Int: RangeReader] = [:]
    private var blocks: [Int: [UInt8]] = [:]
    private var blockOrder: [Int] = []

    init(url: URL, headers: [String: String], userAgent: String) {
        origin = url
        self.headers = headers
        self.userAgent = userAgent
        super.init()
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 30
        config.connectionProxyDictionary = [:]             // Same direct connection mpv uses for other videos.
        config.urlCache = nil
        session = URLSession(configuration: config, delegate: self, delegateQueue: nil)
    }

    var totalSize: Int { lock.withLock { size } }

    func close() {
        let active = lock.withLock { () -> [RangeReader] in
            closed = true
            defer { readers.removeAll() }
            return Array(readers.values)
        }
        active.forEach { $0.finish(DiscError("原盘已关闭")) }
        session.invalidateAndCancel()
    }

    // MARK: - Small cached reads (file system metadata)

    /// Returns fewer bytes only at the end of the image.
    func read(_ offset: Int, _ length: Int) throws -> [UInt8] {
        guard offset >= 0, length > 0 else { return [] }
        var out: [UInt8] = []
        out.reserveCapacity(length)
        while out.count < length {
            let at = offset + out.count
            let base = at / Self.blockSize * Self.blockSize
            let block = try self.block(base)
            guard at - base < block.count else { break }
            out += block[(at - base)..<min(block.count, at - base + length - out.count)]
        }
        return out
    }

    /// Loads scattered metadata with as few requests as possible. Best effort: read() fetches what is missing.
    func prefetch(_ spans: [ByteSpan]) {
        let bs = Self.blockSize
        var merged: [(start: Int, end: Int)] = []
        for span in spans.filter({ $0.length > 0 }).sorted(by: { $0.offset < $1.offset }) {
            let start = span.offset / bs * bs
            let end = (span.offset + span.length + bs - 1) / bs * bs
            if let last = merged.last, start <= last.end + bs, max(last.end, end) - last.start <= 4 * 1024 * 1024 {
                merged[merged.count - 1].end = max(last.end, end)
            } else {
                merged.append((start, end))
            }
        }
        for (start, end) in merged {
            let missing = lock.withLock { stride(from: start, to: end, by: bs).contains { blocks[$0] == nil } }
            guard missing, let data = try? fetch(start, end - start) else { continue }
            for rel in stride(from: 0, to: data.count, by: bs) {
                store(start + rel, Array(data[rel..<min(data.count, rel + bs)]))
            }
        }
    }

    private func block(_ base: Int) throws -> [UInt8] {
        if let hit = lock.withLock({ blocks[base] }) { return hit }
        let data = try fetch(base, Self.blockSize)
        store(base, data)
        return data
    }

    private func store(_ base: Int, _ data: [UInt8]) {
        lock.withLock {
            if blocks.updateValue(data, forKey: base) == nil { blockOrder.append(base) }
            if blockOrder.count > Self.maxCachedBlocks { blocks[blockOrder.removeFirst()] = nil }
        }
    }

    private func fetch(_ start: Int, _ length: Int) throws -> [UInt8] {
        let total = totalSize
        let end = total > 0 ? min(total, start + length) : start + length
        guard end > start else { return [] }
        var lastError: Error = DiscError("读取原盘失败")
        for _ in 0..<2 {
            do {
                let reader = try open(start, end: end)
                defer { reader.cancel() }
                var out: [UInt8] = []
                out.reserveCapacity(end - start)
                while out.count < end - start {
                    let chunk = try reader.read(max: end - start - out.count)
                    if chunk.isEmpty { break }
                    out += chunk
                }
                // The very first read may run past the end of a tiny image; the size is known afterwards.
                if out.count == min(end, max(totalSize, start)) - start { return out }
                lastError = DiscError("原盘数据不完整")
            } catch {
                lastError = error
            }
        }
        throw lastError
    }

    // MARK: - Streaming reads

    /// Requests `start..<end` and waits for the response headers.
    func open(_ start: Int, end: Int) throws -> RangeReader {
        for _ in 0..<2 {
            let target = lock.withLock { resolved } ?? origin
            var request = URLRequest(url: target)
            request.setValue("bytes=\(start)-\(end - 1)", forHTTPHeaderField: "Range")
            authorize(&request)
            let task = session.dataTask(with: request)
            let reader = RangeReader(task: task)
            let accepted = lock.withLock { () -> Bool in
                if !closed { readers[task.taskIdentifier] = reader }
                return !closed
            }
            guard accepted else { throw DiscError("原盘已关闭") }
            task.resume()

            let response: HTTPURLResponse
            do { response = try reader.waitForResponse() } catch { reader.cancel(); throw error }
            switch response.statusCode {
            case 206:
                // Content-Range: bytes 0-1/25000000000
                let parts = (response.value(forHTTPHeaderField: "Content-Range") ?? "")
                    .split(whereSeparator: { " -/".contains($0) })
                guard parts.count == 4, Int(parts[1]) == start else {
                    reader.cancel()
                    throw DiscError("原盘服务器返回的 Range 不正确")
                }
                if let total = Int(parts[3]) { lock.withLock { size = total } }
                return reader
            case 401, 403, 410:
                reader.cancel()
                let expired = lock.withLock { () -> Bool in
                    defer { resolved = nil }
                    return resolved != nil
                }
                if !expired { throw DiscError("原盘地址无权访问（HTTP \(response.statusCode)）") }
            default:
                reader.cancel()
                throw DiscError("原盘服务器不支持 Range 随机读取（HTTP \(response.statusCode)）")
            }
        }
        throw DiscError("原盘直链已过期且重新解析失败")
    }

    private func authorize(_ request: inout URLRequest) {
        request.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        request.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
        guard let url = request.url, url.scheme == origin.scheme, url.host == origin.host, url.port == origin.port else { return }
        for (key, value) in headers { request.setValue(value, forHTTPHeaderField: key) }
    }

    // MARK: - URLSession delegate

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        guard let url = request.url else { completionHandler(nil); return }
        var next = URLRequest(url: url)
        next.setValue(task.originalRequest?.value(forHTTPHeaderField: "Range"), forHTTPHeaderField: "Range")
        authorize(&next)
        lock.withLock { resolved = url }
        completionHandler(next)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                    completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        lock.withLock { readers[dataTask.taskIdentifier] }?.receive(response as? HTTPURLResponse)
        completionHandler(.allow)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        lock.withLock { readers[dataTask.taskIdentifier] }?.receive(data)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        lock.withLock { readers.removeValue(forKey: task.taskIdentifier) }?.finish(error)
    }

    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        InsecureTLSDelegate().urlSession(session, didReceive: challenge, completionHandler: completionHandler)
    }
}

/// One HTTP response consumed by blocking reads. URLSession keeps downloading no matter how slowly it is
/// read (suspending the task does not help), so callers must request bounded ranges.
final class RangeReader {
    private static let stallTimeout: TimeInterval = 12   // Below mpv's --network-timeout=20.

    private let task: URLSessionDataTask
    private let condition = NSCondition()
    private var chunks: [Data] = []
    private var response: HTTPURLResponse?
    private var finished = false
    private var error: Error?

    init(task: URLSessionDataTask) { self.task = task }

    func waitForResponse() throws -> HTTPURLResponse {
        condition.lock(); defer { condition.unlock() }
        let deadline = Date().addingTimeInterval(Self.stallTimeout)
        while response == nil {
            if finished { throw error ?? DiscError("原盘服务器没有响应") }
            if !condition.wait(until: deadline) { throw DiscError("连接原盘服务器超时") }
        }
        return response!
    }

    /// Blocks until data arrives; empty means the response ended.
    func read(max: Int) throws -> Data {
        condition.lock(); defer { condition.unlock() }
        let deadline = Date().addingTimeInterval(Self.stallTimeout)
        while chunks.isEmpty {
            if finished {
                if let error { throw error }
                return Data()
            }
            if !condition.wait(until: deadline) { throw DiscError("读取原盘超时") }
        }
        var chunk = chunks.removeFirst()
        if chunk.count > max {
            chunks.insert(chunk.dropFirst(max), at: 0)
            chunk = chunk.prefix(max)
        }
        return chunk
    }

    func cancel() {
        finish(DiscError("读取已取消"))
        task.cancel()
    }

    fileprivate func receive(_ response: HTTPURLResponse?) {
        condition.lock(); defer { condition.unlock() }
        self.response = response
        condition.broadcast()
    }

    fileprivate func receive(_ data: Data) {
        condition.lock(); defer { condition.unlock() }
        guard !finished, !data.isEmpty else { return }
        chunks.append(data)
        condition.broadcast()
    }

    fileprivate func finish(_ error: Error?) {
        condition.lock(); defer { condition.unlock() }
        guard !finished else { return }
        finished = true
        self.error = error
        condition.broadcast()
    }
}
