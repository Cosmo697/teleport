using Avalonia.Media.Imaging;
using QRCoder;

namespace Teleport.App.ViewModels;

/// <summary>
/// Renders QR codes directly into Avalonia `WriteableBitmap` using Teleport's
/// Matte Graphite (#141518) and Burnished Gold (#E8C868) palette with zero System.Drawing dependency.
/// </summary>
public static class QrCodeHelper
{
    public static WriteableBitmap GenerateGoldQrBitmap(string payload, int targetSizePx = 152)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.L);
        var matrix = data.ModuleMatrix;
        int modules = matrix.Count;
        int quiet = 2;
        int totalModules = modules + quiet * 2;
        int pxPerModule = Math.Max(2, targetSizePx / Math.Max(1, totalModules));
        int size = totalModules * pxPerModule;

        byte[] bgra = new byte[size * size * 4];
        // Matte Graphite #141518 (BGRA)
        const byte bgB = 0x18, bgG = 0x15, bgR = 0x14, bgA = 0xFF;
        // Burnished Gold #E8C868 (BGRA)
        const byte fgB = 0x68, fgG = 0xC8, fgR = 0xE8, fgA = 0xFF;

        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i + 0] = bgB;
            bgra[i + 1] = bgG;
            bgra[i + 2] = bgR;
            bgra[i + 3] = bgA;
        }

        for (int my = 0; my < modules; my++)
        {
            var row = matrix[my];
            for (int mx = 0; mx < modules; mx++)
            {
                if (!row[mx]) continue;
                int startX = (mx + quiet) * pxPerModule;
                int startY = (my + quiet) * pxPerModule;
                for (int dy = 0; dy < pxPerModule; dy++)
                {
                    int rowOffset = (startY + dy) * size * 4;
                    for (int dx = 0; dx < pxPerModule; dx++)
                    {
                        int off = rowOffset + (startX + dx) * 4;
                        bgra[off + 0] = fgB;
                        bgra[off + 1] = fgG;
                        bgra[off + 2] = fgR;
                        bgra[off + 3] = fgA;
                    }
                }
            }
        }

        return BgraBitmapHelper.CreateWriteableBitmap(size, size, bgra);
    }
}
