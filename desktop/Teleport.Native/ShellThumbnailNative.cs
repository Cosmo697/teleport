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
}
