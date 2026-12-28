using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using Teleport.CoreBridge;
using Teleport.CoreBridge.Models;
using Teleport.Native;
using Xunit;

namespace Teleport.Tests;

public class NativeIntegrationTests
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [Fact]
    public void CornerPosition_ExpandsInwardFromBottomRight()
    {
        var (xCompact, yCompact) = WindowChromeNative.ComputeCornerPosition(0, 0, 1920, 1040, 380, 500, "bottom_right", 12);
        var (xSplit, ySplit) = WindowChromeNative.ComputeCornerPosition(0, 0, 1920, 1040, 760, 500, "bottom_right", 12);

        // Right and bottom edges remain strictly anchored in place; Split View expands leftward!
        Assert.Equal(xCompact + 380, xSplit + 760);
        Assert.Equal(yCompact, ySplit);
        Assert.Equal(1920 - 12, xSplit + 760);
        Assert.Equal(1040 - 12, ySplit + 500);
    }

    [Fact]
    public void HoverPreviewPosition_FloatsOutsidePortalAndClamps()
    {
        // Portal at bottom-left -> preview floats cleanly to the RIGHT of the portal
        var (rx, ry) = WindowChromeNative.ComputeHoverPreviewPosition(
            0, 0, 1920, 1040,
            portalX: 12, portalY: 528, portalW: 380,
            rowScreenY: 600, previewW: 304, previewH: 250, gapPx: 10);
        Assert.Equal(12 + 380 + 10, rx);
        Assert.True(ry >= 0 && ry + 250 <= 1040);

        // Portal at bottom-right -> preview floats cleanly to the LEFT of the portal
        var (lx, ly) = WindowChromeNative.ComputeHoverPreviewPosition(
            0, 0, 1920, 1040,
            portalX: 1528, portalY: 528, portalW: 380,
            rowScreenY: 1020, previewW: 304, previewH: 250, gapPx: 10);
        Assert.Equal(1528 - 304 - 10, lx);
        Assert.Equal(1040 - 250, ly); // clamped inside bottom of working area
    }

    [Fact]
    public void ShellThumbnailNative_HandlesMissingFileGracefully()
    {
        var result = ShellThumbnailNative.TryGetThumbnailBgra(
            Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N") + ".mp4"));
        Assert.Null(result);
    }

    [Fact]
    public void HotkeyParser_ParsesCommonCombos()
    {
        Assert.True(GlobalHotkeyService.TryParseHotkey("Ctrl+Shift+T", out uint mods, out uint vk));
        Assert.NotEqual(0u, mods);
        Assert.Equal((uint)'T', vk);

        Assert.True(GlobalHotkeyService.TryParseHotkey("Alt+F8", out uint fMods, out uint fVk));
        Assert.NotEqual(0u, fMods);
        Assert.Equal(0x77u, fVk);

        Assert.False(GlobalHotkeyService.TryParseHotkey("T", out _, out _));
        Assert.False(GlobalHotkeyService.TryParseHotkey("Ctrl+InvalidKey", out _, out _));
    }

    [Fact]
    public void TrayIconBitmapGenerator_ProducesValidIcoStreams()
    {
        foreach (TrayIconState state in Enum.GetValues<TrayIconState>())
        {
            using var ms = TrayIconBitmapGenerator.GenerateIcoStream(state);
            byte[] bytes = ms.ToArray();
            Assert.True(bytes.Length > 1000, $"Expected valid ICO payload for {state}");
            Assert.Equal(0, bytes[0]);
            Assert.Equal(0, bytes[1]);
            Assert.Equal(1, bytes[2]); // ICO type = 1
            Assert.Equal(0, bytes[3]);
            Assert.Equal(1, bytes[4]); // 1 image entry
        }
    }

    [Fact]
    public async Task OleVirtualFileDragOut_StreamsRemoteFileOverIStream()
    {
        string root = Path.Combine(Path.GetTempPath(), "teleport-ole-test-" + Guid.NewGuid().ToString("N"));
        string dataA = Path.Combine(root, "dataA");
        string shareA = Path.Combine(root, "shareA");
        string dataB = Path.Combine(root, "dataB");
        string shareB = Path.Combine(root, "shareB");
        Directory.CreateDirectory(shareA);
        Directory.CreateDirectory(shareB);

        try
        {
            using var clientA = new TeleportClient(new EngineConfig(
                dataA, shareA, "Alice", UseDpapi: false, LocalOnly: true, EnableMdns: false));
            using var clientB = new TeleportClient(new EngineConfig(
                dataB, shareB, "Bob", UseDpapi: false, LocalOnly: true, EnableMdns: false));

            var invite = await clientB.CreateInviteTicketAsync();
            var pair = await clientA.PairWithTicketAsync(invite.Ticket, TeleportPermissions.FullPortal, FolderMapping.SharedRoot());
            Assert.True(pair.Accepted);

            var bobAliceDir = Path.Combine(shareB, "Alice");
            Directory.CreateDirectory(bobAliceDir);
            byte[] payload = new byte[512 * 1024];
            RandomNumberGenerator.Fill(payload);
            byte[] expectedSha = SHA256.HashData(payload);
            await File.WriteAllBytesAsync(Path.Combine(bobAliceDir, "drag_me.bin"), payload);

            bool streamOpened = false;
            var dataObj = new VirtualFileDataObject([
                new VirtualFileDescriptor(
                    "drag_me.bin",
                    payload.Length,
                    DateTimeOffset.UtcNow,
                    () =>
                    {
                        streamOpened = true;
                        return clientA.OpenPullStream(pair.EndpointId, "drag_me.bin");
                    })
            ]);

            // 1. Verify CFSTR_FILEDESCRIPTORW HGLOBAL layout
            var descFmt = new FORMATETC
            {
                cfFormat = dataObj.FileDescriptorFormatId,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL
            };
            Assert.Equal(0, dataObj.QueryGetData(ref descFmt));
            dataObj.GetData(ref descFmt, out var descMed);
            Assert.Equal(TYMED.TYMED_HGLOBAL, descMed.tymed);
            try
            {
                IntPtr ptr = GlobalLock(descMed.unionmember);
                try
                {
                    int count = Marshal.ReadInt32(ptr, 0);
                    Assert.Equal(1, count);
                    uint sizeHigh = unchecked((uint)Marshal.ReadInt32(ptr, 4 + 60));
                    uint sizeLow = unchecked((uint)Marshal.ReadInt32(ptr, 4 + 64));
                    ulong total = ((ulong)sizeHigh << 32) | sizeLow;
                    Assert.Equal((ulong)payload.Length, total);

                    byte[] nameBuf = new byte[260 * 2];
                    Marshal.Copy(IntPtr.Add(ptr, 4 + 72), nameBuf, 0, nameBuf.Length);
                    string fileName = Encoding.Unicode.GetString(nameBuf).Split('\0')[0];
                    Assert.Equal("drag_me.bin", fileName);
                }
                finally
                {
                    GlobalUnlock(descMed.unionmember);
                }
            }
            finally
            {
                GlobalFree(descMed.unionmember);
            }

            // Stream must still be unopened after inspecting descriptor!
            Assert.False(streamOpened);

            // 2. Verify CFSTR_FILECONTENTS COM IStream lazy pull
            var contentFmt = new FORMATETC
            {
                cfFormat = dataObj.FileContentsFormatId,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = 0,
                tymed = TYMED.TYMED_ISTREAM
            };
            Assert.Equal(0, dataObj.QueryGetData(ref contentFmt));
            dataObj.GetData(ref contentFmt, out var contentMed);
            Assert.Equal(TYMED.TYMED_ISTREAM, contentMed.tymed);

            var comStream = (IStream)Marshal.GetObjectForIUnknown(contentMed.unionmember);
            try
            {
                comStream.Stat(out var stat, 0);
                Assert.Equal(payload.Length, stat.cbSize);
                Assert.False(streamOpened); // Even Stat() must not trigger network download!

                using var ms = new MemoryStream();
                byte[] chunk = new byte[64 * 1024];
                IntPtr pcbRead = Marshal.AllocHGlobal(4);
                try
                {
                    while (true)
                    {
                        comStream.Read(chunk, chunk.Length, pcbRead);
                        int read = Marshal.ReadInt32(pcbRead);
                        if (read == 0) break;
                        ms.Write(chunk, 0, read);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pcbRead);
                }

                Assert.True(streamOpened);
                Assert.Equal(expectedSha, SHA256.HashData(ms.ToArray()));
            }
            finally
            {
                Marshal.Release(contentMed.unionmember);
                if (comStream is IDisposable d) d.Dispose();
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }
}
