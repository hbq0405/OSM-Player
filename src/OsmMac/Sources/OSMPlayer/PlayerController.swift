import Foundation

/// macOS counterpart of PlayerForm: owns the mpv process and keeps the same
/// command / snapshot / event semantics the OSM web client expects. Main-queue only.
final class PlayerController {
    /// (type, sessionId): prev / next / ended / closed — same event names as the Windows player.
    var onAction: ((String, String) -> Void)?

    private let settings: AppSettings
    private let reporter = SessionReporter()
    private let subtitleTranslation = SubtitleTranslationController()
    private var mpv: MpvProcess?
    private(set) var active: BridgeMessage?
    private var fileLoaded = false
    private var endedSessionId = ""
    private var lastError: String?
    private var timer: Timer?

    // Blu-ray ISO: parsed on discQueue, streamed to mpv by discServer.
    private let discQueue = DispatchQueue(label: "osm.bluray", qos: .userInitiated)
    private var discServer: BlurayStreamServer?
    private var disc: BlurayDisc?
    private var discSource: DiscSource?
    private var discTitle: BlurayPlaylist?
    private var tracks: [[String: Any]] = []
    private var discGeneration = 0
    private var discOpening = false
    private var discProbed = false
    private var discActivity: NSObjectProtocol?
    /// Position and duration of the feature while an extra is playing.
    private var featureState: (position: Double, duration: Double)?

    // Intro/commercial/outro skip (skipMode 1 = automatic), mirrors PlayerForm.RefreshUiTick.
    private var introAutoSkipped = false
    private var autoSkippedChapters = Set<String>()
    private var outroAutoSkipped = false
    private var outroSkipCancelled = false
    private var outroCountdownStart: Date?

    // Observed mpv properties.
    private var timePos: Double = 0
    private var duration: Double = 0
    private var paused = true
    private var pausedForCache = false
    private var seeking = false
    private var volume: Double = 100
    private var speed: Double = 1
    private var fullscreen = false
    private var ontop = false
    private var hwdec = ""
    private var videoCodec = ""
    private var audioCodec = ""
    private var subDelay: Double = 0

    private lazy var inputConf: URL = {
        let url = AppSettings.directory.appendingPathComponent("input.conf")
        let conf = """
        CLOSE_WIN script-message osm-close
        q script-message osm-close
        Q script-message osm-close
        > script-message osm-next
        < script-message osm-prev
        NEXT script-message osm-next
        PREV script-message osm-prev
        ENTER script-message osm-skip
        b script-message osm-bluray
        B script-message osm-bluray

        """
        try? FileManager.default.createDirectory(at: AppSettings.directory, withIntermediateDirectories: true)
        try? conf.write(to: url, atomically: true, encoding: .utf8)
        return url
    }()

    /// Right-click menu (mpv context_menu.lua format: tab-separated title, command, conditions).
    private lazy var menuConf: URL = {
        let url = AppSettings.directory.appendingPathComponent("menu.conf")
        let rows = [
            "播放\tcycle pause\t\thidden=not pause",
            "暂停\tcycle pause\t\thidden=pause",
            "",
            "上一集\tscript-message osm-prev",
            "下一集\tscript-message osm-next",
            "跳过片头 / 广告 / 片尾\tscript-message osm-skip",
            "蓝光原盘\thidden=not p[\"user-data/osm/bluray\"]",
            "\t标题…\tscript-message osm-bluray",
            "\t章节\t$chapters",
            "\t音轨…\tscript-message osm-audio",
            "\t字幕…\tscript-message osm-subtitle",
            "",
            "音轨\t$audio-tracks",
            "字幕\t$sub-tracks",
            "切换实时字幕翻译\tscript-message osm-toggle-sub-translate",
            "倍速",
        ] + ["0.5", "0.75", "1", "1.25", "1.5", "2"].map { "\t\($0)x\tset speed \($0)\t\tchecked=speed == \($0)" } + [
            "",
            "全屏\tcycle fullscreen\t\tchecked=fullscreen",
            "结束播放\tscript-message osm-close",
        ]
        try? FileManager.default.createDirectory(at: AppSettings.directory, withIntermediateDirectories: true)
        try? (rows.joined(separator: "\n") + "\n").write(to: url, atomically: true, encoding: .utf8)
        return url
    }()

    /// mpv only exposes its list picker to scripts; this one forwards the choice back over IPC.
    private lazy var script: URL = {
        let url = AppSettings.directory.appendingPathComponent("osm.lua")
        let lua = """
        local input = require "mp.input"
        local utils = require "mp.utils"
        mp.register_script_message("osm-pick", function(json)
            local list = utils.parse_json(json)
            input.select({
                prompt = list.prompt,
                items = list.items,
                default_item = list.selected,
                submit = function(index) mp.commandv("script-message", list.reply, list.values[index]) end,
            })
        end)

        """
        try? FileManager.default.createDirectory(at: AppSettings.directory, withIntermediateDirectories: true)
        try? lua.write(to: url, atomically: true, encoding: .utf8)
        return url
    }()

    init(settings: AppSettings) {
        self.settings = settings
        ontop = settings.pinnedTopMost
    }

    var isPlayingActive: Bool { active != nil }

    // MARK: - Commands

    func play(_ command: BridgeMessage) {
        let wasHidden = active == nil
        guard let mpv = ensureMpv() else {
            lastError = "未找到 mpv，请重新安装 OSM Player"
            return
        }
        if active != nil { reporter.stop(position: reportedPosition, duration: reportedDuration, completed: false) }
        closeDisc()
        active = command
        endedSessionId = ""
        lastError = nil
        discProbed = false
        fileLoaded = false
        timePos = command.startTime ?? 0
        duration = 0
        introAutoSkipped = false
        autoSkippedChapters.removeAll()
        outroAutoSkipped = false
        outroSkipCancelled = false
        outroCountdownStart = nil

        let ua = command.userAgent?.trimmingCharacters(in: .whitespaces) ?? ""
        mpv.set("user-agent", ua.isEmpty ? Self.defaultUserAgent : ua)
        // mpv resends these headers after a 302, so the token would reach the CDN. Stream and subtitle
        // URLs already carry it in the query string.
        let headers = (command.headers ?? [:])
            .filter { !$0.key.trimmingCharacters(in: .whitespaces).isEmpty && !$0.value.trimmingCharacters(in: .whitespaces).isEmpty }
            .filter { $0.key.trimmingCharacters(in: .whitespaces).caseInsensitiveCompare("X-Emby-Token") != .orderedSame }
            .map { "\($0.key.trimmingCharacters(in: .whitespaces)): \($0.value.trimmingCharacters(in: .whitespaces))" }
        mpv.set("http-header-fields", headers)
        let start = command.startTime ?? 0
        mpv.set("start", start > 0.2 ? String(format: "%.3f", start) : "none")
        mpv.set("force-media-title", command.title?.isEmpty == false ? command.title! : "OSM 播放")
        mpv.set("aid", "auto")
        mpv.set("sid", "no")
        if let rate = command.rate, rate > 0.2, rate <= 4 { mpv.set("speed", rate) }
        if let v = command.volume, v >= 0, v <= 1.5 { mpv.set("volume", v * 100) }

        let wantFullscreen = command.fullscreen == true || (command.fullscreen != false && settings.defaultFullscreen && wasHidden)
        if wantFullscreen { mpv.set("fullscreen", true) }

        if Self.isBlurayIso(command) {
            mpv.command(["stop"])
            openDisc(command)
        } else {
            mpv.command(["loadfile", command.url ?? "", "replace"])
        }
        mpv.set("pause", false)
        subtitleTranslation.attach(mpv: mpv, command: command)
        reporter.begin(command)
        startTimer()
        Log.write("play session=\(command.sessionId ?? "") item=\(command.itemId ?? "")")
    }

    func update(_ command: BridgeMessage) {
        switch command.type {
        case "pause":
            mpv?.set("pause", command.paused ?? true)
        case "seek":
            outroCountdownStart = nil
            if let pos = command.position { mpv?.command(["seek", pos, "absolute"]) }
        case "volume":
            if let v = command.volume { mpv?.set("volume", v <= 1.5 ? v * 100 : v) }
        case "rate":
            if let r = command.rate { mpv?.set("speed", r) }
        case "fullscreen":
            mpv?.set("fullscreen", command.fullscreen ?? !fullscreen)
        case "stop":
            if let sid = command.sessionId, !sid.isEmpty,
               let activeSid = active?.sessionId, !activeSid.isEmpty,
               sid != activeSid { break }
            stopAndHide(notifyWeb: false)
        case "metadata":
            guard active != nil else { break }
            if let sid = command.sessionId, !sid.isEmpty,
               let activeSid = active?.sessionId, !activeSid.isEmpty,
               sid != activeSid { break }
            if let title = command.title, !title.isEmpty {
                active?.title = title
                mpv?.set("force-media-title", title)
            }
            if let chapters = command.chapters {
                active?.chapters = chapters.filter { $0.end > $0.start }
            }
            active?.hasPrev = command.hasPrev ?? false
            active?.hasNext = command.hasNext ?? false
        default:
            break   // linkedAudio and other Windows-only commands are not supported on macOS yet.
        }
    }

    func stopAndHide(notifyWeb: Bool) {
        let previous = active?.sessionId ?? ""
        if active != nil { reporter.stop(position: reportedPosition, duration: reportedDuration, completed: false) }
        closeDisc()
        subtitleTranslation.reset()
        active = nil
        endedSessionId = ""
        fileLoaded = false
        timer?.invalidate()
        timer = nil
        mpv?.set("fullscreen", false)
        mpv?.command(["stop"])  // idle + force-window=no closes the video window
        if notifyWeb && !previous.isEmpty { onAction?("closed", previous) }
    }

    func setPinned(_ pinned: Bool) {
        settings.pinnedTopMost = pinned
        settings.save()
        mpv?.set("ontop", pinned)
        ontop = pinned
    }

    func shutdown() {
        if active != nil { reporter.stop(position: reportedPosition, duration: reportedDuration, completed: false) }
        closeDisc()
        subtitleTranslation.reset()
        active = nil
        mpv?.onExit = nil
        mpv?.terminate()
        mpv = nil
    }

    func snapshot() -> PlayerSnapshot {
        var s = PlayerSnapshot()
        s.sessionId = active?.sessionId ?? ""
        s.itemId = active?.itemId ?? ""
        s.currentTime = reportedPosition
        s.duration = reportedDuration
        s.paused = mpv == nil ? true : paused
        s.buffering = active != nil && (!fileLoaded || pausedForCache)
        s.volume = volume
        s.rate = speed
        s.fullscreen = fullscreen
        s.pinned = ontop
        s.hwdec = hwdec
        s.videoCodec = videoCodec
        s.audioCodec = audioCodec
        s.error = lastError
        return s
    }

    // MARK: - mpv

    private var effectiveDuration: Double { duration > 0 ? duration : (active?.duration ?? 0) }
    private var reportedPosition: Double { featureState?.position ?? timePos }
    private var reportedDuration: Double { featureState?.duration ?? effectiveDuration }

    private func ensureMpv() -> MpvProcess? {
        if let mpv, mpv.isRunning { return mpv }
        guard let binary = MpvProcess.locateBinary() else { return nil }
        do {
            let p = try MpvProcess(binary: binary, inputConf: inputConf, menuConf: menuConf, script: script, ontop: settings.pinnedTopMost)
            p.onEvent = { [weak self] in self?.handle($0) }
            p.onExit = { [weak self, weak p] in
                guard let self, self.mpv === p else { return }
                // User quit mpv (Cmd+Q): treat as closing the player; respawn on next play.
                self.mpv = nil
                self.stopAndHide(notifyWeb: true)
            }
            mpv = p
            return p
        } catch {
            Log.write("mpv start failed: \(error.localizedDescription)")
            return nil
        }
    }

    private func handle(_ ev: [String: Any]) {
        switch ev["event"] as? String {
        case "property-change":
            propertyChanged(ev["name"] as? String ?? "", ev["data"])
        case "file-loaded":
            onFileLoaded()
        case "end-file":
            if ev["reason"] as? String == "error", let play = active {
                let reason = ev["file_error"] as? String ?? "未知错误"
                Log.write("end-file error: \(reason)")
                if reason.contains("unrecognized file format"), disc == nil, !discOpening, !discProbed {
                    // .strm and extensionless links do not reveal that they point at an ISO.
                    discProbed = true
                    openDisc(play, fallbackError: "播放失败：\(reason)")
                } else {
                    playbackFailed("播放失败：\(reason)")
                }
            }
        case "client-message":
            guard let args = ev["args"] as? [String], let name = args.first else { return }
            clientMessage(name, Array(args.dropFirst()))
        default:
            break
        }
    }

    private func propertyChanged(_ name: String, _ data: Any?) {
        switch name {
        case "time-pos": timePos = data as? Double ?? timePos
        case "duration": duration = data as? Double ?? 0
        case "pause": paused = data as? Bool ?? paused
        case "paused-for-cache": pausedForCache = data as? Bool ?? false
        case "seeking": seeking = data as? Bool ?? false
        case "eof-reached": if data as? Bool == true { onPlaybackEnded(fromOutroSkip: false) }
        case "volume": volume = data as? Double ?? volume
        case "speed": speed = data as? Double ?? speed
        case "fullscreen": fullscreen = data as? Bool ?? false
        case "ontop": ontop = data as? Bool ?? ontop
        case "hwdec-current": hwdec = data as? String ?? ""
        case "current-tracks/video/codec": videoCodec = data as? String ?? ""
        case "current-tracks/audio/codec": audioCodec = data as? String ?? ""
        case "sub-delay": subDelay = data as? Double ?? 0
        case "sid": subtitleTranslation.onSidChanged(SubtitleTranslationController.parseInt(data))
        case "track-list":
            if let list = data as? [[String: Any]] {
                tracks = list
                subtitleTranslation.onTrackListChanged(list)
            }
        default: break
        }
    }

    private func onFileLoaded() {
        guard let mpv, let play = active else { return }
        fileLoaded = true
        if let discTitle {
            mpv.set("chapter-list", discTitle.chapters.enumerated().map { ["title": "章节 \($0 + 1)", "time": $1] as [String: Any] })
            // Track choices and external subtitles belong to the feature.
            if discTitle.isExtra { return }
        }
        if let a = play.audioOrdinal, a >= 0 { mpv.set("aid", a + 1) }
        var selectedExternal = false
        for sub in play.externalSubtitles ?? [] {
            guard let url = sub.url, !url.isEmpty else { continue }
            let selected = sub.selected == true
            mpv.command(["sub-add", url, selected ? "select" : "auto", sub.title ?? "", sub.language ?? ""])
            if selected { selectedExternal = true }
        }
        if !selectedExternal {
            if subtitleTranslation.isActive {
                mpv.set("sid", "no")
            } else if let s = play.subtitleOrdinal, s >= 0 {
                mpv.set("sid", s + 1)
            } else {
                mpv.set("sid", "no")
            }
        }
        subtitleTranslation.onFileLoaded(currentTimeSec: timePos > 0 ? timePos : (play.startTime ?? 0))
    }

    private func clientMessage(_ name: String, _ args: [String]) {
        guard let play = active else {
            if name == "osm-close" { mpv?.command(["stop"]) }
            return
        }
        let sid = play.sessionId ?? ""
        switch name {
        case "osm-close":
            stopAndHide(notifyWeb: true)
        case "osm-next":
            if play.hasNext == true { onAction?("next", sid) } else { mpv?.showText("已经是最后一集") }
        case "osm-prev":
            if play.hasPrev == true { onAction?("prev", sid) } else { mpv?.showText("已经是第一集") }
        case "osm-skip":
            skipActiveChapter()
        case "osm-bluray":
            showDiscTitles()
        case "osm-bluray-title":
            if let title = disc?.titles.first(where: { String($0.id) == args.first }) { playDiscTitle(title) }
        case "osm-audio":
            if disc == nil { mpv?.command(["script-binding", "select/select-aid"]) } else { showDiscTracks("audio", "aid", "选择音轨：") }
        case "osm-subtitle":
            if disc == nil { mpv?.command(["script-binding", "select/select-sid"]) } else { showDiscTracks("sub", "sid", "选择字幕：") }
        case "osm-aid", "osm-sid":
            if let value = args.first { mpv?.set(String(name.dropFirst(4)), Int(value) ?? "no") }
        case "osm-toggle-sub-translate":
            subtitleTranslation.toggle()
        default:
            break
        }
    }

    private func onPlaybackEnded(fromOutroSkip: Bool) {
        guard let play = active else { return }
        if discTitle?.isExtra == true {
            mpv?.showText("播放完毕，按 B 选择其他标题", ms: 4000)
            return
        }
        // The library's runtime may describe another cut than the disc title being played.
        let dur = discTitle.map { max($0.duration, duration) } ?? max(play.duration ?? 0, duration)
        // A network EOF far before the known duration must not mark the item watched.
        if !fromOutroSkip, let url = URL(string: play.url ?? ""), ["http", "https"].contains(url.scheme?.lowercased() ?? ""),
           dur > 0, timePos + min(max(dur * 0.01, 5), 30) < dur {
            lastError = "播放连接提前中断，请重新播放"
            mpv?.showText(lastError!, ms: 4000)
            return
        }
        let sid = play.sessionId ?? ""
        if !sid.isEmpty && endedSessionId == sid { return }
        endedSessionId = sid
        if fromOutroSkip { mpv?.set("pause", true) }
        reporter.stop(position: effectiveDuration, duration: effectiveDuration, completed: true)
        onAction?("ended", sid)
    }

    private func playbackFailed(_ message: String) {
        subtitleTranslation.setEnabled(false)
        lastError = message
        mpv?.showText(message, ms: 4000)
    }

    // MARK: - Blu-ray ISO

    private static func isBlurayIso(_ command: BridgeMessage) -> Bool {
        if command.isBlurayIso == true || ["iso", "bluray"].contains(command.container?.lowercased() ?? "") { return true }
        return URL(string: command.url ?? "")?.path.lowercased().hasSuffix(".iso") == true
    }

    /// Parses the disc and plays its main title. `fallbackError` is shown when the link is not an ISO at all.
    private func openDisc(_ command: BridgeMessage, fallbackError: String? = nil) {
        guard let url = URL(string: command.url ?? "") else { playbackFailed("蓝光原盘地址无效"); return }
        let ua = command.userAgent?.trimmingCharacters(in: .whitespaces) ?? ""
        let headers = (command.headers ?? [:]).filter { !$0.key.isEmpty && !$0.value.isEmpty }
        let source = DiscSource(url: url, headers: headers, userAgent: ua.isEmpty ? Self.defaultUserAgent : ua)
        discSource = source
        discOpening = true
        let generation = discGeneration
        let began = Date()
        discQueue.async { [weak self] in
            let result = Result { () throws -> BlurayDisc in
                // UDF images carry BEA01 / NSR0x volume descriptors from sector 16 on.
                if let fallbackError {
                    let head = try source.read(16 * UdfFilesystem.sector, 2 * UdfFilesystem.sector)
                    let marks = [head.ascii(1, 5), head.ascii(UdfFilesystem.sector + 1, 5)]
                    guard marks.contains(where: { $0 == "BEA01" || $0.hasPrefix("NSR0") }) else { throw DiscError(fallbackError) }
                }
                return try BlurayDisc(source: source, preferredPlaylist: command.blurayPlaylist)
            }
            DispatchQueue.main.async {
                guard let self, self.discGeneration == generation else { return }
                self.discOpening = false
                switch result {
                case .success(let disc):
                    Log.write(String(format: "bluray opened in %.1fs, titles=%d, main=%05d, clips=%d",
                                     Date().timeIntervalSince(began), disc.titles.count, disc.titles[0].id, disc.titles[0].items.count))
                    self.disc = disc
                    self.discActivity = ProcessInfo.processInfo.beginActivity(
                        options: .userInitiatedAllowingIdleSystemSleep, reason: "Streaming Blu-ray to mpv")
                    self.playDiscTitle(disc.titles[0])
                case .failure(let error):
                    Log.write("bluray open failed: \(error.localizedDescription)")
                    self.closeDisc()
                    if fallbackError == nil, (error as? DiscError)?.notBluray == true {
                        // Other images (DVD): leave them to mpv, as before Blu-ray support.
                        self.discProbed = true
                        self.mpv?.command(["loadfile", command.url ?? "", "replace"])
                        return
                    }
                    let message = error.localizedDescription
                    self.playbackFailed(message == fallbackError ? message : "蓝光原盘加载失败：\(message)")
                }
            }
        }
    }

    private func playDiscTitle(_ title: BlurayPlaylist) {
        guard let disc, active != nil, title.id != discTitle?.id else { return }
        let generation = discGeneration
        discQueue.async { [weak self] in
            let result = Result { try disc.stream(for: title) }
            DispatchQueue.main.async {
                guard let self, self.discGeneration == generation else { return }
                do {
                    let stream = try result.get()
                    let server = try self.discServer ?? BlurayStreamServer()
                    self.discServer = server
                    self.load(title, server.publish(stream))
                } catch {
                    Log.write("bluray title \(title.id) failed: \(error.localizedDescription)")
                    self.playbackFailed("蓝光原盘加载失败：\(error.localizedDescription)")
                }
            }
        }
    }

    private func load(_ title: BlurayPlaylist, _ url: String) {
        guard let mpv else { return }
        var start = 0.0
        if discTitle == nil {
            start = active?.startTime ?? 0
        } else {
            mpv.set("aid", "auto")
            mpv.set("sid", "no")
            if title.isExtra {
                featureState = (reportedPosition, reportedDuration)
            } else if let feature = featureState {
                // Back from an extra: resume the feature where it was left.
                start = feature.position
                featureState = nil
            }
            mpv.showText(title.summary, ms: 3000)
        }
        discTitle = title
        fileLoaded = false
        lastError = nil
        timePos = start
        duration = 0
        mpv.set("start", start > 0.2 ? String(format: "%.3f", start) : "none")
        // The disc request headers are for the origin server, not for the local stream.
        mpv.set("http-header-fields", [String]())
        mpv.set("user-data/osm/bluray", true)
        mpv.command(["loadfile", url, "replace"])
        mpv.set("pause", false)
    }

    private func showDiscTitles() {
        guard let disc else { mpv?.showText("当前播放的不是蓝光原盘"); return }
        pick("选择原盘标题：", disc.titles.map { ($0.summary, String($0.id)) }, selected: discTitle.map { String($0.id) }, reply: "osm-bluray-title")
    }

    /// An M2TS carries no languages, so the tracks are named after the playlist entries with the same PID.
    private func showDiscTracks(_ type: String, _ property: String, _ prompt: String) {
        let streams = discTitle?.items.first?.streams ?? []
        let choices = tracks.filter { $0["type"] as? String == type }.map { track -> (String, String) in
            let id = track["id"] as? Int ?? 0
            let codec = track["codec"] as? String ?? ""
            let external = track["external"] as? Bool == true
            let info = external ? nil : streams.first { $0.pid == track["src-id"] as? Int }
            let name = info?.label(codec: codec) ?? track["title"] as? String ?? track["lang"] as? String ?? codec
            return ("\(id). \(name)" + (external ? "（外挂）" : ""), String(id))
        }
        let selected = tracks.first { $0["type"] as? String == type && $0["selected"] as? Bool == true }?["id"] as? Int
        pick(prompt, [("关闭", "no")] + choices, selected: selected.map(String.init) ?? "no", reply: "osm-" + property)
    }

    private func pick(_ prompt: String, _ choices: [(label: String, value: String)], selected: String?, reply: String) {
        let list: [String: Any] = [
            "prompt": prompt, "items": choices.map(\.label), "values": choices.map(\.value), "reply": reply,
            "selected": (choices.firstIndex { $0.value == selected } ?? 0) + 1,
        ]
        guard let json = try? JSONSerialization.data(withJSONObject: list) else { return }
        mpv?.command(["script-message-to", "osm", "osm-pick", String(decoding: json, as: UTF8.self)])
    }

    private func closeDisc() {
        discGeneration += 1
        discSource?.close()
        discServer?.unpublish()
        if let discActivity { ProcessInfo.processInfo.endActivity(discActivity) }
        discActivity = nil
        discSource = nil
        disc = nil
        discTitle = nil
        discOpening = false
        featureState = nil
        mpv?.set("user-data/osm/bluray", false)
    }

    // MARK: - Timer: progress report + intro/outro skip

    private func startTimer() {
        guard timer == nil else { return }
        timer = Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in self?.tick() }
    }

    private func tick() {
        guard active != nil, featureState == nil else { return }
        reporter.tick(position: timePos, duration: effectiveDuration, paused: paused || !fileLoaded)
        subtitleTranslation.onTick(currentTimeSec: timePos, subDelaySec: subDelay, seeking: seeking)
        guard let chap = activeChapter(at: timePos) else {
            outroCountdownStart = nil
            outroSkipCancelled = false
            return
        }
        guard active?.skipMode == 1 else { return }
        let chapType = chap.type.lowercased()
        if chapType == "intro" {
            outroCountdownStart = nil
            if !introAutoSkipped && chap.end < effectiveDuration {
                introAutoSkipped = true
                autoSkippedChapters.insert(chapterSkipKey(chap))
                mpv?.command(["seek", chap.end, "absolute"])
                mpv?.showText("已自动跳过片头")
            }
        } else if chapType == "commercial" {
            outroCountdownStart = nil
            if chap.end < effectiveDuration && autoSkippedChapters.insert(chapterSkipKey(chap)).inserted {
                mpv?.command(["seek", chap.end, "absolute"])
                mpv?.showText("已自动跳过广告")
            }
        } else if paused || pausedForCache || seeking || !fileLoaded {
            outroCountdownStart = nil
        } else if !outroAutoSkipped && !outroSkipCancelled {
            let start = outroCountdownStart ?? Date()
            outroCountdownStart = start
            let left = Int((5 - Date().timeIntervalSince(start)).rounded(.up))
            let target = outroTargetLabel(chap)
            if left <= 0 {
                outroAutoSkipped = true
                outroCountdownStart = nil
                mpv?.showText("已自动跳过\(target)")
                onPlaybackEnded(fromOutroSkip: true)
            } else {
                mpv?.showText("即将跳过\(target) \(left)（Enter 取消）", ms: 700)
            }
        }
    }

    private func isBoundedSkipChapter(_ chap: ChapterRegion) -> Bool {
        let t = chap.type.lowercased()
        return t == "intro" || t == "commercial"
    }

    private func chapterSkipKey(_ chap: ChapterRegion) -> String {
        "\(chap.type.lowercased()):\(Int(chap.start.rounded())):\(Int(chap.end.rounded()))"
    }

    private func outroTargetLabel(_ chap: ChapterRegion?) -> String {
        chap?.type.lowercased() == "preview" ? "下集预告" : "片尾"
    }

    private func activeChapter(at pos: Double) -> ChapterRegion? {
        let dur = effectiveDuration
        guard dur > 0 else { return nil }
        return (active?.chapters ?? []).first { c in
            guard c.end > c.start else { return false }
            return isBoundedSkipChapter(c) ? (pos >= c.start && pos < c.end) : (pos >= c.start && pos <= max(c.end, dur))
        }
    }

    private func skipActiveChapter() {
        let chap = activeChapter(at: timePos)
        if active?.skipMode == 1 && outroCountdownStart != nil {
            outroSkipCancelled = true
            outroCountdownStart = nil
            mpv?.showText("已取消自动跳过\(outroTargetLabel(chap))")
            return
        }
        guard let chap else { return }
        outroCountdownStart = nil
        let chapType = chap.type.lowercased()
        if chapType == "intro" && chap.end < effectiveDuration {
            introAutoSkipped = true
            autoSkippedChapters.insert(chapterSkipKey(chap))
            mpv?.command(["seek", chap.end, "absolute"])
            mpv?.showText("已跳过片头")
        } else if chapType == "commercial" && chap.end < effectiveDuration {
            autoSkippedChapters.insert(chapterSkipKey(chap))
            mpv?.command(["seek", chap.end, "absolute"])
            mpv?.showText("已跳过广告")
        } else {
            outroAutoSkipped = true
            mpv?.showText("已跳过\(outroTargetLabel(chap))")
            onPlaybackEnded(fromOutroSkip: true)
        }
    }

    static let defaultUserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36"
}
