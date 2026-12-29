import Foundation

struct UdfEntry {
    var name: String
    var flags: UInt8 = 0
    var size: Int
    var lbn: Int
    var partition: Int
    var isDirectory: Bool { flags & 2 != 0 }
}

/// Read-only UDF 1.02–2.60 reader (ECMA-167), ported from the Windows player's UdfFilesystem.cs:
/// metadata partition with mirror fallback, short/long/inline allocation descriptors, continuation
/// extents, and a single .iso nested inside the outer image.
final class UdfFilesystem {
    static let sector = 2048

    let source: DiscSource
    /// Where this image lives inside `source`; nil when it is the whole file.
    private let container: [ByteSpan]?
    private let partitionStart: Int
    private var metadata: [UInt8]?
    private let fileSet: UdfEntry

    init(source: DiscSource, container: [ByteSpan]? = nil) throws {
        self.source = source
        self.container = container
        func readImage(_ offset: Int, _ length: Int) throws -> [UInt8] {
            try Self.read(source, container, offset, length)
        }

        var anchor = try readImage(256 * Self.sector, Self.sector)
        if anchor.le16(0) != 2 {
            let total = container.map { $0.reduce(0) { $0 + $1.length } } ?? source.totalSize
            let last = total / Self.sector - 1
            anchor = []
            for sector in [last, last - 256] where sector > 256 {
                let candidate = try readImage(sector * Self.sector, Self.sector)
                if candidate.le16(0) == 2 { anchor = candidate; break }
            }
        }
        guard anchor.count >= 24 else { throw DiscError("未在 ISO 中找到有效的 UDF 文件系统", notBluray: true) }

        let descriptors = try readImage(anchor.le32(20) * Self.sector, min(anchor.le32(16), 256 * Self.sector))
        var partition = -1
        var volume: [UInt8] = []
        scan: for pos in stride(from: 0, to: descriptors.count - Self.sector + 1, by: Self.sector) {
            switch descriptors.le16(pos) {
            case 5: partition = descriptors.le32(pos + 188)
            case 6: volume = Array(descriptors[pos..<(pos + Self.sector)])
            case 8: break scan
            default: break
            }
        }
        guard partition >= 0, !volume.isEmpty else { throw DiscError("未找到有效的 UDF 逻辑卷或分区信息") }
        partitionStart = partition
        fileSet = UdfEntry(name: "", size: volume.le32(248) & 0x3FFF_FFFF, lbn: volume.le32(252), partition: volume.le16(256))

        // Partition maps: a type 2 "Metadata Partition" keeps directories in a separate file.
        var metadataFiles: [Int] = []
        var pos = 440
        let mapsEnd = min(volume.count, pos + volume.le32(264))
        while pos + 2 <= mapsEnd {
            let length = Int(volume[pos + 1])
            guard length > 0, pos + length <= mapsEnd else { break }
            if volume[pos] == 2, length >= 48, volume.ascii(pos + 5, 23).contains("Metadata Partition") {
                metadataFiles = [volume.le32(pos + 40), volume.le32(pos + 44)].filter { $0 != 0xFFFF_FFFF }
            }
            pos += length
        }
        if !metadataFiles.isEmpty {
            metadata = metadataFiles.lazy.compactMap { [self] lbn -> [UInt8]? in
                let entry = UdfEntry(name: "", size: Self.sector, lbn: lbn, partition: 0)
                guard let (size, spans) = try? physicalSpans(entry), size > 0, size <= 128 * 1024 * 1024 else { return nil }
                source.prefetch(spans)
                var data: [UInt8] = []
                for span in spans {
                    guard let part = try? source.read(span.offset, span.length) else { return nil }
                    data += part
                }
                return data.isEmpty ? nil : data
            }.first
            if metadata == nil { throw DiscError("UDF Metadata 分区数据读取失败") }
        }
    }

    // MARK: - Files and directories

    func root() throws -> UdfEntry {
        let block = try readPartition(fileSet.partition, fileSet.lbn, Self.sector)
        return UdfEntry(name: "/", flags: 2, size: block.le32(400) & 0x3FFF_FFFF, lbn: block.le32(404), partition: block.le16(408))
    }

    func list(_ dir: UdfEntry) throws -> [UdfEntry] {
        let data = try readFile(dir)
        var entries: [UdfEntry] = []
        var pos = 0
        while pos + 38 <= data.count, data.le16(pos) == 257 {
            let flags = data[pos + 18]
            let nameLength = Int(data[pos + 19])
            let nameStart = pos + 38 + data.le16(pos + 36)
            guard nameStart + nameLength <= data.count else { break }
            let name = Self.decodeName(data[nameStart..<(nameStart + nameLength)])
            if !name.isEmpty && flags & 0x0C == 0 {   // skip deleted and parent entries
                entries.append(UdfEntry(name: name, flags: flags, size: data.le32(pos + 20) & 0x3FFF_FFFF,
                                        lbn: data.le32(pos + 24), partition: data.le16(pos + 28)))
            }
            pos = (nameStart + nameLength + 3) & ~3
        }
        return entries
    }

    func child(_ dir: UdfEntry, _ name: String) throws -> UdfEntry? {
        try list(dir).first { $0.name.caseInsensitiveCompare(name) == .orderedSame }
    }

    func fileSize(_ entry: UdfEntry) throws -> Int { try info(entry).size }

    func readFile(_ entry: UdfEntry) throws -> [UInt8] {
        let info = try self.info(entry)
        guard info.size > 0 else { return [] }
        guard info.size <= 64 * 1024 * 1024 else { throw DiscError("原盘索引文件过大") }
        if info.allocation == 3 {
            let end = min(info.block.count, info.start + min(info.size, info.length))
            return info.start < end ? Array(info.block[info.start..<end]) : []
        }
        var out: [UInt8] = []
        for extent in try extents(info, entry.partition) where out.count < info.size {
            let take = min(info.size - out.count, extent.length)
            // Types 1 and 2 are unrecorded extents that read as zeros.
            out += extent.type == 0 ? try readPartition(extent.partition, extent.lbn, take) : [UInt8](repeating: 0, count: take)
        }
        return out
    }

    /// Size and location of a file's data inside `source`.
    func physicalSpans(_ entry: UdfEntry) throws -> (size: Int, spans: [ByteSpan]) {
        let info = try self.info(entry)
        guard info.allocation != 3 else { return (info.size, []) }
        var left = info.size
        var spans: [ByteSpan] = []
        for extent in try extents(info, entry.partition) where left > 0 && extent.type == 0 && extent.partition == 0 {
            let take = min(left, extent.length)
            spans += physical((partitionStart + extent.lbn) * Self.sector, take)
            left -= take
        }
        return (info.size, spans)
    }

    func prefetchInfo(_ entries: [UdfEntry]) {
        source.prefetch(entries.filter { $0.partition == 0 }.flatMap { physical((partitionStart + $0.lbn) * Self.sector, Self.sector) })
    }

    func prefetchData(_ entries: [UdfEntry]) {
        source.prefetch(entries.flatMap { (try? physicalSpans($0).spans) ?? [] })
    }

    /// Finds the BDMV directory (most complete one wins), looking into a single nested .iso if needed.
    func findBdmv() throws -> (fs: UdfFilesystem, bdmv: UdfEntry) {
        let root = try self.root()
        if let dir = try searchBdmv(root) { return (self, dir) }
        let nested = try list(root).filter { !$0.isDirectory && $0.name.lowercased().hasSuffix(".iso") }
        if container == nil, nested.count == 1 {
            let (size, spans) = try physicalSpans(nested[0])
            if !spans.isEmpty, spans.reduce(0, { $0 + $1.length }) >= size {
                let inner = try UdfFilesystem(source: source, container: spans)
                if let dir = try inner.searchBdmv(inner.root()) { return (inner, dir) }
            }
        }
        throw DiscError("ISO 镜像中未找到 BDMV 蓝光原盘目录", notBluray: true)
    }

    private func searchBdmv(_ root: UdfEntry) throws -> UdfEntry? {
        var queue = [(entry: root, depth: 0)]
        var visited = Set<[Int]>()
        var best: (entry: UdfEntry, files: Int)?
        while !queue.isEmpty {
            let (current, depth) = queue.removeFirst()
            guard visited.insert([current.partition, current.lbn]).inserted else { continue }
            for child in try list(current) where child.isDirectory {
                if child.name.caseInsensitiveCompare("BDMV") != .orderedSame {
                    if depth < 4 { queue.append((child, depth + 1)) }
                    continue
                }
                let files = try ["PLAYLIST", "STREAM", "CLIPINF"].reduce(0) { sum, name in
                    try sum + (self.child(child, name).map { try list($0).count } ?? 0)
                }
                if files > (best?.files ?? -1) { best = (child, files) }
            }
        }
        return best?.entry
    }

    // MARK: - Low level

    private struct FileInfo {
        var size = 0
        var allocation = -1
        var start = 0
        var length = 0
        var block: [UInt8] = []
    }

    private struct Extent {
        var length: Int
        var lbn: Int
        var partition: Int
        var type: Int
    }

    private func info(_ entry: UdfEntry) throws -> FileInfo {
        let block = try readPartition(entry.partition, entry.lbn, max(Self.sector, min(entry.size, 64 * 1024)))
        let lengths: Int
        switch block.le16(0) {
        case 261: lengths = 168   // File Entry
        case 266: lengths = 208   // Extended File Entry
        default: return FileInfo()
        }
        return FileInfo(size: block.le64(56), allocation: block.le16(34) & 7,
                        start: lengths + 8 + block.le32(lengths), length: block.le32(lengths + 4), block: block)
    }

    private func extents(_ info: FileInfo, _ defaultPartition: Int) throws -> [Extent] {
        guard info.allocation == 0 || info.allocation == 1 else { return [] }
        let step = info.allocation == 0 ? 8 : 16
        var block = info.block, pos = info.start, end = min(block.count, info.start + info.length)
        var partition = defaultPartition
        var result: [Extent] = []
        var chain = 0
        while pos + step <= end {
            let raw = block.le32(pos)
            let extent = Extent(length: raw & 0x3FFF_FFFF, lbn: block.le32(pos + 4),
                                partition: step == 16 ? block.le16(pos + 8) : partition, type: raw >> 30)
            pos += step
            if extent.type == 3 {
                // Allocation continues in another block; large fragmented M2TS files chain many of these.
                chain += 1
                let next = try readPartition(extent.partition, extent.lbn, max(Self.sector, min(extent.length, 256 * 1024)))
                guard chain < 256, next.le16(0) == 258 else { break }
                block = next
                pos = 24
                end = min(next.count, 24 + next.le32(20))
                partition = extent.partition
            } else if extent.length > 0 {
                result.append(extent)
            }
        }
        return result
    }

    private func readPartition(_ partition: Int, _ lbn: Int, _ length: Int) throws -> [UInt8] {
        if partition == 0 {
            return try Self.read(source, container, (partitionStart + lbn) * Self.sector, length)
        }
        let start = lbn * Self.sector
        guard let metadata, start < metadata.count else { return [] }
        return Array(metadata[start..<min(metadata.count, start + length)])
    }

    private func physical(_ offset: Int, _ length: Int) -> [ByteSpan] {
        guard let container else { return [ByteSpan(offset: offset, length: length)] }
        return ByteSpan.map(container, start: offset, length: length)
    }

    private static func read(_ source: DiscSource, _ container: [ByteSpan]?, _ offset: Int, _ length: Int) throws -> [UInt8] {
        guard let container else { return try source.read(offset, length) }
        return try ByteSpan.map(container, start: offset, length: length).reduce(into: []) {
            $0 += try source.read($1.offset, $1.length)
        }
    }

    /// OSTA compressed Unicode: first byte 8 = Latin-1, 16 = UTF-16BE.
    private static func decodeName(_ raw: ArraySlice<UInt8>) -> String {
        guard let kind = raw.first else { return "" }
        let encoding: String.Encoding = kind == 16 ? .utf16BigEndian : .isoLatin1
        return (String(bytes: raw.dropFirst(), encoding: encoding) ?? "").trimmingCharacters(in: ["\0"])
    }
}

/// Bounds-checked integer access: damaged images yield zeros instead of a crash.
extension Array where Element == UInt8 {
    private func integer(_ offset: Int, _ count: Int, bigEndian: Bool) -> UInt64 {
        guard offset >= 0, offset + count <= self.count else { return 0 }
        var value: UInt64 = 0
        for i in 0..<count { value = value << 8 | UInt64(self[bigEndian ? offset + i : offset + count - 1 - i]) }
        return value
    }

    func le16(_ offset: Int) -> Int { Int(integer(offset, 2, bigEndian: false)) }
    func le32(_ offset: Int) -> Int { Int(integer(offset, 4, bigEndian: false)) }
    func le64(_ offset: Int) -> Int { Int(clamping: integer(offset, 8, bigEndian: false)) }
    func be16(_ offset: Int) -> Int { Int(integer(offset, 2, bigEndian: true)) }
    func be32(_ offset: Int) -> Int { Int(integer(offset, 4, bigEndian: true)) }
    func ascii(_ offset: Int, _ length: Int) -> String {
        guard offset >= 0, offset + length <= count else { return "" }
        return String(decoding: self[offset..<(offset + length)], as: UTF8.self).trimmingCharacters(in: ["\0", " "])
    }
}
