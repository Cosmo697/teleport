using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Teleport.CoreBridge.Models;

namespace Teleport.App.ViewModels;

public sealed partial class FileItemViewModel : ObservableObject
{
    public DirEntry Entry { get; }
    public string Name => Entry.Name;
    public string RelPath => Entry.RelPath;
    public bool IsDir => Entry.IsDir;
    public ulong SizeBytes => Entry.SizeBytes;
    public ulong ModifiedUnixMs => Entry.ModifiedUnixMs;

    public string Glyph { get; }
    public IBrush GlyphBackground { get; }
    public IBrush GlyphForeground { get; }
    public string SizeLabel { get; }
    public string ModifiedLabel { get; }
    public bool IsFile => !Entry.IsDir;

    [ObservableProperty] private Bitmap? _thumbnailBitmap;
    [ObservableProperty] private bool _isSelected;
    public bool HasThumbnail => ThumbnailBitmap is not null;
    public bool ShowGlyphFallback => ThumbnailBitmap is null;

    partial void OnThumbnailBitmapChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(HasThumbnail));
        OnPropertyChanged(nameof(ShowGlyphFallback));
    }

    public FileItemViewModel(DirEntry entry)
    {
        Entry = entry;
        SizeLabel = entry.IsDir ? "Folder" : FormatBytes(entry.SizeBytes);
        ModifiedLabel = FormatRelativeTime(entry.ModifiedUnixMs);

        if (entry.IsDir)
        {
            Glyph = "DIR";
            GlyphBackground = new SolidColorBrush(Color.Parse("#28D4AF37"));
            GlyphForeground = new SolidColorBrush(Color.Parse("#E8C868"));
        }
        else
        {
            string ext = Path.GetExtension(entry.Name).TrimStart('.').ToUpperInvariant();
            (Glyph, string bg, string fg) = ext switch
            {
                "PNG" or "JPG" or "JPEG" or "WEBP" or "GIF" or "SVG" or "BMP"
                    => ("IMG", "#26C0A050", "#F3DC96"),
                "MP4" or "MOV" or "MKV" or "WEBM" or "AVI"
                    => ("VID", "#26D4AF37", "#F5E2A8"),
                "MP3" or "WAV" or "FLAC" or "OGG" or "M4A" or "AAC"
                    => ("AUD", "#2622C55E", "#86EFAC"),
                "ZIP" or "7Z" or "RAR" or "TAR" or "GZ"
                    => ("ARC", "#26F59E0B", "#FCD34D"),
                "PDF" or "DOC" or "DOCX" or "TXT" or "MD" or "CSV" or "XLSX"
                    => (ext.Length <= 3 ? ext : "DOC", "#24E8C868", "#F5E2A8"),
                "RS" or "CS" or "PY" or "JS" or "TS" or "JSON" or "AXAML" or "XML" or "HTML" or "CSS"
                    => (ext.Length <= 3 ? ext : "COD", "#28B59124", "#E5C158"),
                _ => (ext.Length is > 0 and <= 3 ? ext : "FILE", "#20FFFFFF", "#A6A49D")
            };
            GlyphBackground = new SolidColorBrush(Color.Parse(bg));
            GlyphForeground = new SolidColorBrush(Color.Parse(fg));
        }
    }

    public static string FormatBytes(ulong bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return idx == 0 ? $"{val:0} {units[idx]}" : $"{val:0.#} {units[idx]}";
    }

    public static string FormatRelativeTime(ulong unixMs)
    {
        if (unixMs == 0) return "";
        var dt = DateTimeOffset.FromUnixTimeMilliseconds((long)unixMs);
        var diff = DateTimeOffset.UtcNow - dt;
        if (diff.TotalSeconds < 60) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        if (diff.TotalDays < 7) return $"{(int)diff.TotalDays}d ago";
        return dt.ToLocalTime().ToString("MMM d");
    }
}
