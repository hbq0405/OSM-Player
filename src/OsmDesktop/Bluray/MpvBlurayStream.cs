using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace OsmDesktop;

/// <summary>
/// Registers the custom `osm-bd://` protocol in libmpv via `mpv_stream_cb_add_ro`
/// and serves virtual seekable Blu-ray PlayItem M2TS streams directly from BlurayDisc.
/// </summary>
internal sealed class MpvBlurayStreamRegistry : IDisposable
{
    private static readonly ConcurrentDictionary<string, BlurayDisc> Discs = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<nint, StreamSession> ActiveStreams = new();
    private static long _nextCookieId = 1;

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

    private sealed class StreamSession : IDisposable
    {
        public BluraySpanStream Stream { get; }
        private byte[] _scratch = new byte[256 * 1024];

        public StreamSession(BluraySpanStream stream) => Stream = stream;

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

    public MpvBlurayStreamRegistry()
    {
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
            MpvInterop.ToUtf8Null("osmbd"),
            0,
            _openDelegate);
    }

    public static void RegisterDisc(BlurayDisc disc)
    {
        Discs[disc.DiscId] = disc;
    }

    public static void UnregisterDisc(string discId)
    {
        if (string.IsNullOrEmpty(discId)) return;
        Discs.TryRemove(discId, out _);
    }

    private int OnOpen(nint userData, nint uriPtr, ref MpvInterop.MpvStreamCbInfo info)
    {
        try
        {
            var uri = MpvInterop.PtrToUtf8(uriPtr);
            // Supported formats:
            //   osmbd://{discId}/pl/{playlistId}          (unified playlist stream: single-clip & multi-clip)
            //   osmbd://{discId}/item/{playlistId}/{idx}  (single PlayItem slice)
            const string prefix = "osmbd://";
            if (!uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return MpvInterop.MpvErrorLoadingFailed;

            var parts = uri[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
                return MpvInterop.MpvErrorLoadingFailed;

            var discId = parts[0];
            var mode = parts[1];
            if (!int.TryParse(parts[2], out var playlistId))
                return MpvInterop.MpvErrorLoadingFailed;

            if (!Discs.TryGetValue(discId, out var disc))
                return MpvInterop.MpvErrorLoadingFailed;

            var playlist = disc.FindPlaylist(playlistId);
            if (playlist == null || playlist.Items.Count == 0)
                return MpvInterop.MpvErrorLoadingFailed;

            BluraySpanStream stream;
            if (mode.Equals("pl", StringComparison.OrdinalIgnoreCase))
            {
                stream = disc.OpenPlaylistStream(playlist);
            }
            else if (mode.Equals("item", StringComparison.OrdinalIgnoreCase) && parts.Length >= 4 &&
                     int.TryParse(parts[3], out var itemIndex) && itemIndex >= 0 && itemIndex < playlist.Items.Count)
            {
                var slices = disc.ResolvePlaylistSlices(playlist);
                stream = disc.OpenSliceStream(slices[itemIndex]);
            }
            else
            {
                return MpvInterop.MpvErrorLoadingFailed;
            }

            if (stream.Length <= 0)
            {
                stream.Dispose();
                return MpvInterop.MpvErrorLoadingFailed;
            }

            var cookie = (nint)Interlocked.Increment(ref _nextCookieId);
            ActiveStreams[cookie] = new StreamSession(stream);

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

    private static long OnRead(nint cookie, nint buf, ulong nbytes)
    {
        return ActiveStreams.TryGetValue(cookie, out var session)
            ? session.ReadInto(buf, nbytes)
            : -1;
    }

    private static long OnSeek(nint cookie, long offset)
    {
        return ActiveStreams.TryGetValue(cookie, out var session)
            ? session.Stream.Seek(offset)
            : MpvInterop.MpvErrorUnsupported;
    }

    private static long OnSize(nint cookie)
    {
        return ActiveStreams.TryGetValue(cookie, out var session)
            ? session.Stream.Length
            : MpvInterop.MpvErrorUnsupported;
    }

    private static void OnClose(nint cookie)
    {
        if (ActiveStreams.TryRemove(cookie, out var session))
            session.Dispose();
    }

    private static void OnCancel(nint cookie)
    {
        if (ActiveStreams.TryGetValue(cookie, out var session))
            session.Stream.Cancel();
    }

    public void Dispose()
    {
        foreach (var kv in ActiveStreams.ToArray())
        {
            if (ActiveStreams.TryRemove(kv.Key, out var session))
                session.Dispose();
        }
    }
}
