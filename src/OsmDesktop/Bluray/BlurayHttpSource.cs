using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace OsmDesktop;

internal readonly record struct BluraySpan(long Offset, long Length);

internal interface IBlurayBlockSource : IDisposable
{
    long TotalSize { get; }
    byte[] ReadExact(long offset, int length, CancellationToken ct = default);
    void PrefetchSpans(IEnumerable<BluraySpan> spans, int gapBytes = 262144, int maxChunkBytes = 4 * 1024 * 1024, CancellationToken ct = default);
    BluraySpanStream OpenSpanStream(IReadOnlyList<BluraySpan> spans);
}

/// <summary>
/// Bounded random-access + high-throughput sequential HTTP Range / local file reader for Blu-ray ISO images.
/// Mirrors TV BlurayInput: manually follows redirects so OSM auth headers never leak to cross-origin CDN targets,
/// and automatically re-resolves expired 115/cloud 302 links on 401/403/410.
/// </summary>
internal sealed class BlurayBlockSource : IBlurayBlockSource
{
    private const int MetaBlockSize = 256 * 1024;
    private const int MaxCachedBlocks = 128; // 32 MiB LRU cache for UDF / MPLS / CLPI metadata
    private const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";
    private static readonly Regex ContentRangeRegex = new(@"bytes\s+(\d+)-(\d+)/(\d+|\*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly string _sourceUrl;
    private readonly bool _isLocalFile;
    private readonly string? _localPath;
    private readonly Dictionary<string, string> _originHeaders;
    private readonly string _userAgent;
    private readonly HttpClient? _http;

    private readonly object _resolveLock = new();
    private Uri? _originUri;
    private Uri? _resolvedUri;
    private long _totalSize = -1;

    private readonly object _cacheLock = new();
    private readonly Dictionary<long, LinkedListNode<(long BaseOffset, byte[] Data)>> _cacheMap = new();
    private readonly LinkedList<(long BaseOffset, byte[] Data)> _cacheLru = new();
    private volatile bool _disposed;

    public long TotalSize => Volatile.Read(ref _totalSize);

    public BlurayBlockSource(string url, Dictionary<string, string>? headers, string? userAgent, bool allowInsecureTls)
    {
        _sourceUrl = url.Trim();
        _userAgent = string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent.Trim();
        _originHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers != null)
        {
            foreach (var kv in headers)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    _originHeaders[kv.Key.Trim()] = kv.Value.Trim();
            }
        }

        if (Uri.TryCreate(_sourceUrl, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            _isLocalFile = false;
            _originUri = parsed;

            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                ConnectTimeout = TimeSpan.FromSeconds(25),
            };
            if (allowInsecureTls)
            {
                handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            }
            _http = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }
        else
        {
            _isLocalFile = true;
            _localPath = _sourceUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                ? new Uri(_sourceUrl).LocalPath
                : _sourceUrl;
            if (!File.Exists(_localPath))
                throw new FileNotFoundException($"找不到蓝光 ISO 文件：{_localPath}", _localPath);
            _totalSize = new FileInfo(_localPath).Length;
        }
    }

    public byte[] ReadExact(long offset, int length, CancellationToken ct = default)
    {
        if (length <= 0) return Array.Empty<byte>();
        if (offset < 0) throw new IOException($"无效的 ISO 读取偏移：{offset}");

        var output = new byte[length];
        var copied = 0;
        while (copied < length)
        {
            ct.ThrowIfCancellationRequested();
            var at = offset + copied;
            var blockBase = (at / MetaBlockSize) * MetaBlockSize;
            var block = GetOrLoadBlock(blockBase, ct);
            var inBlock = (int)(at - blockBase);
            var avail = block.Length - inBlock;
            if (avail <= 0) break;
            var take = Math.Min(length - copied, avail);
            Buffer.BlockCopy(block, inBlock, output, copied, take);
            copied += take;
        }

        if (copied < length)
            Array.Resize(ref output, copied);
        return output;
    }

    public void PrefetchSpans(IEnumerable<BluraySpan> spans, int gapBytes = 262144, int maxChunkBytes = 4 * 1024 * 1024, CancellationToken ct = default)
    {
        if (_isLocalFile) return;

        var aligned = new List<(long Start, long End)>();
        foreach (var s in spans)
        {
            if (s.Length <= 0 || s.Offset < 0) continue;
            var start = (s.Offset / MetaBlockSize) * MetaBlockSize;
            var end = ((s.Offset + s.Length + MetaBlockSize - 1) / MetaBlockSize) * MetaBlockSize;
            aligned.Add((start, end));
        }
        if (aligned.Count == 0) return;

        aligned.Sort((a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(long Start, long End)>();
        foreach (var seg in aligned)
        {
            if (merged.Count == 0)
            {
                merged.Add(seg);
                continue;
            }
            var prev = merged[^1];
            if (seg.Start <= prev.End + gapBytes && (Math.Max(prev.End, seg.End) - prev.Start) <= maxChunkBytes)
                merged[^1] = (prev.Start, Math.Max(prev.End, seg.End));
            else
                merged.Add(seg);
        }

        foreach (var (start, end) in merged)
        {
            ct.ThrowIfCancellationRequested();
            var allCached = true;
            for (var p = start; p < end; p += MetaBlockSize)
            {
                if (!HasCachedBlock(p)) { allCached = false; break; }
            }
            if (allCached) continue;

            try
            {
                var reqEnd = end - 1;
                var total = TotalSize;
                if (total > 0 && reqEnd >= total) reqEnd = total - 1;
                if (reqEnd < start) continue;

                var data = FetchRangeBytes(start, reqEnd, ct);
                for (var rel = 0; rel < data.Length; rel += MetaBlockSize)
                {
                    var len = Math.Min(MetaBlockSize, data.Length - rel);
                    var block = new byte[len];
                    Buffer.BlockCopy(data, rel, block, 0, len);
                    PutCachedBlock(start + rel, block);
                }
            }
            catch
            {
                // Prefetch is best-effort; individual reads will retry if needed.
            }
        }
    }

    public BluraySpanStream OpenSpanStream(IReadOnlyList<BluraySpan> spans)
    {
        return new BluraySpanStream(this, spans);
    }

    internal HttpResponseMessage OpenHttpRange(long start, long? endInclusive, CancellationToken ct)
    {
        if (_http == null || _originUri == null)
            throw new InvalidOperationException("非 HTTP ISO 数据源");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var target = GetTargetUri();
            var response = SendFollowRedirects(target, start, endInclusive, ct);
            var code = (int)response.StatusCode;
            if ((code == 401 || code == 403 || code == 410) && target != _originUri)
            {
                response.Dispose();
                ResetResolvedUri(target);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                ParseContentRangeSize(response, start);
                return response;
            }
            if (response.StatusCode == HttpStatusCode.OK && start == 0 && endInclusive == null)
            {
                if (response.Content.Headers.ContentLength is > 0 and var cl)
                    UpdateTotalSize(cl);
                return response;
            }

            var statusCode = (int)response.StatusCode;
            response.Dispose();
            throw new IOException($"原盘服务器不支持 Range 随机读取（HTTP {statusCode}）");
        }

        throw new IOException("原盘直链鉴权已过期且重新解析失败");
    }

    internal int ReadLocal(long isoOffset, byte[] buffer, int offset, int count)
    {
        if (_localPath == null) throw new InvalidOperationException("非本地文件数据源");
        using var fs = new FileStream(_localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.RandomAccess);
        if (isoOffset >= fs.Length) return 0;
        fs.Position = isoOffset;
        return fs.Read(buffer, offset, count);
    }

    internal FileStream OpenLocalStream()
    {
        if (_localPath == null) throw new InvalidOperationException("非本地文件数据源");
        return new FileStream(_localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 256 * 1024, FileOptions.SequentialScan);
    }

    internal bool IsLocalFile => _isLocalFile;

    private static readonly string[] KnownNonIsoExtensions =
    [
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".webm", ".ts", ".m2ts", ".flv", ".wmv", ".rmvb", ".mpg", ".mpeg", ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".wav"
    ];

    /// <summary>
    /// Lightweight probe for `.strm` or extensionless stream URLs to detect Blu-ray ISO targets:
    /// 1) Inspects 302 Location path (instant exit on known video extensions; instant hit on `.iso`).
    /// 2) Checks Content-Disposition filename for `.iso`.
    /// 3) Checks UDF Volume Recognition Sequence (`BEA01`/`NSR02`/`NSR03`) at byte offset 32768 (sector 16).
    /// When returning true, the resolved redirect URI is preserved on this instance to avoid a second 302 call.
    /// </summary>
    public bool ProbeIsBlurayIso(out string detail, CancellationToken ct = default)
    {
        detail = "";
        if (_isLocalFile)
        {
            if (_localPath != null && _localPath.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            {
                detail = "local-ext=.iso";
                return true;
            }
            var sample = new byte[4096];
            var n = ReadLocal(32768, sample, 0, sample.Length);
            if (HasUdfMagic(sample, n))
            {
                detail = "local-udf-magic";
                return true;
            }
            detail = "local-not-iso";
            return false;
        }

        if (_http == null || _originUri == null) return false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

        var current = _originUri;
        for (var hops = 0; hops < 6; hops++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            req.Headers.Range = new RangeHeaderValue(32768, 32768 + 4095);
            if (SameOrigin(current, _originUri))
            {
                foreach (var kv in _originHeaders)
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }

            using var resp = _http.Send(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            var code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
            {
                var next = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(current, resp.Headers.Location);
                SetResolvedUri(next);
                var nextPath = Uri.UnescapeDataString(next.AbsolutePath);
                if (nextPath.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"redirect-ext=.iso ({next.Host})";
                    return true;
                }
                if (KnownNonIsoExtensions.Any(ext => nextPath.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                {
                    detail = $"redirect-non-iso={Path.GetExtension(nextPath)}";
                    return false;
                }
                current = next;
                continue;
            }

            var disp = resp.Content.Headers.ContentDisposition?.FileNameStar
                ?? resp.Content.Headers.ContentDisposition?.FileName
                ?? "";
            if (disp.Trim('"').EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            {
                if (current != _originUri) SetResolvedUri(current);
                detail = $"content-disposition={disp.Trim('"')}";
                return true;
            }

            if (resp.StatusCode == HttpStatusCode.PartialContent)
            {
                ParseContentRangeSize(resp, 32768);
                if (current != _originUri) SetResolvedUri(current);
                using var stream = resp.Content.ReadAsStream(timeoutCts.Token);
                var buf = new byte[4096];
                var got = 0;
                while (got < buf.Length)
                {
                    var n = stream.Read(buf, got, buf.Length - got);
                    if (n <= 0) break;
                    got += n;
                }
                if (HasUdfMagic(buf, got))
                {
                    detail = $"udf-magic-bytes (http206, host={current.Host})";
                    return true;
                }
                detail = $"http206-not-udf (host={current.Host})";
                return false;
            }

            detail = $"http-{code}";
            return false;
        }

        detail = "too-many-redirects";
        return false;
    }

    private static bool HasUdfMagic(byte[] buf, int length)
    {
        // UDF / ISO-9660 Volume Recognition Sequence at sector 16 (offset 0) & sector 17 (offset 2048):
        // bytes [1..5] are "BEA01", "NSR02", "NSR03", or "CD001"
        foreach (var off in new[] { 1, 2049 })
        {
            if (off + 5 > length) continue;
            if ((buf[off] == 'B' && buf[off + 1] == 'E' && buf[off + 2] == 'A' && buf[off + 3] == '0' && buf[off + 4] == '1') ||
                (buf[off] == 'N' && buf[off + 1] == 'S' && buf[off + 2] == 'R' && buf[off + 3] == '0' && (buf[off + 4] == '2' || buf[off + 4] == '3')))
                return true;
        }
        return false;
    }

    private byte[] GetOrLoadBlock(long blockBase, CancellationToken ct)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(blockBase, out var node))
            {
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
                return node.Value.Data;
            }
        }

        byte[] loaded;
        if (_isLocalFile)
        {
            var buf = new byte[MetaBlockSize];
            var n = ReadLocal(blockBase, buf, 0, MetaBlockSize);
            if (n < MetaBlockSize) Array.Resize(ref buf, Math.Max(0, n));
            loaded = buf;
        }
        else
        {
            var reqEnd = blockBase + MetaBlockSize - 1;
            var total = TotalSize;
            if (total > 0 && reqEnd >= total) reqEnd = total - 1;
            loaded = reqEnd < blockBase ? Array.Empty<byte>() : FetchRangeBytes(blockBase, reqEnd, ct);
        }

        PutCachedBlock(blockBase, loaded);
        return loaded;
    }

    private byte[] FetchRangeBytes(long start, long endInclusive, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
        using var resp = OpenHttpRange(start, endInclusive, timeoutCts.Token);
        using var stream = resp.Content.ReadAsStream(timeoutCts.Token);
        var expected = (int)Math.Min(endInclusive - start + 1, 16 * 1024 * 1024);
        var ms = new MemoryStream(Math.Max(4096, expected));
        var buf = new byte[65536];
        while (true)
        {
            var n = stream.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private HttpResponseMessage SendFollowRedirects(Uri initialUri, long start, long? endInclusive, CancellationToken ct)
    {
        var current = initialUri;
        for (var hops = 0; hops < 8; hops++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            req.Headers.Range = endInclusive.HasValue
                ? new RangeHeaderValue(start, endInclusive.Value)
                : new RangeHeaderValue(start, null);

            if (_originUri != null && SameOrigin(current, _originUri))
            {
                foreach (var kv in _originHeaders)
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }

            var resp = _http!.Send(req, HttpCompletionOption.ResponseHeadersRead, ct);
            var code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
            {
                var next = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(current, resp.Headers.Location);
                resp.Dispose();
                current = next;
                SetResolvedUri(current);
                continue;
            }

            if (resp.StatusCode == HttpStatusCode.PartialContent && current != _originUri)
                SetResolvedUri(current);
            return resp;
        }

        throw new IOException("原盘直链重定向次数过多");
    }

    private void ParseContentRangeSize(HttpResponseMessage resp, long expectedStart)
    {
        var raw = resp.Content.Headers.ContentRange?.ToString();
        if (string.IsNullOrEmpty(raw) && resp.Content.Headers.TryGetValues("Content-Range", out var vals))
            raw = vals.FirstOrDefault();
        if (string.IsNullOrEmpty(raw)) return;

        var m = ContentRangeRegex.Match(raw);
        if (!m.Success) return;

        if (long.TryParse(m.Groups[1].Value, out var rangeStart) && rangeStart != expectedStart)
            throw new IOException($"原盘 Range 起始偏移不匹配（期望 {expectedStart}，实际 {rangeStart}）");

        if (long.TryParse(m.Groups[3].Value, out var total) && total > 0)
            UpdateTotalSize(total);
    }

    private Uri GetTargetUri()
    {
        lock (_resolveLock) return _resolvedUri ?? _originUri!;
    }

    private void SetResolvedUri(Uri uri)
    {
        lock (_resolveLock) _resolvedUri = uri;
    }

    private void ResetResolvedUri(Uri failed)
    {
        lock (_resolveLock)
        {
            if (_resolvedUri == failed) _resolvedUri = null;
        }
    }

    private void UpdateTotalSize(long size)
    {
        if (size > 0) Interlocked.Exchange(ref _totalSize, size);
    }

    private bool HasCachedBlock(long blockBase)
    {
        lock (_cacheLock) return _cacheMap.ContainsKey(blockBase);
    }

    private void PutCachedBlock(long blockBase, byte[] data)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(blockBase, out var existing))
            {
                _cacheLru.Remove(existing);
                _cacheMap.Remove(blockBase);
            }
            var node = new LinkedListNode<(long, byte[])>((blockBase, data));
            _cacheLru.AddFirst(node);
            _cacheMap[blockBase] = node;
            while (_cacheMap.Count > MaxCachedBlocks && _cacheLru.Last != null)
            {
                var tail = _cacheLru.Last;
                _cacheLru.RemoveLast();
                _cacheMap.Remove(tail.Value.BaseOffset);
            }
        }
    }

    private static bool SameOrigin(Uri a, Uri b)
    {
        return a.Scheme.Equals(b.Scheme, StringComparison.OrdinalIgnoreCase) &&
               a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase) &&
               a.Port == b.Port;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http?.Dispose();
        lock (_cacheLock)
        {
            _cacheMap.Clear();
            _cacheLru.Clear();
        }
    }
}

/// <summary>
/// Seekable sequential byte stream mapped across one or more physical ISO byte spans.
/// Designed for libmpv mpv_stream_cb_add_ro with instant Cancel() support for responsive seeking and closing.
/// </summary>
internal sealed class BluraySpanStream : IDisposable
{
    private readonly BlurayBlockSource _source;
    private readonly List<(long VirtualStart, long IsoOffset, long Length)> _segments = new();
    private readonly object _cancelLock = new();

    private CancellationTokenSource _cancelCts = new();
    private long _position;
    private FileStream? _localStream;
    private HttpResponseMessage? _httpResponse;
    private Stream? _httpStream;
    private long _httpIsoPos = -1;
    private volatile bool _disposed;

    public long Length { get; }

    public BluraySpanStream(BlurayBlockSource source, IReadOnlyList<BluraySpan> spans)
    {
        _source = source;
        long cursor = 0;
        foreach (var span in spans)
        {
            if (span.Length <= 0) continue;
            // Coalesce physically contiguous spans to avoid unnecessary Range reopens.
            if (_segments.Count > 0)
            {
                var prev = _segments[^1];
                if (prev.IsoOffset + prev.Length == span.Offset)
                {
                    _segments[^1] = (prev.VirtualStart, prev.IsoOffset, prev.Length + span.Length);
                    cursor += span.Length;
                    continue;
                }
            }
            _segments.Add((cursor, span.Offset, span.Length));
            cursor += span.Length;
        }
        Length = cursor;
    }

    public long Seek(long offset)
    {
        if (_disposed || offset < 0) return -1;
        var clamped = Math.Min(offset, Length);
        _position = clamped;
        return clamped;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (_disposed) return -1;
        if (count <= 0) return 0;
        if (_position >= Length) return 0;

        CancellationToken ct;
        lock (_cancelLock)
        {
            if (_cancelCts.IsCancellationRequested)
            {
                _cancelCts.Dispose();
                _cancelCts = new CancellationTokenSource();
            }
            ct = _cancelCts.Token;
        }

        var segIdx = FindSegment(_position);
        if (segIdx < 0) return 0;

        var seg = _segments[segIdx];
        var inSeg = _position - seg.VirtualStart;
        var avail = seg.Length - inSeg;
        var toRead = (int)Math.Min(count, avail);
        var isoOffset = seg.IsoOffset + inSeg;

        try
        {
            int n;
            if (_source.IsLocalFile)
            {
                _localStream ??= _source.OpenLocalStream();
                if (_localStream.Position != isoOffset) _localStream.Position = isoOffset;
                n = _localStream.Read(buffer, offset, toRead);
            }
            else
            {
                n = ReadHttp(isoOffset, buffer, offset, toRead, ct);
            }

            if (n > 0) _position += n;
            return n;
        }
        catch (OperationCanceledException)
        {
            CloseHttp();
            return -1;
        }
        catch
        {
            CloseHttp();
            return -1;
        }
    }

    public void Cancel()
    {
        lock (_cancelLock)
        {
            try { _cancelCts.Cancel(); } catch { }
        }
    }

    private int ReadHttp(long isoOffset, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        for (var retry = 0; retry < 2; retry++)
        {
            ct.ThrowIfCancellationRequested();

            // If target is slightly ahead on the active open socket, drain up to 192 KiB instead of reopening TCP.
            if (_httpStream != null && _httpIsoPos >= 0 && isoOffset > _httpIsoPos && isoOffset - _httpIsoPos <= 192 * 1024)
            {
                var skip = isoOffset - _httpIsoPos;
                var scratch = new byte[Math.Min(32768, (int)skip)];
                while (skip > 0)
                {
                    var s = ReadStreamWithCancel(_httpStream, scratch, 0, (int)Math.Min(scratch.Length, skip), ct);
                    if (s <= 0) { CloseHttp(); break; }
                    _httpIsoPos += s;
                    skip -= s;
                }
            }

            if (_httpStream == null || _httpIsoPos != isoOffset)
            {
                CloseHttp();
                _httpResponse = _source.OpenHttpRange(isoOffset, null, ct);
                _httpStream = _httpResponse.Content.ReadAsStream(ct);
                _httpIsoPos = isoOffset;
            }

            try
            {
                var n = ReadStreamWithCancel(_httpStream, buffer, offset, count, ct);
                if (n > 0)
                {
                    _httpIsoPos += n;
                    return n;
                }
                CloseHttp();
                if (retry == 0) continue;
                return 0;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                CloseHttp();
                if (retry == 1) throw;
            }
        }
        return 0;
    }

    private static int ReadStreamWithCancel(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        using var reg = ct.Register(() =>
        {
            try { stream.Dispose(); } catch { }
        });
        return stream.Read(buffer, offset, count);
    }

    private int FindSegment(long virtualPos)
    {
        var lo = 0;
        var hi = _segments.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var seg = _segments[mid];
            if (virtualPos < seg.VirtualStart) hi = mid - 1;
            else if (virtualPos >= seg.VirtualStart + seg.Length) lo = mid + 1;
            else return mid;
        }
        return -1;
    }

    private void CloseHttp()
    {
        try { _httpStream?.Dispose(); } catch { }
        try { _httpResponse?.Dispose(); } catch { }
        _httpStream = null;
        _httpResponse = null;
        _httpIsoPos = -1;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cancel();
        CloseHttp();
        try { _localStream?.Dispose(); } catch { }
        _localStream = null;
        lock (_cancelLock)
        {
            try { _cancelCts.Dispose(); } catch { }
        }
    }
}

/// <summary>
/// Mapped block source for nested .iso inside an outer UDF ISO image.
/// </summary>
internal sealed class MappedBlurayBlockSource : IBlurayBlockSource
{
    private readonly IBlurayBlockSource _inner;
    private readonly IReadOnlyList<BluraySpan> _outerSpans;

    public long TotalSize { get; }

    public MappedBlurayBlockSource(IBlurayBlockSource inner, IReadOnlyList<BluraySpan> outerSpans, long totalSize)
    {
        _inner = inner;
        _outerSpans = outerSpans;
        TotalSize = totalSize;
    }

    public byte[] ReadExact(long offset, int length, CancellationToken ct = default)
    {
        var mapped = MapRange(_outerSpans, offset, length);
        if (mapped.Count == 0) return Array.Empty<byte>();
        var ms = new MemoryStream(length);
        foreach (var s in mapped)
        {
            var part = _inner.ReadExact(s.Offset, (int)s.Length, ct);
            ms.Write(part, 0, part.Length);
        }
        return ms.ToArray();
    }

    public void PrefetchSpans(IEnumerable<BluraySpan> spans, int gapBytes = 262144, int maxChunkBytes = 4 * 1024 * 1024, CancellationToken ct = default)
    {
        var mapped = new List<BluraySpan>();
        foreach (var s in spans) mapped.AddRange(MapRange(_outerSpans, s.Offset, s.Length));
        _inner.PrefetchSpans(mapped, gapBytes, maxChunkBytes, ct);
    }

    public BluraySpanStream OpenSpanStream(IReadOnlyList<BluraySpan> spans)
    {
        var mapped = new List<BluraySpan>();
        foreach (var s in spans) mapped.AddRange(MapRange(_outerSpans, s.Offset, s.Length));
        return _inner.OpenSpanStream(mapped);
    }

    public static List<BluraySpan> MapRange(IReadOnlyList<BluraySpan> container, long start, long length)
    {
        var result = new List<BluraySpan>();
        if (length <= 0 || start < 0) return result;
        long cursor = 0;
        var remaining = length;
        var target = start;
        foreach (var s in container)
        {
            if (remaining <= 0) break;
            if (cursor + s.Length <= target)
            {
                cursor += s.Length;
                continue;
            }
            var inSpan = Math.Max(0, target - cursor);
            var take = Math.Min(remaining, s.Length - inSpan);
            if (take > 0)
            {
                result.Add(new BluraySpan(s.Offset + inSpan, take));
                target += take;
                remaining -= take;
            }
            cursor += s.Length;
        }
        return result;
    }

    public void Dispose()
    {
        // Inner source owns lifecycle.
    }
}
