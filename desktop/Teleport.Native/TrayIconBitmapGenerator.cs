namespace Teleport.Native;

public enum TrayIconState
{
    Normal,
    UnreadBadge,
    Stealth
}

/// <summary>
/// Generates crisp 32x32 32bpp ICO streams in memory for the Teleport system tray icon
/// (portal ring on obsidian glass with optional unread emerald dot or stealth amber dot).
/// </summary>
public static class TrayIconBitmapGenerator
{
    private const int Size = 32;

    public static MemoryStream GenerateIcoStream(TrayIconState state)
    {
        // Bottom-up BGRA pixel data for standard BMP-in-ICO (zero external PNG/image deps).
        byte[] bgra = new byte[Size * Size * 4];
        double cx = (Size - 1) / 2.0;
        double cy = (Size - 1) / 2.0;

        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                double dx = x - cx;
                double dy = y - cy;
                double dist = Math.Sqrt(dx * dx + dy * dy);

                // Base matte graphite tile
                byte r = 0, g = 0, b = 0, a = 0;
                if (dist <= 15.2)
                {
                    double edgeAlpha = dist <= 14.2 ? 1.0 : Math.Clamp((15.2 - dist), 0.0, 1.0);
                    r = 22;
                    g = 23;
                    b = 26;
                    a = (byte)(edgeAlpha * 255);

                    // Subtle graphite rim
                    if (dist >= 13.0 && dist <= 14.3)
                    {
                        r = 62;
                        g = 64;
                        b = 70;
                    }

                    // Burnished gold -> champagne portal ring
                    double ringDist = Math.Abs(dist - 8.4);
                    if (ringDist <= 2.4)
                    {
                        double t = Math.Clamp(1.0 - (ringDist / 2.4), 0.0, 1.0);
                        double grad = Math.Clamp((x + (Size - y)) / (double)(Size * 2), 0.0, 1.0);

                        byte ringR, ringG, ringB;
                        if (state == TrayIconState.Stealth)
                        {
                            ringR = (byte)Lerp(110, 166, grad);
                            ringG = (byte)Lerp(109, 164, grad);
                            ringB = (byte)Lerp(104, 157, grad);
                        }
                        else
                        {
                            ringR = (byte)Lerp(181, 243, grad);
                            ringG = (byte)Lerp(145, 220, grad);
                            ringB = (byte)Lerp(36, 150, grad);
                        }

                        r = (byte)Lerp(r, ringR, t);
                        g = (byte)Lerp(g, ringG, t);
                        b = (byte)Lerp(b, ringB, t);
                    }

                    // Inner core dot
                    if (dist <= 2.7)
                    {
                        double coreT = Math.Clamp(1.0 - (dist / 2.7), 0.0, 1.0);
                        r = (byte)Lerp(r, state == TrayIconState.Stealth ? 245 : 232, coreT);
                        g = (byte)Lerp(g, state == TrayIconState.Stealth ? 158 : 200, coreT);
                        b = (byte)Lerp(b, state == TrayIconState.Stealth ? 11 : 104, coreT);
                    }
                }

                // Top-right badge dot for UnreadBadge (emerald) or Stealth (amber)
                if (state is TrayIconState.UnreadBadge or TrayIconState.Stealth)
                {
                    double bx = x - 25.0;
                    double by = y - 6.0;
                    double bd = Math.Sqrt(bx * bx + by * by);
                    if (bd <= 5.4)
                    {
                        double dotA = bd <= 4.6 ? 1.0 : Math.Clamp(5.4 - bd, 0.0, 1.0);
                        if (bd >= 4.0)
                        {
                            // Dark graphite border ring
                            r = 20; g = 21; b = 24; a = (byte)Math.Max(a, dotA * 255);
                        }
                        else
                        {
                            if (state == TrayIconState.UnreadBadge)
                            {
                                r = 34; g = 197; b = 94; // Emerald #22C55E
                            }
                            else
                            {
                                r = 245; g = 158; b = 11; // Amber #F59E0B
                            }
                            a = 255;
                        }
                    }
                }

                // BMP in ICO stores rows bottom-up
                int row = (Size - 1 - y);
                int idx = (row * Size + x) * 4;
                bgra[idx + 0] = b;
                bgra[idx + 1] = g;
                bgra[idx + 2] = r;
                bgra[idx + 3] = a;
            }
        }

        int andMaskBytes = (Size / 8) * Size; // 1bpp mask (all 0 since alpha channel handles transparency)
        int dibSize = 40 + bgra.Length + andMaskBytes;

        var ms = new MemoryStream(22 + dibSize);
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            // ICONDIR
            bw.Write((short)0); // reserved
            bw.Write((short)1); // type = 1 (icon)
            bw.Write((short)1); // count = 1 image

            // ICONDIRENTRY
            bw.Write((byte)Size);
            bw.Write((byte)Size);
            bw.Write((byte)0); // palette colors
            bw.Write((byte)0); // reserved
            bw.Write((short)1); // color planes
            bw.Write((short)32); // bits per pixel
            bw.Write(dibSize);
            bw.Write(22); // offset to DIB

            // BITMAPINFOHEADER
            bw.Write(40); // biSize
            bw.Write(Size); // biWidth
            bw.Write(Size * 2); // biHeight (color + AND mask)
            bw.Write((short)1); // biPlanes
            bw.Write((short)32); // biBitCount
            bw.Write(0); // BI_RGB
            bw.Write(bgra.Length + andMaskBytes);
            bw.Write(0); // biXPelsPerMeter
            bw.Write(0); // biYPelsPerMeter
            bw.Write(0); // biClrUsed
            bw.Write(0); // biClrImportant

            bw.Write(bgra);
            bw.Write(new byte[andMaskBytes]);
        }

        ms.Position = 0;
        return ms;
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
}
