using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;

namespace OsmDesktop;

internal sealed class BlurayStreamInfo
{
    public string Kind { get; init; } = ""; // video / audio / subtitle
    public int Pid { get; init; }
    public byte CodingType { get; init; }
    public string Codec { get; init; } = "";
    public string Language { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public int Channels { get; init; }
    public int SampleRate { get; init; }

    public string FormatLabel(int ordinal)
    {
        var parts = new List<string>();
        var langName = BlurayLanguageNames.ToDisplay(Language);
        if (!string.IsNullOrEmpty(langName)) parts.Add(langName);
        if (!string.IsNullOrEmpty(Codec)) parts.Add(Codec);
        if (Kind == "audio" && Channels > 0)
            parts.Add(Channels switch { 8 => "7.1", 6 => "5.1", 2 => "2.0", 1 => "1.0", _ => $"{Channels}ch" });
        if (Kind == "video" && Height > 0)
            parts.Add(Height >= 2160 ? "4K" : $"{Height}p");
        return parts.Count > 0 ? string.Join(" · ", parts) : $"轨道 #{ordinal + 1}";
    }
}

internal sealed class BlurayPlayItem
{
    public string ClipId { get; init; } = ""; // e.g. "00001"
    public string ClipFileName => $"{ClipId}.m2ts";
    public uint InTime { get; init; }  // 45 kHz
    public uint OutTime { get; init; } // 45 kHz
    public int ConnectionCondition { get; init; }
    public double DurationSeconds => OutTime > InTime ? (OutTime - InTime) / 45000.0 : 0;
    public List<BlurayStreamInfo> VideoStreams { get; } = new();
    public List<BlurayStreamInfo> AudioStreams { get; } = new();
    public List<BlurayStreamInfo> SubtitleStreams { get; } = new();
}

internal sealed class BlurayChapter
{
    public int Number { get; init; }
    public string Title { get; init; } = "";
    public double StartSeconds { get; init; }
    public double EndSeconds { get; init; }
}

internal sealed class BlurayPlaylist
{
    public int Id { get; init; } // e.g. 800 for 00800.mpls
    public string FileName { get; init; } = ""; // e.g. "00800.mpls"
    public List<BlurayPlayItem> Items { get; } = new();
    public List<BlurayChapter> Chapters { get; } = new();
    public double DurationSeconds { get; set; }
    public long UniqueSizeBytes { get; set; }
    public long MaxClipSizeBytes { get; set; }
    public bool IsMainFeature { get; set; }
    public string CategoryLabel { get; set; } = "标题"; // 正片 / 正片分支 / 花絮

    public List<BlurayStreamInfo> VideoStreams => Items.Count > 0 ? Items[0].VideoStreams : new();
    public List<BlurayStreamInfo> AudioStreams => Items.Count > 0 ? Items[0].AudioStreams : new();
    public List<BlurayStreamInfo> SubtitleStreams => Items.Count > 0 ? Items[0].SubtitleStreams : new();

    public string SummaryLine()
    {
        var parts = new List<string>();
        if (VideoStreams.Count > 0)
        {
            var v = VideoStreams[0];
            var res = v.Height >= 2160 ? "4K" : v.Height > 0 ? $"{v.Height}p" : "";
            parts.Add(string.IsNullOrEmpty(res) ? v.Codec : $"{res} {v.Codec}");
        }
        if (AudioStreams.Count > 0) parts.Add($"{AudioStreams.Count}音轨");
        if (SubtitleStreams.Count > 0) parts.Add($"{SubtitleStreams.Count}字幕");
        if (Chapters.Count > 1) parts.Add($"{Chapters.Count}章节");
        if (Items.Count > 1) parts.Add($"{Items.Count}片段");
        return string.Join(" · ", parts);
    }
}

internal readonly record struct BlurayClipSlice(string ClipFileName, long StartByte, long Length, List<BluraySpan> PhysicalSpans);

/// <summary>
/// Full Blu-ray ISO disc parser (UDF + BDMV/META + PLAYLIST MPLS + CLIPINF EP_map).
/// Produces a structured disc menu (Main feature, alternate editions/branches, bonus features, chapters, tracks)
/// and resolves any playlist into physical ISO byte slices for zero-transcode streaming in libmpv.
/// </summary>
internal sealed class BlurayDisc : IDisposable
{
    private readonly BlurayBlockSource _rootSource;
    private readonly UdfFilesystem _fs;
    private readonly UdfEntry _streamDir;
    private readonly UdfEntry? _clipInfDir;
    private readonly Dictionary<string, UdfEntry> _streamEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _streamSizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<BluraySpan>> _streamSpanCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, UdfEntry> _clipInfEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(uint Pts45k, long Spn)>> _epMapCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sliceLock = new();

    public string DiscId { get; } = Guid.NewGuid().ToString("N")[..12];
    public string DiscTitle { get; }
    public string VolumeLabel { get; }
    public string BdmvPath { get; }
    public IReadOnlyList<BlurayPlaylist> AllPlaylists { get; }
    public IReadOnlyList<BlurayPlaylist> MenuPlaylists { get; }
    public BlurayPlaylist MainPlaylist { get; }

    private BlurayDisc(
        BlurayBlockSource rootSource,
        UdfFilesystem fs,
        UdfEntry streamDir,
        UdfEntry? clipInfDir,
        string discTitle,
        string bdmvPath,
        Dictionary<string, UdfEntry> streamEntries,
        Dictionary<string, long> streamSizes,
        Dictionary<string, UdfEntry> clipInfEntries,
        List<BlurayPlaylist> allPlaylists,
        List<BlurayPlaylist> menuPlaylists,
        BlurayPlaylist mainPlaylist)
    {
        _rootSource = rootSource;
        _fs = fs;
        _streamDir = streamDir;
        _clipInfDir = clipInfDir;
        DiscTitle = discTitle;
        VolumeLabel = fs.VolumeLabel;
        BdmvPath = bdmvPath;
        _streamEntries = streamEntries;
        _streamSizes = streamSizes;
        _clipInfEntries = clipInfEntries;
        AllPlaylists = allPlaylists;
        MenuPlaylists = menuPlaylists;
        MainPlaylist = mainPlaylist;
    }

    public static BlurayDisc Open(string url, Dictionary<string, string>? headers, string? userAgent, bool allowInsecureTls, int? preferredPlaylistId = null, CancellationToken ct = default)
    {
        var rootSource = new BlurayBlockSource(url, headers, userAgent, allowInsecureTls);
        return Open(rootSource, preferredPlaylistId, ct);
    }

    public static BlurayDisc Open(BlurayBlockSource rootSource, int? preferredPlaylistId = null, CancellationToken ct = default)
    {
        try
        {
            var outerFs = UdfFilesystem.Open(rootSource, ct);
            var (bdmvDir, pathParts, fs) = outerFs.FindBdmv(ct);
            var bdmvPath = string.Join("/", pathParts);

            // Detect AACS directory for diagnostic messaging if M2TS turns out encrypted.
            var hasAacs = fs.TryFindChild(fs.GetRoot(ct), "AACS", out _, ct);

            if (!fs.TryFindChild(bdmvDir, "PLAYLIST", out var playlistDir, ct))
                throw new IOException("蓝光原盘缺少 BDMV/PLAYLIST 目录");
            if (!fs.TryFindChild(bdmvDir, "STREAM", out var streamDir, ct))
                throw new IOException("蓝光原盘缺少 BDMV/STREAM 目录");

            UdfEntry? clipInfDir = fs.TryFindChild(bdmvDir, "CLIPINF", out var clipDir, ct) ? clipDir : null;

            // 1. Read official disc title from BDMV/META/DL/bdmt_*.xml (prefer Chinese, fallback English)
            var discTitle = TryReadDiscMetaTitle(fs, bdmvDir, ct);
            if (string.IsNullOrWhiteSpace(discTitle))
                discTitle = fs.VolumeLabel;

            // 2. Index STREAM/*.m2ts entries and sizes
            var rawStreams = fs.ListDirectory(streamDir, ct)
                .Where(e => !e.IsDirectory && e.Name.EndsWith(".m2ts", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (rawStreams.Count == 0)
                throw new IOException("蓝光原盘 BDMV/STREAM 目录为空");

            fs.PrefetchEntries(rawStreams, includeData: false, ct);
            var streamEntries = new Dictionary<string, UdfEntry>(StringComparer.OrdinalIgnoreCase);
            var streamSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in rawStreams)
            {
                var info = fs.GetFileInfo(s, ct);
                streamEntries[s.Name] = s;
                streamSizes[s.Name] = info.Size;
            }

            // Index CLIPINF/*.clpi entries (lazy parsed on demand)
            var clipInfEntries = new Dictionary<string, UdfEntry>(StringComparer.OrdinalIgnoreCase);
            if (clipInfDir.HasValue)
            {
                foreach (var c in fs.ListDirectory(clipInfDir.Value, ct))
                {
                    if (!c.IsDirectory && c.Name.EndsWith(".clpi", StringComparison.OrdinalIgnoreCase))
                        clipInfEntries[c.Name] = c;
                }
            }

            // 3. Batch prefetch & parse all PLAYLIST/*.mpls
            var rawPlaylists = fs.ListDirectory(playlistDir, ct)
                .Where(e => !e.IsDirectory && e.Name.EndsWith(".mpls", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            fs.PrefetchEntries(rawPlaylists, includeData: false, ct);
            fs.PrefetchEntries(rawPlaylists, includeData: true, ct);

            var allPlaylists = new List<BlurayPlaylist>();
            foreach (var pe in rawPlaylists)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var bytes = fs.ReadFileBytes(pe, ct);
                    var pl = ParseMpls(pe.Name, bytes, streamSizes);
                    if (pl != null && pl.Items.Count > 0 && pl.Items.All(it => streamEntries.ContainsKey(it.ClipFileName)))
                        allPlaylists.Add(pl);
                }
                catch
                {
                    // Skip malformed playlist entry.
                }
            }

            // Fallback: if no valid MPLS exists, synthesize a playlist from the largest M2TS clip.
            if (allPlaylists.Count == 0)
            {
                var largest = streamSizes.OrderByDescending(kv => kv.Value).First();
                var stem = Path.GetFileNameWithoutExtension(largest.Key);
                var synth = new BlurayPlaylist
                {
                    Id = 0,
                    FileName = largest.Key,
                    DurationSeconds = 0,
                    UniqueSizeBytes = largest.Value,
                    MaxClipSizeBytes = largest.Value,
                    IsMainFeature = true,
                    CategoryLabel = "正片"
                };
                synth.Items.Add(new BlurayPlayItem { ClipId = stem, InTime = 0, OutTime = 0, ConnectionCondition = 1 });
                allPlaylists.Add(synth);
            }

            // 4. Select main playlist (honor OSM hint if valid, else proven largest/longest main-feature heuristic)
            BlurayPlaylist? main = null;
            if (preferredPlaylistId is >= 0)
                main = allPlaylists.FirstOrDefault(p => p.Id == preferredPlaylistId.Value);

            main ??= SelectMainPlaylist(allPlaylists, streamSizes);
            main.IsMainFeature = true;
            main.CategoryLabel = "正片";

            // 5. Verify largest playable clip is not AACS/BD+ encrypted (check 192-byte BDAV sync byte 0x47 at +4)
            var checkItem = main.Items.OrderByDescending(i => streamSizes.GetValueOrDefault(i.ClipFileName)).First();
            VerifyDecryptedSample(fs, streamEntries[checkItem.ClipFileName], hasAacs, ct);

            // 6. Build deduplicated, sorted menu list (Main Feature -> Alternate Editions/Branches -> Bonus Features)
            var menuPlaylists = BuildMenuPlaylists(allPlaylists, main);

            return new BlurayDisc(
                rootSource,
                fs,
                streamDir,
                clipInfDir,
                discTitle,
                bdmvPath,
                streamEntries,
                streamSizes,
                clipInfEntries,
                allPlaylists,
                menuPlaylists,
                main);
        }
        catch
        {
            rootSource.Dispose();
            throw;
        }
    }

    public BlurayPlaylist? FindPlaylist(int playlistId)
    {
        return AllPlaylists.FirstOrDefault(p => p.Id == playlistId);
    }

    public List<BlurayClipSlice> ResolvePlaylistSlices(BlurayPlaylist playlist, CancellationToken ct = default)
    {
        lock (_sliceLock)
        {
            // Batch prefetch UDF File Entries for all clips in this playlist in 1 Range request.
            var uncachedEntries = playlist.Items
                .Select(i => i.ClipFileName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(name => !_streamSpanCache.ContainsKey(name) && _streamEntries.ContainsKey(name))
                .Select(name => _streamEntries[name])
                .ToList();
            if (uncachedEntries.Count > 1)
                _fs.PrefetchEntries(uncachedEntries, includeData: false, ct);

            var slices = new List<BlurayClipSlice>(playlist.Items.Count);
            foreach (var item in playlist.Items)
            {
                ct.ThrowIfCancellationRequested();
                if (!_streamEntries.TryGetValue(item.ClipFileName, out var entry))
                    throw new IOException($"缺少原盘片段文件：{item.ClipFileName}");

                if (!_streamSpanCache.TryGetValue(item.ClipFileName, out var fullSpans))
                {
                    var (_, spans) = _fs.GetPhysicalSpans(entry, ct);
                    fullSpans = spans;
                    _streamSpanCache[item.ClipFileName] = fullSpans;
                }

                var fileSize = _streamSizes[item.ClipFileName];
                long startByte = 0;
                long endByte = fileSize;

                // Only use CLPI EP_map trimming when a PlayItem genuinely selects a sub-range (< 95%) of a clip.
                if (item.OutTime > item.InTime && TryGetEpMap(item.ClipId, ct, out var epMap) && epMap.Count >= 4)
                {
                    var firstPts = epMap[0].Pts45k;
                    var lastPts = epMap[^1].Pts45k;
                    var clipDurSec = lastPts > firstPts ? (lastPts - firstPts) / 45000.0 : 0;
                    if (clipDurSec > 10.0 && item.DurationSeconds > 0 && item.DurationSeconds < clipDurSec * 0.95)
                    {
                        var startSpn = FindSpnAtOrBefore(epMap, item.InTime);
                        var endSpn = FindSpnAfter(epMap, item.OutTime);
                        var sByte = startSpn * 192L;
                        var eByte = endSpn > 0 ? Math.Min(fileSize, endSpn * 192L) : fileSize;
                        var minReasonable = (long)(fileSize * (item.DurationSeconds / clipDurSec) * 0.35);
                        if (eByte > sByte + 192 * 64 && (eByte - sByte) >= minReasonable)
                        {
                            startByte = sByte;
                            endByte = eByte;
                        }
                    }
                }

                // Align to 192-byte BDAV M2TS packet boundaries.
                startByte = (startByte / 192L) * 192L;
                endByte = (endByte / 192L) * 192L;
                var sliceLen = Math.Max(0, endByte - startByte);
                var mappedSpans = startByte == 0 && sliceLen == fileSize
                    ? fullSpans
                    : MappedBlurayBlockSource.MapRange(fullSpans, startByte, sliceLen);

                slices.Add(new BlurayClipSlice(item.ClipFileName, startByte, sliceLen, mappedSpans));
            }
            return slices;
        }
    }

    public BluraySpanStream OpenPlaylistStream(BlurayPlaylist playlist, CancellationToken ct = default)
    {
        var slices = ResolvePlaylistSlices(playlist, ct);
        var allSpans = new List<BluraySpan>();
        foreach (var slice in slices)
            allSpans.AddRange(slice.PhysicalSpans);
        return _fs.Source.OpenSpanStream(allSpans);
    }

    public BluraySpanStream OpenSliceStream(BlurayClipSlice slice)
    {
        return _fs.Source.OpenSpanStream(slice.PhysicalSpans);
    }

    /// <summary>
    /// Builds a unified `osmbd://` virtual M2TS stream URL for both single-clip and multi-clip
    /// Seamless Branching playlists (matching libbluray's continuous bd_read byte stream without mpv edl://).
    /// </summary>
    public string BuildMpvUrl(BlurayPlaylist playlist)
    {
        return $"osmbd://{DiscId}/pl/{playlist.Id}";
    }

    private bool TryGetEpMap(string clipId, CancellationToken ct, out List<(uint Pts45k, long Spn)> map)
    {
        if (_epMapCache.TryGetValue(clipId, out map!))
            return map.Count > 0;

        map = new List<(uint, long)>();
        var clpiName = $"{clipId}.clpi";
        if (_clipInfEntries.TryGetValue(clpiName, out var entry))
        {
            try
            {
                var data = _fs.ReadFileBytes(entry, ct);
                map = ParseClpiEpMap(data);
            }
            catch
            {
                map = new List<(uint, long)>();
            }
        }
        _epMapCache[clipId] = map;
        return map.Count > 0;
    }

    private static long FindSpnAtOrBefore(List<(uint Pts45k, long Spn)> map, uint pts45k)
    {
        long best = 0;
        foreach (var entry in map)
        {
            if (entry.Pts45k <= pts45k) best = entry.Spn;
            else break;
        }
        return best;
    }

    private static long FindSpnAfter(List<(uint Pts45k, long Spn)> map, uint pts45k)
    {
        foreach (var entry in map)
        {
            if (entry.Pts45k >= pts45k) return entry.Spn;
        }
        return 0;
    }

    private static void VerifyDecryptedSample(UdfFilesystem fs, UdfEntry clipEntry, bool hasAacs, CancellationToken ct)
    {
        var (size, spans) = fs.GetPhysicalSpans(clipEntry, ct);
        if (size < 192 * 4 || spans.Count == 0) return;

        var sample = fs.Source.ReadExact(spans[0].Offset, (int)Math.Min(6144, spans[0].Length), ct);
        if (sample.Length < 192 * 4) return;

        var validSync = 0;
        var checkedPkts = Math.Min(16, sample.Length / 192);
        for (var i = 0; i < checkedPkts; i++)
        {
            if (sample[i * 192 + 4] == 0x47) validSync++;
        }

        if (validSync < checkedPkts / 2)
        {
            throw new IOException(hasAacs
                ? "该蓝光原盘受 AACS / BD+ 加密保护，无法直接播放"
                : "蓝光原盘 M2TS 数据格式异常或已加密，无法直接播放");
        }
    }

    private static string TryReadDiscMetaTitle(UdfFilesystem fs, UdfEntry bdmvDir, CancellationToken ct)
    {
        try
        {
            if (!fs.TryFindChild(bdmvDir, "META", out var metaDir, ct)) return "";
            if (!fs.TryFindChild(metaDir, "DL", out var dlDir, ct)) return "";
            var files = fs.ListDirectory(dlDir, ct)
                .Where(e => !e.IsDirectory && e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (files.Count == 0) return "";

            string[] preferred = ["bdmt_zho.xml", "bdmt_chi.xml", "bdmt_zhs.xml", "bdmt_zht.xml", "bdmt_cmn.xml", "bdmt_eng.xml"];
            UdfEntry chosen = files[0];
            foreach (var pref in preferred)
            {
                var hit = files.FirstOrDefault(f => f.Name.Equals(pref, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(hit.Name)) { chosen = hit; break; }
            }

            var xmlBytes = fs.ReadFileBytes(chosen, ct);
            if (xmlBytes.Length == 0) return "";
            var doc = XDocument.Parse(Encoding.UTF8.GetString(xmlBytes).TrimStart('\uFEFF', '\0'));
            var titleNode = doc.Descendants().FirstOrDefault(el => el.Name.LocalName.Equals("name", StringComparison.OrdinalIgnoreCase));
            return titleNode?.Value?.Trim() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static BlurayPlaylist SelectMainPlaylist(List<BlurayPlaylist> playlists, Dictionary<string, long> streamSizes)
    {
        var largestClip = streamSizes.OrderByDescending(kv => kv.Value).FirstOrDefault().Key ?? "";
        BlurayPlaylist? best = null;
        foreach (var p in playlists)
        {
            if (best == null) { best = p; continue; }

            // Prefer playlists containing valid duration > 20 min, then largest unique size, then largest clip, then duration.
            var pFeature = p.DurationSeconds >= 1200;
            var bFeature = best.DurationSeconds >= 1200;
            if (pFeature != bFeature) { if (pFeature) best = p; continue; }

            if (p.UniqueSizeBytes != best.UniqueSizeBytes)
            {
                if (p.UniqueSizeBytes > best.UniqueSizeBytes) best = p;
                continue;
            }
            if (p.MaxClipSizeBytes != best.MaxClipSizeBytes)
            {
                if (p.MaxClipSizeBytes > best.MaxClipSizeBytes) best = p;
                continue;
            }
            if (Math.Abs(p.DurationSeconds - best.DurationSeconds) > 1.0)
            {
                if (p.DurationSeconds > best.DurationSeconds) best = p;
                continue;
            }
            // Prefer playlist referencing the largest clip if still tied.
            var pHasLargest = !string.IsNullOrEmpty(largestClip) && p.Items.Any(i => i.ClipFileName.Equals(largestClip, StringComparison.OrdinalIgnoreCase));
            var bHasLargest = !string.IsNullOrEmpty(largestClip) && best.Items.Any(i => i.ClipFileName.Equals(largestClip, StringComparison.OrdinalIgnoreCase));
            if (pHasLargest && !bHasLargest) best = p;
        }
        return best!;
    }

    private static List<BlurayPlaylist> BuildMenuPlaylists(List<BlurayPlaylist> all, BlurayPlaylist main)
    {
        var result = new List<BlurayPlaylist> { main };
        var seenSignatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            PlaylistSignature(main)
        };

        var mainDur = Math.Max(1.0, main.DurationSeconds);
        var candidates = all
            .Where(p => p.Id != main.Id && p.DurationSeconds >= 15.0)
            .OrderByDescending(p => p.DurationSeconds)
            .ThenByDescending(p => p.UniqueSizeBytes)
            .ThenBy(p => p.Id);

        foreach (var p in candidates)
        {
            var sig = PlaylistSignature(p);
            if (!seenSignatures.Add(sig)) continue;

            p.CategoryLabel = p.DurationSeconds >= mainDur * 0.55 && p.DurationSeconds >= 1200
                ? "正片分支"
                : p.DurationSeconds >= 180 ? "花絮 / 特别收录" : "短片 / 预告";
            result.Add(p);
            if (result.Count >= 48) break;
        }

        return result;
    }

    private static string PlaylistSignature(BlurayPlaylist p)
    {
        var clips = string.Join(",", p.Items.Select(i => $"{i.ClipId}:{i.InTime / 45000}-{i.OutTime / 45000}"));
        return $"{clips}|{(int)Math.Round(p.DurationSeconds)}";
    }

    private static BlurayPlaylist? ParseMpls(string fileName, byte[] data, Dictionary<string, long> streamSizes)
    {
        if (data.Length < 64 || data[0] != 'M' || data[1] != 'P' || data[2] != 'L' || data[3] != 'S')
            return null;

        var playlistStart = (int)BE32(data, 8);
        var markStart = (int)BE32(data, 12);
        if (playlistStart <= 0 || playlistStart + 10 > data.Length)
            return null;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        _ = int.TryParse(stem, out var plId);

        var pl = new BlurayPlaylist { Id = plId, FileName = fileName };
        var numPlayItems = BE16(data, playlistStart + 6);
        var pos = playlistStart + 10;
        var seenClips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var itemStartSeconds = new List<double>(numPlayItems);
        double runningTime = 0;

        for (var i = 0; i < numPlayItems && pos + 22 <= data.Length; i++)
        {
            var itemLen = BE16(data, pos);
            var itemEnd = pos + 2 + itemLen;
            if (itemLen < 20 || itemEnd > data.Length) break;

            var clipId = ReadAscii(data, pos + 2, 5).Trim();
            var flags = BE16(data, pos + 11);
            var isMultiAngle = (flags & 0x0010) != 0;
            var connCond = flags & 0x000F;
            var inTime = BE32(data, pos + 14);
            var outTime = BE32(data, pos + 18);

            var item = new BlurayPlayItem
            {
                ClipId = clipId,
                InTime = inTime,
                OutTime = outTime,
                ConnectionCondition = connCond
            };

            // Parse STN_table if present (video/audio/PGS stream codecs & ISO-639-2 languages)
            var cursor = pos + 34;
            if (isMultiAngle && cursor + 2 <= itemEnd)
            {
                var numAngles = data[cursor];
                cursor += 2;
                if (numAngles > 1) cursor += (numAngles - 1) * 10;
            }
            if (cursor + 16 <= itemEnd)
                ParseStnTable(data, cursor, itemEnd, item);

            pl.Items.Add(item);
            itemStartSeconds.Add(runningTime);
            runningTime += item.DurationSeconds;

            var m2tsName = item.ClipFileName;
            if (streamSizes.TryGetValue(m2tsName, out var clipSize) && seenClips.Add(m2tsName))
            {
                pl.UniqueSizeBytes += clipSize;
                if (clipSize > pl.MaxClipSizeBytes) pl.MaxClipSizeBytes = clipSize;
            }

            pos = itemEnd;
        }

        if (pl.Items.Count == 0) return null;
        pl.DurationSeconds = runningTime;

        // Parse PlayListMark (Blu-ray chapter markers, mark_type == 1)
        if (markStart > 0 && markStart + 6 <= data.Length)
        {
            var numMarks = BE16(data, markStart + 4);
            var mPos = markStart + 6;
            var chapterTimes = new List<double>();
            for (var m = 0; m < numMarks && mPos + 14 <= data.Length; m++, mPos += 14)
            {
                var markType = data[mPos + 1];
                if (markType != 1) continue; // 1 = entry-mark (chapter)
                var refItem = BE16(data, mPos + 2);
                var markTs = BE32(data, mPos + 4);
                if (refItem >= pl.Items.Count) continue;

                var pi = pl.Items[refItem];
                var rel = markTs >= pi.InTime ? (markTs - pi.InTime) / 45000.0 : 0.0;
                var absSec = Math.Clamp(itemStartSeconds[refItem] + rel, 0, Math.Max(0, runningTime));
                if (chapterTimes.Count == 0 || Math.Abs(absSec - chapterTimes[^1]) >= 1.5)
                    chapterTimes.Add(absSec);
            }

            for (var c = 0; c < chapterTimes.Count; c++)
            {
                var start = chapterTimes[c];
                var end = c + 1 < chapterTimes.Count ? chapterTimes[c + 1] : runningTime;
                pl.Chapters.Add(new BlurayChapter
                {
                    Number = c + 1,
                    Title = $"章节 {c + 1:D2}",
                    StartSeconds = start,
                    EndSeconds = Math.Max(start, end)
                });
            }
        }

        return pl;
    }

    private static void ParseStnTable(byte[] data, int stnStart, int itemEnd, BlurayPlayItem item)
    {
        var stnLen = BE16(data, stnStart);
        var stnEnd = Math.Min(itemEnd, stnStart + 2 + stnLen);
        if (stnStart + 16 > stnEnd) return;

        var numVideo = data[stnStart + 4];
        var numAudio = data[stnStart + 5];
        var numPg = data[stnStart + 6];
        var pos = stnStart + 16;

        void ReadGroup(int count, string kind, List<BlurayStreamInfo> target)
        {
            for (var i = 0; i < count && pos + 2 <= stnEnd; i++)
            {
                var entryLen = data[pos];
                var entryEnd = pos + 1 + entryLen;
                if (entryEnd >= stnEnd) break;
                var streamType = entryLen >= 1 ? data[pos + 1] : (byte)0;
                var pid = streamType == 1 && entryLen >= 3 ? BE16(data, pos + 2) : 0;

                var attrPos = entryEnd;
                var attrLen = data[attrPos];
                var attrEnd = attrPos + 1 + attrLen;
                if (attrEnd > stnEnd) break;

                if (attrLen >= 1)
                {
                    var coding = data[attrPos + 1];
                    var codec = MapCodingType(coding);
                    var lang = "";
                    int w = 0, h = 0, ch = 0, sr = 0;

                    if (kind == "video" && attrLen >= 2)
                    {
                        var vf = data[attrPos + 2] >> 4;
                        (w, h) = vf switch
                        {
                            1 or 3 => (720, 480),
                            2 or 7 => (720, 576),
                            4 or 6 => (1920, 1080),
                            5 => (1280, 720),
                            8 => (3840, 2160),
                            _ => (0, 0)
                        };
                    }
                    else if (kind == "audio" && attrLen >= 5)
                    {
                        ch = (data[attrPos + 2] >> 4) switch { 1 => 1, 3 => 2, 6 => 6, 12 => 8, _ => 0 };
                        sr = (data[attrPos + 2] & 0x0F) switch { 1 => 48000, 4 => 96000, 5 => 192000, _ => 0 };
                        lang = ReadAscii(data, attrPos + 3, 3).Trim('\0', ' ');
                    }
                    else if (kind == "subtitle" && attrLen >= 4)
                    {
                        lang = ReadAscii(data, attrPos + 2, 3).Trim('\0', ' ');
                    }

                    target.Add(new BlurayStreamInfo
                    {
                        Kind = kind,
                        Pid = pid,
                        CodingType = coding,
                        Codec = codec,
                        Language = lang,
                        Width = w,
                        Height = h,
                        Channels = ch,
                        SampleRate = sr
                    });
                }

                pos = attrEnd;
            }
        }

        ReadGroup(numVideo, "video", item.VideoStreams);
        ReadGroup(numAudio, "audio", item.AudioStreams);
        ReadGroup(numPg, "subtitle", item.SubtitleStreams);
    }

    private static List<(uint Pts45k, long Spn)> ParseClpiEpMap(byte[] data)
    {
        var result = new List<(uint, long)>();
        if (data.Length < 40 || data[0] != 'H' || data[1] != 'D' || data[2] != 'M' || data[3] != 'V')
            return result;

        var cpiStart = (int)BE32(data, 16);
        if (cpiStart <= 0 || cpiStart + 8 > data.Length) return result;
        var cpiLen = (int)BE32(data, cpiStart);
        if (cpiLen <= 0 || cpiStart + 4 + cpiLen > data.Length) return result;

        var epMapStart = cpiStart + 6;
        if (epMapStart + 2 > data.Length) return result;
        var numStreamPids = data[epMapStart + 1];
        if (numStreamPids == 0 || epMapStart + 2 + 12 > data.Length) return result;

        // First stream PID is the primary video stream.
        var entryOff = epMapStart + 2;
        var numCoarse = ((data[entryOff + 3] & 0x03) << 14) | (data[entryOff + 4] << 6) | (data[entryOff + 5] >> 2);
        var numFine = ((data[entryOff + 5] & 0x03) << 16) | (data[entryOff + 6] << 8) | data[entryOff + 7];
        var subOff = (int)BE32(data, entryOff + 8);

        var subStart = epMapStart + subOff;
        if (subStart < 0 || subStart + 4 > data.Length || numCoarse <= 0 || numFine <= 0) return result;

        var fineRel = (int)BE32(data, subStart);
        var coarseStart = subStart + 4;
        var fineStart = subStart + fineRel;
        if (coarseStart + numCoarse * 8 > data.Length || fineStart + numFine * 4 > data.Length)
            return result;

        uint prevPts = 0;
        long prevSpn = -1;
        for (var c = 0; c < numCoarse; c++)
        {
            var cOff = coarseStart + c * 8;
            var refFine = ((data[cOff] << 10) | (data[cOff + 1] << 2) | (data[cOff + 2] >> 6)) & 0x3FFFF;
            var ptsCoarse = (uint)(((data[cOff + 2] & 0x3F) << 8) | data[cOff + 3]);
            var spnCoarse = BE32(data, cOff + 4);

            var nextRefFine = numFine;
            if (c + 1 < numCoarse)
            {
                var ncOff = coarseStart + (c + 1) * 8;
                nextRefFine = ((data[ncOff] << 10) | (data[ncOff + 1] << 2) | (data[ncOff + 2] >> 6)) & 0x3FFFF;
            }
            nextRefFine = Math.Clamp(nextRefFine, refFine, numFine);

            for (var f = refFine; f < nextRefFine; f++)
            {
                var fOff = fineStart + f * 4;
                var w = BE32(data, fOff);
                var ptsFine = (w >> 17) & 0x7FFu;
                var spnFine = w & 0x1FFFFu;
                // Bit 0 of ptsCoarse overlaps bit 10 of ptsFine (bit 19 of 90 kHz PTS); mask it before ORing.
                var pts45k = ((ptsCoarse & ~1u) << 18) | (ptsFine << 8);
                var spn = (long)((spnCoarse & ~0x1FFFFu) | spnFine);
                if (prevSpn >= 0 && (spn < prevSpn || pts45k < prevPts))
                    continue;
                prevPts = pts45k;
                prevSpn = spn;
                result.Add((pts45k, spn));
            }
        }

        return result;
    }

    private static string MapCodingType(byte coding) => coding switch
    {
        0x01 => "MPEG-1",
        0x02 => "MPEG-2",
        0x1B => "H.264",
        0xEA => "VC-1",
        0x24 => "HEVC",
        0x80 => "LPCM",
        0x81 => "AC-3",
        0x82 => "DTS",
        0x83 => "TrueHD",
        0x84 => "E-AC-3",
        0x85 => "DTS-HD HRA",
        0x86 => "DTS-HD MA",
        0xA1 => "E-AC-3",
        0xA2 => "DTS",
        0x90 or 0x91 => "PGS",
        0x92 => "Text",
        _ => $"0x{coding:X2}"
    };

    private static string ReadAscii(byte[] b, int off, int len)
    {
        if (off < 0 || off + len > b.Length) return "";
        return Encoding.ASCII.GetString(b, off, len);
    }

    private static int BE16(byte[] b, int off) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(off, 2));
    private static uint BE32(byte[] b, int off) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(off, 4));

    public void Dispose()
    {
        _rootSource.Dispose();
    }
}

internal static class BlurayLanguageNames
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chi"] = "中文",
        ["zho"] = "中文",
        ["cmn"] = "国语",
        ["yue"] = "粤语",
        ["eng"] = "英语",
        ["jpn"] = "日语",
        ["kor"] = "韩语",
        ["fre"] = "法语",
        ["fra"] = "法语",
        ["ger"] = "德语",
        ["deu"] = "德语",
        ["spa"] = "西班牙语",
        ["ita"] = "意大利语",
        ["rus"] = "俄语",
        ["por"] = "葡萄牙语",
        ["tha"] = "泰语",
        ["vie"] = "越南语",
        ["ind"] = "印尼语",
        ["ara"] = "阿拉伯语",
        ["hin"] = "印地语",
        ["dut"] = "荷兰语",
        ["nld"] = "荷兰语",
        ["pol"] = "波兰语",
        ["swe"] = "瑞典语",
        ["tur"] = "土耳其语",
        ["und"] = "未标注"
    };

    public static string ToDisplay(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        var trimmed = code.Trim();
        return Map.TryGetValue(trimmed, out var label) ? label : trimmed.ToUpperInvariant();
    }
}
