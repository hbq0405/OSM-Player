using System.Buffers.Binary;
using System.Net;

namespace OsmDesktop;

/// <summary>
/// Loads and caches OSM / Roku binary BIF preview thumbnail packs (`index.bif`) in RAM
/// for zero-latency 60 FPS scrubber hover/drag thumbnail rendering.
/// </summary>
internal sealed class PreviewBifStore : IDisposable
{
    private const int MaxBifBytes = 32 * 1024 * 1024;
    private const int MaxCachedBitmaps = 20;
    private static readonly byte[] BifMagic = [0x89, (byte)'B', (byte)'I', (byte)'F', 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly record struct BifFrame(double Seconds, int Offset, int Length);

    private readonly byte[] _raw;
    private readonly BifFrame[] _frames;
    private readonly object _cacheLock = new();
    private readonly Dictionary<int, LinkedListNode<(int Index, Bitmap Image)>> _cacheMap = new();
    private readonly LinkedList<(int Index, Bitmap Image)> _cacheLru = new();
    private volatile bool _disposed;

    public int FrameCount => _frames.Length;

    private PreviewBifStore(byte[] raw, BifFrame[] frames)
    {
        _raw = raw;
        _frames = frames;
    }

    public static PreviewBifStore? TryParse(byte[] data)
    {
        if (data == null || data.Length < 72) return null;
        for (var i = 0; i < BifMagic.Length; i++)
        {
            if (data[i] != BifMagic[i]) return null;
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));
        var count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
        var multiplier = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16, 4));
        if (version != 0 || count == 0 || count > 100_000) return null;
        if (multiplier == 0) multiplier = 1000;

        var tableBytes = 8L * (count + 1);
        if (64L + tableBytes > data.Length) return null;

        var sentinelOffset = 64 + (int)(8L * count);
        var sentinelStamp = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(sentinelOffset, 4));
        var sentinelEnd = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(sentinelOffset + 4, 4));
        if (sentinelStamp != 0xFFFFFFFFu || sentinelEnd > (uint)data.Length) return null;

        var frames = new BifFrame[count];
        for (var i = 0; i < count; i++)
        {
            var rec = 64 + i * 8;
            var stamp = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(rec, 4));
            var start = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(rec + 4, 4));
            var nextStart = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(rec + 12, 4));
            if (nextStart <= start || nextStart > sentinelEnd) return null;

            var sec = stamp * (double)multiplier / 1000.0;
            frames[i] = new BifFrame(sec, (int)start, (int)(nextStart - start));
        }

        return new PreviewBifStore(data, frames);
    }

    public static async Task<PreviewBifStore?> LoadFromUrlAsync(HttpClient http, string url, string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.TryAddWithoutValidation("X-Emby-Token", token);

            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.NoContent || !res.IsSuccessStatusCode)
                return null;
            if (res.Content.Headers.ContentLength is > MaxBifBytes)
                return null;

            await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream((int)Math.Clamp(res.Content.Headers.ContentLength ?? 262144, 4096, 4 * 1024 * 1024));
            var buf = new byte[65536];
            long total = 0;
            while (true)
            {
                var n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
                if (total > MaxBifBytes) return null;
                ms.Write(buf, 0, n);
            }
            return TryParse(ms.ToArray());
        }
        catch
        {
            return null;
        }
    }

    public static string? ResolveBifUrl(BridgeMessage command)
    {
        if (!string.IsNullOrWhiteSpace(command.PreviewBifUrl))
            return command.PreviewBifUrl.Trim();
        if (string.IsNullOrWhiteSpace(command.ApiOrigin) || string.IsNullOrWhiteSpace(command.ItemId))
            return null;

        var origin = command.ApiOrigin.Trim().TrimEnd('/');
        var itemId = Uri.EscapeDataString(command.ItemId.Trim());
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(command.MediaSourceId))
            query.Add($"MediaSourceId={Uri.EscapeDataString(command.MediaSourceId.Trim())}");
        if (!string.IsNullOrWhiteSpace(command.Token))
            query.Add($"X-Emby-Token={Uri.EscapeDataString(command.Token.Trim())}");
        return query.Count > 0
            ? $"{origin}/api/tv/Videos/{itemId}/index.bif?{string.Join("&", query)}"
            : $"{origin}/api/tv/Videos/{itemId}/index.bif";
    }

    public Image? GetFrameAt(double seconds)
    {
        if (_disposed || _frames.Length == 0) return null;
        var idx = FindNearestIndex(seconds);
        if (idx < 0) return null;

        lock (_cacheLock)
        {
            if (_disposed) return null;
            if (_cacheMap.TryGetValue(idx, out var node))
            {
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
                return node.Value.Image;
            }
        }

        var frame = _frames[idx];
        Bitmap? decoded = null;
        try
        {
            using var ms = new MemoryStream(_raw, frame.Offset, frame.Length, writable: false);
            using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            decoded = new Bitmap(img);
        }
        catch
        {
            decoded?.Dispose();
            return null;
        }

        lock (_cacheLock)
        {
            if (_disposed)
            {
                decoded.Dispose();
                return null;
            }
            if (_cacheMap.TryGetValue(idx, out var existing))
            {
                decoded.Dispose();
                return existing.Value.Image;
            }
            var node = new LinkedListNode<(int, Bitmap)>((idx, decoded));
            _cacheLru.AddFirst(node);
            _cacheMap[idx] = node;
            while (_cacheMap.Count > MaxCachedBitmaps && _cacheLru.Last != null)
            {
                var tail = _cacheLru.Last;
                _cacheLru.RemoveLast();
                _cacheMap.Remove(tail.Value.Index);
                try { tail.Value.Image.Dispose(); } catch { }
            }
            return decoded;
        }
    }

    public int FindNearestIndex(double seconds)
    {
        if (_frames.Length == 0) return -1;
        if (seconds <= _frames[0].Seconds) return 0;
        if (seconds >= _frames[^1].Seconds) return _frames.Length - 1;

        var lo = 0;
        var hi = _frames.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_frames[mid].Seconds < seconds) lo = mid + 1;
            else hi = mid;
        }

        if (lo > 0 && (seconds - _frames[lo - 1].Seconds) <= (_frames[lo].Seconds - seconds))
            return lo - 1;
        return lo;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_cacheLock)
        {
            foreach (var entry in _cacheLru)
            {
                try { entry.Image.Dispose(); } catch { }
            }
            _cacheLru.Clear();
            _cacheMap.Clear();
        }
    }
}
