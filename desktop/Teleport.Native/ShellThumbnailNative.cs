using System.Runtime.InteropServices;

namespace Teleport.Native;

/// <summary>
/// Extracts native Windows Shell thumbnails (videos, images, etc.) via `IShellItemImageFactory`
/// without locking files on disk or bundling any external media decoder.
/// </summary>
public static class ShellThumbnailNative
{
    private const uint SIIGBF_BIGGERSIZEOK = 0x00000001;
    private const uint SIIGBF_THUMBNAILONLY = 0x00000008;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    private static readonly Guid ShellItemImageFactoryGuid = new("BCC18B79-BA16-442F-80C4-8A59C30C463B");

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [ComImport]
    [Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines,
        [Out] byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint uUsage);

    public static (int Width, int Height, byte[] BgraPixels)? TryGetThumbnailBgra(
        string fullPath,
        int maxWidth = 320,
        int maxHeight = 240,
        bool thumbnailOnly = true)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            return null;
        }

        IShellItemImageFactory? factory = null;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr hdc = IntPtr.Zero;

        try
        {
            Guid iid = ShellItemImageFactoryGuid;
            int hr = SHCreateItemFromParsingName(Path.GetFullPath(fullPath), IntPtr.Zero, ref iid, out factory);
            if (hr != 0 || factory is null)
            {
                return null;
            }

            var size = new SIZE { cx = maxWidth, cy = maxHeight };
            uint flags = thumbnailOnly
                ? SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK
                : SIIGBF_BIGGERSIZEOK;
            hr = factory.GetImage(size, flags, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero)
            {
                return null;
            }

            if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), out var bmp) == 0 ||
                bmp.bmWidth <= 0 || bmp.bmHeight <= 0)
            {
                return null;
            }

            int width = bmp.bmWidth;
            int height = bmp.bmHeight;
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // negative = top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB
            };

            hdc = CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                return null;
            }

            byte[] pixels = new byte[width * height * 4];
            int scanLines = GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref bmi, DIB_RGB_COLORS);
            if (scanLines == 0)
            {
                return null;
            }

            // Ensure alpha is opaque if Windows returned 0 alpha for RGB-only video frames
            bool anyAlpha = false;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0)
                {
                    anyAlpha = true;
                    break;
                }
            }
            if (!anyAlpha)
            {
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    pixels[i] = 255;
                }
            }

            return (width, height, pixels);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hdc != IntPtr.Zero) DeleteDC(hdc);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (factory is not null) Marshal.ReleaseComObject(factory);
        }
    }

    public sealed record MediaMetadata(
        string? Title,
        string? Artist,
        string? Album,
        TimeSpan? Duration,
        uint? AudioBitrateBps,
        uint? VideoWidth,
        uint? VideoHeight)
    {
        public string FormatSummary()
        {
            var parts = new List<string>();
            if (VideoWidth is > 0 && VideoHeight is > 0) parts.Add($"{VideoWidth}×{VideoHeight}");
            if (!string.IsNullOrWhiteSpace(Artist)) parts.Add(Artist);
            if (!string.IsNullOrWhiteSpace(Album)) parts.Add(Album);
            if (Duration is { TotalSeconds: >= 0.5 } dur)
            {
                parts.Add(dur.TotalHours >= 1
                    ? $"{(int)dur.TotalHours}:{dur.Minutes:00}:{dur.Seconds:00}"
                    : $"{dur.Minutes}:{dur.Seconds:00}");
            }
            if (AudioBitrateBps is > 0) parts.Add($"{AudioBitrateBps / 1000} kbps");
            return string.Join(" • ", parts);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint uintVal;
        [FieldOffset(8)] public ulong ulongVal;
        [FieldOffset(8)] public IntPtr ptrVal;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);
        [PreserveSig] int Commit();
    }

    private static readonly Guid PropertyStoreGuid = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly PROPERTYKEY PKEY_Title = new() { fmtid = new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), pid = 2 };
    private static readonly PROPERTYKEY PKEY_Music_Artist = new() { fmtid = new Guid("56A3372E-CE9C-11D2-9F0E-006097C686F6"), pid = 2 };
    private static readonly PROPERTYKEY PKEY_Music_AlbumTitle = new() { fmtid = new Guid("56A3372E-CE9C-11D2-9F0E-006097C686F6"), pid = 4 };
    private static readonly PROPERTYKEY PKEY_Media_Duration = new() { fmtid = new Guid("64440490-4C8B-11D1-8B70-080036B11A03"), pid = 3 };
    private static readonly PROPERTYKEY PKEY_Audio_EncodingBitrate = new() { fmtid = new Guid("64440490-4C8B-11D1-8B70-080036B11A03"), pid = 4 };
    private static readonly PROPERTYKEY PKEY_Video_FrameWidth = new() { fmtid = new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), pid = 3 };
    private static readonly PROPERTYKEY PKEY_Video_FrameHeight = new() { fmtid = new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), pid = 4 };

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHGetPropertyStoreFromParsingName(
        string pszPath,
        IntPtr pbc,
        uint flags,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore ppv);

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    public static MediaMetadata? TryGetMediaMetadata(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            return null;
        }

        IPropertyStore? store = null;
        try
        {
            Guid iid = PropertyStoreGuid;
            int hr = SHGetPropertyStoreFromParsingName(Path.GetFullPath(fullPath), IntPtr.Zero, 0 /* GPS_DEFAULT */, ref iid, out store);
            if (hr != 0 || store is null) return null;

            string? title = ReadStringProp(store, PKEY_Title);
            string? artist = ReadStringProp(store, PKEY_Music_Artist);
            string? album = ReadStringProp(store, PKEY_Music_AlbumTitle);
            ulong? duration100ns = ReadUInt64Prop(store, PKEY_Media_Duration);
            uint? bitrate = ReadUInt32Prop(store, PKEY_Audio_EncodingBitrate);
            uint? vidW = ReadUInt32Prop(store, PKEY_Video_FrameWidth);
            uint? vidH = ReadUInt32Prop(store, PKEY_Video_FrameHeight);

            TimeSpan? duration = duration100ns is > 0 ? TimeSpan.FromTicks((long)duration100ns.Value) : null;
            if (title is null && artist is null && album is null && duration is null && bitrate is null && vidW is null && vidH is null)
            {
                return null;
            }
            return new MediaMetadata(title, artist, album, duration, bitrate, vidW, vidH);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (store is not null) Marshal.ReleaseComObject(store);
        }
    }

    private static string? ReadStringProp(IPropertyStore store, PROPERTYKEY key)
    {
        var k = key;
        if (store.GetValue(ref k, out var pv) != 0) return null;
        try
        {
            const ushort VT_LPWSTR = 31;
            if (pv.vt == VT_LPWSTR && pv.ptrVal != IntPtr.Zero)
            {
                return Marshal.PtrToStringUni(pv.ptrVal);
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }

    private static uint? ReadUInt32Prop(IPropertyStore store, PROPERTYKEY key)
    {
        var k = key;
        if (store.GetValue(ref k, out var pv) != 0) return null;
        try
        {
            const ushort VT_UI4 = 19;
            return pv.vt == VT_UI4 ? pv.uintVal : null;
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }

    private static ulong? ReadUInt64Prop(IPropertyStore store, PROPERTYKEY key)
    {
        var k = key;
        if (store.GetValue(ref k, out var pv) != 0) return null;
        try
        {
            const ushort VT_UI8 = 21;
            return pv.vt == VT_UI8 ? pv.ulongVal : null;
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }
}
