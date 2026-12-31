using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace MapleKiosk.Web.Mcp;

/// <summary>
/// Where the site is, as the agent reached it: the issuer of its tokens and the /mcp resource they are for. Read from
/// the request (after forwarded headers), so nothing is configured. A token is bound to the address it was issued
/// under. Only over https, or plain http on the loopback for local testing.
/// </summary>
public sealed record McpOrigin(string Issuer)
{
    public string ResourceUrl => Issuer + SiteMcp.Route;
    public string ResourceMetadataUrl => Issuer + "/.well-known/oauth-protected-resource" + SiteMcp.Route;

    /// <summary>The origin of this request, or null when agent sign-in may not be offered over it.</summary>
    public static McpOrigin? Of(HttpRequest request)
    {
        var host = request.Host;
        if (!host.HasValue) return null;
        var secure = string.Equals(request.Scheme, "https", StringComparison.OrdinalIgnoreCase);
        var loopback = string.Equals(request.Scheme, "http", StringComparison.OrdinalIgnoreCase) && IsLoopback(host.Host);
        return secure || loopback ? new McpOrigin($"{request.Scheme.ToLowerInvariant()}://{host.Value.ToLowerInvariant()}") : null;
    }

    private static bool IsLoopback(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
}

/// <summary>
/// Authenticates an agent on /mcp by its bearer token, issued by the site's own OAuth server
/// (<see cref="McpOAuthService"/>). It acts as the person who approved it, whose place on the team is re-read on every
/// request. Never the default scheme: a browser's cookie can't drive /mcp, and a token can't open an admin page.
/// </summary>
public sealed class McpBearerAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, McpOAuthService oauth)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "McpBearer";

    /// <summary>The role of an agent that may use every tool; without it, only the ones that write articles.</summary>
    public const string FullAccess = "McpFull";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // An agent gets plain status codes, not the site's /not-found page in their place.
        if (Context.Features.Get<IStatusCodePagesFeature>() is { } pages) pages.Enabled = false;

        var header = Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var presented = header[prefix.Length..].Trim();
        if (presented.Length == 0) return AuthenticateResult.Fail("Empty bearer.");

        if (McpOrigin.Of(Request) is not { } origin) return AuthenticateResult.Fail("Agent sign-in needs https.");

        var token = await oauth.FindAccessTokenAsync(presented, origin, Context.RequestAborted);
        if (token is null) return AuthenticateResult.Fail("Unknown, expired or revoked bearer.");
        if (!await oauth.MayConnectAsync(token.Email, Context.RequestAborted))
        {
            Logger.LogWarning("MCP token for {Email} refused: no longer on the team.", token.Email);
            return AuthenticateResult.Fail("This account may no longer connect an agent.");
        }

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, token.Email),
            new Claim(ClaimTypes.Email, token.Email),
            .. McpOAuth.IsMuse(token.ClientId) ? Array.Empty<Claim>() : [new Claim(ClaimTypes.Role, FullAccess)],
        ], SchemeName)), SchemeName));
    }

    // A bearer challenge, not a redirect to /signin. The pointer (RFC 9728 §5.1) is what starts Claude's sign-in.
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = McpOrigin.Of(Request) is { } origin
            ? $"Bearer resource_metadata=\"{origin.ResourceMetadataUrl}\", scope=\"{McpOAuth.Scope}\""
            : "Bearer";
        return Task.CompletedTask;
    }
}
