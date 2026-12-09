import Foundation

/// Same-origin relay used by plain-HTTP OSM pages: subscribes to /api/tv/DesktopPlayer/Events (SSE)
/// for each paired server and posts state/events to /api/tv/DesktopPlayer/Report (ServerRelayClient.cs).
final class ServerRelayClient {
    var onStatusChanged: (() -> Void)?

    private let settings: AppSettings
    private let player: PlayerController
    private let stream = makeSession(timeout: 0)
    private let http = makeSession(timeout: 5)
    private var workers: [String: Task<Void, Never>] = [:]
    private var activeSource: PairedServerEntry?
    private var stateTimer: Timer?

    var connectedCount: Int { workers.count }

    init(settings: AppSettings, player: PlayerController) {
        self.settings = settings
        self.player = player
        stateTimer = Timer.scheduledTimer(withTimeInterval: 1.2, repeats: true) { [weak self] _ in
            self?.pushStateIfActive()
        }
    }

    func startSavedServers() {
        settings.pairedServers.forEach { ensureWorker($0, forceRestart: false) }
    }

    /// Called for /pair, /play and protocol launches that carry apiOrigin + clientId + token.
    func maybePair(from command: BridgeMessage) {
        let token = command.token ?? command.headers?["X-Emby-Token"] ?? ""
        let origin = (command.apiOrigin ?? "").trimmingCharacters(in: .whitespaces).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        let cid = (command.clientId ?? "").trimmingCharacters(in: .whitespaces)
        let tok = token.trimmingCharacters(in: .whitespaces)
        guard !origin.isEmpty, !cid.isEmpty, !tok.isEmpty else { return }
        let entry = PairedServerEntry(apiOrigin: origin, clientId: cid, token: tok)
        settings.upsertPairedServer(entry)
        ensureWorker(entry, forceRestart: true)
    }

    func playerAction(_ type: String, _ sessionId: String) {
        guard let source = activeSource else { return }
        post(source, state: player.snapshot(), event: ["type": type, "sessionId": sessionId], attempts: 3)
        if type == "closed" { activeSource = nil }
    }

    private func pushStateIfActive() {
        guard let source = activeSource, player.isPlayingActive else { return }
        post(source, state: player.snapshot(), event: nil, attempts: 1)
    }

    private func ensureWorker(_ entry: PairedServerEntry, forceRestart: Bool) {
        let key = "\(entry.apiOrigin)|\(entry.clientId)"
        if let existing = workers[key] {
            if !forceRestart { return }
            existing.cancel()
        }
        workers[key] = Task { [weak self] in await self?.runWorker(entry) }
        onStatusChanged?()
    }

    private func runWorker(_ entry: PairedServerEntry) async {
        var delay: UInt64 = 1500
        let ver = AppVersion.current.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        let cid = entry.clientId.addingPercentEncoding(withAllowedCharacters: .alphanumerics) ?? ""
        let tok = entry.token.addingPercentEncoding(withAllowedCharacters: .alphanumerics) ?? ""
        while !Task.isCancelled {
            do {
                guard let url = URL(string: "\(entry.apiOrigin)/api/tv/DesktopPlayer/Events?ClientId=\(cid)&Version=\(ver)&X-Emby-Token=\(tok)") else { return }
                var req = URLRequest(url: url)
                req.setValue("text/event-stream", forHTTPHeaderField: "Accept")
                req.setValue(entry.token, forHTTPHeaderField: "X-Emby-Token")
                let (bytes, response) = try await stream.bytes(for: req)
                let status = (response as? HTTPURLResponse)?.statusCode ?? 0
                if status == 401 || status == 403 { break }   // wait for the browser to re-pair
                guard (200..<300).contains(status) else { throw URLError(.badServerResponse) }
                delay = 1500

                // Parse SSE by hand: AsyncBytes.lines drops the blank lines that terminate events.
                var line = Data()
                var eventName = ""
                var payload = ""
                for try await byte in bytes {
                    if byte != 0x0A { line.append(byte); continue }
                    var text = String(decoding: line, as: UTF8.self)
                    line.removeAll(keepingCapacity: true)
                    if text.hasSuffix("\r") { text.removeLast() }
                    if text.isEmpty {
                        if eventName == "command", !payload.isEmpty {
                            let data = Data(payload.utf8)
                            await MainActor.run { self.handleCommand(entry, data) }
                        }
                        eventName = ""
                        payload = ""
                    } else if text.hasPrefix("event:") {
                        eventName = text.dropFirst(6).trimmingCharacters(in: .whitespaces)
                    } else if text.hasPrefix("data:") {
                        if !payload.isEmpty { payload += "\n" }
                        payload += text.dropFirst(5).trimmingCharacters(in: .whitespaces)
                    }
                }
            } catch {
                if Task.isCancelled { break }
                try? await Task.sleep(nanoseconds: delay * 1_000_000)
                delay = min(delay * 2, 10_000)
            }
        }
        await MainActor.run {
            let key = "\(entry.apiOrigin)|\(entry.clientId)"
            if Task.isCancelled == false { self.workers[key] = nil }
            self.onStatusChanged?()
        }
    }

    private func handleCommand(_ source: PairedServerEntry, _ data: Data) {
        guard let msg = BridgeMessage.decode(data), !msg.type.isEmpty else { return }
        if msg.type.lowercased() == "play", msg.url?.isEmpty == false {
            activeSource = source
            player.play(msg)
            pushStateIfActive()
        } else {
            player.update(msg)
        }
    }

    private func post(_ source: PairedServerEntry, state: PlayerSnapshot, event: [String: String]?, attempts: Int) {
        guard let url = URL(string: "\(source.apiOrigin)/api/tv/DesktopPlayer/Report"),
              let stateObj = try? JSONSerialization.jsonObject(with: jsonData(state)) else { return }
        var payload: [String: Any] = ["ClientId": source.clientId, "State": stateObj]
        payload["Event"] = event ?? NSNull()
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.setValue(source.token, forHTTPHeaderField: "X-Emby-Token")
        req.httpBody = try? JSONSerialization.data(withJSONObject: payload)
        let http = self.http
        Task {
            for attempt in 0..<attempts {
                if let (_, res) = try? await http.data(for: req), let code = (res as? HTTPURLResponse)?.statusCode,
                   (200..<300).contains(code) || code == 401 || code == 403 {
                    return
                }
                if attempt + 1 < attempts { try? await Task.sleep(nanoseconds: attempt == 0 ? 350_000_000 : 900_000_000) }
            }
        }
    }
}
