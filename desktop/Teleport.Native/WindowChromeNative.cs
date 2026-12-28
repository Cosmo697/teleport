using System.Runtime.InteropServices;

namespace Teleport.Native;

/// <summary>
/// Windows DWM visual chrome helpers (dark mode, rounded corners, Windows 11 Acrylic backdrop)
/// and DPI-aware corner anchoring math that expands Split View inward from the screen edge.
/// </summary>
public static class WindowChromeNative
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    /// <summary>
    /// Applies Windows 11 immersive dark mode, rounded corners, and Acrylic backdrop where supported.
    /// Safe to call on Windows 10 (unsupported attributes return non-zero HRESULT and are ignored).
    /// </summary>
    public static void ApplyPortalChrome(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;

        int darkMode = 1;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

        int cornerPref = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

        int backdrop = DWMSBT_TRANSIENTWINDOW;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
    }

    /// <summary>
    /// Configures a floating hover preview window so it never steals focus, never shows in
    /// Alt+Tab / taskbar, and lets mouse events pass straight through.
    /// </summary>
    public static void MakeFloatingPreviewWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        ApplyPortalChrome(hwnd);
        long exStyle = GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64();
        exStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
        SetWindowLongPtr64(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    public static void BringToFront(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        ShowWindow(hwnd, SW_SHOW);
        ShowWindow(hwnd, SW_RESTORE);
        SetForegroundWindow(hwnd);
    }

    /// <summary>
    /// Places a floating hover preview window outside the portal (whichever side has more
    /// horizontal space inside the monitor working area) vertically aligned near the hovered row.
    /// </summary>
    public static (int X, int Y) ComputeHoverPreviewPosition(
        int workLeft,
        int workTop,
        int workWidth,
        int workHeight,
        int portalX,
        int portalY,
        int portalW,
        int rowScreenY,
        int previewW,
        int previewH,
        int gapPx = 10)
    {
        int spaceRight = (workLeft + workWidth) - (portalX + portalW);
        int spaceLeft = portalX - workLeft;

        int x = spaceRight >= previewW + gapPx || spaceRight >= spaceLeft
            ? portalX + portalW + gapPx
            : portalX - previewW - gapPx;

        int y = rowScreenY - (previewH / 2);

        x = Math.Max(workLeft, Math.Min(x, workLeft + Math.Max(0, workWidth - previewW)));
        y = Math.Max(workTop, Math.Min(y, workTop + Math.Max(0, workHeight - previewH)));
        return (x, y);
    }

    /// <summary>
    /// Computes the top-left pixel coordinate for a window anchored to one of the four
    /// working-area corners. Expanding width for Split View keeps the anchored edge fixed
    /// so the window expands inward rather than clipping off-screen.
    /// </summary>
    public static (int X, int Y) ComputeCornerPosition(
        int workLeft,
        int workTop,
        int workWidth,
        int workHeight,
        int winWidthPx,
        int winHeightPx,
        string anchor,
        int marginPx = 14)
    {
        int x, y;
        switch ((anchor ?? "bottom_right").ToLowerInvariant())
        {
            case "top_left":
                x = workLeft + marginPx;
                y = workTop + marginPx;
                break;
            case "top_right":
                x = workLeft + workWidth - winWidthPx - marginPx;
                y = workTop + marginPx;
                break;
            case "bottom_left":
                x = workLeft + marginPx;
                y = workTop + workHeight - winHeightPx - marginPx;
                break;
            case "bottom_right":
            default:
                x = workLeft + workWidth - winWidthPx - marginPx;
                y = workTop + workHeight - winHeightPx - marginPx;
                break;
        }

        // Clamp inside the working area so huge windows never escape off-screen.
        x = Math.Max(workLeft, Math.Min(x, workLeft + Math.Max(0, workWidth - winWidthPx)));
        y = Math.Max(workTop, Math.Min(y, workTop + Math.Max(0, workHeight - winHeightPx)));
        return (x, y);
    }
}
