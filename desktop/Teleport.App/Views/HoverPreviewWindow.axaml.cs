using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SkiaSharp;
using Teleport.App.ViewModels;
using Teleport.Native;

namespace Teleport.App.Views;

/// <summary>
/// Non-focus-stealing floating preview card displayed outside the main Teleport portal
/// when hovering over media files (images, animated GIF/WebP, videos, audio).
/// Static bitmaps are owned by the caller's LRU cache; animated frame bitmaps are owned here.
/// </summary>
public partial class HoverPreviewWindow : Window
{
    public const double PreviewLogicalWidth = 304;
    private const double EstimatedLogicalHeight = 250;
    private const int MaxAnimatedFrames = 60;

    private readonly DispatcherTimer _animTimer = new();
    private readonly List<(WriteableBitmap Bitmap, TimeSpan Duration)> _animFrames = [];
    private int _animIndex;

    public HoverPreviewWindow()
    {
        InitializeComponent();
        _animTimer.Tick += (_, _) => AdvanceAnimationFrame();
        Opened += (_, _) =>
        {
            if (TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
            {
                WindowChromeNative.MakeFloatingPreviewWindow(hwnd);
            }
        };
        Closed += (_, _) => StopAndDisposeAnimation();
    }

    public void ShowLoading(string fileName, string meta, bool isRemote)
    {
        StopAndDisposeAnimation();
        PreviewImage.Source = null;
        PreviewImage.IsVisible = false;
        MediaCardPanel.IsVisible = false;
        LoadingLabel.IsVisible = true;
        SetFooter(fileName, meta, isRemote);
    }

    public void ShowBitmap(Bitmap bitmap, string fileName, string meta, bool isRemote)
    {
        StopAndDisposeAnimation();
        LoadingLabel.IsVisible = false;
        MediaCardPanel.IsVisible = false;
        PreviewImage.Source = bitmap;
        PreviewImage.IsVisible = true;
        SetFooter(fileName, meta, isRemote);
    }

    /// <summary>
    /// Attempts to decode an animated GIF/WebP with SkiaSharp and play it inside the hover window.
    /// Returns false if the media is static (1 frame) or cannot be decoded as an animation.
    /// </summary>
    public bool TryShowAnimatedImage(byte[] bytes, string fileName, string baseMeta, bool isRemote)
    {
        StopAndDisposeAnimation();
        try
        {
            using var skData = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(skData);
            if (codec is null || codec.FrameCount <= 1) return false;

            var info = codec.Info;
            double scale = Math.Min(1.0, 320.0 / Math.Max(1, Math.Max(info.Width, info.Height)));
            int dstW = Math.Max(1, (int)Math.Round(info.Width * scale));
            int dstH = Math.Max(1, (int)Math.Round(info.Height * scale));
            var targetInfo = new SKImageInfo(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Unpremul);

            using var rawBmp = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            var framesInfo = codec.FrameInfo;
            int count = Math.Min(codec.FrameCount, MaxAnimatedFrames);

            for (int i = 0; i < count; i++)
            {
                var opts = new SKCodecOptions(i);
                var result = codec.GetPixels(rawBmp.Info, rawBmp.GetPixels(), opts);
                if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput) continue;

                using var scaled = (dstW != info.Width || dstH != info.Height)
                    ? rawBmp.Resize(targetInfo, SKFilterQuality.Medium)
                    : null;
                var src = scaled ?? rawBmp;
                byte[] bgra = new byte[src.RowBytes * src.Height];
                System.Runtime.InteropServices.Marshal.Copy(src.GetPixels(), bgra, 0, bgra.Length);
                var wb = BgraBitmapHelper.CreateWriteableBitmap(src.Width, src.Height, bgra);

                int durMs = (framesInfo is not null && i < framesInfo.Length) ? framesInfo[i].Duration : 100;
                if (durMs < 25) durMs = 100;
                _animFrames.Add((wb, TimeSpan.FromMilliseconds(durMs)));
            }

            if (_animFrames.Count <= 1)
            {
                StopAndDisposeAnimation();
                return false;
            }

            LoadingLabel.IsVisible = false;
            MediaCardPanel.IsVisible = false;
            _animIndex = 0;
            PreviewImage.Source = _animFrames[0].Bitmap;
            PreviewImage.IsVisible = true;
            SetFooter(fileName, $"{info.Width} × {info.Height} • {_animFrames.Count}f • {baseMeta}", isRemote);
            _animTimer.Interval = _animFrames[0].Duration;
            _animTimer.Start();
            return true;
        }
        catch
        {
            StopAndDisposeAnimation();
            return false;
        }
    }

    private void AdvanceAnimationFrame()
    {
        if (_animFrames.Count <= 1)
        {
            _animTimer.Stop();
            return;
        }
        _animIndex = (_animIndex + 1) % _animFrames.Count;
        var frame = _animFrames[_animIndex];
        PreviewImage.Source = frame.Bitmap;
        _animTimer.Interval = frame.Duration;
    }

    public void ShowMediaCard(string glyph, string fileName, string meta, string subtitle, bool isRemote)
    {
        StopAndDisposeAnimation();
        PreviewImage.Source = null;
        PreviewImage.IsVisible = false;
        LoadingLabel.IsVisible = false;
        CardGlyph.Text = glyph;
        CardSubtitle.Text = subtitle;
        MediaCardPanel.IsVisible = true;
        SetFooter(fileName, meta, isRemote);
    }

    public void ClearImageReference()
    {
        StopAndDisposeAnimation();
        PreviewImage.Source = null;
        PreviewImage.IsVisible = false;
    }

    private void StopAndDisposeAnimation()
    {
        _animTimer.Stop();
        if (_animFrames.Count > 0)
        {
            PreviewImage.Source = null;
            foreach (var f in _animFrames) f.Bitmap.Dispose();
            _animFrames.Clear();
            _animIndex = 0;
        }
    }

    public void PositionNearPortal(Window portal, int rowScreenY)
    {
        var screen = portal.Screens.ScreenFromWindow(portal) ?? portal.Screens.Primary;
        if (screen is null) return;

        var wa = screen.WorkingArea;
        double scale = screen.Scaling <= 0 ? 1.0 : screen.Scaling;
        int portalW = (int)Math.Round(portal.Width * scale);
        int previewW = (int)Math.Round(PreviewLogicalWidth * scale);
        double logicalH = Bounds.Height > 40 ? Bounds.Height : EstimatedLogicalHeight;
        int previewH = (int)Math.Round(logicalH * scale);
        int gap = (int)Math.Round(10 * scale);

        var (x, y) = WindowChromeNative.ComputeHoverPreviewPosition(
            wa.X, wa.Y, wa.Width, wa.Height,
            portal.Position.X, portal.Position.Y, portalW,
            rowScreenY, previewW, previewH, gap);

        Position = new PixelPoint(x, y);
    }

    private void SetFooter(string fileName, string meta, bool isRemote)
    {
        TitleLabel.Text = fileName;
        MetaLabel.Text = meta;
        if (isRemote)
        {
            BadgeLabel.Text = "REMOTE";
            BadgeLabel.Foreground = new SolidColorBrush(Color.Parse("#F3DC96"));
            BadgeBorder.Background = new SolidColorBrush(Color.Parse("#28D4AF37"));
        }
        else
        {
            BadgeLabel.Text = "LOCAL";
            BadgeLabel.Foreground = new SolidColorBrush(Color.Parse("#86EFAC"));
            BadgeBorder.Background = new SolidColorBrush(Color.Parse("#2422C55E"));
        }
    }
}
