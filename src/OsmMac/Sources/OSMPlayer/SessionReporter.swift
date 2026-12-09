import Foundation

/// Lets TLS through for self-signed home servers, matching the Windows default AllowInsecureTls=true.
final class InsecureTLSDelegate: NSObject, URLSessionDelegate {
    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        if challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
           let trust = challenge.protectionSpace.serverTrust {
            completionHandler(.useCredential, URLCredential(trust: trust))
        } else {
            completionHandler(.performDefaultHandling, nil)
        }
    }
}

func makeSession(timeout: TimeInterval) -> URLSession {
    let config = URLSessionConfiguration.ephemeral
    config.timeoutIntervalForRequest = timeout
    config.timeoutIntervalForResource = timeout > 0 ? timeout : 7 * 24 * 3600
    return URLSession(configuration: config, delegate: InsecureTLSDelegate(), delegateQueue: nil)
}

/// Direct /api/tv/Sessions/Playing reports for osm-player:// launches (plain-HTTP intranet pages),
/// same payload as OsmSessionReporter.cs.
final class SessionReporter {
    private let http = makeSession(timeout: 8)
    private var active: BridgeMessage?
    private var started = false
    private var lastProgress = Date.distantPast

    func begin(_ command: BridgeMessage) {
        started = false
        lastProgress = .distantPast
        if command.directReport == true, command.apiOrigin?.isEmpty == false, command.itemId?.isEmpty == false {
            active = command
        } else {
            active = nil
        }
    }

    func tick(position: Double, duration: Double, paused: Bool) {
        guard let target = active else { return }
        if !started && !paused {
            started = true
            lastProgress = Date()
            post(target, "", position, duration, paused: paused, completed: nil)
        } else if started && Date().timeIntervalSince(lastProgress) >= 10 {
            lastProgress = Date()
            post(target, "/Progress", position, duration, paused: paused, completed: nil)
        }
    }

    func stop(position: Double, duration: Double, completed: Bool) {
        guard let target = active else { return }
        active = nil
        started = false
        post(target, "/Stopped", position, duration, paused: true, completed: completed)
    }

    private func post(_ t: BridgeMessage, _ suffix: String, _ position: Double, _ duration: Double, paused: Bool, completed: Bool?) {
        let origin = (t.apiOrigin ?? "").trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        guard let url = URL(string: "\(origin)/api/tv/Sessions/Playing\(suffix)") else { return }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        let host = Host.current().localizedName ?? "Mac"
        req.setValue("application/json", forHTTPHeaderField: "Accept")
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.setValue("OSM Player", forHTTPHeaderField: "X-Emby-Client")
        req.setValue(host, forHTTPHeaderField: "X-Emby-Device-Name")
        req.setValue("osm-player-\(host)", forHTTPHeaderField: "X-Emby-Device-Id")
        req.setValue(AppVersion.current, forHTTPHeaderField: "X-Emby-Version")
        for (k, v) in t.headers ?? [:] where !k.isEmpty && !v.isEmpty { req.setValue(v, forHTTPHeaderField: k) }
        var payload: [String: Any] = [
            "ItemId": t.itemId ?? "",
            "MediaSourceId": t.mediaSourceId ?? "",
            "PlaySessionId": t.sessionId ?? "",
            "TranscodeSessionId": "",
            "PositionTicks": Int64((max(0, position) * 1e7).rounded()),
            "RunTimeTicks": Int64((max(0, duration) * 1e7).rounded()),
            "AudioStreamIndex": t.audioStreamIndex ?? -1,
            "SubtitleStreamIndex": t.subtitleStreamIndex ?? -1,
            "IsPaused": paused,
            "PlayMethod": "DirectPlay",
            "CanSeek": true,
            "DanmakuActive": false,
        ]
        if let completed { payload["PlayedToCompletion"] = completed }
        req.httpBody = try? JSONSerialization.data(withJSONObject: payload)
        http.dataTask(with: req).resume()   // fire-and-forget: never disrupt playback
    }
}

enum AppVersion {
    static var current: String {
        Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0.0.0"
    }
}
