using System.Security.Cryptography;
using System.Text;

namespace MapleKiosk.Web.Mcp;

/// <summary>
/// The pure rules of the OAuth 2.1 server that lets an MCP client (claude.ai, Claude Code) act on /mcp as a
/// signed-in member of the team. No I/O and no clock: the host reads, fetches and stores; this decides. Every rule
/// here is security-relevant, so every rule is a fast test.
///
/// <para>Shape, per the MCP authorization spec (2025-11-25) and Claude's connector docs: authorization-code
/// grant with S256 PKCE only; public clients only (<c>token_endpoint_auth_method=none</c>); clients identified
/// by a Client ID Metadata Document — an HTTPS URL on a host we trust, never an open registration endpoint;
/// tokens bound to this server's /mcp resource; refresh tokens rotated on every use.</para>
/// </summary>
public static class McpOAuth
{
    public const string Scope = "mcp";
    public const string OfflineAccessScope = "offline_access";
    public static readonly IReadOnlyList<string> ScopesSupported = new[] { Scope, OfflineAccessScope };

    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    /// <summary>Short on purpose: a leaked access token is good for an hour, and the role is re-read on every call anyway.</summary>
    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromHours(1);
    /// <summary>How long a connection survives without use. Each refresh issues a new one, so an active connection never lapses.</summary>
    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(30);

    /// <summary>Claude Code's Client ID Metadata Document — the one client id we can name more precisely than by host.</summary>
    public const string ClaudeCodeClientId = "https://claude.ai/oauth/claude-code-client-metadata";

    /// <summary>
    /// What to call a client in the list of connections (/admin/agents). The client's own <c>client_name</c> is not
    /// stored (it is the client's claim, fetched at consent), so this names it from its id: Claude Code by its
    /// known document, anything else by the host that serves its document.
    /// </summary>
    public static string ClientLabel(string? clientId) =>
        string.Equals(clientId, ClaudeCodeClientId, StringComparison.Ordinal) ? "Claude Code"
        : IsMuse(clientId) ? "Muse (Meta)"
        : Uri.TryCreate(clientId, UriKind.Absolute, out var uri) ? uri.Host
        : clientId ?? "";

    /// <summary>
    /// Meta's Muse has no metadata document: its owner types this client ID in the app. Sign-in can only return to Muse's
    /// own addresses. It gets the article tools alone (<see cref="McpBearerAuthenticationHandler.FullAccess"/>): Meta may
    /// use what a connector returns to improve its AI, so nothing a guest or reader wrote goes to it.
    /// </summary>
    public const string MuseClientId = "muse";
    public static readonly McpClientMetadata Muse = new(MuseClientId, "Muse (Meta)",
        ["https://agent.meta.ai/api/hatch/oauth/callback", "https://muse.ai/api/hatch/oauth/callback"], "none");
    public static bool IsMuse(string? clientId) => string.Equals(clientId, MuseClientId, StringComparison.Ordinal);

    /// <summary>A new code or token: 256 random bits, base64url. Only its <see cref="Hash"/> is ever stored.</summary>
    public static string NewSecret() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>What is stored and looked up: hex SHA-256. A copied database holds nothing usable.</summary>
    public static string Hash(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    // ---- PKCE (RFC 7636), S256 only ----

    /// <summary>A verifier is 43-128 characters from the unreserved set (RFC 7636 §4.1).</summary>
    public static bool IsValidCodeVerifier(string? verifier) =>
        verifier is { Length: >= 43 and <= 128 } && verifier.All(IsUnreserved);

    /// <summary>A challenge is the base64url SHA-256 of a verifier: always 43 characters.</summary>
    public static bool IsValidCodeChallenge(string? challenge) =>
        challenge is { Length: 43 } && challenge.All(IsUnreserved);

    public static bool PkceMatches(string verifier, string challenge)
    {
        if (!IsValidCodeVerifier(verifier) || !IsValidCodeChallenge(challenge)) return false;
        var computed = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    // ---- client identity (Client ID Metadata Documents) ----

    /// <summary>
    /// Whether a client_id is a metadata-document URL we are willing to fetch: https, no credentials, query or
    /// fragment, a real path, and a host on the operator's trust list (exact match — <c>claude.ai</c> does not
    /// admit <c>evil-claude.ai</c> or <c>claude.ai.evil.com</c>). The list is what bounds the server-side fetch:
    /// an unknown client_id is refused before anything is requested, so it cannot be used to probe the network.
    /// </summary>
    public static bool IsTrustedClientId(string? clientId, IEnumerable<string> trustedHosts)
    {
        if (!Uri.TryCreate(clientId, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort) return false;
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) return false;
        if (uri.AbsolutePath.Length <= 1) return false;
        return trustedHosts.Any(h => string.Equals(h?.Trim(), uri.Host, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Why a fetched metadata document is unusable for <paramref name="clientId"/>, or null when it is fine.
    /// The document must name itself (client_id equals the URL it was fetched from), list redirect URIs, and be a
    /// public client — this server issues no client secrets.
    /// </summary>
    public static string? ClientMetadataError(McpClientMetadata? doc, string clientId)
    {
        if (doc is null) return "The client metadata document is missing or not valid JSON.";
        if (!string.Equals(doc.ClientId, clientId, StringComparison.Ordinal))
            return "The client metadata document's client_id does not match the URL it was fetched from.";
        if (doc.RedirectUris is not { Count: > 0 })
            return "The client metadata document lists no redirect_uris.";
        if (doc.TokenEndpointAuthMethod is not (null or "none"))
            return $"Unsupported token_endpoint_auth_method '{doc.TokenEndpointAuthMethod}'; only public clients (none) are accepted.";
        return null;
    }

    /// <summary>
    /// Whether a redirect_uri presented at /authorize is one the client registered. Exact string match, with
    /// one exception the spec requires for native clients (RFC 8252 §7.3): a loopback URI — http on
    /// <c>127.0.0.1</c> or <c>localhost</c> — matches whatever port the client picked this session, provided
    /// the scheme, host and path are the registered ones. That is how Claude Code's ephemeral callback works.
    /// </summary>
    public static bool RedirectUriMatches(IEnumerable<string> registered, string? presented)
    {
        if (string.IsNullOrEmpty(presented)) return false;
        if (!Uri.TryCreate(presented, UriKind.Absolute, out var p) || p.Fragment.Length > 0) return false;

        foreach (var r in registered)
        {
            if (string.Equals(r, presented, StringComparison.Ordinal)) return true;
            if (IsLoopback(r, out var reg) && IsLoopback(presented, out _)
                && string.Equals(reg!.Host, p.Host, StringComparison.OrdinalIgnoreCase)
                && string.Equals(reg.AbsolutePath, p.AbsolutePath, StringComparison.Ordinal)
                && reg.Query == p.Query)
                return true;
        }
        return false;
    }

    private static bool IsLoopback(string value, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var u)) return false;
        if (u.Scheme != Uri.UriSchemeHttp) return false;
        if (!string.Equals(u.Host, "localhost", StringComparison.OrdinalIgnoreCase) && u.Host != "127.0.0.1") return false;
        uri = u;
        return true;
    }

    // ---- resource (RFC 8707) and scope ----

    /// <summary>
    /// The canonical form of a resource URI for comparison: lowercase scheme and host, no trailing slash, no
    /// fragment. Null when it is not an absolute http(s) URI at all.
    /// </summary>
    public static string? CanonicalResource(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var u)) return null;
        if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) return null;
        if (u.Fragment.Length > 0) return null;
        var port = u.IsDefaultPort ? "" : $":{u.Port}";
        return $"{u.Scheme}://{u.Host.ToLowerInvariant()}{port}{u.AbsolutePath.TrimEnd('/')}{u.Query}";
    }

    /// <summary>
    /// The resource a token is issued for. A client that names one must name this server's /mcp; a client that
    /// names none gets it anyway, so every token is bound to /mcp either way. Null = refuse (invalid_target).
    /// </summary>
    public static string? ResolveResource(string? requested, string ours)
    {
        if (string.IsNullOrWhiteSpace(requested)) return CanonicalResource(ours);
        var canonical = CanonicalResource(requested);
        return canonical is not null && canonical == CanonicalResource(ours) ? canonical : null;
    }

    /// <summary>
    /// The scope to grant, normalised: always includes <see cref="Scope"/>. Null when the request names a
    /// scope this server does not know (invalid_scope) — a typo must not quietly widen or narrow anything.
    /// </summary>
    public static string? ResolveScope(string? requested)
    {
        var asked = (requested ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (asked.Any(s => !ScopesSupported.Contains(s))) return null;
        return string.Join(' ', asked.Append(Scope).Distinct().OrderBy(s => s == Scope ? 0 : 1));
    }

    private static bool IsUnreserved(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '.' or '_' or '~';

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>The fields of a Client ID Metadata Document this server reads.</summary>
public sealed record McpClientMetadata(
    string? ClientId,
    string? ClientName,
    IReadOnlyList<string>? RedirectUris,
    string? TokenEndpointAuthMethod);
