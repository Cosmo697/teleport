using System.Text;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Teleport.App.ViewModels;

public sealed partial class FilePreviewViewModel : ObservableObject, IDisposable
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".xml", ".csv", ".log", ".rs", ".cs", ".py", ".js", ".ts",
        ".tsx", ".jsx", ".html", ".css", ".yaml", ".yml", ".toml", ".ini", ".ps1", ".bat",
        ".sh", ".axaml", ".csproj", ".iss", ".cfg", ".conf", ".sql"
    };

    private const int MaxTextBytes = 128 * 1024;
    private const long MaxRemotePeekBytes = 10 * 1024 * 1024;

    private readonly Action _onClose;
    private readonly Action<string> _onOpenExternal;
    private readonly Action<string> _onRevealInFolder;
    private readonly Func<FileItemViewModel, Task> _onSaveRemote;

    [ObservableProperty] private string _fileName = "";
    [ObservableProperty] private string _sizeLabel = "";
    [ObservableProperty] private string _metaLabel = "";
    [ObservableProperty] private string _localPath = "";
    [ObservableProperty] private bool _isLocalFile;
    [ObservableProperty] private bool _isRemoteFile;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _errorMessage;

    [ObservableProperty] private Bitmap? _imageBitmap;
    [ObservableProperty] private string _textContent = "";
    [ObservableProperty] private bool _isImageMode;
    [ObservableProperty] private bool _isTextMode;
    [ObservableProperty] private bool _isGenericMode;

    private FileItemViewModel? _remoteItem;

    public FilePreviewViewModel(
        Action onClose,
        Action<string> onOpenExternal,
        Action<string> onRevealInFolder,
        Func<FileItemViewModel, Task> onSaveRemote)
    {
        _onClose = onClose;
        _onOpenExternal = onOpenExternal;
        _onRevealInFolder = onRevealInFolder;
        _onSaveRemote = onSaveRemote;
    }

    public static bool CanInlinePreview(string fileName)
    {
        string ext = Path.GetExtension(fileName);
        return ImageExtensions.Contains(ext) || TextExtensions.Contains(ext);
    }

    public void ShowLocalFile(string fullPath)
    {
        ClearContent();
        FileName = Path.GetFileName(fullPath);
        LocalPath = fullPath;
        IsLocalFile = true;
        IsRemoteFile = false;
        _remoteItem = null;

        if (!File.Exists(fullPath))
        {
            ErrorMessage = "File could not be found on disk (it may have been moved or deleted).";
            IsGenericMode = true;
            return;
        }

        try
        {
            var info = new FileInfo(fullPath);
            SizeLabel = FileItemViewModel.FormatBytes((ulong)info.Length);
            MetaLabel = $"{SizeLabel}  •  {info.LastWriteTime:g}";
            string ext = info.Extension;

            if (ImageExtensions.Contains(ext))
            {
                // Read into MemoryStream so the file on disk is NEVER locked while previewed.
                byte[] bytes = File.ReadAllBytes(fullPath);
                using var ms = new MemoryStream(bytes);
                var bmp = new Bitmap(ms);
                ImageBitmap = bmp;
                MetaLabel = $"{bmp.PixelSize.Width} × {bmp.PixelSize.Height}  •  {SizeLabel}";
                IsImageMode = true;
            }
            else if (TextExtensions.Contains(ext))
            {
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int toRead = (int)Math.Min(info.Length, MaxTextBytes);
                byte[] buf = new byte[toRead];
                int read = fs.Read(buf, 0, toRead);
                string text = Encoding.UTF8.GetString(buf, 0, read);
                if (info.Length > MaxTextBytes)
                {
                    text += "\n\n… (truncated — click Open to view full file)";
                }
                TextContent = text;
                IsTextMode = true;
            }
            else
            {
                IsGenericMode = true;
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Preview unavailable: {ex.Message}";
            IsGenericMode = true;
        }
    }

    public async Task ShowRemotePeekAsync(FileItemViewModel item, Func<Stream> openStream)
    {
        ClearContent();
        FileName = item.Name;
        SizeLabel = item.SizeLabel;
        MetaLabel = $"{item.SizeLabel}  •  Remote Peer";
        LocalPath = "";
        IsLocalFile = false;
        IsRemoteFile = true;
        _remoteItem = item;

        string ext = Path.GetExtension(item.Name);
        if (!CanInlinePreview(item.Name) || (long)item.SizeBytes > MaxRemotePeekBytes)
        {
            IsGenericMode = true;
            return;
        }

        IsLoading = true;
        try
        {
            byte[] bytes = await Task.Run(() =>
            {
                using var src = openStream();
                using var ms = new MemoryStream();
                src.CopyTo(ms);
                return ms.ToArray();
            });

            if (ImageExtensions.Contains(ext))
            {
                using var ms = new MemoryStream(bytes);
                var bmp = new Bitmap(ms);
                ImageBitmap = bmp;
                MetaLabel = $"{bmp.PixelSize.Width} × {bmp.PixelSize.Height}  •  {SizeLabel}  •  Remote";
                IsImageMode = true;
            }
            else if (TextExtensions.Contains(ext))
            {
                int take = Math.Min(bytes.Length, MaxTextBytes);
                string text = Encoding.UTF8.GetString(bytes, 0, take);
                if (bytes.Length > MaxTextBytes)
                {
                    text += "\n\n… (truncated — click Save to My Folder to view full file)";
                }
                TextContent = text;
                IsTextMode = true;
            }
            else
            {
                IsGenericMode = true;
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Remote peek failed: {ex.Message}";
            IsGenericMode = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void OpenExternal()
    {
        if (IsLocalFile && !string.IsNullOrEmpty(LocalPath))
        {
            _onOpenExternal(LocalPath);
        }
    }

    [RelayCommand]
    private void RevealInFolder()
    {
        if (IsLocalFile && !string.IsNullOrEmpty(LocalPath))
        {
            _onRevealInFolder(LocalPath);
        }
    }

    [RelayCommand]
    private async Task SaveRemoteAsync()
    {
        if (_remoteItem is not null)
        {
            await _onSaveRemote(_remoteItem);
        }
    }

    [RelayCommand]
    private void Close()
    {
        ClearContent();
        _onClose();
    }

    private void ClearContent()
    {
        ImageBitmap?.Dispose();
        ImageBitmap = null;
        TextContent = "";
        ErrorMessage = null;
        IsImageMode = false;
        IsTextMode = false;
        IsGenericMode = false;
        IsLoading = false;
    }

    public void Dispose() => ClearContent();
}
