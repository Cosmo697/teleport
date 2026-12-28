namespace Teleport.CoreBridge;

/// <summary>
/// Read-only streaming view over a remote file pulled through teleport_core.dll.
/// Designed to plug directly into Win32 OLE IStream virtual file drag-out.
/// </summary>
public sealed class TeleportPullStream : Stream
{
    private IntPtr _streamHandle;
    private readonly long _length;
    private long _position;
    private bool _disposed;

    internal TeleportPullStream(IntPtr streamHandle, ulong totalSize)
    {
        _streamHandle = streamHandle;
        _length = (long)totalSize;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException("TeleportPullStream is forward-only.");
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count == 0) return 0;

        byte[] readBuf = offset == 0 ? buffer : new byte[count];
        nint n = NativeMethods.teleport_pull_read(_streamHandle, readBuf, (nuint)count, out IntPtr errPtr);
        if (n < 0)
        {
            string err = NativeMethods.TakeString(errPtr);
            throw new IOException($"Remote pull read failed: {err}");
        }

        int read = (int)n;
        if (offset != 0 && read > 0)
        {
            Buffer.BlockCopy(readBuf, 0, buffer, offset, read);
        }
        _position += read;
        return read;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            IntPtr h = Interlocked.Exchange(ref _streamHandle, IntPtr.Zero);
            if (h != IntPtr.Zero)
            {
                NativeMethods.teleport_pull_close(h);
            }
        }
        base.Dispose(disposing);
    }
}
