import Foundation

struct BlurayStreamInfo {
    var pid: Int
    var kind: String        // video / audio / subtitle
    var codec: String
    var language = ""       // ISO 639-2
    var channels = ""
    var height = 0

    /// `codec` is what mpv decodes: each TrueHD stream also shows up as a separate AC-3 core track.
    func label(codec mpvCodec: String) -> String {
        [BlurayStreamInfo.languageNames[language.lowercased()] ?? language.uppercased(),
         codec == "TrueHD" && mpvCodec == "ac3" ? "AC-3 核心" : codec, channels]
            .filter { !$0.isEmpty }.joined(separator: " · ")
    }

    private static let languageNames = [
        "chi": "中文", "zho": "中文", "cmn": "国语", "yue": "粤语", "eng": "英语", "jpn": "日语", "kor": "韩语",
        "fre": "法语", "fra": "法语", "ger": "德语", "deu": "德语", "spa": "西班牙语", "ita": "意大利语",
        "rus": "俄语", "por": "葡萄牙语", "tha": "泰语", "vie": "越南语", "ind": "印尼语", "ara": "阿拉伯语",
        "hin": "印地语", "dut": "荷兰语", "nld": "荷兰语", "pol": "波兰语", "swe": "瑞典语", "tur": "土耳其语",
        "und": "未标注",
    ]
}

struct BlurayPlayItem {
    var clip: String        // "00001"
    var inTime: Int         // 45 kHz
    var outTime: Int
    var streams: [BlurayStreamInfo] = []
    var ticks: Int { max(0, outTime - inTime) }
    var file: String { "\(clip).M2TS" }
}

struct BlurayPlaylist {
    var id: Int             // 800 for 00800.mpls
    var items: [BlurayPlayItem] = []
    var chapters: [Double] = []
    var bytes = 0           // Size of the distinct clips it references.
    var category = "正片"

    var duration: Double { Double(items.reduce(0) { $0 + $1.ticks }) / 45000 }
    /// Extras must not touch the watch progress of the feature.
    var isExtra: Bool { !category.hasPrefix("正片") }

    var summary: String {
        let seconds = Int(duration)
        let streams = items.first?.streams ?? []
        var parts = [category, String(format: "%d:%02d:%02d", seconds / 3600, seconds / 60 % 60, seconds % 60)]
        if let video = streams.first(where: { $0.kind == "video" }) {
            parts.append((video.height >= 2160 ? "4K " : video.height > 0 ? "\(video.height)p " : "") + video.codec)
        }
        for (kind, label) in [("audio", "音轨"), ("subtitle", "字幕")] {
            let count = streams.filter { $0.kind == kind }.count
            if count > 0 { parts.append("\(count) \(label)") }
        }
        parts.append(String(format: "%05d", id))
        return parts.joined(separator: " · ")
    }
}

/// A playlist laid out as one continuous M2TS byte stream over the ISO.
struct BlurayTitleStream {
    struct Clip {
        var start: Int      // Offset in the virtual stream, always a multiple of 192.
        var shift: Int      // Added to the clip's 90 kHz timestamps to keep the joined timeline continuous.
    }

    let source: DiscSource
    let spans: [ByteSpan]
    let clips: [Clip]
    let length: Int
}

/// Blu-ray ISO structure (PLAYLIST/CLIPINF/STREAM), ported from the Windows player's BlurayDisc.cs.
/// Not thread-safe: use from one queue.
final class BlurayDisc {
    let source: DiscSource
    /// Main feature first, then alternate cuts and extras without duplicates.
    let titles: [BlurayPlaylist]

    private let fs: UdfFilesystem
    private let clipFiles: [String: UdfEntry]
    private let clipInfoFiles: [String: UdfEntry]

    init(source: DiscSource, preferredPlaylist: Int?) throws {
        self.source = source
        let (fs, bdmv) = try UdfFilesystem(source: source).findBdmv()
        self.fs = fs
        func files(_ directory: String, _ suffix: String) throws -> [UdfEntry] {
            guard let dir = try fs.child(bdmv, directory) else { return [] }
            return try fs.list(dir).filter { !$0.isDirectory && $0.name.uppercased().hasSuffix(suffix) }
        }
        func byName(_ entries: [UdfEntry]) -> [String: UdfEntry] {
            Dictionary(entries.map { ($0.name.uppercased(), $0) }, uniquingKeysWith: { first, _ in first })
        }

        let streams = try files("STREAM", ".M2TS")
        guard !streams.isEmpty else { throw DiscError("蓝光原盘缺少 BDMV/STREAM 视频文件") }
        fs.prefetchInfo(streams)
        clipFiles = byName(streams)
        clipInfoFiles = byName((try? files("CLIPINF", ".CLPI")) ?? [])
        let sizes = try clipFiles.mapValues { try fs.fileSize($0) }

        let lists = try files("PLAYLIST", ".MPLS").sorted { $0.name < $1.name }
        fs.prefetchInfo(lists)
        fs.prefetchData(lists)
        var playlists: [BlurayPlaylist] = []
        for entry in lists {
            guard let data = try? fs.readFile(entry), let id = Int(entry.name.dropLast(5)),
                  var playlist = Self.parsePlaylist(data, id: id),
                  playlist.items.allSatisfy({ sizes[$0.file] != nil }) else { continue }
            playlist.bytes = Set(playlist.items.map(\.file)).reduce(0) { $0 + sizes[$1]! }
            playlists.append(playlist)
        }
        if playlists.isEmpty, let largest = sizes.max(by: { $0.value < $1.value }) {
            let item = BlurayPlayItem(clip: String(largest.key.dropLast(5)), inTime: 0, outTime: 0)
            playlists = [BlurayPlaylist(id: 0, items: [item], bytes: largest.value)]
        }

        // The server's choice wins; otherwise the largest title over 20 minutes, then the longest.
        let main = playlists.first { $0.id == preferredPlaylist } ?? playlists.max {
            ($0.duration >= 1200 ? 1 : 0, $0.bytes, $0.duration, -$0.id) < ($1.duration >= 1200 ? 1 : 0, $1.bytes, $1.duration, -$1.id)
        }!
        titles = Self.menuTitles(playlists, main)

        // BDAV packets are 192 bytes with a 0x47 sync byte at +4; anything else means the disc is encrypted.
        let largest = main.items.max { sizes[$0.file]! < sizes[$1.file]! }!
        if let span = try fs.physicalSpans(clipFiles[largest.file]!).spans.first {
            let sample = try source.read(span.offset, min(span.length, 192 * 16))
            let synced = stride(from: 4, to: sample.count, by: 192).filter { sample[$0] == 0x47 }.count
            if synced < sample.count / 192 / 2 { throw DiscError("该蓝光原盘已加密，无法直接播放") }
        }
    }

    private static func menuTitles(_ all: [BlurayPlaylist], _ main: BlurayPlaylist) -> [BlurayPlaylist] {
        func signature(_ p: BlurayPlaylist) -> String { p.items.map { "\($0.clip):\($0.inTime / 45000)-\($0.outTime / 45000)" }.joined(separator: ",") }
        var seen: Set = [signature(main)]
        var result = [main]
        for var title in all.sorted(by: { ($0.duration, $0.bytes, -$0.id) > ($1.duration, $1.bytes, -$1.id) })
        where title.duration >= 15 && result.count < 48 && seen.insert(signature(title)).inserted {
            title.category = title.duration >= max(1200, main.duration * 0.55) ? "正片分支" : title.duration >= 180 ? "花絮" : "短片"
            result.append(title)
        }
        return result
    }

    // MARK: - Title layout

    func stream(for title: BlurayPlaylist) throws -> BlurayTitleStream {
        fs.prefetchInfo(title.items.compactMap { clipFiles[$0.file] })
        var spans: [ByteSpan] = []
        var clips: [BlurayTitleStream.Clip] = []
        var length = 0
        var elapsed = 0   // 45 kHz
        for item in title.items {
            let (size, file) = try fs.physicalSpans(clipFiles[item.file]!)
            let range = trimmedRange(item, size)
            let part = ByteSpan.map(file, start: range.lowerBound, length: range.count)
            guard part.reduce(0, { $0 + $1.length }) == range.count else { throw DiscError("原盘片段 \(item.file) 不完整") }
            // A joined title starts at 10 s, leaving room for clock values that precede the first frame.
            clips.append(.init(start: length, shift: title.items.count > 1 ? (450_000 + elapsed - item.inTime) * 2 : 0))
            for span in part {
                if let last = spans.last, last.offset + last.length == span.offset {
                    spans[spans.count - 1].length += span.length
                } else {
                    spans.append(span)
                }
            }
            length += range.count
            elapsed += item.ticks
        }
        guard length > 0 else { throw DiscError("该标题没有可播放的内容") }
        return BlurayTitleStream(source: source, spans: spans, clips: clips, length: length)
    }

    /// Bytes of the clip that the play item covers, cut at key frames.
    private func trimmedRange(_ item: BlurayPlayItem, _ size: Int) -> Range<Int> {
        let whole = 0..<(size / 192 * 192)
        guard item.ticks > 0, let entry = clipInfoFiles["\(item.clip).CLPI"],
              let map = (try? fs.readFile(entry)).map(Self.parseKeyFrames), map.count >= 4 else { return whole }
        let start = (map.last { $0.time <= item.inTime }?.packet ?? 0) * 192
        let end = map.first { $0.time >= item.outTime }.map { min($0.packet * 192, whole.upperBound) } ?? whole.upperBound
        // Distrust an index that disagrees with the clip's average bitrate.
        let clipTicks = map.last!.time - map.first!.time
        let expected = clipTicks > 0 ? Double(size) * Double(item.ticks) / Double(clipTicks) : 0
        return end > start && Double(end - start) >= min(expected, Double(size)) * 0.35 ? start..<end : whole
    }

    // MARK: - MPLS / CLPI

    private static func parsePlaylist(_ data: [UInt8], id: Int) -> BlurayPlaylist? {
        guard data.ascii(0, 4) == "MPLS" else { return nil }
        let list = data.be32(8), marks = data.be32(12)
        var playlist = BlurayPlaylist(id: id)
        var starts: [Int] = [], elapsed = 0
        var pos = list + 10
        for _ in 0..<data.be16(list + 6) {
            let end = pos + 2 + data.be16(pos)
            guard end - pos >= 22, end <= data.count else { break }
            var item = BlurayPlayItem(clip: data.ascii(pos + 2, 5), inTime: data.be32(pos + 14), outTime: data.be32(pos + 18))
            var table = pos + 34
            if data.be16(pos + 11) & 0x10 != 0, table < end { table += 2 + max(0, Int(data[table]) - 1) * 10 }   // extra angles
            item.streams = parseStreams(data, table, end)
            playlist.items.append(item)
            starts.append(elapsed)
            elapsed += item.ticks
            pos = end
        }
        guard !playlist.items.isEmpty else { return nil }

        if marks > 0 {
            for i in 0..<data.be16(marks + 4) {
                let mark = marks + 6 + i * 14
                let index = data.be16(mark + 2)
                guard mark + 14 <= data.count, data[mark + 1] == 1, index < starts.count else { continue }
                let time = Double(min(elapsed, starts[index] + max(0, data.be32(mark + 4) - playlist.items[index].inTime))) / 45000
                if playlist.chapters.last.map({ time - $0 >= 1.5 }) ?? true { playlist.chapters.append(time) }
            }
        }
        return playlist
    }

    private static func parseStreams(_ data: [UInt8], _ table: Int, _ itemEnd: Int) -> [BlurayStreamInfo] {
        let end = min(itemEnd, table + 2 + data.be16(table))
        guard table + 16 <= end else { return [] }
        var result: [BlurayStreamInfo] = []
        var pos = table + 16
        for (offset, kind) in [(4, "video"), (5, "audio"), (6, "subtitle")] {
            for _ in 0..<data[table + offset] {
                guard pos < end else { return result }
                let attributes = pos + 1 + Int(data[pos])
                guard attributes < end else { return result }
                let next = attributes + 1 + Int(data[attributes])
                guard next <= end, next - attributes >= 5, data[pos] >= 3 else { return result }
                var info = BlurayStreamInfo(pid: data[pos + 1] == 1 ? data.be16(pos + 2) : 0, kind: kind,
                                            codec: codecNames[data[attributes + 1]] ?? "")
                let format = data[attributes + 2] >> 4
                switch kind {
                case "video":
                    info.height = [1: 480, 2: 576, 3: 480, 4: 1080, 5: 720, 6: 1080, 7: 576, 8: 2160][format] ?? 0
                case "audio":
                    info.channels = [1: "1.0", 3: "2.0", 6: "5.1", 12: "7.1"][format] ?? ""
                    info.language = data.ascii(attributes + 3, 3)
                default:
                    info.language = data.ascii(attributes + 2, 3)
                }
                result.append(info)
                pos = next
            }
        }
        return result
    }

    private static let codecNames: [UInt8: String] = [
        0x01: "MPEG-1", 0x02: "MPEG-2", 0x1B: "H.264", 0xEA: "VC-1", 0x24: "HEVC", 0x80: "LPCM", 0x81: "AC-3", 0x82: "DTS",
        0x83: "TrueHD", 0x84: "E-AC-3", 0x85: "DTS-HD HRA", 0x86: "DTS-HD MA", 0xA1: "E-AC-3", 0xA2: "DTS", 0x90: "PGS", 0x92: "Text",
    ]

    /// Key frame index (EP_map) of the clip's video stream: 45 kHz time -> 192-byte packet number.
    private static func parseKeyFrames(_ data: [UInt8]) -> [(time: Int, packet: Int)] {
        guard data.ascii(0, 4) == "HDMV" else { return [] }
        let maps = data.be32(16) + 6
        guard maps + 14 <= data.count, data[maps + 1] > 0 else { return [] }
        // 14 bits of stream type, then 16 bits of coarse and 18 bits of fine entry counts.
        let counts = data.be16(maps + 4) << 32 | data.be32(maps + 6)
        let coarseCount = counts >> 18 & 0xFFFF
        let fineCount = counts & 0x3FFFF
        let map = maps + data.be32(maps + 10)
        let fine = map + data.be32(map)
        guard coarseCount > 0, map + 4 + coarseCount * 8 <= data.count, fine + fineCount * 4 <= data.count else { return [] }

        var result: [(time: Int, packet: Int)] = []
        result.reserveCapacity(fineCount)
        for i in 0..<coarseCount {
            let entry = map + 4 + i * 8
            let first = data.be32(entry) >> 14
            let last = i + 1 < coarseCount ? min(data.be32(entry + 8) >> 14, fineCount) : fineCount
            guard first <= last else { return [] }
            for j in first..<last {
                let value = data.be32(fine + j * 4)
                // Bit 0 of the coarse time overlaps the top bit of the fine time.
                let time = (data.be32(entry) & 0x3FFE) << 18 | (value >> 17 & 0x7FF) << 8
                let packet = data.be32(entry + 4) & ~0x1FFFF | value & 0x1FFFF
                if let previous = result.last, time < previous.time || packet < previous.packet { continue }
                result.append((time, packet))
            }
        }
        return result
    }
}
