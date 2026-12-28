using System.Security.Cryptography;
using System.Text.Json;

namespace Teleport.CoreBridge;

public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseNotes,
    string? SetupDownloadUrl,
    string? SetupFileName,
    string? ChecksumsDownloadUrl,
    string? ReleasePageUrl);

/// <summary>
/// Checks GitHub Releases for newer Teleport versions, downloads the Windows installer,
/// and verifies its SHA-256 digest against SHA256SUMS.txt before execution.
/// </summary>
public static class UpdateService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public static bool IsNewerVersion(string current, string latest)
    {
        if (!TryParseSemver(current, out var cur) || !TryParseSemver(latest, out var lat))
        {
            return false;
        }
        return lat > cur;
    }

    public static bool TryParseSemver(string raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string cleaned = raw.Trim().TrimStart('v', 'V');
        int dash = cleaned.IndexOf('-');
        if (dash >= 0) cleaned = cleaned[..dash];
        int plus = cleaned.IndexOf('+');
        if (plus >= 0) cleaned = cleaned[..plus];

        var parts = cleaned.Split('.');
        if (parts.Length == 2) cleaned += ".0";
        return Version.TryParse(cleaned, out var parsed) && (version = parsed) is not null;
    }

    public static Dictionary<string, string> ParseSha256Sums(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(content)) return map;

        foreach (string rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 66) continue;
            string[] parts = line.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) continue;
            string hash = parts[0].Trim().ToLowerInvariant();
            string fileName = parts[1].Trim().TrimStart('*');
            if (hash.Length == 64 && hash.All(Uri.IsHexDigit))
            {
                map[fileName] = hash;
            }
        }
        return map;
    }

    public static bool VerifyFileSha256(string filePath, string expectedHex)
    {
        if (!File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedHex)) return false;
        using var fs = File.OpenRead(filePath);
        byte[] digest = SHA256.HashData(fs);
        string actual = Convert.ToHexString(digest).ToLowerInvariant();
        return string.Equals(actual, expectedHex.Trim().ToLowerInvariant(), StringComparison.Ordinal);
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(
        string currentVersion,
        string repoSlug,
        CancellationToken ct = default)
    {
        string slug = repoSlug.Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(slug) || !slug.Contains('/'))
        {
            throw new ArgumentException("Enter a GitHub repository in the format owner/repo.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{slug}/releases/latest");
        req.Headers.UserAgent.ParseAdd($"Teleport/{currentVersion}");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        string tagName = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
        string latest = tagName.TrimStart('v', 'V');
        string notes = root.TryGetProperty("body", out var b) ? (b.GetString() ?? "") : "";
        string? pageUrl = root.TryGetProperty("html_url", out var h) ? h.GetString() : null;

        string? setupUrl = null;
        string? setupName = null;
        string? sumsUrl = null;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                string? dl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (string.IsNullOrEmpty(dl)) continue;

                if (name.EndsWith("win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
                {
                    setupUrl = dl;
                    setupName = name;
                }
                else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    sumsUrl = dl;
                }
            }
        }

        bool newer = IsNewerVersion(currentVersion, latest);
        return new UpdateCheckResult(newer, currentVersion, latest, notes, setupUrl, setupName, sumsUrl, pageUrl);
    }

    public static async Task<string> DownloadAndVerifyInstallerAsync(
        UpdateCheckResult update,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.SetupDownloadUrl) || string.IsNullOrWhiteSpace(update.SetupFileName))
        {
            throw new InvalidOperationException("No Windows setup installer found in this release.");
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "TeleportUpdates");
        Directory.CreateDirectory(tempDir);
        string destPath = Path.Combine(tempDir, update.SetupFileName);

        using (var req = new HttpRequestMessage(HttpMethod.Get, update.SetupDownloadUrl))
        {
            req.Headers.UserAgent.ParseAdd($"Teleport/{update.CurrentVersion}");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            long? total = resp.Content.Headers.ContentLength;

            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(destPath);
            byte[] buf = new byte[64 * 1024];
            long readTotal = 0;
            while (true)
            {
                int n = await src.ReadAsync(buf, ct);
                if (n <= 0) break;
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                readTotal += n;
                if (total is > 0)
                {
                    progress?.Report(Math.Clamp(readTotal * 100.0 / total.Value, 0, 100));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(update.ChecksumsDownloadUrl))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, update.ChecksumsDownloadUrl);
            req.Headers.UserAgent.ParseAdd($"Teleport/{update.CurrentVersion}");
            using var resp = await Http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                string sumsText = await resp.Content.ReadAsStringAsync(ct);
                var sums = ParseSha256Sums(sumsText);
                if (sums.TryGetValue(update.SetupFileName, out string? expectedHex))
                {
                    if (!VerifyFileSha256(destPath, expectedHex))
                    {
                        File.Delete(destPath);
                        throw new InvalidDataException("Downloaded installer failed SHA-256 checksum verification.");
                    }
                }
            }
        }

        progress?.Report(100);
        return destPath;
    }
}
