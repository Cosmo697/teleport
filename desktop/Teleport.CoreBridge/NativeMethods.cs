using System.Runtime.InteropServices;

namespace Teleport.CoreBridge;

internal static class NativeMethods
{
    private const string DllName = "teleport_core";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void EventCallbackDelegate(IntPtr jsonPtr, IntPtr userData);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr teleport_core_version();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void teleport_free_string(IntPtr ptr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr teleport_engine_start(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
        EventCallbackDelegate callback,
        IntPtr userData,
        out IntPtr outError);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr teleport_engine_command(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string cmdJson,
        out IntPtr outError);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void teleport_engine_stop(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr teleport_pull_open(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string peerId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string relPath,
        ulong offset,
        out ulong outTotalSize,
        out IntPtr outError);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint teleport_pull_read(
        IntPtr stream,
        byte[] buf,
        nuint bufLen,
        out IntPtr outError);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void teleport_pull_close(IntPtr stream);

    internal static string TakeString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return string.Empty;
        try
        {
            return Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
        }
        finally
        {
            teleport_free_string(ptr);
        }
    }
}
