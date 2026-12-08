import Foundation

struct PairedServerEntry: Codable, Equatable {
    var apiOrigin: String
    var clientId: String
    var token: String
}

/// Stored at ~/Library/Application Support/OSM-Player/settings.json.
final class AppSettings: Codable {
    var listenPort = 48621
    var pinnedTopMost = true
    var defaultFullscreen = false
    var pairedServers: [PairedServerEntry] = []

    enum CodingKeys: String, CodingKey { case listenPort, pinnedTopMost, defaultFullscreen, pairedServers }

    init() {}

    required init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        listenPort = (try? c.decode(Int.self, forKey: .listenPort)) ?? 48621
        pinnedTopMost = (try? c.decode(Bool.self, forKey: .pinnedTopMost)) ?? true
        defaultFullscreen = (try? c.decode(Bool.self, forKey: .defaultFullscreen)) ?? false
        pairedServers = (try? c.decode([PairedServerEntry].self, forKey: .pairedServers)) ?? []
    }

    static var directory: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("OSM-Player", isDirectory: true)
    }

    private static var path: URL { directory.appendingPathComponent("settings.json") }

    static func load() -> AppSettings {
        guard let data = try? Data(contentsOf: path),
              let loaded = try? JSONDecoder().decode(AppSettings.self, from: data) else { return AppSettings() }
        return loaded
    }

    func save() {
        try? FileManager.default.createDirectory(at: Self.directory, withIntermediateDirectories: true)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted]
        if let data = try? encoder.encode(self) {
            try? data.write(to: Self.path, options: .atomic)
        }
    }

    /// Returns true when the entry is new or its token changed.
    @discardableResult
    func upsertPairedServer(_ entry: PairedServerEntry) -> Bool {
        if let i = pairedServers.firstIndex(where: {
            $0.apiOrigin.caseInsensitiveCompare(entry.apiOrigin) == .orderedSame && $0.clientId == entry.clientId
        }) {
            if pairedServers[i].token == entry.token { return false }
            pairedServers[i].token = entry.token
        } else {
            pairedServers.append(entry)
            if pairedServers.count > 8 { pairedServers.removeFirst() }
        }
        save()
        return true
    }
}
