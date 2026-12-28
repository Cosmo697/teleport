using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Teleport.Native;

/// <summary>
/// Watches Windows power resume (`WM_POWERBROADCAST`) and network address changes
/// (`NetworkChange.NetworkAddressChanged`), debouncing bursts and raising `ReconnectRequested`.
/// Uses an invisible top-level window because `WM_POWERBROADCAST` is not sent to `HWND_MESSAGE`.
/// </summary>
public sealed class PowerAndNetworkWatcher : IDisposable
{
    private const uint WM_POWERBROADCAST = 0x0218;
    private const int PBT_APMRESUMESUSPEND = 0x0007;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_QUIT = 0x0012;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;

    public event Action? ReconnectRequested;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private IntPtr _hwnd;
    private WndProcDelegate? _wndProc;
    private CancellationTokenSource? _debounceCts;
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

    public PowerAndNetworkWatcher()
    {
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        _thread = new Thread(MessageLoop)
        {
            IsBackground = true,
            Name = "Teleport.PowerWatcher"
        };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => ScheduleReconnect();

    private void ScheduleReconnect()
    {
        if (_disposed) return;
        var prev = Interlocked.Exchange(ref _debounceCts, null);
        prev?.Cancel();
        prev?.Dispose();

        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _debounceCts, cts);
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000, token);
                if (!token.IsCancellationRequested && !_disposed)
                {
                    ReconnectRequested?.Invoke();
                }
            }
            catch (TaskCanceledException) { }
        });
    }

    private void MessageLoop()
    {
        try
        {
            string className = $"TeleportPower_{Guid.NewGuid():N}";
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
            _hwnd = CreateWindowExW(WS_EX_TOOLWINDOW, className, "", WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
        }
        catch { }
        finally
        {
            _ready.Set();
        }

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_POWERBROADCAST)
        {
            int code = wParam.ToInt32();
            if (code == PBT_APMRESUMESUSPEND || code == PBT_APMRESUMEAUTOMATIC)
            {
                ScheduleReconnect();
            }
        }
        else if (msg == WM_CLOSE)
        {
            DestroyWindow(hWnd);
            PostMessageW(IntPtr.Zero, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            var prev = Interlocked.Exchange(ref _debounceCts, null);
            prev?.Cancel();
            prev?.Dispose();
            if (_hwnd != IntPtr.Zero)
            {
                PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
            _ready.Dispose();
        }
    }
}
