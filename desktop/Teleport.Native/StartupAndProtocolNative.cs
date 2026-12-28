using System.IO.Pipes;
using System.Text;
using Microsoft.Win32;

namespace Teleport.Native;

/// <summary>
/// Manages Windows startup registry entry, `teleport://` URI protocol registration,
/// and single-instance named pipe forwarding (no admin elevation required).
/// </summary>
public static class StartupAndProtocolNative
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "Teleport";
    private const string ProtocolKeyPath = @"Software\Classes\teleport";

    public static void SetLaunchOnStartup(bool enabled, string exePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (key is null) return;
        if (enabled && !string.IsNullOrWhiteSpace(exePath))
        {
            key.SetValue(AppValueName, $"\"{exePath}\" --tray");
        }
        else
        {
            key.DeleteValue(AppValueName, throwOnMissingValue: false);
        }
    }

    public static bool IsLaunchOnStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(AppValueName) is string s && !string.IsNullOrWhiteSpace(s);
    }

    public static void RegisterUriProtocol(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        using var root = Registry.CurrentUser.CreateSubKey(ProtocolKeyPath);
        if (root is null) return;
        root.SetValue(null, "URL:Teleport Pair Protocol");
        root.SetValue("URL Protocol", string.Empty);

        using var icon = root.CreateSubKey("DefaultIcon");
        icon?.SetValue(null, $"\"{exePath}\",0");

        using var cmd = root.CreateSubKey(@"shell\open\command");
        cmd?.SetValue(null, $"\"{exePath}\" \"%1\"");
    }

    private const string FileContextMenuKey = @"Software\Classes\*\shell\TeleportSend";
    private const string DirContextMenuKey = @"Software\Classes\Directory\shell\TeleportSend";

    public static void SetExplorerContextMenu(bool enabled, string exePath)
    {
        if (enabled && !string.IsNullOrWhiteSpace(exePath))
        {
            RegisterShellEntry(FileContextMenuKey, exePath);
            RegisterShellEntry(DirContextMenuKey, exePath);
        }
        else
        {
            Registry.CurrentUser.DeleteSubKeyTree(FileContextMenuKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(DirContextMenuKey, throwOnMissingSubKey: false);
        }
    }

    public static bool IsExplorerContextMenuEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(FileContextMenuKey);
        return key is not null;
    }

    private static void RegisterShellEntry(string subKeyPath, string exePath)
    {
        using var root = Registry.CurrentUser.CreateSubKey(subKeyPath);
        if (root is null) return;
        root.SetValue(null, "Send with Teleport");
        root.SetValue("MUIVerb", "Send with Teleport");
        root.SetValue("Icon", $"\"{exePath}\",0");

        using var cmd = root.CreateSubKey("command");
        cmd?.SetValue(null, $"\"{exePath}\" --send \"%1\"");
    }
}

/// <summary>
/// Ensures a single Teleport tray instance per user (unless `--data-dir` override is passed for side-by-side testing).
/// Forwards `SHOW` or `URI:teleport://pair/...` commands from secondary launches to the primary instance.
/// </summary>
public sealed class SingleInstanceIpc : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _listenTask;
    private bool _disposed;

    public event Action<string>? MessageReceived;
    public bool IsPrimary { get; }

    public SingleInstanceIpc(string instanceScope = "default")
    {
        string user = Sanitize(Environment.UserName);
        string scope = Sanitize(instanceScope);
        string mutexName = $@"Local\Teleport_SingleInstance_{user}_{scope}";
        _pipeName = $"Teleport_IPC_{user}_{scope}";

        _mutex = new Mutex(true, mutexName, out bool createdNew);
        IsPrimary = createdNew;
        _listenTask = IsPrimary ? Task.Run(ListenLoopAsync) : Task.CompletedTask;
    }

    public static bool TryForwardToPrimary(string message, string instanceScope = "default")
    {
        string user = Sanitize(Environment.UserName);
        string scope = Sanitize(instanceScope);
        string pipeName = $"Teleport_IPC_{user}_{scope}";
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            client.Connect(1200);
            byte[] bytes = Encoding.UTF8.GetBytes(message);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task ListenLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(_cts.Token);
                using var ms = new MemoryStream();
                await server.CopyToAsync(ms, _cts.Token);
                string msg = Encoding.UTF8.GetString(ms.ToArray()).Trim();
                if (!string.IsNullOrEmpty(msg))
                {
                    MessageReceived?.Invoke(msg);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(250);
            }
        }
    }

    private static string Sanitize(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "default";
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _cts.Cancel();
            if (IsPrimary)
            {
                try { _mutex.ReleaseMutex(); } catch { }
            }
            _mutex.Dispose();
            _cts.Dispose();
        }
    }
}
