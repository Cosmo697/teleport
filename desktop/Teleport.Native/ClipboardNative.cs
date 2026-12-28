using System.Runtime.InteropServices;
using System.Text;

namespace Teleport.Native;

public sealed record ClipboardPayload(
    List<string>? FilePaths = null,
    (int Width, int Height, byte[] Pixels)? ImageBgra = null,
    string? Text = null)
{
    public bool HasContent =>
        (FilePaths is { Count: > 0 }) ||
        ImageBgra is not null ||
        !string.IsNullOrWhiteSpace(Text);
}

/// <summary>
/// Dependency-free Win32 clipboard reader supporting files (`CF_HDROP`),
/// screenshots/images (`CF_DIB` / `CF_DIBV5`), and Unicode text (`CF_UNICODETEXT`).
/// </summary>
public static class ClipboardNative
{
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_HDROP = 15;
    private const uint CF_DIB = 8;
    private const uint CF_DIBV5 = 17;
    private const uint BI_BITFIELDS = 3;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr hMem);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    public static ClipboardPayload? TryReadClipboard()
    {
        if (!OpenClipboard(IntPtr.Zero))
        {
            return null;
        }

        try
        {
            // 1. Files copied in Explorer
            if (IsClipboardFormatAvailable(CF_HDROP))
            {
                IntPtr hDrop = GetClipboardData(CF_HDROP);
                if (hDrop != IntPtr.Zero)
                {
                    uint count = DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
                    var paths = new List<string>((int)count);
                    for (uint i = 0; i < count; i++)
                    {
                        uint len = DragQueryFileW(hDrop, i, null, 0);
                        if (len == 0) continue;
                        var sb = new StringBuilder((int)len + 2);
                        DragQueryFileW(hDrop, i, sb, len + 2);
                        string p = sb.ToString();
                        if (!string.IsNullOrWhiteSpace(p)) paths.Add(p);
                    }
                    if (paths.Count > 0) return new ClipboardPayload(FilePaths: paths);
                }
            }

            // 2. Screenshots / copied images (Win+Shift+S, PrintScreen, browser Copy Image)
            if (IsClipboardFormatAvailable(CF_DIBV5) || IsClipboardFormatAvailable(CF_DIB))
            {
                uint fmt = IsClipboardFormatAvailable(CF_DIB) ? CF_DIB : CF_DIBV5;
                IntPtr hDib = GetClipboardData(fmt);
                if (hDib != IntPtr.Zero)
                {
                    var img = DecodeDib(hDib);
                    if (img is not null)
                    {
                        return new ClipboardPayload(ImageBgra: img);
                    }
                }
            }

            // 3. Unicode text (or teleport:// invite links)
            if (IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                IntPtr hText = GetClipboardData(CF_UNICODETEXT);
                if (hText != IntPtr.Zero)
                {
                    IntPtr ptr = GlobalLock(hText);
                    if (ptr != IntPtr.Zero)
                    {
                        try
                        {
                            string? text = Marshal.PtrToStringUni(ptr);
                            if (!string.IsNullOrWhiteSpace(text))
                            {
                                return new ClipboardPayload(Text: text);
                            }
                        }
                        finally
                        {
                            GlobalUnlock(hText);
                        }
                    }
                }
            }

            return null;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static (int Width, int Height, byte[] Pixels)? DecodeDib(IntPtr hDib)
    {
        IntPtr ptr = GlobalLock(hDib);
        if (ptr == IntPtr.Zero) return null;

        try
        {
            int totalBytes = (int)Math.Min(GlobalSize(hDib), (nuint)(64 * 1024 * 1024));
            if (totalBytes < 40) return null;

            byte[] raw = new byte[totalBytes];
            Marshal.Copy(ptr, raw, 0, totalBytes);

            uint biSize = BitConverter.ToUInt32(raw, 0);
            if (biSize < 40 || biSize >= raw.Length) return null;

            int width = BitConverter.ToInt32(raw, 4);
            int rawHeight = BitConverter.ToInt32(raw, 8);
            ushort bpp = BitConverter.ToUInt16(raw, 14);
            uint compression = BitConverter.ToUInt32(raw, 16);
            uint clrUsed = BitConverter.ToUInt32(raw, 32);

            if (width <= 0 || rawHeight == 0 || width > 8192 || Math.Abs(rawHeight) > 8192)
                return null;
            if (bpp != 24 && bpp != 32)
                return null;

            bool topDown = rawHeight < 0;
            int height = Math.Abs(rawHeight);

            int pixelOffset = (int)biSize;
            if (biSize == 40 && compression == BI_BITFIELDS)
            {
                pixelOffset += 12; // 3 DWORD channel masks
            }
            if (clrUsed > 0)
            {
                pixelOffset += (int)(clrUsed * 4);
            }
            if (pixelOffset >= raw.Length) return null;

            int srcBytesPerPixel = bpp / 8;
            int srcStride = ((width * srcBytesPerPixel + 3) / 4) * 4;
            if (pixelOffset + (long)srcStride * height > raw.Length)
                return null;

            byte[] bgra = new byte[width * height * 4];
            bool anyAlpha = false;

            for (int y = 0; y < height; y++)
            {
                int srcY = topDown ? y : (height - 1 - y);
                int srcRow = pixelOffset + srcY * srcStride;
                int dstRow = y * width * 4;

                if (bpp == 32)
                {
                    Buffer.BlockCopy(raw, srcRow, bgra, dstRow, width * 4);
                    if (!anyAlpha)
                    {
                        for (int x = 3; x < width * 4; x += 4)
                        {
                            if (bgra[dstRow + x] != 0)
                            {
                                anyAlpha = true;
                                break;
                            }
                        }
                    }
                }
                else // 24bpp BGR
                {
                    anyAlpha = true;
                    for (int x = 0; x < width; x++)
                    {
                        int si = srcRow + x * 3;
                        int di = dstRow + x * 4;
                        bgra[di + 0] = raw[si + 0];
                        bgra[di + 1] = raw[si + 1];
                        bgra[di + 2] = raw[si + 2];
                        bgra[di + 3] = 255;
                    }
                }
            }

            // Windows clipboard 32bpp DIBs often leave alpha=0; force opaque when all zero.
            if (!anyAlpha)
            {
                for (int i = 3; i < bgra.Length; i += 4)
                {
                    bgra[i] = 255;
                }
            }

            return (width, height, bgra);
        }
        finally
        {
            GlobalUnlock(hDib);
        }
    }
}
