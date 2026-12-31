using System.Collections.Concurrent;
using System.Text.Json;

namespace MapleKiosk.Web.Mcp;

/// <summary>
/// Fetches a client's Client ID Metadata Document — the JSON at the HTTPS URL that is its client_id — so the
/// authorize step can learn the client's name and registered redirect URIs without a registration endpoint.
///
/// <para>This is a server-side fetch of a URL a stranger chooses, so it is fenced: only hosts on
/// <see cref="TrustedClientHosts"/> (checked before any request), no redirects followed (a redirect
/// could leave the trusted host), a short timeout, and a size cap. Documents are cached for ten minutes.</para>
/// </summary>
public sealed class McpClientMetadataFetcher
{
    public const string HttpClientName = "mcp-client-metadata";

    /// <summary>Hosts whose client documents may be fetched (exact match): Claude, on the web and Claude Code.</summary>
    public static readonly string[] TrustedClientHosts = ["claude.ai"];

    private const int MaxBytes = 64 * 1024;
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _http;
    private readonly ILogger<McpClientMetadataFetcher> _logger;
    private readonly ConcurrentDictionary<string, (McpClientMetadata Doc, DateTime Until)> _cache = new(StringComparer.Ordinal);

    public McpClientMetadataFetcher(IHttpClientFactory http, ILogger<McpClientMetadataFetcher> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>The validated document, or the reason it cannot be used. Never throws for a bad client.</summary>
    public async Task<(McpClientMetadata? Doc, string? Error)> GetAsync(string? clientId, CancellationToken ct)
    {
        if (McpOAuth.IsMuse(clientId)) return (McpOAuth.Muse, null);

        if (!McpOAuth.IsTrustedClientId(clientId, TrustedClientHosts))
            return (null, "Unknown client. Only clients identified by a metadata document on a trusted host can connect.");

        if (_cache.TryGetValue(clientId!, out var hit) && hit.Until > DateTime.UtcNow)
            return (hit.Doc, null);

        McpClientMetadata? doc;
        try
        {
            using var response = await _http.CreateClient(HttpClientName)
                .GetAsync(clientId, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Client metadata {ClientId} returned HTTP {Status}.", clientId, (int)response.StatusCode);
                return (null, $"The client's metadata document could not be fetched (HTTP {(int)response.StatusCode}).");
            }
            if (response.Content.Headers.ContentLength > MaxBytes)
                return (null, "The client's metadata document is too large.");

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[MaxBytes + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false)) > 0)
                read += n;
            if (read > MaxBytes) return (null, "The client's metadata document is too large.");

            doc = Parse(buffer.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // Handled: an unreachable client is an authorize-time refusal, logged with the client it concerns.
            _logger.LogWarning(ex, "Client metadata {ClientId} could not be fetched.", clientId);
            return (null, "The client's metadata document could not be fetched.");
        }

        if (McpOAuth.ClientMetadataError(doc, clientId!) is { } error)
        {
            _logger.LogWarning("Client metadata {ClientId} rejected: {Reason}", clientId, error);
            return (null, error);
        }

        _cache[clientId!] = (doc!, DateTime.UtcNow + CacheFor);
        return (doc, null);
    }

    /// <summary>Reads the fields we use; anything malformed is null, which <see cref="McpOAuth.ClientMetadataError"/> refuses.</summary>
    internal static McpClientMetadata? Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            using var d = JsonDocument.Parse(json.ToArray());
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? Str(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var redirects = root.TryGetProperty("redirect_uris", out var r) && r.ValueKind == JsonValueKind.Array
                ? r.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : null;

            return new McpClientMetadata(Str("client_id"), Str("client_name"), redirects, Str("token_endpoint_auth_method"));
        }
        catch (JsonException)
        {
            // Handled: malformed JSON is reported to the caller as "not valid JSON" by ClientMetadataError(null).
            return null;
        }
    }
}
