using System.Security.Claims;
using System.Text.Json;
using MapleKiosk.Web.Components;
using MapleKiosk.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MapleKiosk.Web.Mcp;

/// <summary>
/// The OAuth server behind /mcp over HTTP: discovery (RFC 9728, RFC 8414), the consent page a signed-in member of the
/// team approves (<see cref="AgentConsent"/>), and the token endpoint. Same design as the provisioning console's.
/// </summary>
public static class McpOAuthEndpoints
{
    public const string AuthorizePath = "/oauth/authorize";
    public const string TokenPath = "/oauth/token";
    public const string RegisterPath = "/oauth/register";

    public static void MapMcpOAuth(this IEndpointRouteBuilder app)
    {
        // Under the resource's path (where the 401 points) and at the root (the fallback probe).
        app.MapGet("/.well-known/oauth-protected-resource" + SiteMcp.Route, ProtectedResource).AllowAnonymous();
        app.MapGet("/.well-known/oauth-protected-resource", ProtectedResource).AllowAnonymous();
        app.MapGet("/.well-known/oauth-authorization-server", AuthorizationServer).AllowAnonymous();

        // Signed out → /signin and back here; signed in as a customer → /access-denied.
        var team = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireRole(AppAuthValidator.AdminRole).Build();
        app.MapGet(AuthorizePath, ConsentPage).RequireAuthorization(team);
        // Antiforgery is checked by hand in Decide, which reads the form itself.
        app.MapPost(AuthorizePath, Decide).RequireAuthorization(team).DisableAntiforgery();

        // Called by the client with no cookie, so there is nothing for antiforgery to protect.
        app.MapPost(TokenPath, Token).AllowAnonymous().DisableAntiforgery();
        app.MapPost(RegisterPath, Register).AllowAnonymous().DisableAntiforgery();
    }

    private static IResult ProtectedResource(HttpRequest request) =>
        McpOrigin.Of(request) is not { } o ? Results.NotFound() : Results.Json(new Dictionary<string, object>
        {
            ["resource"] = o.ResourceUrl,
            ["authorization_servers"] = new[] { o.Issuer },
            ["scopes_supported"] = new[] { McpOAuth.Scope },
            ["bearer_methods_supported"] = new[] { "header" },
            ["resource_name"] = "MapleKiosk website",
        });

    private static IResult AuthorizationServer(HttpRequest request) =>
        McpOrigin.Of(request) is not { } o ? Results.NotFound() : Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = o.Issuer,
            ["authorization_endpoint"] = o.Issuer + AuthorizePath,
            ["token_endpoint"] = o.Issuer + TokenPath,
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            // Claude identifies itself by a metadata document; registration only knows Muse (see Register).
            ["registration_endpoint"] = o.Issuer + RegisterPath,
            ["token_endpoint_auth_methods_supported"] = new[] { "none" },
            ["client_id_metadata_document_supported"] = true,
            ["scopes_supported"] = McpOAuth.ScopesSupported,
            ["authorization_response_iss_parameter_supported"] = true,
        });

    private static async Task<IResult> ConsentPage(HttpContext http, McpOAuthService oauth, IAntiforgery antiforgery, CancellationToken ct)
    {
        var q = http.Request.Query;
        var req = Read(name => q[name]);
        var origin = McpOrigin.Of(http.Request);
        var check = await oauth.CheckAuthorizeAsync(req, origin, ct);
        if (check.Fatal is not null) return Page(http, new() { ["Fatal"] = check.Fatal });
        if (check.RedirectError is not null)
            return Results.Redirect(oauth.ErrorRedirect(req, check.RedirectError, check.RedirectErrorDescription, origin!));

        var tokens = antiforgery.GetAndStoreTokens(http);
        return Page(http, new()
        {
            ["Request"] = req,
            ["ClientName"] = check.ClientName,
            ["Email"] = Email(http),
            ["AntiforgeryField"] = tokens.FormFieldName,
            ["AntiforgeryToken"] = tokens.RequestToken,
        });
    }

    private static async Task<IResult> Decide(HttpContext http, McpOAuthService oauth, IAntiforgery antiforgery, CancellationToken ct)
    {
        if (!http.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(http))
            return Page(http, new() { ["Fatal"] = "This page expired. Start again from your agent." });

        var form = await http.Request.ReadFormAsync(ct);
        var req = Read(name => form[name]);
        // Checked again: the hidden fields came back from a browser.
        var origin = McpOrigin.Of(http.Request);
        var check = await oauth.CheckAuthorizeAsync(req, origin, ct);
        if (check.Fatal is not null) return Page(http, new() { ["Fatal"] = check.Fatal });
        if (check.RedirectError is not null)
            return Results.Redirect(oauth.ErrorRedirect(req, check.RedirectError, check.RedirectErrorDescription, origin!));

        var email = Email(http);
        if (form["decision"] != "approve" || !await oauth.MayConnectAsync(email, ct))
            return Results.Redirect(oauth.ErrorRedirect(req, "access_denied", "The request was not approved.", origin!));
        return Results.Redirect(await oauth.IssueCodeAsync(req, check, email!, origin!, ct));
    }

    /// <summary>
    /// Automatic registration (RFC 7591), which Muse asks for. Nothing is stored and no new client is made: a request
    /// whose every redirect URI is Muse's own is told its fixed client ID, and any other is refused.
    /// </summary>
    private static async Task<IResult> Register(HttpContext http, ILogger<McpOAuthService> logger, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = 16 * 1024;
        string[] uris;
        try
        {
            using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            uris = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("redirect_uris", out var r) && r.ValueKind == JsonValueKind.Array
                ? r.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : "").ToArray() : [];
        }
        catch (JsonException) { return TokenError("invalid_client_metadata", "Send the client metadata as JSON."); }
        catch (BadHttpRequestException) { return TokenError("invalid_client_metadata", "The client metadata is too large."); }

        if (uris.Length == 0 || !uris.All(u => McpOAuth.Muse.RedirectUris!.Contains(u, StringComparer.Ordinal)))
        {
            logger.LogWarning("Agent registration refused; redirect URIs: {Uris}", ForLog(string.Join(' ', uris)));
            return TokenError("invalid_redirect_uri", "This client can't register here.");
        }
        return Results.Json(new Dictionary<string, object>
        {
            ["client_id"] = McpOAuth.MuseClientId, ["client_id_issued_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["client_name"] = McpOAuth.Muse.ClientName!, ["redirect_uris"] = uris,
            ["token_endpoint_auth_method"] = "none", ["grant_types"] = new[] { "authorization_code", "refresh_token" },
            ["response_types"] = new[] { "code" }, ["scope"] = string.Join(' ', McpOAuth.ScopesSupported),
        }, statusCode: StatusCodes.Status201Created);
    }

    // What a stranger sent, kept short and on one line.
    private static string ForLog(string s) => new(s.Take(300).Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private static async Task<IResult> Token(HttpContext http, McpOAuthService oauth, ILogger<McpOAuthService> logger, CancellationToken ct)
    {
        if (McpOrigin.Of(http.Request) is not { } origin) return Results.NotFound();
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.HasFormContentType)
        {
            logger.LogWarning("Agent token request refused: sent as {ContentType}.", ForLog(http.Request.ContentType ?? "nothing"));
            return TokenError("invalid_request", "Send the request as application/x-www-form-urlencoded.");
        }

        var form = await http.Request.ReadFormAsync(ct);
        var result = form["grant_type"].ToString() switch
        {
            "authorization_code" => await oauth.ExchangeCodeAsync(
                form["code"], form["redirect_uri"], form["client_id"], form["code_verifier"], form["resource"], origin, ct),
            "refresh_token" => await oauth.RefreshAsync(form["refresh_token"], form["client_id"], origin, ct),
            _ => new McpTokenResult(null, "unsupported_grant_type", "Supported: authorization_code, refresh_token."),
        };
        if (result.Tokens is { } tokens) return Results.Json(tokens);
        logger.LogWarning("Agent token request refused for client {ClientId}: {Error} {Reason}", ForLog(form["client_id"].ToString()), result.Error, result.ErrorDescription);
        return TokenError(result.Error!, result.ErrorDescription);
    }

    private static IResult TokenError(string error, string? description) =>
        Results.Json(new Dictionary<string, string?> { ["error"] = error, ["error_description"] = description },
            statusCode: StatusCodes.Status400BadRequest);

    private static McpAuthorizeRequest Read(Func<string, string?> get) => new(
        get("response_type"), get("client_id"), get("redirect_uri"), get("state"),
        get("code_challenge"), get("code_challenge_method"), get("scope"), get("resource"));

    private static string? Email(HttpContext http) => http.User.FindFirst(ClaimTypes.Email)?.Value;

    private static IResult Page(HttpContext http, Dictionary<string, object?> parameters)
    {
        // Never framed by another site (a hidden "Approve"), never kept.
        http.Response.Headers.XFrameOptions = "DENY";
        http.Response.Headers.CacheControl = "no-store";
        return new RazorComponentResult<AgentConsent>(parameters);
    }
}
