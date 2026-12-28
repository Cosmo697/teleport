using System.Runtime.InteropServices;

namespace Teleport.Native;

/// <summary>
/// Registers a system-wide Win32 hotkey on a dedicated message-only window thread,
/// so the hotkey works reliably even while Teleport is hidden in the system tray.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int WM_QUIT = 0x0012;
    private const int WM_USER_REGISTER = 0x0401;
    private const int HOTKEY_ID = 0x4C50;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly WndProcDelegate _wndProcDelegate;
    private IntPtr _hwnd;
    private uint _threadId;
    private uint _pendingMods;
    private uint _pendingVk;
    private bool _disposed;
    private readonly object _lock = new();

    public event Action? HotkeyPressed;
    public bool IsRegistered { get; private set; }

    public GlobalHotkeyService()
    {
        _wndProcDelegate = WndProc;
        _thread = new Thread(MessageLoop)
        {
            IsBackground = true,
            Name = "Teleport-Hotkey"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(3));
    }

    public bool Register(string? hotkeySpec)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return false;
        if (string.IsNullOrWhiteSpace(hotkeySpec))
        {
            Unregister();
            return true;
        }

        if (!TryParseHotkey(hotkeySpec, out uint mods, out uint vk))
        {
            return false;
        }

        lock (_lock)
        {
            _pendingMods = mods | MOD_NOREPEAT;
            _pendingVk = vk;
        }
        PostMessageW(_hwnd, WM_USER_REGISTER, new IntPtr(1), IntPtr.Zero);
        return true;
    }

    public void Unregister()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        PostMessageW(_hwnd, WM_USER_REGISTER, IntPtr.Zero, IntPtr.Zero);
    }

    private void MessageLoop()
    {
        _threadId = GetCurrentThreadId();
        string className = "TeleportHotkeyWindow_" + Guid.NewGuid().ToString("N");
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = GetModuleHandleW(null),
            lpszClassName = className
        };

        RegisterClassExW(ref wc);
        _hwnd = CreateWindowExW(0, className, "TeleportHotkey", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        _ready.Set();

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        if (_hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, HOTKEY_ID);
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        IsRegistered = false;
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            HotkeyPressed?.Invoke();
            return IntPtr.Zero;
        }
        if (msg == WM_USER_REGISTER)
        {
            UnregisterHotKey(hWnd, HOTKEY_ID);
            IsRegistered = false;
            if (wParam != IntPtr.Zero)
            {
                uint mods, vk;
                lock (_lock)
                {
                    mods = _pendingMods;
                    vk = _pendingVk;
                }
                IsRegistered = RegisterHotKey(hWnd, HOTKEY_ID, mods, vk);
            }
            return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public static bool TryParseHotkey(string spec, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(spec)) return false;

        var parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in parts)
        {
            string token = raw.ToUpperInvariant();
            switch (token)
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= MOD_CONTROL;
                    break;
                case "SHIFT":
                    modifiers |= MOD_SHIFT;
                    break;
                case "ALT":
                    modifiers |= MOD_ALT;
                    break;
                case "WIN":
                case "META":
                case "SUPER":
                    modifiers |= MOD_WIN;
                    break;
                default:
                    if (token.Length == 1 && token[0] is >= 'A' and <= 'Z')
                    {
                        vk = token[0];
                    }
                    else if (token.Length == 1 && token[0] is >= '0' and <= '9')
                    {
                        vk = token[0];
                    }
                    else if (token.StartsWith('F') && int.TryParse(token.AsSpan(1), out int fNum) && fNum is >= 1 and <= 12)
                    {
                        vk = (uint)(0x70 + (fNum - 1));
                    }
                    else if (token == "SPACE")
                    {
                        vk = 0x20;
                    }
                    else
                    {
                        return false;
                    }
                    break;
            }
        }
        return vk != 0 && modifiers != 0;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (_threadId != 0)
            {
                PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
            _ready.Dispose();
        }
    }
}
