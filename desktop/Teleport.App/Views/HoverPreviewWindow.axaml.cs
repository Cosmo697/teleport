using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Teleport.Native;

namespace Teleport.App.Views;

/// <summary>
/// Non-focus-stealing floating preview card displayed outside the main Teleport portal
/// when hovering over media files (images, videos, audio).
/// Bitmaps are owned by the caller's LRU cache and never disposed here.
/// </summary>
public partial class HoverPreviewWindow : Window
{
    public const double PreviewLogicalWidth = 304;
    private const double EstimatedLogicalHeight = 250;

    public HoverPreviewWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            if (TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
            {
                WindowChromeNative.MakeFloatingPreviewWindow(hwnd);
            }
        };
    }

    public void ShowLoading(string fileName, string meta, bool isRemote)
    {
        PreviewImage.Source = null;
        PreviewImage.IsVisible = false;
        MediaCardPanel.IsVisible = false;
        LoadingLabel.IsVisible = true;
        SetFooter(fileName, meta, isRemote);
    }

    public void ShowBitmap(Bitmap bitmap, string fileName, string meta, bool isRemote)
    {
        LoadingLabel.IsVisible = false;
        MediaCardPanel.IsVisible = false;
        PreviewImage.Source = bitmap;
        PreviewImage.IsVisible = true;
        SetFooter(fileName, meta, isRemote);
    }

    public void ShowMediaCard(string glyph, string fileName, string meta, string subtitle, bool isRemote)
    {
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
        PreviewImage.Source = null;
        PreviewImage.IsVisible = false;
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
