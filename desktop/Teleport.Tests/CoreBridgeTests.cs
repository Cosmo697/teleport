using System.Security.Cryptography;
using Teleport.CoreBridge;
using Teleport.CoreBridge.Models;
using Xunit;

namespace Teleport.Tests;

public class CoreBridgeTests
{
    [Fact]
    public void CoreVersion_ReturnsSemver()
    {
        string version = TeleportClient.GetCoreVersion();
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.Matches(@"^\d+\.\d+\.\d+", version);
    }

    [Fact]
    public async Task TwoEngines_Pair_List_Push_And_PullStream_EndToEnd()
    {
        string root = Path.Combine(Path.GetTempPath(), "teleport-dotnet-test-" + Guid.NewGuid().ToString("N"));
        string dataA = Path.Combine(root, "dataA");
        string shareA = Path.Combine(root, "shareA");
        string dataB = Path.Combine(root, "dataB");
        string shareB = Path.Combine(root, "shareB");
        Directory.CreateDirectory(shareA);
        Directory.CreateDirectory(shareB);

        try
        {
            using var clientA = new TeleportClient(new EngineConfig(
                DataDir: dataA,
                ShareDir: shareA,
                DisplayName: "Alice",
                UseDpapi: false,
                LocalOnly: true,
                AutoAcceptPairs: false,
                EnableMdns: false));

            using var clientB = new TeleportClient(new EngineConfig(
                DataDir: dataB,
                ShareDir: shareB,
                DisplayName: "Bob",
                UseDpapi: false,
                LocalOnly: true,
                AutoAcceptPairs: false,
                EnableMdns: false));

            var invite = await clientB.CreateInviteTicketAsync();
            Assert.StartsWith("teleport://pair/", invite.Ticket);

            var pair = await clientA.PairWithTicketAsync(invite.Ticket, TeleportPermissions.FullPortal, FolderMapping.SharedRoot());
            Assert.True(pair.Accepted);
            Assert.Equal(6, pair.SasCode.Length);

            var bobAliceDir = Path.Combine(shareB, "Alice");
            Directory.CreateDirectory(bobAliceDir);
            var remoteSeed = Path.Combine(bobAliceDir, "from_bob.txt");
            var seedBytes = System.Text.Encoding.UTF8.GetBytes("Streamed through Win32-ready TeleportPullStream!");
            await File.WriteAllBytesAsync(remoteSeed, seedBytes);

            var listing = await clientA.ListRemoteDirAsync(pair.EndpointId, "");
            Assert.Single(listing.Entries);
            Assert.Equal("from_bob.txt", listing.Entries[0].Name);

            // Push a 1.5 MB binary file from Alice -> Bob and verify SHA-256
            var pushSrc = Path.Combine(shareA, "upload.bin");
            var pushBytes = new byte[1536 * 1024];
            RandomNumberGenerator.Fill(pushBytes);
            await File.WriteAllBytesAsync(pushSrc, pushBytes);
            var expectedSha = SHA256.HashData(pushBytes);

            await clientA.PushFileAsync(pair.EndpointId, pushSrc, "upload.bin");
            var receivedPath = Path.Combine(bobAliceDir, "upload.bin");
            Assert.True(File.Exists(receivedPath));
            var actualSha = SHA256.HashData(await File.ReadAllBytesAsync(receivedPath));
            Assert.Equal(expectedSha, actualSha);

            // Pull from_bob.txt through TeleportPullStream (IStream backend)
            using var pullStream = clientA.OpenPullStream(pair.EndpointId, "from_bob.txt");
            Assert.Equal(seedBytes.Length, pullStream.Length);
            using var ms = new MemoryStream();
            pullStream.CopyTo(ms);
            Assert.Equal(seedBytes, ms.ToArray());

            var telemetry = await clientA.GetPeerTelemetryAsync(pair.EndpointId);
            Assert.Equal(TeleportConnectionModes.DirectLan, telemetry.Mode);

            // Verify peer-scoped ListLocalDir returns Bob's Alice subfolder & pushed file + local_path in history
            var selfA = await clientA.GetSelfInfoAsync();
            var bobLocal = await clientB.ListLocalDirAsync("", selfA.EndpointId);
            Assert.False(string.IsNullOrWhiteSpace(bobLocal.RootPath));
            Assert.EndsWith("Alice", bobLocal.RootPath);
            Assert.Contains(bobLocal.Entries, e => e.Name == "upload.bin");

            var bobHist = await clientB.GetTransferHistoryAsync(10);
            Assert.Contains(bobHist, h => h.LocalPath is not null && h.LocalPath.EndsWith("upload.bin"));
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
