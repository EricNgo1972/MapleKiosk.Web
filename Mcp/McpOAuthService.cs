using MapleKiosk.Web.Onboarding;
using MapleKiosk.Web.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace MapleKiosk.Web.Mcp;

/// <summary>The parameters of an /oauth/authorize request, as received.</summary>
public sealed record McpAuthorizeRequest(
    string? ResponseType, string? ClientId, string? RedirectUri, string? State,
    string? CodeChallenge, string? CodeChallengeMethod, string? Scope, string? Resource);

/// <summary>
/// The outcome of checking an authorize request. <see cref="Fatal"/> is shown on our own page and never
/// redirected — the redirect URI is not trusted yet. <see cref="RedirectError"/> goes back to the (validated)
/// client. Otherwise the request is good and <see cref="ClientName"/>, <see cref="Scope"/> and
/// <see cref="Resource"/> are what the grant will carry.
/// </summary>
public sealed record McpAuthorizeCheck(
    string? Fatal, string? RedirectError, string? RedirectErrorDescription,
    string? ClientName, string? Scope, string? Resource);

/// <summary>A token endpoint answer: either the token JSON or an RFC 6749 §5.2 error.</summary>
public sealed record McpTokenResult(object? Tokens, string? Error, string? ErrorDescription);

/// <summary>
/// The OAuth 2.1 authorization server behind /mcp: authorize-request checks, code issue, code exchange,
/// refresh with rotation, and access-token lookup. The rules themselves are in <see cref="McpOAuth"/> (pure,
/// tested); this class does the reading, fetching and storing around them.
///
/// <para>Every method takes the <see cref="McpOrigin"/> the request came in on: the issuer named in redirects, and
/// the /mcp resource a token is bound to and checked against.</para>
///
/// <para>Who may connect: the team (<see cref="AppAuthValidator.IsStaffAsync"/>) — checked at consent, at every code
/// exchange and refresh, and on every /mcp request, so someone taken off /admin/users loses their agent at once.</para>
/// </summary>
public sealed class McpOAuthService
{
    private readonly McpGrantStore _grants;
    private readonly McpClientMetadataFetcher _clients;
    private readonly UserDirectory _users;
    private readonly ILogger<McpOAuthService> _logger;

    public McpOAuthService(
        McpGrantStore grants, McpClientMetadataFetcher clients, UserDirectory users, ILogger<McpOAuthService> logger)
    {
        _grants = grants;
        _clients = clients;
        _users = users;
        _logger = logger;
    }

    /// <summary>Whether this person may connect an agent right now, read from the team list, not the cookie.</summary>
    public async Task<bool> MayConnectAsync(string? email, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return !string.IsNullOrWhiteSpace(email)
            && await AppAuthValidator.IsStaffAsync(OnboardingRecord.CanonicalEmail(email), _users).ConfigureAwait(false);
    }

    public async Task<McpAuthorizeCheck> CheckAuthorizeAsync(McpAuthorizeRequest req, McpOrigin? origin, CancellationToken ct)
    {
        if (origin is null)
            return new(Fatal: "Agent sign-in is only available over https.", null, null, null, null, null);

        // Client and redirect first: until both check out, nothing may be sent to the redirect URI.
        var (doc, clientError) = await _clients.GetAsync(req.ClientId, ct).ConfigureAwait(false);
        if (doc is null) return new(Fatal: clientError, null, null, null, null, null);
        if (!McpOAuth.RedirectUriMatches(doc.RedirectUris!, req.RedirectUri))
            return new(Fatal: "The redirect URI is not one this client registered.", null, null, null, null, null);

        if (req.ResponseType != "code")
            return Redirect("unsupported_response_type", "Only response_type=code is supported.");
        if (req.CodeChallengeMethod != "S256" || !McpOAuth.IsValidCodeChallenge(req.CodeChallenge))
            return Redirect("invalid_request", "PKCE with code_challenge_method=S256 is required.");

        var scope = McpOAuth.ResolveScope(req.Scope);
        if (scope is null) return Redirect("invalid_scope", $"Supported scopes: {string.Join(' ', McpOAuth.ScopesSupported)}.");

        var resource = McpOAuth.ResolveResource(req.Resource, origin.ResourceUrl);
        if (resource is null) return Redirect("invalid_target", $"This server's resource is {origin.ResourceUrl}.");

        var name = string.IsNullOrWhiteSpace(doc.ClientName) ? new Uri(req.ClientId!).Host : doc.ClientName!;
        return new(null, null, null, name, scope, resource);

        static McpAuthorizeCheck Redirect(string error, string description) => new(null, error, description, null, null, null);
    }

    /// <summary>
    /// Records the consent as a code and returns where to send the browser. The caller has already run
    /// <see cref="CheckAuthorizeAsync"/> on this exact request and checked <see cref="MayConnectAsync"/>.
    /// </summary>
    public async Task<string> IssueCodeAsync(
        McpAuthorizeRequest req, McpAuthorizeCheck check, string email, McpOrigin origin, CancellationToken ct)
    {
        var code = McpOAuth.NewSecret();
        var now = DateTime.UtcNow;
        await _grants.SaveCodeAsync(new McpAuthCode(
            McpOAuth.Hash(code), req.ClientId!, req.RedirectUri!, req.CodeChallenge!, check.Resource!, check.Scope!,
            OnboardingRecord.CanonicalEmail(email), now + McpOAuth.CodeLifetime, now), ct).ConfigureAwait(false);

        _logger.LogInformation("MCP agent connection approved by {Email} for client {ClientId}.", OnboardingRecord.CanonicalEmail(email), req.ClientId);
        return RedirectWith(req.RedirectUri!, ("code", code), ("state", req.State), ("iss", origin.Issuer));
    }

    /// <summary>Where to send the browser to report an error to a client whose redirect URI has been validated.</summary>
    public string ErrorRedirect(McpAuthorizeRequest req, string error, string? description, McpOrigin origin) =>
        RedirectWith(req.RedirectUri!, ("error", error), ("error_description", description), ("state", req.State),
            ("iss", origin.Issuer));

    public async Task<McpTokenResult> ExchangeCodeAsync(
        string? code, string? redirectUri, string? clientId, string? codeVerifier, string? resource, McpOrigin origin,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(codeVerifier))
            return Error("invalid_request", "code and code_verifier are required.");

        // Redeemed (deleted) first, checked second: a code that fails any check below is spent, not left for
        // a second attempt to guess the verifier.
        var stored = await _grants.RedeemCodeAsync(McpOAuth.Hash(code), ct).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        if (stored is null || stored.ExpiresUtc <= now)
            return Error("invalid_grant", "The code is invalid, expired or already used.");
        if (!string.Equals(stored.ClientId, clientId, StringComparison.Ordinal))
            return Error("invalid_grant", "The code was issued to another client.");
        if (!string.Equals(stored.RedirectUri, redirectUri, StringComparison.Ordinal))
            return Error("invalid_grant", "redirect_uri does not match the authorization request.");
        if (!McpOAuth.PkceMatches(codeVerifier, stored.CodeChallenge))
            return Error("invalid_grant", "code_verifier does not match.");
        if (!string.IsNullOrWhiteSpace(resource) && McpOAuth.CanonicalResource(resource) != stored.Resource)
            return Error("invalid_target", "resource does not match the authorization request.");
        if (stored.Resource != McpOAuth.CanonicalResource(origin.ResourceUrl))
            return Error("invalid_grant", "The code was issued under another address of this site.");
        if (!await MayConnectAsync(stored.Email, ct).ConfigureAwait(false))
            return Error("invalid_grant", "This account may no longer connect an agent.");

        return await IssueTokensAsync(Guid.NewGuid().ToString("n"), stored.ClientId, stored.Email, stored.Resource, stored.Scope, ct)
            .ConfigureAwait(false);
    }

    public async Task<McpTokenResult> RefreshAsync(string? refreshToken, string? clientId, McpOrigin origin, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(refreshToken)) return Error("invalid_request", "refresh_token is required.");

        var hash = McpOAuth.Hash(refreshToken);
        var now = DateTime.UtcNow;
        var used = await _grants.UseRefreshTokenAsync(hash, now, ct).ConfigureAwait(false);
        if (used is null)
        {
            // A refresh token is good once. Seeing a used one again means two parties hold it — the client and
            // a thief, in some order — so the whole connection is revoked and a person signs in again.
            var known = await _grants.FindTokenAsync(hash, ct).ConfigureAwait(false);
            if (known is { Kind: McpTokenKind.Refresh, UsedUtc: not null, RevokedUtc: null })
            {
                await _grants.RevokeGrantAsync(known.GrantId, now, ct).ConfigureAwait(false);
                _logger.LogWarning("MCP refresh token replayed for grant {GrantId} ({Email}); grant revoked.", known.GrantId, known.Email);
            }
            return Error("invalid_grant", "The refresh token is invalid, expired or already used.");
        }

        if (!string.Equals(used.ClientId, clientId, StringComparison.Ordinal))
            return Error("invalid_grant", "The refresh token was issued to another client.");
        if (used.Resource != McpOAuth.CanonicalResource(origin.ResourceUrl))
            return Error("invalid_grant", "The refresh token was issued under another address of this site.");
        if (!await MayConnectAsync(used.Email, ct).ConfigureAwait(false))
        {
            await _grants.RevokeGrantAsync(used.GrantId, now, ct).ConfigureAwait(false);
            return Error("invalid_grant", "This account may no longer connect an agent.");
        }

        return await IssueTokensAsync(used.GrantId, used.ClientId, used.Email, used.Resource, used.Scope, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The live access token behind a bearer value, if it is one of ours, issued for the /mcp this request
    /// reached, unexpired and unrevoked. The caller still checks <see cref="MayConnectAsync"/> — a token would otherwise
    /// outlive a removal from the team by up to an hour.
    /// </summary>
    public async Task<McpToken?> FindAccessTokenAsync(string bearer, McpOrigin origin, CancellationToken ct)
    {
        var token = await _grants.FindActiveAccessTokenAsync(McpOAuth.Hash(bearer), DateTime.UtcNow, ct).ConfigureAwait(false);
        return token is not null && token.Resource == McpOAuth.CanonicalResource(origin.ResourceUrl) ? token : null;
    }

    /// <summary>Every live agent connection, most recently active first.</summary>
    public Task<IReadOnlyList<McpConnection>> ListConnectionsAsync(CancellationToken ct) =>
        _grants.ListLiveGrantsAsync(DateTime.UtcNow, ct);

    /// <summary>
    /// Ends a connection: every token of the grant is revoked, so the agent's next /mcp call is refused and its
    /// refresh token no longer works — it must be approved again. False when no such live connection
    /// exists (unknown, already revoked or lapsed); revoking twice is harmless.
    /// </summary>
    public async Task<bool> RevokeConnectionAsync(string grantId, string actor, CancellationToken ct)
    {
        var live = (await _grants.ListLiveGrantsAsync(DateTime.UtcNow, ct).ConfigureAwait(false))
            .FirstOrDefault(c => string.Equals(c.GrantId, grantId, StringComparison.Ordinal));
        if (live is null) return false;

        await _grants.RevokeGrantAsync(live.GrantId, DateTime.UtcNow, ct).ConfigureAwait(false);
        _logger.LogInformation("MCP agent connection {GrantId} ({ClientId}, signed in as {Email}) revoked by {Actor}.",
            live.GrantId, live.ClientId, live.Email, actor);
        return true;
    }

    private async Task<McpTokenResult> IssueTokensAsync(
        string grantId, string clientId, string email, string resource, string scope, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var access = McpOAuth.NewSecret();
        var refresh = McpOAuth.NewSecret();

        await _grants.SaveTokenAsync(new McpToken(McpOAuth.Hash(access), McpTokenKind.Access, grantId, clientId, email,
            resource, scope, now + McpOAuth.AccessTokenLifetime, now), ct).ConfigureAwait(false);
        await _grants.SaveTokenAsync(new McpToken(McpOAuth.Hash(refresh), McpTokenKind.Refresh, grantId, clientId, email,
            resource, scope, now + McpOAuth.RefreshTokenLifetime, now), ct).ConfigureAwait(false);
        await _grants.PruneAsync(now, ct).ConfigureAwait(false);

        return new McpTokenResult(new Dictionary<string, object>
        {
            ["access_token"] = access,
            ["token_type"] = "Bearer",
            ["expires_in"] = (int)McpOAuth.AccessTokenLifetime.TotalSeconds,
            ["refresh_token"] = refresh,
            ["scope"] = scope,
        }, null, null);
    }

    private static McpTokenResult Error(string error, string description) => new(null, error, description);

    private static string RedirectWith(string redirectUri, params (string Key, string? Value)[] values) =>
        QueryHelpers.AddQueryString(redirectUri,
            values.Where(v => !string.IsNullOrEmpty(v.Value)).Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)));
}
