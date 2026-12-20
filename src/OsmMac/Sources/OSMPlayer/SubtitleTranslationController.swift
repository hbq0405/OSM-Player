import CoreFoundation
import Foundation

/// macOS counterpart of SubtitleTranslationController.cs:
/// polls /api/tv/Items/{itemId}/{sourceId}/SubtitleTranslation after file-loaded,
/// atomically writes translated cues to a local temp .srt file, and hot-reloads
/// the external track in mpv via JSON IPC (`sub-add` / `sub-reload`).
/// Main-queue only.
final class SubtitleTranslationController {
    private struct CueKey: Hashable, Comparable {
        let start: Int64
        let end: Int64

        static func < (lhs: CueKey, rhs: CueKey) -> Bool {
            lhs.start != rhs.start ? lhs.start < rhs.start : lhs.end < rhs.end
        }
    }

    private struct TranslationResponse: Decodable {
        let enabled: Bool?
        let key: String?
        let complete: Bool?
        let cues: [TranslatedCue]?

        enum CodingKeys: String, CodingKey {
            case enabled = "Enabled"
            case key = "Key"
            case complete = "Complete"
            case cues = "Cues"
        }
    }

    private struct TranslatedCue: Decodable {
        let start: Int64?
        let end: Int64?
        let text: String?
    }

    private static let unreservedQueryChars: CharacterSet = {
        var cs = CharacterSet.alphanumerics
        cs.insert(charactersIn: "-._~")
        return cs
    }()

    private let http = makeSession(timeout: 15)
    private let tempDir: URL = FileManager.default.temporaryDirectory
        .appendingPathComponent("osm-desktop-subtitles", isDirectory: true)

    private weak var mpv: MpvProcess?
    private var command: BridgeMessage?
    private var plan: SubtitleTranslationPlan?
    private var cues: [CueKey: String] = [:]

    private var srtURL: URL?
    private var lastWrittenSrt = ""
    private var enabled = false
    private var disabledByServer = false
    private var complete = false
    private var trackAdded = false
    private var fileLoaded = false
    private var loading = false
    private var loadingNoticeShown = false
    private var generation: Int64 = 0
    private var lastPositionMs: Int64 = -1
    private var lastRequestDate = Date.distantPast
    private var retryAfterDate = Date.distantPast
    private var activeTask: URLSessionDataTask?
    private var managedTrackId: Int?
    private var managedTrackSelectedOnce = false

    var available: Bool { plan != nil && !disabledByServer }
    var isActive: Bool { available && enabled }

    var label: String {
        if let custom = plan?.label?.trimmingCharacters(in: .whitespacesAndNewlines), !custom.isEmpty {
            return custom
        }
        let modeText = plan?.mode == "convert" ? "繁简转换" : "实时翻译"
        let targetText = plan?.target == "cht" ? "繁中" : "简中"
        return "\(modeText)（\(targetText)）"
    }

    private var trackTitle: String {
        let key = plan?.key?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return key.isEmpty ? label : "\(label) [OSM-AI]"
    }

    func attach(mpv: MpvProcess, command: BridgeMessage) {
        reset()
        self.mpv = mpv
        self.command = command
        guard let plan = command.subtitleTranslation,
              let key = plan.key?.trimmingCharacters(in: .whitespacesAndNewlines), !key.isEmpty,
              let origin = command.apiOrigin?.trimmingCharacters(in: .whitespacesAndNewlines), !origin.isEmpty,
              let itemId = command.itemId?.trimmingCharacters(in: .whitespacesAndNewlines), !itemId.isEmpty,
              let sourceId = command.mediaSourceId?.trimmingCharacters(in: .whitespacesAndNewlines), !sourceId.isEmpty
        else {
            return
        }

        self.plan = plan
        self.enabled = (command.subtitleStreamIndex == -2)

        let filtered = String(key.prefix(16).filter { $0.isASCII && ($0.isLetter || $0.isNumber) })
        let safeKey = filtered.isEmpty ? "live" : filtered
        try? FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
        srtURL = tempDir.appendingPathComponent("osm-ai-\(safeKey)-\(getpid()).srt")
    }

    func onFileLoaded(currentTimeSec: Double) {
        fileLoaded = true
        guard isActive, let mpv else { return }
        if !cues.isEmpty {
            syncSrtToMpv(forceSelect: true)
        } else {
            mpv.set("sid", "no")
            if !loadingNoticeShown {
                loadingNoticeShown = true
                mpv.showText(plan?.isBitmap == true ? "正在识别并翻译图片字幕…" : "正在准备实时字幕翻译…", ms: 2800)
            }
            if !loading {
                let startSec = currentTimeSec > 0 ? currentTimeSec : (command?.startTime ?? 0)
                let posMs = max(0, Int64((startSec * 1000).rounded()))
                poll(positionMs: posMs)
            }
        }
    }

    func setEnabled(_ on: Bool, showOsd: Bool = false) {
        guard plan != nil, !disabledByServer else {
            enabled = false
            if on && showOsd {
                mpv?.showText("当前影片暂无实时字幕翻译")
            }
            return
        }
        enabled = on
        if !on {
            activeTask?.cancel()
            activeTask = nil
            loading = false
            if showOsd {
                if managedTrackId != nil {
                    mpv?.set("sid", "no")
                }
                mpv?.showText("已关闭实时字幕翻译")
            }
            return
        }

        if let mpv, fileLoaded {
            if let id = managedTrackId {
                mpv.set("sid", id)
            } else if !cues.isEmpty {
                syncSrtToMpv(forceSelect: true)
            } else {
                mpv.set("sid", "no")
                mpv.showText(plan?.isBitmap == true ? "正在识别并翻译图片字幕…" : "正在准备实时字幕翻译…", ms: 2800)
            }
        }
        lastRequestDate = .distantPast
        retryAfterDate = .distantPast
        if fileLoaded && !loading {
            let startSec = lastPositionMs >= 0 ? Double(lastPositionMs) / 1000.0 : (command?.startTime ?? 0)
            poll(positionMs: max(0, Int64((startSec * 1000).rounded())))
        }
    }

    func toggle() {
        setEnabled(!isActive, showOsd: true)
    }

    func onTick(currentTimeSec: Double, subDelaySec: Double, seeking: Bool) {
        guard isActive, fileLoaded, mpv != nil, !seeking else { return }

        let subtitlePosSec = max(0, currentTimeSec - subDelaySec)
        let posMs = Int64((subtitlePosSec * 1000).rounded())
        let jumped = lastPositionMs >= 0 && abs(posMs - lastPositionMs) > 5000
        lastPositionMs = posMs

        if complete && trackAdded { return }

        let now = Date()
        if loading || now < retryAfterDate { return }

        let interval: TimeInterval = cues.isEmpty ? 1.2 : 2.0
        if jumped || now.timeIntervalSince(lastRequestDate) >= interval {
            poll(positionMs: posMs)
        }
    }

    func onTrackListChanged(_ tracks: [[String: Any]]) {
        guard plan != nil else { return }
        let expectedTitle = trackTitle
        var foundId: Int?
        var selected = false
        for track in tracks {
            guard (track["type"] as? String)?.lowercased() == "sub",
                  (track["external"] as? Bool) == true,
                  let title = (track["title"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines),
                  title == expectedTitle,
                  let id = Self.parseInt(track["id"])
            else { continue }
            foundId = id
            selected = (track["selected"] as? Bool) == true
            break
        }
        managedTrackId = foundId
        if foundId != nil && selected {
            managedTrackSelectedOnce = true
        }
    }

    func onSidChanged(_ sid: Int?) {
        guard trackAdded, let managed = managedTrackId else { return }
        if sid == managed {
            managedTrackSelectedOnce = true
            if !enabled && available {
                enabled = true
                lastRequestDate = .distantPast
                retryAfterDate = .distantPast
            }
        } else if managedTrackSelectedOnce && enabled {
            // User switched to another track or disabled subtitles from mpv UI.
            enabled = false
        }
    }

    func reset() {
        generation &+= 1
        activeTask?.cancel()
        activeTask = nil
        mpv = nil
        command = nil
        plan = nil
        cues.removeAll()
        lastWrittenSrt = ""
        enabled = false
        disabledByServer = false
        complete = false
        trackAdded = false
        fileLoaded = false
        loading = false
        loadingNoticeShown = false
        lastPositionMs = -1
        lastRequestDate = .distantPast
        retryAfterDate = .distantPast
        managedTrackId = nil
        managedTrackSelectedOnce = false
        cleanupSrtFile()
    }

    private func cleanupSrtFile() {
        guard let url = srtURL else { return }
        srtURL = nil
        try? FileManager.default.removeItem(at: url)
    }

    private func poll(positionMs: Int64) {
        guard let cmd = command,
              let plan = plan,
              let rawOrigin = cmd.apiOrigin,
              let rawItemId = cmd.itemId,
              let rawSourceId = cmd.mediaSourceId,
              let key = plan.key
        else { return }

        let origin = rawOrigin.trimmingCharacters(in: .whitespacesAndNewlines).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        let itemId = Self.escapeComponent(rawItemId)
        let sourceId = Self.escapeComponent(rawSourceId)
        let sessionId = Self.escapeComponent(cmd.sessionId ?? "")
        guard let url = URL(string: "\(origin)/api/tv/Items/\(itemId)/\(sourceId)/SubtitleTranslation?PlaySessionId=\(sessionId)") else {
            return
        }

        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Accept")
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if let ua = cmd.userAgent?.trimmingCharacters(in: .whitespacesAndNewlines), !ua.isEmpty {
            req.setValue(ua, forHTTPHeaderField: "User-Agent")
        }
        let host = Host.current().localizedName ?? "Mac"
        let clientId = (cmd.clientId ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        req.setValue("OSM Player", forHTTPHeaderField: "X-Emby-Client")
        req.setValue(host, forHTTPHeaderField: "X-Emby-Device-Name")
        req.setValue(clientId.isEmpty ? "osm-player-\(host)" : clientId, forHTTPHeaderField: "X-Emby-Device-Id")
        req.setValue(AppVersion.current, forHTTPHeaderField: "X-Emby-Version")

        var token = (cmd.token ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if token.isEmpty, let headers = cmd.headers {
            for (k, v) in headers where k.caseInsensitiveCompare("X-Emby-Token") == .orderedSame {
                token = v.trimmingCharacters(in: .whitespacesAndNewlines)
                break
            }
        }
        if !token.isEmpty {
            req.setValue(token, forHTTPHeaderField: "X-Emby-Token")
        }
        if let headers = cmd.headers {
            let skip: Set<String> = [
                "x-emby-token", "x-emby-client", "x-emby-device-name", "x-emby-device-id", "x-emby-version",
            ]
            for (k, v) in headers {
                let tk = k.trimmingCharacters(in: .whitespacesAndNewlines)
                let tv = v.trimmingCharacters(in: .whitespacesAndNewlines)
                if tk.isEmpty || tv.isEmpty || skip.contains(tk.lowercased()) { continue }
                req.setValue(tv, forHTTPHeaderField: tk)
            }
        }

        let body: [String: Any] = [
            "key": key,
            "position": positionMs,
            "cues": [] as [Any],
            "server_extract": true,
        ]
        guard let bodyData = try? JSONSerialization.data(withJSONObject: body) else { return }
        req.httpBody = bodyData

        let gen = generation
        loading = true
        lastRequestDate = Date()

        let task = http.dataTask(with: req) { [weak self] data, response, error in
            DispatchQueue.main.async {
                guard let self, gen == self.generation else { return }
                self.loading = false
                self.activeTask = nil

                if let err = error as NSError?, err.domain == NSURLErrorDomain, err.code == NSURLErrorCancelled {
                    return
                }
                if let error {
                    Log.write("subtitle-translation err item=\(rawItemId) pos=\(positionMs): \(error.localizedDescription)")
                    self.retryAfterDate = Date().addingTimeInterval(3)
                    return
                }
                let status = (response as? HTTPURLResponse)?.statusCode ?? 0
                guard (200..<300).contains(status), let data else {
                    Log.write("subtitle-translation http=\(status) item=\(rawItemId) source=\(rawSourceId) pos=\(positionMs)")
                    self.retryAfterDate = Date().addingTimeInterval(3)
                    return
                }
                guard let parsed = try? JSONDecoder().decode(TranslationResponse.self, from: data) else {
                    Log.write("subtitle-translation decode failed item=\(rawItemId) pos=\(positionMs)")
                    self.retryAfterDate = Date().addingTimeInterval(3)
                    return
                }

                if parsed.enabled != true {
                    self.disabledByServer = true
                    self.enabled = false
                    return
                }
                if let respKey = parsed.key?.trimmingCharacters(in: .whitespacesAndNewlines),
                   !respKey.isEmpty, respKey != key {
                    self.disabledByServer = true
                    self.enabled = false
                    return
                }

                self.complete = (parsed.complete == true)
                var changed = false
                for cue in parsed.cues ?? [] {
                    guard let start = cue.start, let end = cue.end, end > start,
                          let rawText = cue.text?.trimmingCharacters(in: .whitespacesAndNewlines), !rawText.isEmpty
                    else { continue }
                    let ck = CueKey(start: start, end: end)
                    if self.cues[ck] != rawText {
                        self.cues[ck] = rawText
                        changed = true
                    }
                }
                if (changed || (!self.cues.isEmpty && !self.trackAdded)) && self.isActive && self.fileLoaded {
                    self.syncSrtToMpv(forceSelect: !self.trackAdded)
                }
            }
        }
        activeTask = task
        task.resume()
    }

    private func syncSrtToMpv(forceSelect: Bool) {
        guard let mpv, let url = srtURL, !cues.isEmpty else { return }
        let srt = renderSrt()
        guard !srt.isEmpty else { return }

        let contentChanged = (srt != lastWrittenSrt)
        if contentChanged {
            do {
                try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
                // Prefix UTF-8 BOM so mpv/libass always detects UTF-8 on every locale.
                let data = Data("\u{FEFF}\(srt)".utf8)
                try data.write(to: url, options: .atomic)
                lastWrittenSrt = srt
            } catch {
                Log.write("subtitle-translation write failed: \(error.localizedDescription)")
                return
            }
        }

        if !trackAdded {
            trackAdded = true
            mpv.command(["sub-add", url.path, isActive ? "select" : "auto", trackTitle, "chi"])
        } else {
            if contentChanged {
                if let id = managedTrackId {
                    mpv.command(["sub-reload", id])
                } else {
                    mpv.command(["sub-reload"])
                }
            }
            if forceSelect && isActive, let id = managedTrackId {
                mpv.set("sid", id)
            }
        }
    }

    private func renderSrt() -> String {
        let sorted = cues.keys.sorted()
        var out = ""
        out.reserveCapacity(sorted.count * 64)
        var idx = 0
        for key in sorted {
            guard let text = cues[key], !text.isEmpty else { continue }
            idx += 1
            let normalized = text
                .replacingOccurrences(of: "\r\n", with: "\n")
                .replacingOccurrences(of: "\n", with: "\r\n")
            out += "\(idx)\r\n"
            out += "\(Self.formatStamp(key.start)) --> \(Self.formatStamp(key.end))\r\n"
            out += "\(normalized)\r\n\r\n"
        }
        return out
    }

    private static func formatStamp(_ rawMs: Int64) -> String {
        let ms = max(0, rawMs)
        let milli = ms % 1000
        let totalSec = ms / 1000
        let sec = totalSec % 60
        let totalMin = totalSec / 60
        let min = totalMin % 60
        let hours = totalMin / 60
        return String(format: "%02lld:%02lld:%02lld,%03lld", hours, min, sec, milli)
    }

    private static func escapeComponent(_ value: String) -> String {
        value.addingPercentEncoding(withAllowedCharacters: unreservedQueryChars) ?? value
    }

    static func parseInt(_ raw: Any?) -> Int? {
        if let n = raw as? NSNumber, CFGetTypeID(n) != CFBooleanGetTypeID() {
            return n.intValue
        }
        if let s = raw as? String, let v = Int(s) {
            return v
        }
        return nil
    }
}
