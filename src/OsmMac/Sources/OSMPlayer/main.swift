import AppKit

final class AppDelegate: NSObject, NSApplicationDelegate {
    private let settings = AppSettings.load()
    private lazy var player = PlayerController(settings: settings)
    private lazy var relay = ServerRelayClient(settings: settings, player: player)
    private var server: LocalApiServer?
    private var statusItem: NSStatusItem!
    private var eventSeq: Int64 = 0
    private var events: [PlayerEventRecord] = []
    private var serverError: String?

    func applicationWillFinishLaunching(_ notification: Notification) {
        // Register before launch finishes so a cold start from osm-player:// still receives the URL.
        NSAppleEventManager.shared().setEventHandler(
            self, andSelector: #selector(handleURLEvent(_:withReply:)),
            forEventClass: AEEventClass(kInternetEventClass), andEventID: AEEventID(kAEGetURL))
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        player.onAction = { [weak self] type, sid in
            self?.recordAction(type, sid)
            self?.relay.playerAction(type, sid)
        }
        relay.onStatusChanged = { [weak self] in DispatchQueue.main.async { self?.rebuildMenu() } }

        let server = LocalApiServer(port: settings.listenPort) { [weak self] req in
            guard let self else { return HTTPResponse(status: 500, body: Data()) }
            return DispatchQueue.main.sync { self.route(req) }
        }
        do {
            try server.start()
            self.server = server
        } catch {
            serverError = "端口 \(settings.listenPort) 启动失败"
            Log.write("local api start failed: \(error)")
        }
        relay.startSavedServers()

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        statusItem.button?.image = NSImage(systemSymbolName: "play.rectangle.fill", accessibilityDescription: "OSM Player")
        statusItem.button?.image?.isTemplate = true
        rebuildMenu()
        Log.write("started v\(AppVersion.current) port=\(settings.listenPort)")
    }

    func applicationWillTerminate(_ notification: Notification) {
        player.shutdown()
        server?.stop()
    }

    // MARK: - osm-player://play?data=<base64url(json)>

    @objc private func handleURLEvent(_ event: NSAppleEventDescriptor, withReply reply: NSAppleEventDescriptor) {
        guard let raw = event.paramDescriptor(forKeyword: keyDirectObject)?.stringValue,
              let msg = Self.decodeProtocolPlay(raw) else { return }
        if msg.type.lowercased() == "pair" {
            relay.maybePair(from: msg)
        } else if msg.url?.isEmpty == false {
            relay.maybePair(from: msg)
            player.play(msg)
        }
    }

    static func decodeProtocolPlay(_ raw: String) -> BridgeMessage? {
        guard let comps = URLComponents(string: raw),
              var b64 = comps.queryItems?.first(where: { $0.name.lowercased() == "data" })?.value else { return nil }
        b64 = b64.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        b64 += String(repeating: "=", count: (4 - b64.count % 4) % 4)
        guard let data = Data(base64Encoded: b64) else { return nil }
        return BridgeMessage.decode(data)
    }

    // MARK: - Local API (same routes as LocalApiServer.cs)

    private func route(_ req: HTTPRequest) -> HTTPResponse {
        let path = req.path.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        switch (req.method, path) {
        case ("GET", "health"):
            return json(200, [
                "ok": true, "engine": "libmpv", "platform": "macos", "version": AppVersion.current,
                "playing": player.isPlayingActive, "danmakuBackend": "", "danmakuFps": 0,
            ])
        case ("GET", "state"):
            let sid = req.query["sessionId"] ?? ""
            let after = Int64(req.query["after"] ?? "") ?? 0
            let pending = events.filter { $0.seq > after && (sid.isEmpty || $0.sessionId == sid) }
            let body = "{\"ok\":true,\"state\":\(String(decoding: jsonData(player.snapshot()), as: UTF8.self)),\"events\":\(String(decoding: jsonData(pending), as: UTF8.self))}"
            return HTTPResponse(status: 200, body: Data(body.utf8))
        case ("POST", "play"), ("POST", "command"), ("POST", "pair"):
            guard var msg = BridgeMessage.decode(req.body) else { return json(400, ["ok": false, "error": "invalid_json"]) }
            if path == "pair" || msg.type.lowercased() == "pair" {
                relay.maybePair(from: msg)
                return json(200, ["ok": true, "paired": true])
            }
            if path == "play" || msg.type.lowercased() == "play" {
                guard msg.url?.isEmpty == false else { return json(400, ["ok": false, "error": "missing_url"]) }
                msg.type = "play"
                relay.maybePair(from: msg)
                player.play(msg)
                return json(200, ["ok": true, "sessionId": msg.sessionId ?? ""])
            }
            player.update(msg)
            return json(200, ["ok": true])
        default:
            return json(404, ["ok": false, "error": "not_found"])
        }
    }

    private func json(_ status: Int, _ obj: [String: Any]) -> HTTPResponse {
        HTTPResponse(status: status, body: (try? JSONSerialization.data(withJSONObject: obj)) ?? Data())
    }

    private func recordAction(_ type: String, _ sid: String) {
        eventSeq += 1
        events.append(PlayerEventRecord(seq: eventSeq, type: type, sessionId: sid))
        if events.count > 64 { events.removeFirst(events.count - 64) }
    }

    // MARK: - Menu bar

    private func rebuildMenu() {
        let menu = NSMenu()
        let status = serverError ?? "本地端口 127.0.0.1:\(settings.listenPort) · 已连接服务器 \(relay.connectedCount)"
        menu.addItem(withTitle: "OSM Player v\(AppVersion.current)", action: nil, keyEquivalent: "").isEnabled = false
        menu.addItem(withTitle: status, action: nil, keyEquivalent: "").isEnabled = false
        if MpvProcess.locateBinary() == nil {
            menu.addItem(withTitle: "未找到 mpv，无法播放", action: nil, keyEquivalent: "").isEnabled = false
        }
        menu.addItem(.separator())
        let pin = menu.addItem(withTitle: "窗口置顶", action: #selector(togglePinned), keyEquivalent: "")
        pin.state = settings.pinnedTopMost ? .on : .off
        let full = menu.addItem(withTitle: "默认全屏播放", action: #selector(toggleDefaultFullscreen), keyEquivalent: "")
        full.state = settings.defaultFullscreen ? .on : .off
        menu.addItem(withTitle: "停止播放", action: #selector(stopPlayback), keyEquivalent: "")
        menu.addItem(withTitle: "打开日志目录", action: #selector(openLogs), keyEquivalent: "")
        menu.addItem(.separator())
        menu.addItem(withTitle: "退出 OSM Player", action: #selector(quit), keyEquivalent: "q")
        menu.items.forEach { if $0.action != nil { $0.target = self } }
        statusItem.menu = menu
    }

    @objc private func togglePinned() { player.setPinned(!settings.pinnedTopMost); rebuildMenu() }
    @objc private func toggleDefaultFullscreen() { settings.defaultFullscreen.toggle(); settings.save(); rebuildMenu() }
    @objc private func stopPlayback() { player.stopAndHide(notifyWeb: true) }
    @objc private func openLogs() { NSWorkspace.shared.open(AppSettings.directory) }
    @objc private func quit() { NSApp.terminate(nil) }
}

signal(SIGPIPE, SIG_IGN)
let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
