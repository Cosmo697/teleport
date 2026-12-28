using System.Security.Cryptography;
using Teleport.CoreBridge;
using Xunit;

namespace Teleport.Tests;

public class UpdateAndNativeTests
{
    [Fact]
    public void UpdateService_SemVerComparison()
    {
        Assert.True(UpdateService.IsNewerVersion("0.2.1", "0.3.0"));
        Assert.True(UpdateService.IsNewerVersion("0.2.9", "v0.3.0"));
        Assert.True(UpdateService.IsNewerVersion("0.3.0", "1.0.0"));
        Assert.False(UpdateService.IsNewerVersion("0.3.0", "v0.3.0"));
        Assert.False(UpdateService.IsNewerVersion("0.3.1", "0.3.0"));
        Assert.False(UpdateService.IsNewerVersion("bad", "0.3.0"));
    }

    [Fact]
    public void UpdateService_ParsesAndVerifiesSha256Sums()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), "tp-sha-test-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            byte[] content = System.Text.Encoding.UTF8.GetBytes("teleport-installer-bytes");
            File.WriteAllBytes(tempFile, content);
            string expectedHex = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            string sumsContent = $"{expectedHex}  Teleport-0.3.0-win-x64-setup.exe\n" +
                                 "0000000000000000000000000000000000000000000000000000000000000000  other.zip\n";

            var parsed = UpdateService.ParseSha256Sums(sumsContent);
            Assert.Equal(2, parsed.Count);
            Assert.Equal(expectedHex, parsed["Teleport-0.3.0-win-x64-setup.exe"]);
            Assert.True(UpdateService.VerifyFileSha256(tempFile, expectedHex));
            Assert.False(UpdateService.VerifyFileSha256(tempFile, new string('f', 64)));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AppIcon_ExistsAndHasMultiResolutionIcoHeader()
    {
        string dir = AppContext.BaseDirectory;
        string? icoPath = null;
        for (int i = 0; i < 8; i++)
        {
            string candidate = Path.Combine(dir, "desktop", "Teleport.App", "Assets", "teleport.ico");
            if (File.Exists(candidate))
            {
                icoPath = candidate;
                break;
            }
            string candidate2 = Path.Combine(dir, "Teleport.App", "Assets", "teleport.ico");
            if (File.Exists(candidate2))
            {
                icoPath = candidate2;
                break;
            }
            var parent = Directory.GetParent(dir);
            if (parent is null) break;
            dir = parent.FullName;
        }

        Assert.NotNull(icoPath);
        byte[] bytes = File.ReadAllBytes(icoPath!);
        Assert.True(bytes.Length > 10_000);
        Assert.Equal(0, bytes[0]);
        Assert.Equal(0, bytes[1]);
        Assert.Equal(1, bytes[2]); // ICO type
        Assert.Equal(0, bytes[3]);
        Assert.Equal(6, bytes[4]); // 6 resolutions: 16, 32, 48, 64, 128, 256
    }
}
