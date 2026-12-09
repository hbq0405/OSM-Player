import Foundation
import Network

struct HTTPRequest {
    var method: String
    var path: String
    var query: [String: String]
    var headers: [String: String]   // lower-cased keys
    var body: Data
}

struct HTTPResponse {
    var status: Int
    var body: Data
}

/// Minimal HTTP/1.1 server bound to 127.0.0.1, one request per connection.
/// Serves the same endpoints as the Windows player: /health, /state, /play, /command, /pair.
final class LocalApiServer {
    private let port: UInt16
    private let handler: (HTTPRequest) -> HTTPResponse
    private var listener: NWListener?
    private let queue = DispatchQueue(label: "osm.local-api")

    init(port: Int, handler: @escaping (HTTPRequest) -> HTTPResponse) {
        self.port = UInt16(port)
        self.handler = handler
    }

    func start() throws {
        let params = NWParameters.tcp
        params.allowLocalEndpointReuse = true
        params.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: NWEndpoint.Port(rawValue: port)!)
        let listener = try NWListener(using: params)
        listener.newConnectionHandler = { [weak self] conn in self?.accept(conn) }
        listener.stateUpdateHandler = { state in
            if case .failed(let err) = state { Log.write("local api failed: \(err)") }
        }
        listener.start(queue: queue)
        self.listener = listener
    }

    func stop() {
        listener?.cancel()
        listener = nil
    }

    private func accept(_ conn: NWConnection) {
        conn.start(queue: queue)
        receive(conn, buffer: Data())
    }

    private func receive(_ conn: NWConnection, buffer: Data) {
        conn.receive(minimumIncompleteLength: 1, maximumLength: 64 * 1024) { [weak self] data, _, isComplete, error in
            guard let self else { conn.cancel(); return }
            var buf = buffer
            if let data { buf.append(data) }
            if buf.count > 4 * 1024 * 1024 || error != nil { conn.cancel(); return }
            if let req = Self.parse(buf) {
                self.respond(conn, req)
            } else if isComplete {
                conn.cancel()
            } else {
                self.receive(conn, buffer: buf)
            }
        }
    }

    /// Returns nil until the full header block and Content-Length body have arrived.
    private static func parse(_ buf: Data) -> HTTPRequest? {
        guard let headerEnd = buf.range(of: Data("\r\n\r\n".utf8)) else { return nil }
        let head = String(decoding: buf[..<headerEnd.lowerBound], as: UTF8.self)
        var lines = head.components(separatedBy: "\r\n")
        let parts = lines.removeFirst().split(separator: " ")
        guard parts.count >= 2 else { return nil }
        var headers: [String: String] = [:]
        for line in lines {
            guard let colon = line.firstIndex(of: ":") else { continue }
            headers[line[..<colon].trimmingCharacters(in: .whitespaces).lowercased()] =
                line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
        }
        let length = Int(headers["content-length"] ?? "0") ?? 0
        let bodyStart = headerEnd.upperBound
        guard buf.count - bodyStart >= length else { return nil }
        let comps = URLComponents(string: String(parts[1]))
        var query: [String: String] = [:]
        for item in comps?.queryItems ?? [] { query[item.name] = item.value ?? "" }
        return HTTPRequest(
            method: String(parts[0]).uppercased(),
            path: comps?.path ?? String(parts[1]),
            query: query,
            headers: headers,
            body: buf.subdata(in: bodyStart..<(bodyStart + length)))
    }

    private func respond(_ conn: NWConnection, _ req: HTTPRequest) {
        let res = req.method == "OPTIONS" ? HTTPResponse(status: 204, body: Data()) : handler(req)
        let origin = req.headers["origin"].flatMap { $0.isEmpty ? nil : $0 } ?? "*"
        var head = "HTTP/1.1 \(res.status) \(Self.reason(res.status))\r\n"
        head += "Access-Control-Allow-Origin: \(origin)\r\n"
        head += "Vary: Origin\r\n"
        head += "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n"
        head += "Access-Control-Allow-Headers: Content-Type\r\n"
        head += "Access-Control-Allow-Private-Network: true\r\n"
        head += "Cache-Control: no-store\r\n"
        if res.status != 204 { head += "Content-Type: application/json; charset=utf-8\r\n" }
        head += "Content-Length: \(res.body.count)\r\n"
        head += "Connection: close\r\n\r\n"
        var out = Data(head.utf8)
        out.append(res.body)
        conn.send(content: out, completion: .contentProcessed { _ in conn.cancel() })
    }

    private static func reason(_ status: Int) -> String {
        switch status {
        case 200: return "OK"
        case 204: return "No Content"
        case 400: return "Bad Request"
        case 404: return "Not Found"
        default: return "Internal Server Error"
        }
    }
}

enum Log {
    private static let url = AppSettings.directory.appendingPathComponent("player.log")
    private static let lock = NSLock()

    static func write(_ message: String) {
        lock.lock(); defer { lock.unlock() }
        let line = "\(ISO8601DateFormatter().string(from: Date())) \(message)\n"
        try? FileManager.default.createDirectory(at: AppSettings.directory, withIntermediateDirectories: true)
        if let h = try? FileHandle(forWritingTo: url) {
            h.seekToEndOfFile()
            h.write(Data(line.utf8))
            try? h.close()
        } else {
            try? Data(line.utf8).write(to: url)
        }
    }
}
