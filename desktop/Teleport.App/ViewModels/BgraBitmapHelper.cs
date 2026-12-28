using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Teleport.App.ViewModels;

public static class BgraBitmapHelper
{
    public static WriteableBitmap CreateWriteableBitmap(int width, int height, byte[] bgra)
    {
        var wb = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);
        using var fb = wb.Lock();
        int srcStride = width * 4;
        if (fb.RowBytes == srcStride)
        {
            Marshal.Copy(bgra, 0, fb.Address, Math.Min(bgra.Length, fb.RowBytes * height));
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(bgra, y * srcStride, IntPtr.Add(fb.Address, y * fb.RowBytes), Math.Min(srcStride, fb.RowBytes));
            }
        }
        return wb;
    }
}
