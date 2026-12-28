using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Teleport.Native;

/// <summary>
/// Describes a remote virtual file that Windows Explorer or any drop target can receive
/// directly over an OLE COM IStream without pre-downloading to disk before dragging begins.
/// </summary>
public sealed record VirtualFileDescriptor(
    string FileName,
    long FileSize,
    DateTimeOffset LastWriteTime,
    Func<Stream> OpenStream,
    bool IsDirectory = false);

[ComImport]
[Guid("00000121-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDropSource
{
    [PreserveSig]
    int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool fEscapePressed, uint grfKeyState);

    [PreserveSig]
    int GiveFeedback(uint dwEffect);
}

[ComImport]
[Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDataObjectAsyncCapability
{
    [PreserveSig]
    int SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool fDoOpAsync);

    [PreserveSig]
    int GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool pfIsOpAsync);

    [PreserveSig]
    int StartOperation(IBindCtx? pbcReserved);

    [PreserveSig]
    int InOperation([MarshalAs(UnmanagedType.Bool)] out bool pfInAsyncOp);

    [PreserveSig]
    int EndOperation(int hResult, IBindCtx? pbcReserved, uint dwEffects);
}

/// <summary>
/// Native Win32 OLE Drag-Out entry point using `CFSTR_FILEDESCRIPTORW` + `CFSTR_FILECONTENTS` (IStream)
/// and `IDataObjectAsyncCapability` so remote files stream lazily when dropped onto Desktop/Explorer.
/// </summary>
public static class OleVirtualFileDragOut
{
    public const uint DROPEFFECT_NONE = 0;
    public const uint DROPEFFECT_COPY = 1;

    private const int DRAGDROP_S_DROP = 0x00040100;
    private const int DRAGDROP_S_CANCEL = 0x00040101;
    private const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;
    private const uint MK_LBUTTON = 0x0001;

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(IntPtr pvReserved);

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop(
        System.Runtime.InteropServices.ComTypes.IDataObject pDataObj,
        IDropSource pDropSource,
        uint dwOKEffects,
        out uint pdwEffect);

    public static uint DoDragDrop(IReadOnlyList<VirtualFileDescriptor> files)
    {
        if (files.Count == 0) return DROPEFFECT_NONE;

        _ = OleInitialize(IntPtr.Zero);
        var dataObject = new VirtualFileDataObject(files);
        var dropSource = new OleDropSource();

        _ = DoDragDrop(dataObject, dropSource, DROPEFFECT_COPY, out uint effect);
        return effect;
    }

    private sealed class OleDropSource : IDropSource
    {
        public int QueryContinueDrag(bool fEscapePressed, uint grfKeyState)
        {
            if (fEscapePressed) return DRAGDROP_S_CANCEL;
            if ((grfKeyState & MK_LBUTTON) == 0) return DRAGDROP_S_DROP;
            return 0; // S_OK
        }

        public int GiveFeedback(uint dwEffect) => DRAGDROP_S_USEDEFAULTCURSORS;
    }
}

/// <summary>
/// COM `IDataObject` advertising `FileGroupDescriptorW` (HGLOBAL) and `FileContents` (lazy IStream).
/// </summary>
public sealed class VirtualFileDataObject : System.Runtime.InteropServices.ComTypes.IDataObject, IDataObjectAsyncCapability
{
    public const string CFSTR_FILEDESCRIPTORW = "FileGroupDescriptorW";
    public const string CFSTR_FILECONTENTS = "FileContents";
    public const string CFSTR_PERFORMEDDROPEFFECT = "Performed DropEffect";

    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;

    private const uint FD_ATTRIBUTES = 0x00000004;
    private const uint FD_WRITESTIME = 0x00000020;
    private const uint FD_FILESIZE = 0x00000040;
    private const uint FD_PROGRESSUI = 0x00004000;
    private const uint FD_UNICODE = 0x80000000;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

    private const int S_OK = 0;
    private const int DV_E_FORMATETC = unchecked((int)0x80040064);
    private const int DV_E_LINDEX = unchecked((int)0x80040068);
    private const int E_NOTIMPL = unchecked((int)0x80004001);

    private readonly IReadOnlyList<VirtualFileDescriptor> _files;
    private readonly short _cfFileDescriptorW;
    private readonly short _cfFileContents;
    private readonly short _cfPerformedDropEffect;
    private bool _isAsyncMode = true;
    private bool _inAsyncOp;
    private uint _performedDropEffect;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    public VirtualFileDataObject(IReadOnlyList<VirtualFileDescriptor> files)
    {
        _files = files;
        _cfFileDescriptorW = unchecked((short)RegisterClipboardFormatW(CFSTR_FILEDESCRIPTORW));
        _cfFileContents = unchecked((short)RegisterClipboardFormatW(CFSTR_FILECONTENTS));
        _cfPerformedDropEffect = unchecked((short)RegisterClipboardFormatW(CFSTR_PERFORMEDDROPEFFECT));
    }

    public short FileDescriptorFormatId => _cfFileDescriptorW;
    public short FileContentsFormatId => _cfFileContents;

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;

        if (format.cfFormat == _cfFileDescriptorW && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
        {
            medium = new STGMEDIUM
            {
                tymed = TYMED.TYMED_HGLOBAL,
                unionmember = BuildFileGroupDescriptorHGlobal(_files),
                pUnkForRelease = null
            };
            return;
        }

        if (format.cfFormat == _cfFileContents && (format.tymed & TYMED.TYMED_ISTREAM) != 0)
        {
            int index = format.lindex < 0 ? 0 : format.lindex;
            if (index >= _files.Count)
            {
                Marshal.ThrowExceptionForHR(DV_E_LINDEX);
            }
            var item = _files[index];
            var comStream = item.IsDirectory
                ? new LazyManagedComStream(item.FileName, 0, () => Stream.Null)
                : new LazyManagedComStream(item.FileName, item.FileSize, item.OpenStream);
            IntPtr pStream = Marshal.GetComInterfaceForObject(comStream, typeof(IStream));
            medium = new STGMEDIUM
            {
                tymed = TYMED.TYMED_ISTREAM,
                unionmember = pStream,
                pUnkForRelease = null
            };
            return;
        }

        if (format.cfFormat == _cfPerformedDropEffect && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
        {
            IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, 4);
            IntPtr ptr = GlobalLock(hMem);
            try { Marshal.WriteInt32(ptr, unchecked((int)_performedDropEffect)); }
            finally { GlobalUnlock(hMem); }

            medium = new STGMEDIUM
            {
                tymed = TYMED.TYMED_HGLOBAL,
                unionmember = hMem,
                pUnkForRelease = null
            };
            return;
        }

        Marshal.ThrowExceptionForHR(DV_E_FORMATETC);
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) =>
        Marshal.ThrowExceptionForHR(E_NOTIMPL);

    public int QueryGetData(ref FORMATETC format)
    {
        if (format.cfFormat == _cfFileDescriptorW && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
            return S_OK;
        if (format.cfFormat == _cfFileContents && (format.tymed & TYMED.TYMED_ISTREAM) != 0)
            return (format.lindex < 0 || format.lindex < _files.Count) ? S_OK : DV_E_LINDEX;
        if (format.cfFormat == _cfPerformedDropEffect && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
            return S_OK;
        return DV_E_FORMATETC;
    }

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        formatOut.ptd = IntPtr.Zero;
        return 0x00040130; // DATA_S_SAMEFORMATETC
    }

    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release)
    {
        if (formatIn.cfFormat == _cfPerformedDropEffect && medium.tymed == TYMED.TYMED_HGLOBAL && medium.unionmember != IntPtr.Zero)
        {
            IntPtr ptr = GlobalLock(medium.unionmember);
            try { _performedDropEffect = unchecked((uint)Marshal.ReadInt32(ptr)); }
            finally { GlobalUnlock(medium.unionmember); }
        }
        if (release && medium.unionmember != IntPtr.Zero && medium.tymed == TYMED.TYMED_HGLOBAL)
        {
            GlobalFree(medium.unionmember);
        }
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction == DATADIR.DATADIR_GET)
        {
            var formats = new List<FORMATETC>
            {
                new()
                {
                    cfFormat = _cfFileDescriptorW,
                    dwAspect = DVASPECT.DVASPECT_CONTENT,
                    lindex = -1,
                    tymed = TYMED.TYMED_HGLOBAL
                }
            };
            for (int i = 0; i < _files.Count; i++)
            {
                formats.Add(new FORMATETC
                {
                    cfFormat = _cfFileContents,
                    dwAspect = DVASPECT.DVASPECT_CONTENT,
                    lindex = i,
                    tymed = TYMED.TYMED_ISTREAM
                });
            }
            return new EnumFormatEtcImpl(formats.ToArray());
        }
        Marshal.ThrowExceptionForHR(E_NOTIMPL);
        return null!;
    }

    public int DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection)
    {
        connection = 0;
        return unchecked((int)0x80040003); // OLE_E_ADVISENOTSUPPORTED
    }

    public void DUnadvise(int connection) => Marshal.ThrowExceptionForHR(unchecked((int)0x80040003));
    public int EnumDAdvise(out IEnumSTATDATA? enumAdvise) { enumAdvise = null; return unchecked((int)0x80040003); }

    // IDataObjectAsyncCapability
    public int SetAsyncMode(bool fDoOpAsync) { _isAsyncMode = fDoOpAsync; return S_OK; }
    public int GetAsyncMode(out bool pfIsOpAsync) { pfIsOpAsync = _isAsyncMode; return S_OK; }
    public int StartOperation(IBindCtx? pbcReserved) { _inAsyncOp = true; return S_OK; }
    public int InOperation(out bool pfInAsyncOp) { pfInAsyncOp = _inAsyncOp; return S_OK; }
    public int EndOperation(int hResult, IBindCtx? pbcReserved, uint dwEffects)
    {
        _inAsyncOp = false;
        _performedDropEffect = dwEffects;
        return S_OK;
    }

    /// <summary>
    /// Builds a packed FILEGROUPDESCRIPTORW HGLOBAL block:
    /// 4-byte `cItems` followed by `cItems` * 592-byte `FILEDESCRIPTORW` entries.
    /// </summary>
    private static IntPtr BuildFileGroupDescriptorHGlobal(IReadOnlyList<VirtualFileDescriptor> files)
    {
        const int FileDescriptorSize = 592;
        int totalSize = 4 + files.Count * FileDescriptorSize;
        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (nuint)totalSize);
        if (hGlobal == IntPtr.Zero) throw new OutOfMemoryException("GlobalAlloc failed for FILEGROUPDESCRIPTORW.");

        IntPtr basePtr = GlobalLock(hGlobal);
        try
        {
            Marshal.WriteInt32(basePtr, 0, files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                var f = files[i];
                int entryOffset = 4 + i * FileDescriptorSize;

                // dwFlags (offset 0, uint32)
                uint flags = f.IsDirectory
                    ? (FD_ATTRIBUTES | FD_WRITESTIME | FD_UNICODE)
                    : (FD_ATTRIBUTES | FD_FILESIZE | FD_WRITESTIME | FD_PROGRESSUI | FD_UNICODE);
                Marshal.WriteInt32(basePtr, entryOffset + 0, unchecked((int)flags));

                // dwFileAttributes (offset 36, uint32)
                uint attrs = f.IsDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
                Marshal.WriteInt32(basePtr, entryOffset + 36, unchecked((int)attrs));

                // ftLastWriteTime (offset 52, FILETIME = int64)
                long fileTime = f.LastWriteTime.ToFileTime();
                Marshal.WriteInt64(basePtr, entryOffset + 52, fileTime);

                // nFileSizeHigh (offset 60, uint32), nFileSizeLow (offset 64, uint32)
                ulong size = f.IsDirectory ? 0UL : (ulong)Math.Max(0, f.FileSize);
                Marshal.WriteInt32(basePtr, entryOffset + 60, unchecked((int)(size >> 32)));
                Marshal.WriteInt32(basePtr, entryOffset + 64, unchecked((int)(size & 0xFFFFFFFF)));

                // cFileName (offset 72, WCHAR[260]) — preserve nested relative paths for folder drag-out
                string safeName = SanitizeRelativeDescriptorPath(f.FileName);
                if (safeName.Length > 259) safeName = safeName[..259];
                byte[] nameBytes = Encoding.Unicode.GetBytes(safeName + '\0');
                Marshal.Copy(nameBytes, 0, IntPtr.Add(basePtr, entryOffset + 72), nameBytes.Length);
            }
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        return hGlobal;
    }

    private static string SanitizeRelativeDescriptorPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "file";
        var segments = raw.Replace('/', '\\')
            .Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s != "." && s != ".." && !s.Contains(':'))
            .ToArray();
        return segments.Length == 0 ? "file" : string.Join('\\', segments);
    }

    private sealed class EnumFormatEtcImpl : IEnumFORMATETC
    {
        private readonly FORMATETC[] _formats;
        private int _index;

        public EnumFormatEtcImpl(FORMATETC[] formats, int index = 0)
        {
            _formats = formats;
            _index = index;
        }

        public int Next(int celt, FORMATETC[] rgelt, int[] pceltFetched)
        {
            int fetched = 0;
            while (fetched < celt && _index < _formats.Length)
            {
                rgelt[fetched++] = _formats[_index++];
            }
            if (pceltFetched != null && pceltFetched.Length > 0)
            {
                pceltFetched[0] = fetched;
            }
            return fetched == celt ? 0 : 1; // S_OK : S_FALSE
        }

        public int Skip(int celt)
        {
            _index = Math.Min(_index + celt, _formats.Length);
            return _index < _formats.Length ? 0 : 1;
        }

        public int Reset() { _index = 0; return 0; }
        public void Clone(out IEnumFORMATETC newEnum) => newEnum = new EnumFormatEtcImpl(_formats, _index);
    }

    /// <summary>
    /// Lazy COM `IStream` that defers calling `openStream()` until the first `Read`,
    /// preventing hover probes from triggering premature network pulls.
    /// </summary>
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class LazyManagedComStream : IStream, IDisposable
    {
        private readonly string _name;
        private readonly long _size;
        private readonly Func<Stream> _openStream;
        private Stream? _inner;
        private long _position;
        private bool _disposed;

        public LazyManagedComStream(string name, long size, Func<Stream> openStream)
        {
            _name = name;
            _size = size;
            _openStream = openStream;
        }

        public void Read(byte[] pv, int cb, IntPtr pcbRead)
        {
            int totalRead = 0;
            if (!_disposed && cb > 0)
            {
                _inner ??= _openStream();
                while (totalRead < cb)
                {
                    int n = _inner.Read(pv, totalRead, cb - totalRead);
                    if (n <= 0) break;
                    totalRead += n;
                }
                _position += totalRead;
            }
            if (pcbRead != IntPtr.Zero)
            {
                Marshal.WriteInt32(pcbRead, totalRead);
            }
        }

        public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
        {
            // Support Explorer querying current position (SEEK_CUR, 0) or start (SEEK_SET, 0)
            if (plibNewPosition != IntPtr.Zero)
            {
                Marshal.WriteInt64(plibNewPosition, _position);
            }
        }

        public void Stat(out STATSTG pstatstg, int grfStatFlag)
        {
            pstatstg = new STATSTG
            {
                pwcsName = (grfStatFlag & 1) == 0 ? _name : string.Empty,
                type = 2, // STGTY_STREAM
                cbSize = _size
            };
        }

        public void Write(byte[] pv, int cb, IntPtr pcbWritten) => Marshal.ThrowExceptionForHR(E_NOTIMPL);
        public void SetSize(long libNewSize) => Marshal.ThrowExceptionForHR(E_NOTIMPL);
        public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten) => Marshal.ThrowExceptionForHR(E_NOTIMPL);
        public void Commit(int grfCommitFlags) { }
        public void Revert() { }
        public void LockRegion(long libOffset, long cb, int dwLockType) { }
        public void UnlockRegion(long libOffset, long cb, int dwLockType) { }
        public void Clone(out IStream ppstm) => throw new NotSupportedException();

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                _inner?.Dispose();
                _inner = null;
            }
        }
    }
}
