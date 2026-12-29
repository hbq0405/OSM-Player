import Foundation

/// Same wire format as the Windows player's BridgeMessage (camelCase keys).
/// Only the fields the macOS player uses are decoded; unknown keys are ignored.
struct BridgeMessage: Codable {
    var type: String = ""
    var sessionId: String?
    var itemId: String?
    var mediaSourceId: String?
    var apiOrigin: String?
    var clientId: String?
    var token: String?
    var directReport: Bool?
    var userAgent: String?
    var title: String?
    var url: String?
    var container: String?
    var isBlurayIso: Bool?
    var blurayPlaylist: Int?
    var headers: [String: String]?
    var startTime: Double?
    var duration: Double?
    var skipMode: Int?
    var chapters: [ChapterRegion]?
    var volume: Double?
    var rate: Double?
    var paused: Bool?
    var position: Double?
    var audioStreamIndex: Int?
    var subtitleStreamIndex: Int?
    var audioOrdinal: Int?
    var subtitleOrdinal: Int?
    var externalSubtitles: [ExternalSubtitleItem]?
    var subtitleTranslation: SubtitleTranslationPlan?
    var hasPrev: Bool?
    var hasNext: Bool?
    var fullscreen: Bool?

    static func decode(_ data: Data) -> BridgeMessage? {
        try? JSONDecoder().decode(BridgeMessage.self, from: data)
    }
}

struct ChapterRegion: Codable {
    var type: String = ""
    var start: Double = 0
    var end: Double = 0
}

struct ExternalSubtitleItem: Codable {
    var title: String?
    var language: String?
    var url: String?
    var selected: Bool?
}

struct SubtitleTranslationPlan: Codable {
    var key: String?
    var sourceIndex: Int?
    var sourceOrdinal: Int?
    var mode: String?
    var target: String?
    var isBitmap: Bool?
    var label: String?
}

/// Same keys as the Windows player's PlayerSnapshot.
struct PlayerSnapshot: Codable {
    var type = "state"
    var sessionId = ""
    var itemId = ""
    var currentTime: Double = 0
    var duration: Double = 0
    var paused = true
    var buffering = false
    var volume: Double = 100
    var rate: Double = 1
    var fullscreen = false
    var pinned = false
    var hwdec = ""
    var videoCodec = ""
    var audioCodec = ""
    var linkedAudioAvailable = false
    var linkedAudioEnabled = false
    var linkedAudioActive = false
    var error: String?
}

struct PlayerEventRecord: Codable {
    var seq: Int64
    var type: String
    var sessionId: String
}

func jsonData<T: Encodable>(_ value: T) -> Data {
    (try? JSONEncoder().encode(value)) ?? Data("{}".utf8)
}
