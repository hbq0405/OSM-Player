using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace OsmDesktop;

/// <summary>
/// Registers the custom `osmhttp://` protocol in libmpv via `mpv_stream_cb_add_ro`.
/// Starts in single-connection sequential HTTP mode (ideal for 115/cloud 302 streams and
/// well-interleaved files) and automatically engages a bounded multi-region LRU block cache
/// with HTTP/1.1 keep-alive and background prefetch whenever the demuxer ping-pongs across
/// distant byte offsets (such as non-interleaved local MP4s whose audio and video chunks are
/// separated by tens or hundreds of megabytes).
/// </summary>
internal sealed class MpvHttpStreamRegistry : IDisposable
{
    private readonly bool _allowInsecureTls;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, HttpStreamSpec> _specs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<nint, StreamSession> _activeStreams = new();
    private long _nextSpecId;
    private long _nextCookieId;
    private volatile bool _disposed;

    // Keep unmanaged delegates rooted for the lifetime of the registry so GC never collects them.
    private readonly MpvInterop.MpvStreamCbOpenRoFn _openDelegate;
    private readonly MpvInterop.MpvStreamCbReadFn _readDelegate;
    private readonly MpvInterop.MpvStreamCbSeekFn _seekDelegate;
    private readonly MpvInterop.MpvStreamCbSizeFn _sizeDelegate;
    private readonly MpvInterop.MpvStreamCbCloseFn _closeDelegate;
    private readonly MpvInterop.MpvStreamCbCancelFn _cancelDelegate;

    private readonly nint _readPtr;
    private readonly nint _seekPtr;
    private readonly nint _sizePtr;
    private readonly nint _closePtr;
    private readonly nint _cancelPtr;

    internal sealed record HttpStreamSpec(
        string Id,
        Uri OriginUri,
        Dictionary<string, string> OriginHeaders,
        string UserAgent,
        TimeSpan NetworkTimeout,
        CancellationTokenSource OpenCts,
        long CreatedStamp);

    private sealed class StreamSession : IDisposable
    {
        public AdaptiveHttpStream Stream { get; }
        private byte[] _scratch = new byte[256 * 1024];

        public StreamSession(AdaptiveHttpStream stream) => Stream = stream;

        public long ReadInto(nint buf, ulong nbytes)
        {
            if (nbytes == 0) return 0;
            var want = (int)Math.Min(nbytes, 1024 * 1024);
            if (_scratch.Length < want) _scratch = new byte[want];
            var n = Stream.Read(_scratch, 0, want);
            if (n > 0) Marshal.Copy(_scratch, 0, buf, n);
            return n;
        }

        public void Dispose() => Stream.Dispose();
    }

    public MpvHttpStreamRegistry(bool allowInsecureTls)
    {
        _allowInsecureTls = allowInsecureTls;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 4,
        };
        if (_allowInsecureTls)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        _openDelegate = OnOpen;
        _readDelegate = OnRead;
        _seekDelegate = OnSeek;
        _sizeDelegate = OnSize;
        _closeDelegate = OnClose;
        _cancelDelegate = OnCancel;

        _readPtr = Marshal.GetFunctionPointerForDelegate(_readDelegate);
        _seekPtr = Marshal.GetFunctionPointerForDelegate(_seekDelegate);
        _sizePtr = Marshal.GetFunctionPointerForDelegate(_sizeDelegate);
        _closePtr = Marshal.GetFunctionPointerForDelegate(_closeDelegate);
        _cancelPtr = Marshal.GetFunctionPointerForDelegate(_cancelDelegate);
    }

    public int RegisterOn(nint mpvHandle)
    {
        if (mpvHandle == 0) return -1;
        return MpvInterop.mpv_stream_cb_add_ro(
            mpvHandle,
            MpvInterop.ToUtf8Null("osmhttp"),
            0,
            _openDelegate);
    }

    public static bool ShouldWrapUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return false;

        var path = uri.AbsolutePath;
        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/hls/", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    public string RegisterUrl(string url, Dictionary<string, string>? headers, string userAgent, out string specId, TimeSpan? networkTimeout = null)
    {
        var uri = new Uri(url.Trim(), UriKind.Absolute);
        var copiedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers != null)
        {
            foreach (var kv in headers)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    copiedHeaders[kv.Key.Trim()] = kv.Value.Trim();
            }
        }

        specId = Interlocked.Increment(ref _nextSpecId).ToString();
        var spec = new HttpStreamSpec(
            specId,
            uri,
            copiedHeaders,
            userAgent,
            networkTimeout ?? TimeSpan.FromSeconds(20),
            new CancellationTokenSource(),
            Stopwatch.GetTimestamp());

        _specs[specId] = spec;
        PruneOldSpecs();

        var fileName = ExtractSafeFileName(uri);
        return $"osmhttp://{specId}/{fileName}";
    }

    public void CancelSpec(string? specId)
    {
        if (string.IsNullOrEmpty(specId)) return;
        if (_specs.TryGetValue(specId, out var spec))
        {
            try { spec.OpenCts.Cancel(); } catch { }
        }
    }

    private static string ExtractSafeFileName(Uri uri)
    {
        var seg = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(seg)) return "stream";
        var cleaned = new string(seg.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "stream" : cleaned;
    }

    private void PruneOldSpecs()
    {
        if (_specs.Count <= 64) return;
        var oldest = _specs.Values.OrderBy(s => s.CreatedStamp).Take(_specs.Count - 32).ToList();
        foreach (var item in oldest)
        {
            if (_specs.TryRemove(item.Id, out var removed))
            {
                try { removed.OpenCts.Cancel(); } catch { }
                try { removed.OpenCts.Dispose(); } catch { }
            }
        }
    }

    private int OnOpen(nint userData, nint uriPtr, ref MpvInterop.MpvStreamCbInfo info)
    {
        if (_disposed) return MpvInterop.MpvErrorLoadingFailed;
        try
        {
            var uri = MpvInterop.PtrToUtf8(uriPtr);
            const string prefix = "osmhttp://";
            if (!uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return MpvInterop.MpvErrorLoadingFailed;

            var rest = uri[prefix.Length..];
            var slash = rest.IndexOf('/');
            var specId = slash >= 0 ? rest[..slash] : rest;
            if (string.IsNullOrEmpty(specId) || !_specs.TryGetValue(specId, out var spec))
                return MpvInterop.MpvErrorLoadingFailed;

            var stream = new AdaptiveHttpStream(_http, spec);
            if (!stream.Open())
            {
                stream.Dispose();
                return MpvInterop.MpvErrorLoadingFailed;
            }

            var cookie = (nint)Interlocked.Increment(ref _nextCookieId);
            _activeStreams[cookie] = new StreamSession(stream);

            info.Cookie = cookie;
            info.ReadFn = _readPtr;
            info.SeekFn = _seekPtr;
            info.SizeFn = _sizePtr;
            info.CloseFn = _closePtr;
            info.CancelFn = _cancelPtr;
            return 0;
        }
        catch
        {
            return MpvInterop.MpvErrorLoadingFailed;
        }
    }

    private long OnRead(nint cookie, nint buf, ulong nbytes)
    {
        return _activeStreams.TryGetValue(cookie, out var session)
            ? session.ReadInto(buf, nbytes)
            : -1;
    }

    private long OnSeek(nint cookie, long offset)
    {
        return _activeStreams.TryGetValue(cookie, out var session)
            ? session.Stream.Seek(offset)
            : MpvInterop.MpvErrorUnsupported;
    }

    private long OnSize(nint cookie)
    {
        return _activeStreams.TryGetValue(cookie, out var session)
            ? session.Stream.SizeForMpv
            : MpvInterop.MpvErrorUnsupported;
    }

    private void OnClose(nint cookie)
    {
        if (_activeStreams.TryRemove(cookie, out var session))
            session.Dispose();
    }

    private void OnCancel(nint cookie)
    {
        if (_activeStreams.TryGetValue(cookie, out var session))
            session.Stream.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var kv in _activeStreams.ToArray())
        {
            if (_activeStreams.TryRemove(kv.Key, out var session))
                session.Dispose();
        }
        foreach (var kv in _specs.ToArray())
        {
            if (_specs.TryRemove(kv.Key, out var spec))
            {
                try { spec.OpenCts.Cancel(); } catch { }
                try { spec.OpenCts.Dispose(); } catch { }
            }
        }
        _http.Dispose();
    }
}

/// <summary>
/// Seekable HTTP stream with automatic transition from open-ended sequential streaming
/// to a multi-region 2 MiB LRU block cache (with keep-alive reuse and async prefetch)
/// upon detecting non-interleaved ping-pong seeks.
/// </summary>
internal sealed class AdaptiveHttpStream : IDisposable
{
    internal const int BlockSize = 2 * 1024 * 1024;          // 2 MiB per cached block
    internal const int MaxCachedBlocks = 32;                  // 64 MiB max RAM per active stream
    private const int ForwardDrainLimit = 256 * 1024;         // Drain up to 256 KiB before reopening
    private const long PingPongReturnProximity = 4 * 1024 * 1024;
    private const double PingPongWindowSeconds = 3.0;
    private const int PingPongReturnThreshold = 2;
    private const int DistantSeekBurstThreshold = 8;
    private const int MaxRetries = 3;

    private static readonly Regex ContentRangeRegex =
        new(@"bytes\s+(\d+)-(\d+)/(\d+|\*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly MpvHttpStreamRegistry.HttpStreamSpec _spec;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _cancelLock = new();
    private CancellationTokenSource _opCts = new();
    private bool _cancelSignaled;

    private readonly object _resolveLock = new();
    private Uri? _resolvedUri;

    private long _totalSize = -1;
    private bool _supportsRange;
    private long _position;

    // Sequential mode state
    private HttpResponseMessage? _seqResponse;
    private Stream? _seqStream;
    private long _seqOffset = -1;

    // Ping-pong seek detection state
    private readonly List<(long Stamp, long FromOffset, long ToOffset)> _recentSeeks = new(16);
    private bool _blockCacheMode;

    // Multi-region LRU block cache state
    private readonly object _cacheLock = new();
    private readonly Dictionary<long, LinkedListNode<(long BlockIndex, byte[] Data)>> _cacheMap = new();
    private readonly LinkedList<(long BlockIndex, byte[] Data)> _cacheLru = new();
    private readonly Dictionary<long, Task<byte[]>> _inFlightBlocks = new();
    private readonly SemaphoreSlim _prefetchGate = new(1, 1);

    private volatile bool _disposed;

    // Diagnostics / test observability
    internal bool IsBlockCacheMode => Volatile.Read(ref _blockCacheMode);
    internal long HttpRequestCount => Interlocked.Read(ref _httpRequestCount);
    private long _httpRequestCount;

    public long SizeForMpv => _totalSize >= 0 ? _totalSize : MpvInterop.MpvErrorUnsupported;

    public AdaptiveHttpStream(HttpClient http, MpvHttpStreamRegistry.HttpStreamSpec spec)
    {
        _http = http;
        _spec = spec;
    }

    public bool Open()
    {
        if (_disposed || _spec.OpenCts.IsCancellationRequested) return false;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (_disposed || _spec.OpenCts.IsCancellationRequested) return false;
            try
            {
                using var openLink = CancellationTokenSource.CreateLinkedTokenSource(GetOperationToken(), _spec.OpenCts.Token);
                var ct = openLink.Token;
                var response = OpenHttpRange(0, null, ct);
                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    ParseContentRangeSize(response, 0);
                    _supportsRange = true;
                    _seqResponse = response;
                    _seqStream = response.Content.ReadAsStream(ct);
                    _seqOffset = 0;
                    _position = 0;
                    return true;
                }
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    if (response.Content.Headers.ContentLength is >= 0 and var cl)
                        _totalSize = cl;
                    _supportsRange = _totalSize > 0 &&
                        response.Headers.AcceptRanges.Any(v => v.Equals("bytes", StringComparison.OrdinalIgnoreCase));
                    _seqResponse = response;
                    _seqStream = response.Content.ReadAsStream(ct);
                    _seqOffset = 0;
                    _position = 0;
                    return true;
                }
                response.Dispose();
                if ((int)response.StatusCode is >= 400 and < 500)
                    return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch
            {
                if (attempt == 1) return false;
                SleepBackoff(300, _disposeCts.Token);
            }
        }
        return false;
    }

    public long Seek(long offset)
    {
        if (_disposed || !_supportsRange || offset < 0)
            return MpvInterop.MpvErrorUnsupported;

        ResetCancelSignal();
        var clamped = _totalSize >= 0 ? Math.Min(offset, _totalSize) : offset;
        _position = clamped;
        return clamped;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (_disposed) return -1;
        if (count <= 0) return 0;
        if (_totalSize >= 0 && _position >= _totalSize) return 0;

        CancellationToken ct;
        lock (_cancelLock)
        {
            if (_cancelSignaled)
            {
                _cancelSignaled = false;
                ReplaceOpCtsLocked();
                return -1;
            }
            ct = _opCts.Token;
        }

        try
        {
            return _blockCacheMode
                ? ReadBlockCached(buffer, offset, count, ct)
                : ReadSequential(buffer, offset, count, ct);
        }
        catch (OperationCanceledException)
        {
            ResetCancelSignal();
            return -1;
        }
        catch
        {
            return -1;
        }
    }

    public void Cancel()
    {
        lock (_cancelLock)
        {
            _cancelSignaled = true;
            try { _opCts.Cancel(); } catch { }
        }
    }

    private void ResetCancelSignal()
    {
        lock (_cancelLock)
        {
            _cancelSignaled = false;
            if (_opCts.IsCancellationRequested && !_disposed)
                ReplaceOpCtsLocked();
        }
    }

    private void ReplaceOpCtsLocked()
    {
        try { _opCts.Dispose(); } catch { }
        _opCts = new CancellationTokenSource();
    }

    private CancellationToken GetOperationToken()
    {
        lock (_cancelLock) return _opCts.Token;
    }

    private int ReadSequential(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        for (var retry = 0; retry <= MaxRetries; retry++)
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed) return -1;
            if (_totalSize >= 0 && _position >= _totalSize) return 0;

            // If target is slightly ahead on the active open socket, drain instead of reopening TCP.
            if (_seqStream != null && _seqOffset >= 0 &&
                _position > _seqOffset && _position - _seqOffset <= ForwardDrainLimit)
            {
                var skip = _position - _seqOffset;
                var scratch = new byte[(int)Math.Min(32768, skip)];
                while (skip > 0)
                {
                    var drained = ReadWithTimeout(_seqStream, scratch, 0, (int)Math.Min(scratch.Length, skip), ct);
                    if (drained <= 0)
                    {
                        CloseSequential();
                        break;
                    }
                    _seqOffset += drained;
                    skip -= drained;
                }
            }

            if (_seqStream == null || _seqOffset != _position)
            {
                if (!_supportsRange && _position > 0)
                    return -1;

                var departedFrom = _seqOffset;
                CloseSequential();

                if (departedFrom >= 0 && departedFrom != _position && _supportsRange && _totalSize > BlockSize)
                {
                    if (RecordDistantSeekAndCheckPingPong(departedFrom, _position))
                    {
                        Volatile.Write(ref _blockCacheMode, true);
                        return ReadBlockCached(buffer, offset, count, ct);
                    }
                }

                try
                {
                    var resp = OpenHttpRange(_position, null, ct);
                    if (resp.StatusCode == HttpStatusCode.PartialContent)
                    {
                        ParseContentRangeSize(resp, _position);
                        _seqResponse = resp;
                        _seqStream = resp.Content.ReadAsStream(ct);
                        _seqOffset = _position;
                    }
                    else if (resp.StatusCode == HttpStatusCode.OK && _position == 0)
                    {
                        if (resp.Content.Headers.ContentLength is >= 0 and var cl)
                            _totalSize = cl;
                        _seqResponse = resp;
                        _seqStream = resp.Content.ReadAsStream(ct);
                        _seqOffset = 0;
                    }
                    else
                    {
                        var status = (int)resp.StatusCode;
                        resp.Dispose();
                        if (status is >= 400 and < 500) return -1;
                        if (retry == MaxRetries) return -1;
                        SleepBackoff(RetryDelayMs(retry), ct);
                        continue;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
                {
                    throw;
                }
                catch
                {
                    CloseSequential();
                    if (retry == MaxRetries) return -1;
                    SleepBackoff(RetryDelayMs(retry), ct);
                    continue;
                }
            }

            try
            {
                var n = ReadWithTimeout(_seqStream!, buffer, offset, count, ct);
                if (n > 0)
                {
                    _seqOffset += n;
                    _position += n;
                    return n;
                }

                // n == 0: genuine EOF or premature truncation
                CloseSequential();
                if (_totalSize < 0 || _position >= _totalSize)
                    return 0;

                if (retry == MaxRetries) return -1;
                SleepBackoff(RetryDelayMs(retry), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
            {
                CloseSequential();
                throw;
            }
            catch
            {
                CloseSequential();
                if (retry == MaxRetries) return -1;
                SleepBackoff(RetryDelayMs(retry), ct);
            }
        }
        return -1;
    }

    private bool RecordDistantSeekAndCheckPingPong(long fromOffset, long toOffset)
    {
        var now = Stopwatch.GetTimestamp();
        var cutoff = now - (long)(PingPongWindowSeconds * Stopwatch.Frequency);
        _recentSeeks.RemoveAll(s => s.Stamp < cutoff);

        var returnHits = 0;
        for (var i = 0; i < _recentSeeks.Count; i++)
        {
            if (Math.Abs(toOffset - _recentSeeks[i].FromOffset) <= PingPongReturnProximity)
                returnHits++;
        }

        _recentSeeks.Add((now, fromOffset, toOffset));

        // Count total ping-pong returns inside the active window
        var totalReturns = 0;
        for (var i = 1; i < _recentSeeks.Count; i++)
        {
            var cur = _recentSeeks[i];
            for (var j = 0; j < i; j++)
            {
                if (Math.Abs(cur.ToOffset - _recentSeeks[j].FromOffset) <= PingPongReturnProximity)
                {
                    totalReturns++;
                    break;
                }
            }
        }

        return (returnHits > 0 && totalReturns >= PingPongReturnThreshold) ||
               _recentSeeks.Count >= DistantSeekBurstThreshold;
    }

    private int ReadBlockCached(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        if (_totalSize >= 0 && _position >= _totalSize) return 0;

        var blockIndex = _position / BlockSize;
        var blockStart = blockIndex * BlockSize;
        var inBlock = (int)(_position - blockStart);

        var data = GetOrLoadBlock(blockIndex, ct);
        if (data.Length <= inBlock)
            return 0;

        var take = Math.Min(count, data.Length - inBlock);
        Buffer.BlockCopy(data, inBlock, buffer, offset, take);
        _position += take;

        // Prefetch the next sequential block in this region once we cross halfway or advance sequentially.
        var nextBlock = blockIndex + 1;
        if (nextBlock * BlockSize < _totalSize &&
            (inBlock + take >= BlockSize / 2 || (blockIndex > 0 && HasCachedBlock(blockIndex - 1))))
        {
            MaybePrefetchBlock(nextBlock);
        }

        return take;
    }

    private byte[] GetOrLoadBlock(long blockIndex, CancellationToken ct)
    {
        Task<byte[]>? existingTask = null;
        var createdTask = false;
        TaskCompletionSource<byte[]>? tcs = null;

        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(blockIndex, out var node))
            {
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
                return node.Value.Data;
            }
            if (_inFlightBlocks.TryGetValue(blockIndex, out existingTask))
            {
                // Join existing in-flight fetch (e.g. background prefetch for this exact block).
            }
            else
            {
                tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                _inFlightBlocks[blockIndex] = tcs.Task;
                createdTask = true;
            }
        }

        if (!createdTask && existingTask != null)
        {
            try
            {
                return existingTask.WaitAsync(ct).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // The shared prefetch failed; fall through and try our own direct fetch once.
                return FetchAndCacheBlockDirect(blockIndex, ct);
            }
        }

        try
        {
            var fetched = FetchBlockWithRetries(blockIndex, ct);
            PutCachedBlock(blockIndex, fetched);
            tcs!.TrySetResult(fetched);
            return fetched;
        }
        catch (Exception ex)
        {
            tcs!.TrySetException(ex);
            throw;
        }
        finally
        {
            lock (_cacheLock)
            {
                if (_inFlightBlocks.TryGetValue(blockIndex, out var cur) && cur == tcs!.Task)
                    _inFlightBlocks.Remove(blockIndex);
            }
        }
    }

    private byte[] FetchAndCacheBlockDirect(long blockIndex, CancellationToken ct)
    {
        var fetched = FetchBlockWithRetries(blockIndex, ct);
        PutCachedBlock(blockIndex, fetched);
        return fetched;
    }

    private void MaybePrefetchBlock(long blockIndex)
    {
        if (_disposed || blockIndex < 0 || blockIndex * BlockSize >= _totalSize)
            return;

        TaskCompletionSource<byte[]>? tcs = null;
        lock (_cacheLock)
        {
            if (_cacheMap.ContainsKey(blockIndex) || _inFlightBlocks.ContainsKey(blockIndex))
                return;
            if (!_prefetchGate.Wait(0))
                return;
            tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = tcs.Task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _inFlightBlocks[blockIndex] = tcs.Task;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var data = FetchBlockWithRetries(blockIndex, _disposeCts.Token);
                PutCachedBlock(blockIndex, data);
                tcs!.TrySetResult(data);
            }
            catch (Exception ex)
            {
                tcs!.TrySetException(ex);
            }
            finally
            {
                lock (_cacheLock)
                {
                    if (_inFlightBlocks.TryGetValue(blockIndex, out var cur) && cur == tcs!.Task)
                        _inFlightBlocks.Remove(blockIndex);
                }
                try { _prefetchGate.Release(); } catch { }
            }
        });
    }

    private byte[] FetchBlockWithRetries(long blockIndex, CancellationToken ct)
    {
        var start = blockIndex * BlockSize;
        var endInclusive = Math.Min(start + BlockSize - 1, _totalSize - 1);
        if (endInclusive < start) return Array.Empty<byte>();
        var expected = (int)(endInclusive - start + 1);
        var result = new byte[expected];
        var filled = 0;

        for (var retry = 0; retry <= MaxRetries; retry++)
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed) throw new OperationCanceledException();

            var reqStart = start + filled;
            try
            {
                using var resp = OpenHttpRange(reqStart, endInclusive, ct);
                if (resp.StatusCode != HttpStatusCode.PartialContent &&
                    !(resp.StatusCode == HttpStatusCode.OK && reqStart == 0 && endInclusive == _totalSize - 1))
                {
                    var code = (int)resp.StatusCode;
                    if (code is >= 400 and < 500)
                        throw new IOException($"HTTP {code} while fetching block {blockIndex}");
                    if (retry == MaxRetries)
                        throw new IOException($"HTTP {code} while fetching block {blockIndex}");
                    SleepBackoff(RetryDelayMs(retry), ct);
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.PartialContent)
                    ParseContentRangeSize(resp, reqStart);

                using var stream = resp.Content.ReadAsStream(ct);
                while (filled < expected)
                {
                    var n = ReadWithTimeout(stream, result, filled, expected - filled, ct);
                    if (n <= 0) break;
                    filled += n;
                }

                if (filled == expected)
                    return result;

                // Truncated response; retry remaining bytes.
                if (retry == MaxRetries)
                    throw new IOException($"Truncated block {blockIndex}: got {filled}/{expected} bytes");
                SleepBackoff(RetryDelayMs(retry), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
            {
                throw;
            }
            catch
            {
                if (retry == MaxRetries) throw;
                SleepBackoff(RetryDelayMs(retry), ct);
            }
        }

        return result;
    }

    private HttpResponseMessage OpenHttpRange(long start, long? endInclusive, CancellationToken ct)
    {
        for (var resolveAttempt = 0; resolveAttempt < 2; resolveAttempt++)
        {
            var target = GetTargetUri();
            var response = SendFollowRedirects(target, start, endInclusive, ct);
            var code = (int)response.StatusCode;
            if ((code == 401 || code == 403 || code == 410) && target != _spec.OriginUri)
            {
                response.Dispose();
                ResetResolvedUri(target);
                continue;
            }
            return response;
        }

        throw new IOException("直链鉴权已过期且重新解析失败");
    }

    private HttpResponseMessage SendFollowRedirects(Uri initialUri, long start, long? endInclusive, CancellationToken ct)
    {
        var current = initialUri;
        for (var hops = 0; hops < 8; hops++)
        {
            if (_disposed) throw new OperationCanceledException();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            linked.CancelAfter(_spec.NetworkTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("User-Agent", _spec.UserAgent);
            req.Headers.Range = endInclusive.HasValue
                ? new RangeHeaderValue(start, endInclusive.Value)
                : new RangeHeaderValue(start, null);

            if (SameOrigin(current, _spec.OriginUri))
            {
                foreach (var kv in _spec.OriginHeaders)
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }

            Interlocked.Increment(ref _httpRequestCount);
            var resp = _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .GetAwaiter().GetResult();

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

            if (resp.StatusCode == HttpStatusCode.PartialContent && current != _spec.OriginUri)
                SetResolvedUri(current);
            return resp;
        }

        throw new IOException("HTTP 重定向次数过多");
    }

    private int ReadWithTimeout(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        if (_disposed) throw new OperationCanceledException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        linked.CancelAfter(_spec.NetworkTimeout);
        return stream.ReadAsync(buffer.AsMemory(offset, count), linked.Token)
            .AsTask().GetAwaiter().GetResult();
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
            throw new IOException($"HTTP Range 起始偏移不匹配（期望 {expectedStart}，实际 {rangeStart}）");

        if (long.TryParse(m.Groups[3].Value, out var total) && total > 0)
            Interlocked.Exchange(ref _totalSize, total);
    }

    private bool HasCachedBlock(long blockIndex)
    {
        lock (_cacheLock) return _cacheMap.ContainsKey(blockIndex);
    }

    private void PutCachedBlock(long blockIndex, byte[] data)
    {
        if (_disposed) return;
        lock (_cacheLock)
        {
            if (_disposed) return;
            if (_cacheMap.TryGetValue(blockIndex, out var existing))
            {
                _cacheLru.Remove(existing);
                _cacheMap.Remove(blockIndex);
            }
            var node = new LinkedListNode<(long, byte[])>((blockIndex, data));
            _cacheLru.AddFirst(node);
            _cacheMap[blockIndex] = node;
            while (_cacheMap.Count > MaxCachedBlocks && _cacheLru.Last != null)
            {
                var tail = _cacheLru.Last;
                _cacheLru.RemoveLast();
                _cacheMap.Remove(tail.Value.BlockIndex);
            }
        }
    }

    private Uri GetTargetUri()
    {
        lock (_resolveLock) return _resolvedUri ?? _spec.OriginUri;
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

    private static bool SameOrigin(Uri a, Uri b)
    {
        return a.Scheme.Equals(b.Scheme, StringComparison.OrdinalIgnoreCase) &&
               a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase) &&
               a.Port == b.Port;
    }

    private static int RetryDelayMs(int retry) => retry switch
    {
        0 => 400,
        1 => 1000,
        _ => 2000
    };

    private static void SleepBackoff(int ms, CancellationToken ct)
    {
        try { Task.Delay(ms, ct).GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
    }

    private void CloseSequential()
    {
        try { _seqStream?.Dispose(); } catch { }
        try { _seqResponse?.Dispose(); } catch { }
        _seqStream = null;
        _seqResponse = null;
        _seqOffset = -1;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cancel();
        try { _disposeCts.Cancel(); } catch { }
        CloseSequential();
        lock (_cacheLock)
        {
            _cacheMap.Clear();
            _cacheLru.Clear();
            _inFlightBlocks.Clear();
        }
        lock (_cancelLock)
        {
            try { _opCts.Dispose(); } catch { }
        }
        try { _disposeCts.Dispose(); } catch { }
        try { _prefetchGate.Dispose(); } catch { }
    }
}
