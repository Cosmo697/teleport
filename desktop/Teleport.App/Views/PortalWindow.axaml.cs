using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Teleport.App.ViewModels;
using Teleport.Native;

namespace Teleport.App.Views;

public partial class PortalWindow : Window
{
    private const double CompactWidth = 380;
    private const double SplitWidth = 760;
    private const double PortalHeight = 500;

    private const int MaxPreviewCacheEntries = 16;

    private readonly PortalViewModel _vm;
    private readonly Dictionary<string, (Bitmap Bitmap, string Meta)> _previewCache = new();
    private readonly LinkedList<string> _previewLru = new();
    private HoverPreviewWindow? _hoverPreview;
    private CancellationTokenSource? _hoverCts;
    private CancellationTokenSource? _hoverHideCts;
    private CancellationTokenSource? _resizeSaveCts;
    private bool _isApplyingLayout;
    private FileItemViewModel? _dragCandidate;
    private Point _dragStartPoint;
    private bool _isDraggingOut;
    private bool _allowRealClose;

    public PortalWindow()
    {
        _vm = null!;
        InitializeComponent();
    }

    public PortalWindow(PortalViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();

        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);

        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        KeyDown += OnPortalKeyDown;
        SizeChanged += OnPortalSizeChanged;

        _vm.LayoutRequested += ApplyLayout;
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(PortalViewModel.IsSplitView)
                or nameof(PortalViewModel.IsLocalTabActive)
                or nameof(PortalViewModel.ShowLocalPane)
                or nameof(PortalViewModel.ShowRemotePane))
            {
                UpdatePaneColumns();
            }
            else if (args.PropertyName == nameof(PortalViewModel.ActiveOverlay) && !_vm.IsNoOverlayOpen)
            {
                HideHoverPreviewImmediate();
            }
        };
        _vm.HideToTrayRequested += HideToTray;
        _vm.ShowWindowRequested += ShowAndFocus;
        _vm.CopyToClipboardRequested += text =>
        {
            if (Clipboard is not null)
            {
                _ = Clipboard.SetTextAsync(text);
            }
        };
    }

    public void ForceQuit()
    {
        _allowRealClose = true;
        DisposeHoverPreview();
        Close();
    }

    public void ShowAndFocus()
    {
        ApplyLayout();
        if (!IsVisible)
        {
            Show();
        }
        _vm.IsWindowVisible = true;
        _vm.ClearUnreadBadge();
        Activate();
        if (TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
        {
            WindowChromeNative.BringToFront(hwnd);
        }
    }

    public void HideToTray()
    {
        HideHoverPreviewImmediate();
        _vm.IsWindowVisible = false;
        Hide();
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
        {
            WindowChromeNative.ApplyPortalChrome(hwnd);
        }
        ApplyLayout();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            HideToTray();
        }
    }

    private void ApplyLayout()
    {
        _isApplyingLayout = true;
        try
        {
            double compactW = Math.Clamp(_vm.PortalWidth, 340, 900);
            double height = Math.Clamp(_vm.PortalHeight, 380, 950);
            double targetWidth = _vm.IsSplitView ? compactW * 2 : compactW;

            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen is not null)
            {
                double maxLogicalW = screen.WorkingArea.Width / Math.Max(1.0, screen.Scaling) * 0.94;
                double maxLogicalH = screen.WorkingArea.Height / Math.Max(1.0, screen.Scaling) * 0.94;
                targetWidth = Math.Min(targetWidth, maxLogicalW);
                height = Math.Min(height, maxLogicalH);
            }

            Width = targetWidth;
            Height = height;
            Topmost = _vm.IsAlwaysOnTop;
            OuterShell.Opacity = _vm.WindowOpacity;
            UpdatePaneColumns();
            SnapToConfiguredCorner(targetWidth, height);
        }
        finally
        {
            _isApplyingLayout = false;
        }
    }

    private void OnPortalSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_isApplyingLayout || !IsLoaded || !IsVisible) return;

        double compactW = _vm.IsSplitView ? e.NewSize.Width / 2.0 : e.NewSize.Width;
        double h = e.NewSize.Height;

        _resizeSaveCts?.Cancel();
        _resizeSaveCts = new CancellationTokenSource();
        var token = _resizeSaveCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(600, token);
                if (!token.IsCancellationRequested)
                {
                    await _vm.SavePortalSizeAsync(compactW, h);
                }
            }
            catch (TaskCanceledException) { }
        });
    }

    private async void OnPortalKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.V &&
            e.KeyModifiers.HasFlag(KeyModifiers.Control) &&
            FocusManager?.GetFocusedElement() is not TextBox &&
            _vm.IsNoOverlayOpen)
        {
            e.Handled = true;
            await _vm.HandleClipboardPasteAsync();
        }
        else if (e.Key == Key.Escape && _vm.HasMultiSelection)
        {
            _vm.ClearSelection();
        }
    }

    private void UpdatePaneColumns()
    {
        if (PanesGrid?.ColumnDefinitions.Count != 2) return;
        if (_vm.IsSplitView)
        {
            PanesGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            PanesGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        }
        else if (_vm.IsLocalTabActive)
        {
            PanesGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            PanesGrid.ColumnDefinitions[1].Width = new GridLength(0);
        }
        else
        {
            PanesGrid.ColumnDefinitions[0].Width = new GridLength(0);
            PanesGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        }
    }

    private void SnapToConfiguredCorner(double logicalWidth, double logicalHeight)
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;

        var wa = screen.WorkingArea;
        double scale = screen.Scaling <= 0 ? 1.0 : screen.Scaling;
        int winW = (int)Math.Round(logicalWidth * scale);
        int winH = (int)Math.Round(logicalHeight * scale);
        int margin = (int)Math.Round(12 * scale);

        var (x, y) = WindowChromeNative.ComputeCornerPosition(
            wa.X, wa.Y, wa.Width, wa.Height,
            winW, winH, _vm.CornerAnchor, margin);

        Position = new PixelPoint(x, y);
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsLeftButtonPressed)
        {
            if (e.ClickCount == 2)
            {
                SnapToConfiguredCorner(Width, Height);
            }
            else if (e.Source is not Button)
            {
                BeginMoveDrag(e);
            }
        }
    }

    // --- Drag-In (External OS Files/Folders -> Peer Share Folder) ---
    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            HideHoverPreviewImmediate();
            _vm.IsDragOver = true;
            OuterShell.BorderBrush = new SolidColorBrush(Color.Parse("#CCD4AF37"));
            e.DragEffects = DragDropEffects.Copy;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        _vm.IsDragOver = false;
        OuterShell.BorderBrush = new SolidColorBrush(Color.Parse("#26FFFFFF"));
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        _vm.IsDragOver = false;
        OuterShell.BorderBrush = new SolidColorBrush(Color.Parse("#26FFFFFF"));

        var items = e.DataTransfer.TryGetFiles();
        if (items is null) return;

        var localPaths = items
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToList();

        if (localPaths.Count > 0)
        {
            await _vm.HandleExternalDropAsync(localPaths);
        }
    }

    private void LocalItem_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: FileItemViewModel item } &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            _vm.SelectItem(item, isRemote: false, ctrl, shift);
        }
    }

    // --- Drag-Out (Remote Peer File -> Desktop / Explorer via Native Win32 OLE IStream) ---
    private void RemoteItem_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: FileItemViewModel item } &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (ctrl || shift || !item.IsSelected)
            {
                _vm.SelectItem(item, isRemote: true, ctrl, shift);
            }
            _dragCandidate = item;
            _dragStartPoint = e.GetPosition(this);
            _isDraggingOut = false;
        }
    }

    private async void RemoteItem_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragCandidate is null || _isDraggingOut) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragCandidate = null;
            return;
        }

        Point current = e.GetPosition(this);
        double dx = current.X - _dragStartPoint.X;
        double dy = current.Y - _dragStartPoint.Y;
        if (dx * dx + dy * dy >= 36.0) // 6px drag threshold
        {
            HideHoverPreviewImmediate();
            var item = _dragCandidate;
            _dragCandidate = null;
            _isDraggingOut = true;
            try
            {
                await _vm.StartDragOutAsync(item);
            }
            finally
            {
                _isDraggingOut = false;
            }
        }
    }

    private void RemoteItem_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragCandidate = null;
        _isDraggingOut = false;
    }

    private async void RemoteItem_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: FileItemViewModel item })
        {
            await _vm.ActivateRemoteItemAsync(item);
        }
    }

    private async void LocalItem_DoubleTapped(object? sender, TappedEventArgs e)
    {
        HideHoverPreviewImmediate();
        if (sender is Control { DataContext: FileItemViewModel item })
        {
            await _vm.ActivateLocalItemAsync(item);
        }
    }

    // --- Floating External Hover Preview (No Click Required) ---
    private void LocalItem_PointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Control control && control.DataContext is FileItemViewModel item)
        {
            ScheduleHoverPreview(control, item, isRemote: false);
        }
    }

    private void RemoteItem_PointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Control control && control.DataContext is FileItemViewModel item)
        {
            ScheduleHoverPreview(control, item, isRemote: true);
        }
    }

    private void FileItem_PointerExited(object? sender, PointerEventArgs e)
    {
        _hoverCts?.Cancel();
        _hoverHideCts?.Cancel();
        _hoverHideCts = new CancellationTokenSource();
        var token = _hoverHideCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(120, token);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                    {
                        HideHoverPreviewImmediate();
                    }
                });
            }
            catch (TaskCanceledException) { }
        });
    }

    private void ScheduleHoverPreview(Control anchor, FileItemViewModel item, bool isRemote)
    {
        if (item.IsDir || !PortalViewModel.IsHoverPreviewMedia(item.Name) || _isDraggingOut || !_vm.IsNoOverlayOpen)
        {
            HideHoverPreviewImmediate();
            return;
        }

        _hoverHideCts?.Cancel();
        _hoverCts?.Cancel();
        _hoverCts = new CancellationTokenSource();
        var token = _hoverCts.Token;

        int rowScreenY;
        try
        {
            var pt = anchor.PointToScreen(new Point(0, anchor.Bounds.Height / 2.0));
            rowScreenY = pt.Y;
        }
        catch
        {
            rowScreenY = Position.Y + (int)(Height / 2);
        }

        string cacheKey = isRemote
            ? $"remote:{_vm.SelectedPeer?.EndpointId}:{item.RelPath}:{item.ModifiedUnixMs}"
            : $"local:{_vm.GetFullLocalPath(item)}:{item.ModifiedUnixMs}";

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(200, token);
                if (token.IsCancellationRequested) return;

                if (TryGetCachedPreview(cacheKey, out var cached))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested && _vm.IsNoOverlayOpen && !_isDraggingOut)
                        {
                            ShowFloatingBitmap(cached.Bitmap, item.Name, cached.Meta, isRemote, rowScreenY);
                        }
                    });
                    return;
                }

                if (!isRemote)
                {
                    await LoadLocalHoverPreviewAsync(item, cacheKey, rowScreenY, token);
                }
                else
                {
                    await LoadRemoteHoverPreviewAsync(item, cacheKey, rowScreenY, token);
                }
            }
            catch (TaskCanceledException) { }
            catch
            {
                // Hover preview failures should stay silent and unobtrusive.
            }
        });
    }

    private Task LoadLocalHoverPreviewAsync(FileItemViewModel item, string cacheKey, int rowScreenY, CancellationToken token)
    {
        string fullPath = _vm.GetFullLocalPath(item);
        if (!File.Exists(fullPath)) return Task.CompletedTask;

        if (PortalViewModel.IsImageMedia(item.Name))
        {
            byte[] bytes = File.ReadAllBytes(fullPath);
            if (token.IsCancellationRequested) return Task.CompletedTask;
            string ext = Path.GetExtension(item.Name).ToLowerInvariant();
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || !_vm.IsNoOverlayOpen || _isDraggingOut) return;
                try
                {
                    if (ext is ".gif" or ".webp")
                    {
                        var win = EnsureHoverPreviewWindow();
                        if (win.TryShowAnimatedImage(bytes, item.Name, item.SizeLabel, isRemote: false))
                        {
                            win.PositionNearPortal(this, rowScreenY);
                            if (!win.IsVisible) win.Show();
                            return;
                        }
                    }
                    using var ms = new MemoryStream(bytes);
                    var bmp = new Bitmap(ms);
                    string meta = $"{bmp.PixelSize.Width} × {bmp.PixelSize.Height}  •  {item.SizeLabel}";
                    PutCachedPreview(cacheKey, bmp, meta);
                    ShowFloatingBitmap(bmp, item.Name, meta, isRemote: false, rowScreenY);
                }
                catch { }
            });
        }
        else if (PortalViewModel.IsVideoMedia(item.Name))
        {
            var thumb = ShellThumbnailNative.TryGetThumbnailBgra(fullPath, 320, 240);
            var mediaMeta = ShellThumbnailNative.TryGetMediaMetadata(fullPath)?.FormatSummary();
            if (token.IsCancellationRequested) return Task.CompletedTask;
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || !_vm.IsNoOverlayOpen || _isDraggingOut) return;
                string meta = !string.IsNullOrWhiteSpace(mediaMeta)
                    ? $"{mediaMeta}  •  {item.SizeLabel}"
                    : $"{item.Glyph}  •  {item.SizeLabel}";
                if (thumb is { Width: > 0, Height: > 0 } t)
                {
                    try
                    {
                        var wb = BgraBitmapHelper.CreateWriteableBitmap(t.Width, t.Height, t.BgraPixels);
                        PutCachedPreview(cacheKey, wb, meta);
                        ShowFloatingBitmap(wb, item.Name, meta, isRemote: false, rowScreenY);
                        return;
                    }
                    catch { }
                }
                ShowFloatingMediaCard(item.Glyph, item.Name, meta, "Double-click to preview or open", isRemote: false, rowScreenY);
            });
        }
        else if (PortalViewModel.IsAudioMedia(item.Name))
        {
            var mediaMeta = ShellThumbnailNative.TryGetMediaMetadata(fullPath)?.FormatSummary();
            var thumb = ShellThumbnailNative.TryGetThumbnailBgra(fullPath, 240, 240, thumbnailOnly: true);
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || !_vm.IsNoOverlayOpen || _isDraggingOut) return;
                string meta = !string.IsNullOrWhiteSpace(mediaMeta)
                    ? $"{mediaMeta}  •  {item.SizeLabel}"
                    : $"Audio  •  {item.SizeLabel}";
                if (thumb is { Width: > 0, Height: > 0 } t)
                {
                    try
                    {
                        var wb = BgraBitmapHelper.CreateWriteableBitmap(t.Width, t.Height, t.BgraPixels);
                        PutCachedPreview(cacheKey, wb, meta);
                        ShowFloatingBitmap(wb, item.Name, meta, isRemote: false, rowScreenY);
                        return;
                    }
                    catch { }
                }
                ShowFloatingMediaCard("AUD", item.Name, meta, "Double-click or Open to play", isRemote: false, rowScreenY);
            });
        }
        return Task.CompletedTask;
    }

    private async Task LoadRemoteHoverPreviewAsync(FileItemViewModel item, string cacheKey, int rowScreenY, CancellationToken token)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!token.IsCancellationRequested && _vm.IsNoOverlayOpen && !_isDraggingOut)
            {
                var win = EnsureHoverPreviewWindow();
                win.ShowLoading(item.Name, item.SizeLabel, isRemote: true);
                win.PositionNearPortal(this, rowScreenY);
                if (!win.IsVisible) win.Show();
            }
        });

        try
        {
            var result = await _vm.GetRemoteHoverThumbnailAsync(item, token);
            if (token.IsCancellationRequested) return;
            if (result is { } res)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested || !_vm.IsNoOverlayOpen || _isDraggingOut)
                    {
                        res.Bitmap.Dispose();
                        return;
                    }
                    PutCachedPreview(cacheKey, res.Bitmap, res.Meta);
                    ShowFloatingBitmap(res.Bitmap, item.Name, res.Meta, isRemote: true, rowScreenY);
                });
                return;
            }
        }
        catch { }

        string subtitle = PortalViewModel.IsVideoMedia(item.Name)
            ? "Drag out or click ↓ to save & play"
            : PortalViewModel.IsAudioMedia(item.Name)
                ? "Drag out or click ↓ to listen"
                : "Click ↓ or drag out to view full file";
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested || !_vm.IsNoOverlayOpen || _isDraggingOut) return;
            ShowFloatingMediaCard(item.Glyph, item.Name, $"{item.Glyph}  •  {item.SizeLabel}", subtitle, isRemote: true, rowScreenY);
        });
    }

    private HoverPreviewWindow EnsureHoverPreviewWindow()
    {
        _hoverPreview ??= new HoverPreviewWindow();
        return _hoverPreview;
    }

    private void ShowFloatingBitmap(Bitmap bitmap, string fileName, string meta, bool isRemote, int rowScreenY)
    {
        var win = EnsureHoverPreviewWindow();
        win.ShowBitmap(bitmap, fileName, meta, isRemote);
        win.PositionNearPortal(this, rowScreenY);
        if (!win.IsVisible) win.Show();
    }

    private void ShowFloatingMediaCard(string glyph, string fileName, string meta, string subtitle, bool isRemote, int rowScreenY)
    {
        var win = EnsureHoverPreviewWindow();
        win.ShowMediaCard(glyph, fileName, meta, subtitle, isRemote);
        win.PositionNearPortal(this, rowScreenY);
        if (!win.IsVisible) win.Show();
    }

    private void HideHoverPreviewImmediate()
    {
        _hoverCts?.Cancel();
        _hoverHideCts?.Cancel();
        if (_hoverPreview is { IsVisible: true } win)
        {
            win.ClearImageReference();
            win.Hide();
        }
    }

    private void DisposeHoverPreview()
    {
        HideHoverPreviewImmediate();
        if (_hoverPreview is not null)
        {
            _hoverPreview.Close();
            _hoverPreview = null;
        }
        lock (_previewCache)
        {
            foreach (var entry in _previewCache.Values)
            {
                entry.Bitmap.Dispose();
            }
            _previewCache.Clear();
            _previewLru.Clear();
        }
    }

    private bool TryGetCachedPreview(string key, out (Bitmap Bitmap, string Meta) value)
    {
        lock (_previewCache)
        {
            if (_previewCache.TryGetValue(key, out value))
            {
                _previewLru.Remove(key);
                _previewLru.AddLast(key);
                return true;
            }
        }
        value = default;
        return false;
    }

    private void PutCachedPreview(string key, Bitmap bitmap, string meta)
    {
        Bitmap? evicted = null;
        lock (_previewCache)
        {
            if (_previewCache.TryGetValue(key, out var old))
            {
                evicted = old.Bitmap;
                _previewLru.Remove(key);
            }
            _previewCache[key] = (bitmap, meta);
            _previewLru.AddLast(key);

            while (_previewLru.Count > MaxPreviewCacheEntries)
            {
                string oldestKey = _previewLru.First!.Value;
                _previewLru.RemoveFirst();
                if (_previewCache.Remove(oldestKey, out var removed))
                {
                    evicted ??= removed.Bitmap;
                }
            }
        }
        if (evicted is not null && !ReferenceEquals(evicted, bitmap))
        {
            _hoverPreview?.ClearImageReference();
            evicted.Dispose();
        }
    }
}
