using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace OsmDesktop;

internal static class MpvInterop
{
    private const string LibraryName = "mpv-2";
    private static int _resolverInstalled;

    public const int MpvFormatNone = 0;
    public const int MpvFormatString = 1;
    public const int MpvFormatFlag = 3;
    public const int MpvFormatInt64 = 4;
    public const int MpvFormatDouble = 5;

    public const int MpvEventNone = 0;
    public const int MpvEventShutdown = 1;
    public const int MpvEventCommandReply = 5;
    public const int MpvEventStartFile = 6;
    public const int MpvEventEndFile = 7;
    public const int MpvEventFileLoaded = 8;
    public const int MpvEventPropertyChange = 22;

    public const int MpvEndFileReasonEof = 0;
    public const int MpvEndFileReasonStop = 2;
    public const int MpvEndFileReasonQuit = 3;
    public const int MpvEndFileReasonError = 4;

    public const int MpvErrorUnsupported = -11;
    public const int MpvErrorLoadingFailed = -13;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate long MpvStreamCbReadFn(nint cookie, nint buf, ulong nbytes);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate long MpvStreamCbSeekFn(nint cookie, long offset);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate long MpvStreamCbSizeFn(nint cookie);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void MpvStreamCbCloseFn(nint cookie);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void MpvStreamCbCancelFn(nint cookie);

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvStreamCbInfo
    {
        public nint Cookie;
        public nint ReadFn;
        public nint SeekFn;
        public nint SizeFn;
        public nint CloseFn;
        public nint CancelFn;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int MpvStreamCbOpenRoFn(nint userData, nint uri, ref MpvStreamCbInfo info);

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEvent
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserdata;
        public nint Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventProperty
    {
        public nint Name;
        public int Format;
        public nint Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventEndFileData
    {
        public int Reason;
        public int Error;
        public long PlaylistEntryId;
        public long PlaylistInsertId;
        public int PlaylistInsertNumEntries;
    }

    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _resolverInstalled, 1) != 0) return;

        // libmpv requires LC_NUMERIC=C before mpv_create().
        try { SetLocaleUcrt(4, "C"); } catch { }
        try { SetLocaleMsvcrt(4, "C"); } catch { }

        NativeLibrary.SetDllImportResolver(typeof(MpvInterop).Assembly, ResolveLibrary);
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != LibraryName) return 0;

        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "mpv-2.dll"),
            Path.Combine(baseDir, "libmpv-2.dll"),
            Path.Combine(baseDir, "native", "mpv-2.dll"),
            Path.Combine(baseDir, "native", "libmpv-2.dll"),
            "mpv-2.dll",
            "libmpv-2.dll",
        ];

        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out var handle))
                return handle;
        }

        return 0;
    }

    public static byte[] ToUtf8Null(string value)
    {
        var count = Encoding.UTF8.GetByteCount(value);
        var bytes = new byte[count + 1];
        Encoding.UTF8.GetBytes(value, 0, value.Length, bytes, 0);
        bytes[count] = 0;
        return bytes;
    }

    public static string PtrToUtf8(nint ptr) => ptr == 0 ? "" : Marshal.PtrToStringUTF8(ptr) ?? "";

    public static string ErrorText(int code) => PtrToUtf8(mpv_error_string(code));

    [DllImport("ucrtbase.dll", EntryPoint = "setlocale", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint SetLocaleUcrt(int category, [MarshalAs(UnmanagedType.LPStr)] string locale);

    [DllImport("msvcrt.dll", EntryPoint = "setlocale", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint SetLocaleMsvcrt(int category, [MarshalAs(UnmanagedType.LPStr)] string locale);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint mpv_create();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_initialize(nint ctx);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_terminate_destroy(nint ctx);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_wakeup(nint ctx);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_free(nint data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint mpv_error_string(int error);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_option_string(nint ctx, byte[] name, byte[] data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property_string(nint ctx, byte[] name, byte[] data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property(nint ctx, byte[] name, int format, ref double data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property(nint ctx, byte[] name, int format, ref int data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint mpv_get_property_string(nint ctx, byte[] name);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_observe_property(nint ctx, ulong replyUserdata, byte[] name, int format);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command_async(nint ctx, ulong replyUserdata, nint[] args);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command_string(nint ctx, byte[] args);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint mpv_wait_event(nint ctx, double timeout);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_stream_cb_add_ro(nint ctx, byte[] protocol, nint userData, MpvStreamCbOpenRoFn openFn);
}
