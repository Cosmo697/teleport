using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Teleport.CoreBridge;

/// <summary>
/// Optional `@handle` directory / short-code rendezvous client.
/// Works with the bundled `scripts/directory-server.py` or any compatible HTTP JSON server.
/// </summary>
public static partial class DirectoryService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    [GeneratedRegex("^[a-z0-9._-]{2,32}$")]
    private static partial Regex HandleRegex();

    public static string? NormalizeHandle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string cleaned = raw.Trim().TrimStart('@').ToLowerInvariant();
        return HandleRegex().IsMatch(cleaned) ? cleaned : null;
    }

    public static async Task RegisterHandleAsync(
        string directoryUrl,
        string handle,
        string inviteTicket,
        CancellationToken ct = default)
    {
        string baseUrl = NormalizeBaseUrl(directoryUrl);
        string norm = NormalizeHandle(handle)
            ?? throw new ArgumentException("Handle must be 2–32 chars (letters, digits, '.', '_', '-').");

        using var resp = await Http.PostAsJsonAsync(
            $"{baseUrl}/api/v1/handles",
            new { handle = norm, ticket = inviteTicket },
            ct);
        resp.EnsureSuccessStatusCode();
    }

    public static async Task<string> LookupHandleAsync(
        string directoryUrl,
        string handle,
        CancellationToken ct = default)
    {
        string baseUrl = NormalizeBaseUrl(directoryUrl);
        string norm = NormalizeHandle(handle)
            ?? throw new ArgumentException("Invalid @handle format.");

        using var resp = await Http.GetAsync($"{baseUrl}/api/v1/handles/{Uri.EscapeDataString(norm)}", ct);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (doc.RootElement.TryGetProperty("ticket", out var t) && t.GetString() is { Length: > 0 } ticket)
        {
            return ticket;
        }
        throw new InvalidOperationException($"Directory response for @{norm} did not include a ticket.");
    }

    private static string NormalizeBaseUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("Configure a Directory Server URL in Settings → Network first.");
        }
        string trimmed = url.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            throw new ArgumentException("Directory Server URL must start with http:// or https://");
        }
        return trimmed;
    }
}
