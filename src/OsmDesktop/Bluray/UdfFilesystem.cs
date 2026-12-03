using System.Buffers.Binary;
using System.Text;

namespace OsmDesktop;

internal readonly record struct UdfEntry(string Name, byte Flags, long Size, long Lbn, long Partition)
{
    public bool IsDirectory => (Flags & 2) != 0;
    public bool IsDeleted => (Flags & 4) != 0;
    public bool IsParent => (Flags & 8) != 0;
}

internal readonly record struct UdfFileInfo(long Size, int AllocType, int AdStart, int AdLength, byte[] RawEntry);

internal readonly record struct UdfExtent(long Size, long Lbn, long Partition, int ExtentType, bool Embedded);

/// <summary>
/// Pure C# UDF 1.02–2.60 filesystem reader for Blu-ray ISO images (ECMA-167).
/// Supports Metadata Partition (UDF 2.50/2.60) with Mirror fallback, File Entry (261) & Extended File Entry (266),
/// short/long/inline allocation descriptors, AED (258) continuation chains for 40GB+ fragmented M2TS files,
/// and nested ISO-in-ISO containers.
/// </summary>
internal sealed class UdfFilesystem
{
    public const int SectorSize = 2048;

    private readonly IBlurayBlockSource _source;
    private readonly long _partitionStart;
    private readonly byte[]? _metadata;
    private readonly UdfEntry _fsd;

    public IBlurayBlockSource Source => _source;
    public string VolumeLabel { get; }

    private UdfFilesystem(IBlurayBlockSource source, long partitionStart, byte[]? metadata, UdfEntry fsd, string volumeLabel)
    {
        _source = source;
        _partitionStart = partitionStart;
        _metadata = metadata;
        _fsd = fsd;
        VolumeLabel = volumeLabel;
    }

    public static UdfFilesystem Open(IBlurayBlockSource source, CancellationToken ct = default)
    {
        var anchor = ReadAvdp(source, ct);
        var vdsLen = (int)Math.Min(U32(anchor, 16), 256 * SectorSize);
        var vdsLoc = U32(anchor, 20);
        if (vdsLen < SectorSize)
            throw new IOException("UDF 卷描述符序列无效");

        var descriptors = source.ReadExact(vdsLoc * SectorSize, vdsLen, ct);
        long partitionStart = -1;
        byte[]? lvd = null;

        for (var pos = 0; pos + SectorSize <= descriptors.Length; pos += SectorSize)
        {
            var tag = U16(descriptors, pos);
            if (tag == 8) break; // Terminating Descriptor
            if (tag == 5)
            {
                partitionStart = U32(descriptors, pos + 188);
            }
            else if (tag == 6)
            {
                lvd = new byte[SectorSize];
                Buffer.BlockCopy(descriptors, pos, lvd, 0, SectorSize);
            }
        }

        if (partitionStart < 0 || lvd == null)
            throw new IOException("未找到有效的 UDF 逻辑卷或分区信息");

        var volLabel = DecodeDString(lvd, 84, 128);
        var fsd = new UdfEntry(
            "FSD",
            0,
            U32(lvd, 248) & 0x3FFFFFFF,
            U32(lvd, 252),
            U16(lvd, 256));

        var mapTableLen = (int)U32(lvd, 264);
        var mapCount = (int)U32(lvd, 268);
        var posMap = 440;
        var mapEnd = Math.Min(lvd.Length, posMap + mapTableLen);
        var hasPhysical = false;
        long metaLbn = -1;
        long mirrorLbn = -1;

        for (var i = 0; i < mapCount && posMap + 2 <= mapEnd; i++)
        {
            var kind = lvd[posMap];
            var len = lvd[posMap + 1];
            if (len == 0 || posMap + len > mapEnd) break;

            if (kind == 1 && len >= 6)
            {
                hasPhysical = true;
            }
            else if (kind == 2 && len >= 48)
            {
                var id = Encoding.ASCII.GetString(lvd, posMap + 5, Math.Min(23, len - 5));
                if (id.Contains("Metadata Partition", StringComparison.OrdinalIgnoreCase))
                {
                    metaLbn = U32(lvd, posMap + 40);
                    mirrorLbn = U32(lvd, posMap + 44);
                }
            }
            posMap += len;
        }

        byte[]? metadata = null;
        if (metaLbn >= 0)
        {
            metadata = TryLoadMetadataFile(source, partitionStart, metaLbn, ct);
            if ((metadata == null || metadata.Length == 0) && mirrorLbn >= 0 && mirrorLbn != 0xFFFFFFFF)
                metadata = TryLoadMetadataFile(source, partitionStart, mirrorLbn, ct);
            if (metadata == null || metadata.Length == 0)
                throw new IOException("UDF Metadata 分区数据读取失败");
        }
        else if (!(hasPhysical && fsd.Partition == 0))
        {
            throw new IOException("未找到可用的 UDF 分区映射");
        }

        return new UdfFilesystem(source, partitionStart, metadata, fsd, volLabel);
    }

    private static byte[] ReadAvdp(IBlurayBlockSource source, CancellationToken ct)
    {
        var primary = source.ReadExact(256L * SectorSize, SectorSize, ct);
        if (primary.Length >= 24 && U16(primary, 0) == 2)
            return primary;

        if (source.TotalSize >= 512L * SectorSize)
        {
            var lastSec = (source.TotalSize / SectorSize) - 1;
            foreach (var sec in new[] { lastSec, lastSec - 256 })
            {
                if (sec <= 0) continue;
                var candidate = source.ReadExact(sec * SectorSize, SectorSize, ct);
                if (candidate.Length >= 24 && U16(candidate, 0) == 2)
                    return candidate;
            }
        }

        throw new IOException("未在 ISO 中找到有效的 UDF 文件系统（AVDP）");
    }

    private static byte[]? TryLoadMetadataFile(IBlurayBlockSource source, long partitionStart, long lbn, CancellationToken ct)
    {
        try
        {
            var fe = source.ReadExact((partitionStart + lbn) * SectorSize, SectorSize, ct);
            var info = ParseFileInfo(fe);
            if (info.Size <= 0 || info.Size > 128 * 1024 * 1024) return null;

            var spans = new List<BluraySpan>();
            var extents = ReadAllExtents(info, 0, (p, b, len) => source.ReadExact((partitionStart + b) * SectorSize, len, ct));
            foreach (var ext in extents)
            {
                if (ext.Embedded || ext.ExtentType != 0 || ext.Size <= 0) continue;
                spans.Add(new BluraySpan((partitionStart + ext.Lbn) * SectorSize, ext.Size));
            }
            if (spans.Count == 0) return null;

            source.PrefetchSpans(spans, gapBytes: 262144, maxChunkBytes: 8 * 1024 * 1024, ct);
            var ms = new MemoryStream((int)Math.Min(info.Size, 32 * 1024 * 1024));
            foreach (var s in spans)
            {
                var remaining = s.Length;
                var off = s.Offset;
                while (remaining > 0)
                {
                    var take = (int)Math.Min(remaining, 2 * 1024 * 1024);
                    var chunk = source.ReadExact(off, take, ct);
                    if (chunk.Length == 0) break;
                    ms.Write(chunk, 0, chunk.Length);
                    off += chunk.Length;
                    remaining -= chunk.Length;
                }
            }
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    public long PhysicalOffset(long lbn) => (_partitionStart + lbn) * SectorSize;

    public UdfEntry GetRoot(CancellationToken ct = default)
    {
        var fsdBytes = ReadEntryBlock(_fsd, ct);
        return new UdfEntry(
            "/",
            2,
            U32(fsdBytes, 400) & 0x3FFFFFFF,
            U32(fsdBytes, 404),
            U16(fsdBytes, 408));
    }

    public UdfFileInfo GetFileInfo(UdfEntry entry, CancellationToken ct = default)
    {
        var fe = ReadEntryBlock(entry, ct);
        return ParseFileInfo(fe);
    }

    public byte[] ReadFileBytes(UdfEntry entry, CancellationToken ct = default)
    {
        var info = GetFileInfo(entry, ct);
        if (info.Size <= 0) return Array.Empty<byte>();
        if (info.AllocType == 3)
        {
            var len = (int)Math.Min(info.Size, Math.Min(info.AdLength, Math.Max(0, info.RawEntry.Length - info.AdStart)));
            var embedded = new byte[len];
            Buffer.BlockCopy(info.RawEntry, info.AdStart, embedded, 0, len);
            return embedded;
        }

        var extents = ReadAllExtents(info, entry.Partition, (part, lbn, len) => ReadPartitionData(part, lbn, len, ct));
        var ms = new MemoryStream((int)Math.Min(info.Size, 16 * 1024 * 1024));
        long left = info.Size;
        foreach (var ext in extents)
        {
            if (left <= 0 || ext.Size <= 0) break;
            var take = (int)Math.Min(left, ext.Size);
            if (ext.ExtentType == 0)
            {
                var part = ext.Partition < 0 ? entry.Partition : ext.Partition;
                var data = ReadPartitionData(part, ext.Lbn, take, ct);
                ms.Write(data, 0, Math.Min(take, data.Length));
            }
            else
            {
                // Unrecorded / zero-filled extent
                ms.Write(new byte[take], 0, take);
            }
            left -= take;
        }
        return ms.ToArray();
    }

    public (long FileSize, List<BluraySpan> Spans) GetPhysicalSpans(UdfEntry entry, CancellationToken ct = default)
    {
        var info = GetFileInfo(entry, ct);
        var extents = ReadAllExtents(info, entry.Partition, (part, lbn, len) => ReadPartitionData(part, lbn, len, ct));
        var spans = new List<BluraySpan>(extents.Count);
        long left = info.Size;
        foreach (var ext in extents)
        {
            if (left <= 0) break;
            if (ext.Embedded)
                throw new IOException($"文件 {entry.Name} 为内联数据，不支持流式物理映射");
            if (ext.Size <= 0 || ext.ExtentType != 0) continue;
            var part = ext.Partition < 0 ? entry.Partition : ext.Partition;
            if (part != 0) continue;
            var take = Math.Min(left, ext.Size);
            spans.Add(new BluraySpan(PhysicalOffset(ext.Lbn), take));
            left -= take;
        }
        return (info.Size, spans);
    }

    public List<UdfEntry> ListDirectory(UdfEntry dir, CancellationToken ct = default)
    {
        var data = ReadFileBytes(dir, ct);
        var entries = new List<UdfEntry>();
        var pos = 0;
        while (pos + 38 <= data.Length && U16(data, pos) == 257)
        {
            var flags = data[pos + 18];
            var nameLen = data[pos + 19];
            var icbSize = U32(data, pos + 20) & 0x3FFFFFFF;
            var icbLbn = U32(data, pos + 24);
            var icbPart = U16(data, pos + 28);
            var implLen = U16(data, pos + 36);
            var nameStart = pos + 38 + implLen;
            if (nameStart + nameLen > data.Length) break;

            var name = DecodeOstaString(data, nameStart, nameLen);
            if (!string.IsNullOrEmpty(name) && (flags & 4) == 0 && (flags & 8) == 0)
            {
                entries.Add(new UdfEntry(name, flags, icbSize, icbLbn, icbPart));
            }
            pos += (38 + implLen + nameLen + 3) & ~3;
        }
        return entries;
    }

    public bool TryFindChild(UdfEntry dir, string name, out UdfEntry child, CancellationToken ct = default)
    {
        foreach (var entry in ListDirectory(dir, ct))
        {
            if (entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                child = entry;
                return true;
            }
        }
        child = default;
        return false;
    }

    public void PrefetchEntries(IEnumerable<UdfEntry> entries, bool includeData, CancellationToken ct = default)
    {
        var spans = new List<BluraySpan>();
        foreach (var e in entries)
        {
            if (includeData)
            {
                var (_, fileSpans) = GetPhysicalSpans(e, ct);
                spans.AddRange(fileSpans);
            }
            else if (e.Partition == 0)
            {
                spans.Add(new BluraySpan(PhysicalOffset(e.Lbn), Math.Max(SectorSize, e.Size)));
            }
        }
        _source.PrefetchSpans(spans, gapBytes: 262144, maxChunkBytes: 4 * 1024 * 1024, ct);
    }

    public (UdfEntry BdmvDir, List<string> PathParts, UdfFilesystem ActiveFs) FindBdmv(CancellationToken ct = default)
    {
        var root = GetRoot(ct);
        var (dir, pathParts) = SearchBdmv(root, ct);
        if (pathParts.Count > 0)
            return (dir, pathParts, this);

        // Support nested single .iso wrapped inside an outer UDF ISO (matches OSM ingest).
        var nestedCandidates = ListDirectory(root, ct)
            .Where(e => !e.IsDirectory && e.Name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nestedCandidates.Count == 1)
        {
            var innerEntry = nestedCandidates[0];
            var (innerSize, innerSpans) = GetPhysicalSpans(innerEntry, ct);
            if (innerSpans.Count > 0 && innerSpans.Sum(s => s.Length) >= innerSize)
            {
                var mapped = new MappedBlurayBlockSource(_source, innerSpans, innerSize);
                var nestedFs = Open(mapped, ct);
                var (nestedDir, nestedPath) = nestedFs.SearchBdmv(nestedFs.GetRoot(ct), ct);
                if (nestedPath.Count > 0)
                {
                    nestedPath.Insert(0, innerEntry.Name);
                    return (nestedDir, nestedPath, nestedFs);
                }
            }
        }

        throw new IOException("ISO 镜像中未找到 BDMV 蓝光原盘目录");
    }

    private (UdfEntry Dir, List<string> PathParts) SearchBdmv(UdfEntry root, CancellationToken ct)
    {
        var queue = new Queue<(UdfEntry Entry, List<string> Path)>();
        var visited = new HashSet<(long Part, long Lbn)>();
        queue.Enqueue((root, new List<string>()));

        UdfEntry bestDir = default;
        List<string> bestPath = new();
        int[] bestScore = [-1, -1, -1, int.MinValue];

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (cur, curPath) = queue.Dequeue();
            if (!visited.Add((cur.Partition, cur.Lbn))) continue;

            foreach (var child in ListDirectory(cur, ct))
            {
                if (!child.IsDirectory) continue;
                var nextPath = new List<string>(curPath) { child.Name };
                if (!child.Name.Equals("BDMV", StringComparison.OrdinalIgnoreCase))
                {
                    if (curPath.Count < 4) queue.Enqueue((child, nextPath));
                    continue;
                }

                int[] score = [0, 0, 0, -nextPath.Count];
                foreach (var sub in new[] { "PLAYLIST", "STREAM", "CLIPINF" })
                {
                    if (TryFindChild(child, sub, out var subDir, ct))
                    {
                        var count = ListDirectory(subDir, ct).Count;
                        score[1]++;
                        score[2] += count;
                        if (count > 0) score[0]++;
                    }
                }

                var better = bestPath.Count == 0;
                for (var i = 0; i < score.Length; i++)
                {
                    if (score[i] != bestScore[i])
                    {
                        better = better || score[i] > bestScore[i];
                        break;
                    }
                }
                if (better)
                {
                    bestDir = child;
                    bestPath = nextPath;
                    bestScore = score;
                }
            }
        }

        return (bestDir, bestPath);
    }

    private byte[] ReadEntryBlock(UdfEntry e, CancellationToken ct)
    {
        var len = (int)Math.Max(SectorSize, Math.Min(e.Size, 64 * 1024));
        return ReadPartitionData(e.Partition, e.Lbn, len, ct);
    }

    private byte[] ReadPartitionData(long partition, long lbn, int length, CancellationToken ct)
    {
        if (partition == 0)
            return _source.ReadExact(PhysicalOffset(lbn), length, ct);

        if (_metadata == null) return Array.Empty<byte>();
        var start = lbn * SectorSize;
        if (start < 0 || start >= _metadata.Length) return Array.Empty<byte>();
        var take = (int)Math.Min(length, _metadata.Length - start);
        var buf = new byte[take];
        Buffer.BlockCopy(_metadata, (int)start, buf, 0, take);
        return buf;
    }

    private static UdfFileInfo ParseFileInfo(byte[] fe)
    {
        if (fe.Length < 176) return new UdfFileInfo(0, -1, 0, 0, fe);
        var tag = U16(fe, 0);
        var allocType = U16(fe, 34) & 7;
        var lea = tag switch
        {
            261 => 168,
            266 => 208,
            _ => -1
        };
        if (lea < 0 || lea + 8 > fe.Length)
            return new UdfFileInfo(0, -1, 0, 0, fe);

        var eaLen = (int)U32(fe, lea);
        var adLen = (int)U32(fe, lea + 4);
        var size = U64(fe, 56);
        var adStart = lea + 8 + eaLen;
        return new UdfFileInfo(size, allocType, adStart, adLen, fe);
    }

    private static List<UdfExtent> ReadAllExtents(UdfFileInfo info, long defaultPartition, Func<long, long, int, byte[]> readPartition)
    {
        var result = new List<UdfExtent>();
        if (info.AllocType == 3)
        {
            result.Add(new UdfExtent(info.AdLength, 0, -1, 0, true));
            return result;
        }
        if (info.AllocType is not (0 or 1))
            return result;

        var step = info.AllocType == 0 ? 8 : 16;
        var buf = info.RawEntry;
        var start = info.AdStart;
        var length = info.AdLength;
        var currentPartition = defaultPartition;
        var visitedAed = new HashSet<(long, long)>();

        for (var chain = 0; chain < 256; chain++)
        {
            var end = Math.Min(buf.Length, start + length);
            var jumped = false;

            for (var pos = start; pos + step <= end; pos += step)
            {
                var rawLen = U32(buf, pos);
                var extType = (int)((rawLen >> 30) & 3);
                var extSize = rawLen & 0x3FFFFFFF;
                var lbn = U32(buf, pos + 4);
                var part = info.AllocType == 1 ? U16(buf, pos + 8) : currentPartition;

                if (extSize == 0 && lbn == 0) continue;

                if (extType == 3)
                {
                    // Continuation Allocation Extent Descriptor (AED, tag 258)
                    if (!visitedAed.Add((part, lbn))) break;
                    var aedLen = (int)Math.Max(SectorSize, Math.Min(extSize, 256 * 1024));
                    var aed = readPartition(part, lbn, aedLen);
                    if (aed.Length < 24 || U16(aed, 0) != 258) break;
                    buf = aed;
                    start = 24;
                    length = (int)U32(aed, 20);
                    currentPartition = part;
                    jumped = true;
                    break;
                }

                result.Add(new UdfExtent(extSize, lbn, part, extType, false));
            }

            if (!jumped) break;
        }

        return result;
    }

    private static string DecodeDString(byte[] data, int offset, int fieldLength)
    {
        if (offset < 0 || offset + fieldLength > data.Length || fieldLength < 2) return "";
        var actualLen = data[offset + fieldLength - 1];
        if (actualLen <= 1 || actualLen > fieldLength - 1) return "";
        return DecodeOstaString(data, offset, actualLen).Trim();
    }

    private static string DecodeOstaString(byte[] data, int offset, int length)
    {
        if (length <= 0 || offset + length > data.Length) return "";
        var compId = data[offset];
        var payloadOffset = offset + 1;
        var payloadLen = length - 1;
        if (payloadLen <= 0) return "";

        if (compId == 8)
            return Encoding.Latin1.GetString(data, payloadOffset, payloadLen).TrimEnd('\0');
        if (compId == 16)
            return Encoding.BigEndianUnicode.GetString(data, payloadOffset, payloadLen & ~1).TrimEnd('\0');
        return Encoding.UTF8.GetString(data, payloadOffset, payloadLen).TrimEnd('\0');
    }

    private static int U16(byte[] b, int off) => off + 2 <= b.Length ? BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(off, 2)) : 0;
    private static long U32(byte[] b, int off) => off + 4 <= b.Length ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(off, 4)) : 0;
    private static long U64(byte[] b, int off) => off + 8 <= b.Length ? (long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(off, 8)), (ulong)long.MaxValue) : 0;
}
