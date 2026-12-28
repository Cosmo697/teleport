using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using Teleport.CoreBridge;
using Teleport.Native;
using Xunit;

namespace Teleport.Tests;

public class V04FeaturesTests
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [Fact]
    public void VirtualFolderDescriptor_PreservesDirectoryFlagsAndNestedPaths()
    {
        var files = new[]
        {
            new VirtualFileDescriptor("MyFolder", 0, DateTimeOffset.UtcNow, () => Stream.Null, IsDirectory: true),
            new VirtualFileDescriptor("MyFolder/sub/hello.txt", 5, DateTimeOffset.UtcNow, () => new MemoryStream("hello"u8.ToArray()))
        };

        var dataObj = new VirtualFileDataObject(files);
        var fmt = new FORMATETC
        {
            cfFormat = dataObj.FileDescriptorFormatId,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED.TYMED_HGLOBAL
        };

        dataObj.GetData(ref fmt, out var medium);
        Assert.Equal(TYMED.TYMED_HGLOBAL, medium.tymed);
        Assert.NotEqual(IntPtr.Zero, medium.unionmember);

        try
        {
            IntPtr ptr = GlobalLock(medium.unionmember);
            try
            {
                int count = Marshal.ReadInt32(ptr, 0);
                Assert.Equal(2, count);

                // Item 0: directory attribute 0x10 at offset 4 + 36
                uint attrs0 = unchecked((uint)Marshal.ReadInt32(ptr, 4 + 36));
                Assert.Equal(0x10u, attrs0);
                string name0 = Marshal.PtrToStringUni(IntPtr.Add(ptr, 4 + 72)) ?? "";
                Assert.Equal("MyFolder", name0);

                // Item 1: nested relative path with backslashes
                const int item1 = 4 + 592;
                uint attrs1 = unchecked((uint)Marshal.ReadInt32(ptr, item1 + 36));
                Assert.Equal(0x80u, attrs1);
                string name1 = Marshal.PtrToStringUni(IntPtr.Add(ptr, item1 + 72)) ?? "";
                Assert.Equal(@"MyFolder\sub\hello.txt", name1);
            }
            finally
            {
                GlobalUnlock(medium.unionmember);
            }
        }
        finally
        {
            GlobalFree(medium.unionmember);
        }
    }

    [Fact]
    public void DirectoryService_NormalizeHandle_ValidatesCorrectly()
    {
        Assert.Equal("alice.pc", DirectoryService.NormalizeHandle("@Alice.PC"));
        Assert.Equal("bob_99", DirectoryService.NormalizeHandle("  bob_99 "));
        Assert.Null(DirectoryService.NormalizeHandle("a")); // too short
        Assert.Null(DirectoryService.NormalizeHandle("bad/handle"));
        Assert.Null(DirectoryService.NormalizeHandle(""));
    }

    [Fact]
    public async Task DirectoryService_RegisterAndLookup_RoundTripOverLoopback()
    {
        int port = 18787 + Random.Shared.Next(1, 5000);
        string prefix = $"http://127.0.0.1:{port}/";
        string storedTicket = "";

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        var serverTask = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                var ctx = await listener.GetContextAsync();
                if (ctx.Request.HttpMethod == "POST")
                {
                    using var doc = await JsonDocument.ParseAsync(ctx.Request.InputStream);
                    storedTicket = doc.RootElement.GetProperty("ticket").GetString() ?? "";
                    byte[] body = Encoding.UTF8.GetBytes("{\"registered\":true}");
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.OutputStream.Write(body, 0, body.Length);
                    ctx.Response.Close();
                }
                else
                {
                    byte[] body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { handle = "alice", ticket = storedTicket }));
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.OutputStream.Write(body, 0, body.Length);
                    ctx.Response.Close();
                }
            }
        });

        string fakeTicket = "teleport://pair/dGVzdA";
        await DirectoryService.RegisterHandleAsync(prefix, "@Alice", fakeTicket);
        string lookedUp = await DirectoryService.LookupHandleAsync(prefix, "@alice");
        Assert.Equal(fakeTicket, lookedUp);
        await serverTask;
    }

    [Fact]
    public void ShellThumbnailNative_TryGetMediaMetadata_HandlesNonMediaFileGracefully()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"tp-meta-{Guid.NewGuid():N}.txt");
        File.WriteAllText(temp, "plain text");
        try
        {
            var meta = ShellThumbnailNative.TryGetMediaMetadata(temp);
            Assert.Null(meta);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
