import Foundation

/// Runs the bundled mpv as a child process (its own window, VideoToolbox hwdec, built-in OSC)
/// and talks to it over mpv's JSON IPC socket. All callbacks are delivered on the main queue.
final class MpvProcess {
    var onEvent: (([String: Any]) -> Void)?
    var onExit: (() -> Void)?

    private let process = Process()
    private let socketPath: String
    private var fd: Int32 = -1
    private let writeQueue = DispatchQueue(label: "osm.mpv.write")

    static let observed = [
        "time-pos", "duration", "pause", "paused-for-cache", "seeking", "eof-reached",
        "volume", "speed", "fullscreen", "ontop", "hwdec-current",
        "current-tracks/video/codec", "current-tracks/audio/codec",
        "sub-delay", "sid", "track-list",
    ]

    /// Bundled mpv first (OSM-Player.app/Contents/Resources/mpv.app), then common install paths.
    static func locateBinary() -> String? {
        var candidates: [String] = []
        if let env = ProcessInfo.processInfo.environment["OSM_MPV_PATH"] { candidates.append(env) }
        if let res = Bundle.main.resourceURL {
            candidates.append(res.appendingPathComponent("mpv.app/Contents/MacOS/mpv").path)
        }
        candidates += ["/Applications/mpv.app/Contents/MacOS/mpv", "/opt/homebrew/bin/mpv", "/usr/local/bin/mpv"]
        return candidates.first { FileManager.default.isExecutableFile(atPath: $0) }
    }

    init(binary: String, inputConf: URL, menuConf: URL, script: URL, ontop: Bool) throws {
        socketPath = NSTemporaryDirectory() + "osm-player-\(getpid()).sock"
        unlink(socketPath)
        process.executableURL = URL(fileURLWithPath: binary)
        process.arguments = [
            "--no-config",
            "--idle=yes",
            "--force-window=no",
            // keep-open=always still pauses at EOF with loop-playlist on; looping only makes the
            // control-bar prev/next buttons clickable (the OSC disables them for a 1-item playlist).
            "--keep-open=always",
            "--loop-playlist=inf",
            "--input-ipc-server=\(socketPath)",
            "--input-conf=\(inputConf.path)",
            "--script=\(script.path)",
            "--hwdec=auto-safe",
            "--ontop=\(ontop ? "yes" : "no")",
            "--autofit=40%x40%",
            "--geometry=-24-72",
            "--hr-seek=yes",
            "--cache=yes",
            "--demuxer-max-bytes=256MiB",
            "--demuxer-max-back-bytes=64MiB",
            "--demuxer-readahead-secs=60",
            // mpv's default curl backend ignores the two options below and never times out a stalled
            // read, so use lavf (same as MpvPlayer.cs).
            "--curl-enabled=no",
            "--network-timeout=20",
            "--stream-lavf-o=reconnect=1,reconnect_delay_max=2",
            "--tls-verify=no",
            "--volume-max=150",
            "--sub-auto=no",
            "--sub-font-size=46",
            "--osd-font-size=30",
            "--screenshot-directory=~~desktop/",
            // Right-click menu with episode controls; control-bar audio/subtitle buttons open track lists.
            "--script-opts-append=select-menu_conf_path=\(menuConf.path)",
            "--script-opts-append=osc-playlist_prev_mbtn_left_command=script-message osm-prev",
            "--script-opts-append=osc-playlist_next_mbtn_left_command=script-message osm-next",
            "--script-opts-append=osc-audio_track_mbtn_left_command=script-message osm-audio; script-message-to osc osc-hide",
            "--script-opts-append=osc-sub_track_mbtn_left_command=script-message osm-subtitle; script-message-to osc osc-hide",
        ]
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        process.terminationHandler = { [weak self] _ in
            DispatchQueue.main.async { self?.onExit?() }
        }
        try process.run()
        try connect()
        for (i, name) in Self.observed.enumerated() {
            command(["observe_property", i + 1, name])
        }
    }

    var isRunning: Bool { process.isRunning }

    private func connect() throws {
        let deadline = Date().addingTimeInterval(5)
        while Date() < deadline {
            let s = socket(AF_UNIX, SOCK_STREAM, 0)
            var one: Int32 = 1
            setsockopt(s, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))
            var addr = sockaddr_un()
            addr.sun_family = sa_family_t(AF_UNIX)
            withUnsafeMutableBytes(of: &addr.sun_path) { raw in
                let bytes = Array(socketPath.utf8.prefix(raw.count - 1))
                raw.copyBytes(from: bytes + [0])
            }
            let ok = withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Foundation.connect(s, $0, socklen_t(MemoryLayout<sockaddr_un>.size)) == 0
                }
            }
            if ok {
                fd = s
                startReader()
                return
            }
            close(s)
            if !process.isRunning { break }
            Thread.sleep(forTimeInterval: 0.05)
        }
        process.terminate()
        throw NSError(domain: "OSMPlayer", code: 1, userInfo: [NSLocalizedDescriptionKey: "无法连接 mpv IPC"])
    }

    private func startReader() {
        let fd = self.fd
        Thread.detachNewThread { [weak self] in
            var pending = Data()
            var chunk = [UInt8](repeating: 0, count: 64 * 1024)
            while true {
                let n = read(fd, &chunk, chunk.count)
                if n <= 0 { close(fd); break }
                pending.append(contentsOf: chunk[0..<n])
                while let nl = pending.firstIndex(of: 0x0A) {
                    let line = pending[pending.startIndex..<nl]
                    pending.removeSubrange(pending.startIndex...nl)
                    guard let obj = try? JSONSerialization.jsonObject(with: line) as? [String: Any],
                          obj["event"] != nil else { continue }
                    DispatchQueue.main.async { self?.onEvent?(obj) }
                }
            }
        }
    }

    func command(_ args: [Any]) {
        guard fd >= 0,
              var data = try? JSONSerialization.data(withJSONObject: ["command": args]) else { return }
        data.append(0x0A)
        let fd = self.fd
        writeQueue.async {
            data.withUnsafeBytes { raw in
                var off = 0
                while off < raw.count {
                    let n = write(fd, raw.baseAddress! + off, raw.count - off)
                    if n <= 0 { return }
                    off += n
                }
            }
        }
    }

    func set(_ name: String, _ value: Any) { command(["set_property", name, value]) }

    func showText(_ text: String, ms: Int = 1600) { command(["show-text", text, ms]) }

    func terminate() {
        command(["quit"])
        let p = process
        let fd = self.fd
        let path = socketPath
        self.fd = -1
        writeQueue.async {
            // The reader thread closes the descriptor once it sees EOF.
            if fd >= 0 { shutdown(fd, SHUT_RDWR) }
            unlink(path)
        }
        DispatchQueue.global().asyncAfter(deadline: .now() + 1.5) { if p.isRunning { p.terminate() } }
    }
}
