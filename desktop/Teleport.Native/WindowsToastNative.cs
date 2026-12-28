using System.Runtime.InteropServices;

namespace Teleport.Native;

/// <summary>
/// Lightweight Win32 native notification balloon/toast service backed by `Shell_NotifyIconW`
/// (`NIF_INFO`). Zero WinRT package identity required — works identically in portable & installed builds.
/// </summary>
public sealed class WindowsToastService : IDisposable
{
    private const uint WM_APP = 0x8000;
    private const uint WM_TOAST_CALLBACK = WM_APP + 0x42;
    private const uint NIN_BALLOONUSERCLICK = 0x0405;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_STATE = 0x00000008;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIS_HIDDEN = 0x00000001;
    private const uint NIIF_INFO = 0x00000001;
    private const uint NIIF_NOSOUND = 0x00000010;

    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private const int IDI_APPLICATION = 32512;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private IntPtr _hwnd;
    private uint _iconId = 9042;
    private WndProcDelegate? _wndProc;
    private Action? _pendingClick;
    private bool _iconAdded;
    private bool _disposed;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    private const uint WM_QUIT = 0x0012;
    private const uint WM_CLOSE = 0x0010;

    public WindowsToastService()
    {
        _thread = new Thread(MessageLoop)
        {
            IsBackground = true,
            Name = "Teleport.ToastService"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    private void MessageLoop()
    {
        try
        {
            string className = $"TeleportToast_{Guid.NewGuid():N}";
            IntPtr hInst = GetModuleHandleW(null);
            _wndProc = WndProc;
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _wndProc,
                hInstance = hInst,
                lpszClassName = className
            };
            RegisterClassExW(ref wc);

            _hwnd = CreateWindowExW(0, className, "TeleportToast", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, hInst, IntPtr.Zero);
            if (_hwnd != IntPtr.Zero)
            {
                var nid = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = _hwnd,
                    uID = _iconId,
                    uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_STATE,
                    uCallbackMessage = WM_TOAST_CALLBACK,
                    hIcon = LoadIconW(IntPtr.Zero, new IntPtr(IDI_APPLICATION)),
                    szTip = "Teleport",
                    dwState = NIS_HIDDEN,
                    dwStateMask = NIS_HIDDEN,
                    szInfo = "",
                    szInfoTitle = ""
                };
                _iconAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
            }
        }
        catch
        {
            // Toast support is best-effort.
        }
        finally
        {
            _ready.Set();
        }

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        if (_iconAdded && _hwnd != IntPtr.Zero)
        {
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = _iconId,
                szTip = "",
                szInfo = "",
                szInfoTitle = ""
            };
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            _iconAdded = false;
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TOAST_CALLBACK && ((ulong)lParam.ToInt64() & 0xFFFF) == NIN_BALLOONUSERCLICK)
        {
            var cb = Interlocked.Exchange(ref _pendingClick, null);
            try { cb?.Invoke(); } catch { }
            return IntPtr.Zero;
        }
        if (msg == WM_CLOSE)
        {
            DestroyWindow(hWnd);
            PostMessageW(IntPtr.Zero, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public void Show(string title, string message, Action? onClick = null)
    {
        if (_disposed || !_iconAdded || _hwnd == IntPtr.Zero) return;
        try
        {
            Interlocked.Exchange(ref _pendingClick, onClick);
            string safeTitle = title.Length > 63 ? title[..63] : title;
            string safeMsg = message.Length > 255 ? message[..255] : message;
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = _iconId,
                uFlags = NIF_INFO,
                szTip = "",
                szInfoTitle = safeTitle,
                szInfo = safeMsg,
                dwInfoFlags = NIIF_INFO | NIIF_NOSOUND
            };
            Shell_NotifyIconW(NIM_MODIFY, ref nid);
        }
        catch { }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (_hwnd != IntPtr.Zero)
            {
                PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
            _ready.Dispose();
        }
    }
}
