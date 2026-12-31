using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using MapleKiosk.Web.Assistant;
using MapleKiosk.Web.Mcp;
using MapleKiosk.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace MapleKiosk.Web.Tests;

/// <summary>
/// /mcp over real HTTP: sign-in, consent, tokens, and the tools through the SDK's own client. Only the client's metadata
/// document and the email/SMS senders are faked, and the live storage is switched off.
/// </summary>
public sealed class SiteMcpTests : IAsyncLifetime
{
    private const string Staff = "someone@spc-technology.com";
    private const string ClientId = "https://claude.ai/oauth/test-client";
    private const string RedirectUri = "https://claude.ai/api/mcp/auth_callback";
    // RFC 7636 Appendix B pair.
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    private sealed class FakeSender : IGuestSender
    {
        public readonly List<(string Channel, string To, string Subject, string Body, string ReplyTo)> Sent = [];
        public string? Error;

        public Task<string?> EmailAsync(string to, string subject, string html, string replyTo, string? unsubscribeUrl = null)
        {
            if (Error is null) Sent.Add(("email", to, subject, html, replyTo));
            return Task.FromResult(Error);
        }

        public Task<string?> SmsAsync(string phone, string text, CancellationToken ct)
        {
            if (Error is null) Sent.Add(("sms", phone, "", text, ""));
            return Task.FromResult(Error);
        }
    }

    private sealed class ClientDocument : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                { client_id = ClientId, client_name = "Claude <b>", redirect_uris = new[] { RedirectUri }, token_endpoint_auth_method = "none" })),
            });
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mcp-{Guid.NewGuid():N}");
    private readonly FakeSender _sender = new();
    private WebApplication _app = null!;
    private HttpClient _browser = null!;
    private string _url = "";

    static SiteMcpTests() => Environment.SetEnvironmentVariable("STORAGE_CONNECTION_STRING", null); // this process only

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        var b = WebApplication.CreateBuilder(new WebApplicationOptions
        { ContentRootPath = _root, ApplicationName = typeof(SiteMcp).Assembly.GetName().Name, EnvironmentName = "Test" });
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddRazorComponents();
        b.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o => { o.LoginPath = "/signin"; o.AccessDeniedPath = "/access-denied"; });
        b.Services.AddAuthorization();
        b.Services.AddSingleton<UserDirectory>();
        b.Services.AddSingleton<EmailService>();
        b.Services.AddSingleton<ChatLog>();
        b.Services.AddSiteMcp();
        b.Services.AddBlog();
        b.Services.AddSingleton<IGuestSender>(_sender);
        b.Services.AddHttpClient(McpClientMetadataFetcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ClientDocument());

        _app = b.Build();
        _app.UseStatusCodePagesWithReExecute("/not-found"); // as Program.cs
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.UseAntiforgery();
        _app.MapGet("/not-found", () => Results.Text("the site's not-found page"));
        _app.MapGet("/test-login", (HttpContext http, string email, string role) => http.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.Email, email), new(ClaimTypes.Role, role)], CookieAuthenticationDefaults.AuthenticationScheme))));
        _app.MapSiteMcp();
        await _app.StartAsync();
        _url = _app.Urls.Single();
        _browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(_url) };
    }

    public async Task DisposeAsync()
    {
        _browser.Dispose();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    // ---- helpers ----

    private Dictionary<string, string?> AuthorizeRequest(string redirect = RedirectUri) => new()
    {
        ["response_type"] = "code", ["client_id"] = ClientId, ["redirect_uri"] = redirect, ["state"] = "st4te",
        ["code_challenge"] = Challenge, ["code_challenge_method"] = "S256", ["scope"] = "mcp offline_access", ["resource"] = _url + "/mcp",
    };

    private Task<HttpResponseMessage> OpenConsentAsync(string redirect = RedirectUri) =>
        _browser.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", AuthorizeRequest(redirect)));

    private async Task<HttpResponseMessage> DecideAsync(string decision)
    {
        var html = await (await OpenConsentAsync()).Content.ReadAsStringAsync();
        var form = Regex.Matches(html, "<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\"")
            .ToDictionary(m => WebUtility.HtmlDecode(m.Groups[1].Value), m => WebUtility.HtmlDecode(m.Groups[2].Value));
        form["decision"] = decision;
        return await _browser.PostAsync("/oauth/authorize", new FormUrlEncodedContent(form));
    }

    private async Task<JsonElement> TokenAsync(params (string, string)[] form)
    {
        var r = await _browser.PostAsync("/oauth/token", new FormUrlEncodedContent(form.ToDictionary(f => f.Item1, f => f.Item2)));
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    }

    private async Task<JsonElement> ConnectAsync()
    {
        await _browser.GetAsync($"/test-login?email={Staff}&role=Admin");
        var back = (await DecideAsync("approve")).Headers.Location!;
        Assert.StartsWith(RedirectUri, back.ToString());
        var q = QueryHelpers.ParseQuery(back.Query);
        Assert.Equal("st4te", q["state"]);
        return await TokenAsync(("grant_type", "authorization_code"), ("code", q["code"]!), ("redirect_uri", RedirectUri),
            ("client_id", ClientId), ("code_verifier", Verifier), ("resource", _url + "/mcp"));
    }

    private static string S(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    private async Task<HttpStatusCode> PingAsync(string? token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", new MediaTypeHeaderValue("application/json")) };
        req.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (token is not null) req.Headers.Authorization = new("Bearer", token);
        return (await _browser.SendAsync(req)).StatusCode;
    }

    private async Task<McpClient> AgentAsync() => await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
    {
        Endpoint = new Uri(_url + "/mcp"), TransportMode = HttpTransportMode.StreamableHttp,
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + S(await ConnectAsync(), "access_token") },
    }));

    private static async Task<(string Text, bool Error)> CallAsync(McpClient agent, string tool, params (string, object?)[] args)
    {
        var r = await agent.CallToolAsync(tool, args.ToDictionary(a => a.Item1, a => a.Item2));
        return (string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text)), r.IsError == true);
    }

    private async Task<string> GuestWritesAsync(string? email = "lan@example.com", string? phone = "+15145550199", string text = "What does it <cost>?")
    {
        var id = ChatLog.IdFor(null);
        var log = _app.Services.GetRequiredService<ChatLog>();
        await log.RecordTranscriptAsync(id, [new ChatLine("user", text, DateTimeOffset.UtcNow, "/contact")], "fr", null, "Contact form");
        await log.SaveMessageAsync(id, new GuestContact("Lan", phone, email, "Nails Laval", null), new GuestMessage("sales", false, text, DateTimeOffset.UtcNow));
        return id;
    }

    // ---- sign-in ----

    [Fact]
    public async Task Without_a_token_mcp_points_to_the_sign_in()
    {
        using var r = await _browser.PostAsync("/mcp", new StringContent("{}", new MediaTypeHeaderValue("application/json")));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains($"resource_metadata=\"{_url}/.well-known/oauth-protected-resource/mcp\"", r.Headers.WwwAuthenticate.ToString());
        Assert.DoesNotContain("not-found page", await r.Content.ReadAsStringAsync());

        var resource = JsonDocument.Parse(await _browser.GetStringAsync("/.well-known/oauth-protected-resource/mcp")).RootElement;
        Assert.Equal(_url + "/mcp", S(resource, "resource"));
        var server = JsonDocument.Parse(await _browser.GetStringAsync("/.well-known/oauth-authorization-server")).RootElement;
        Assert.Equal(_url + "/oauth/token", S(server, "token_endpoint"));
    }

    [Fact]
    public async Task A_browser_cookie_does_not_open_mcp()
    {
        await _browser.GetAsync($"/test-login?email={Staff}&role=Admin");
        Assert.Equal(HttpStatusCode.Unauthorized, await PingAsync(null));
    }

    [Fact]
    public async Task Consent_needs_a_team_sign_in()
    {
        Assert.Contains("/signin?ReturnUrl=%2Foauth%2Fauthorize%3F", (await OpenConsentAsync()).Headers.Location!.ToString());
        await _browser.GetAsync("/test-login?email=customer@example.com&role=Customer");
        Assert.Contains("/access-denied", (await OpenConsentAsync()).Headers.Location!.ToString());
        // A cookie that still says Admin after the person left the team gets no code.
        await _browser.GetAsync("/test-login?email=gone@example.com&role=Admin");
        Assert.Contains("error=access_denied", (await DecideAsync("approve")).Headers.Location!.Query);
    }

    [Fact]
    public async Task Consent_page_is_encoded_unframed_and_never_redirects_to_an_unknown_address()
    {
        await _browser.GetAsync($"/test-login?email={Staff}&role=Admin");
        using var page = await OpenConsentAsync();
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("Claude &lt;b&gt;", await page.Content.ReadAsStringAsync());

        using var bad = await OpenConsentAsync("https://evil.example/cb");
        Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
        Assert.Contains("redirect URI is not one", await bad.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Consent_post_without_its_antiforgery_token_gives_no_code()
    {
        await _browser.GetAsync($"/test-login?email={Staff}&role=Admin");
        var form = AuthorizeRequest();
        form["decision"] = "approve";
        using var r = await _browser.PostAsync("/oauth/authorize", new FormUrlEncodedContent(form));
        Assert.Null(r.Headers.Location);
        Assert.Contains("expired", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Cancel_goes_back_with_access_denied()
    {
        await _browser.GetAsync($"/test-login?email={Staff}&role=Admin");
        Assert.Contains("error=access_denied", (await DecideAsync("deny")).Headers.Location!.Query);
    }

    [Fact]
    public async Task Refresh_rotates_and_a_replay_ends_the_connection()
    {
        var first = await ConnectAsync();
        Assert.Equal(HttpStatusCode.OK, await PingAsync(S(first, "access_token")));
        Task<JsonElement> Refresh(string token) => TokenAsync(("grant_type", "refresh_token"), ("refresh_token", token), ("client_id", ClientId));

        var second = await Refresh(S(first, "refresh_token"));
        Assert.Equal(HttpStatusCode.OK, await PingAsync(S(second, "access_token")));
        Assert.Equal("invalid_grant", S(await Refresh(S(first, "refresh_token")), "error"));
        Assert.Equal(HttpStatusCode.Unauthorized, await PingAsync(S(second, "access_token")));
    }

    [Fact]
    public async Task Disconnecting_cuts_the_agent_off_at_once()
    {
        var token = S(await ConnectAsync(), "access_token");
        var oauth = _app.Services.GetRequiredService<McpOAuthService>();
        var c = Assert.Single(await oauth.ListConnectionsAsync(default));
        Assert.Equal(Staff, c.Email);
        Assert.True(await oauth.RevokeConnectionAsync(c.GrantId, Staff, default));
        Assert.Equal(HttpStatusCode.Unauthorized, await PingAsync(token));
        Assert.Empty(await oauth.ListConnectionsAsync(default));
    }

    // ---- tools ----

    [Fact]
    public async Task The_tools_are_exactly_these()
    {
        await using var agent = await AgentAsync();
        Assert.Equal(["email_blog_post", "get_blog_post", "get_guest_message", "list_blog_comments", "list_blog_posts", "list_guest_messages",
            "mark_guest_message_handled", "moderate_blog_comment", "publish_blog_post", "reply_to_blog_comment", "reply_to_guest", "save_blog_post"],
            (await agent.ListToolsAsync()).Select(t => t.Name).Order());
    }

    [Fact]
    public async Task Read_then_reply_by_email_once()
    {
        var id = await GuestWritesAsync();
        await using var agent = await AgentAsync();

        Assert.Contains(id, (await CallAsync(agent, "list_guest_messages")).Text);
        Assert.Contains("Nails Laval", (await CallAsync(agent, "get_guest_message", ("id", id))).Text);

        var (text, error) = await CallAsync(agent, "reply_to_guest", ("id", id), ("text", "Bonjour Lan,\n<merci>"));
        Assert.False(error, text);
        Assert.Contains("Sent by email to lan@example.com", text);
        Assert.Contains("Already sent", (await CallAsync(agent, "reply_to_guest", ("id", id), ("text", "Bonjour Lan,\n<merci>"))).Text);

        var mail = Assert.Single(_sender.Sent);
        Assert.Equal(("lan@example.com", "Votre message à MapleKiosk", "sales@maplekiosk.ca"), (mail.To, mail.Subject, mail.ReplyTo));
        Assert.Contains("&lt;merci&gt;", mail.Body);
        Assert.Contains("&lt;cost&gt;", mail.Body);

        Assert.DoesNotContain(id, (await CallAsync(agent, "list_guest_messages")).Text);
        Assert.Contains(id, (await CallAsync(agent, "list_guest_messages", ("status", "answered"))).Text);
        var saved = Assert.Single((await _app.Services.GetRequiredService<ChatLog>().GetAsync(id))!.Replies);
        Assert.Equal(Staff, saved.By);
    }

    [Fact]
    public async Task A_guest_without_email_is_texted_and_a_new_message_waits_again()
    {
        var id = await GuestWritesAsync(email: null);
        await using var agent = await AgentAsync();
        Assert.True((await CallAsync(agent, "reply_to_guest", ("id", id), ("text", "Hi"), ("channel", "email"))).Error);
        Assert.False((await CallAsync(agent, "reply_to_guest", ("id", id), ("text", "Hi"))).Error);
        Assert.Equal(("sms", "+15145550199"), (_sender.Sent.Single().Channel, _sender.Sent.Single().To));

        await _app.Services.GetRequiredService<ChatLog>().SaveMessageAsync(id, new GuestContact("Lan", "+15145550199", null, null, null),
            new GuestMessage("sales", false, "One more thing", DateTimeOffset.UtcNow));
        Assert.Contains("One more thing", (await CallAsync(agent, "list_guest_messages")).Text);
    }

    [Fact]
    public async Task A_failed_send_is_reported_and_the_message_still_waits()
    {
        var id = await GuestWritesAsync();
        await using var agent = await AgentAsync();
        _sender.Error = "SendGrid 500";
        var (text, error) = await CallAsync(agent, "reply_to_guest", ("id", id), ("text", "Hi"));
        Assert.True(error);
        Assert.Contains("Not sent: SendGrid 500", text);
        Assert.Contains(id, (await CallAsync(agent, "list_guest_messages")).Text);

        _sender.Error = null;
        Assert.False((await CallAsync(agent, "reply_to_guest", ("id", id), ("text", "Hi"))).Error);
    }

    [Fact]
    public async Task Handled_without_a_reply_leaves_the_waiting_list_and_can_come_back()
    {
        var id = await GuestWritesAsync();
        await using var agent = await AgentAsync();
        await CallAsync(agent, "mark_guest_message_handled", ("id", id));
        Assert.DoesNotContain(id, (await CallAsync(agent, "list_guest_messages")).Text);
        await CallAsync(agent, "mark_guest_message_handled", ("id", id), ("handled", false));
        Assert.Contains(id, (await CallAsync(agent, "list_guest_messages")).Text);
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task Conversations_without_a_message_and_odd_ids_are_not_served()
    {
        var chat = ChatLog.IdFor(null);
        await _app.Services.GetRequiredService<ChatLog>().RecordTranscriptAsync(chat, [new ChatLine("user", "hi", DateTimeOffset.UtcNow, "/")], "en", null, null);
        await using var agent = await AgentAsync();
        foreach (var id in new[] { chat, "../../secrets", "" })
            Assert.True((await CallAsync(agent, "get_guest_message", ("id", id))).Error);
    }

    [Fact]
    public async Task An_agent_writes_and_publishes_an_article()
    {
        await using var agent = await AgentAsync();
        Assert.True((await CallAsync(agent, "publish_blog_post", ("slug", "hello"))).Error);
        var (text, error) = await CallAsync(agent, "save_blog_post", ("slug", "hello"), ("title", "Hello"), ("summary", "Hi."), ("body", "Text."));
        Assert.False(error, text);
        Assert.Contains("draft", text);
        Assert.False((await CallAsync(agent, "publish_blog_post", ("slug", "hello"))).Error);
        Assert.Equal(Staff, (await _app.Services.GetRequiredService<BlogService>().GetAsync("hello"))!.UpdatedBy);
        Assert.Contains("card-disputes-nail-salons", (await CallAsync(agent, "list_blog_posts")).Text);
    }

    [Fact]
    public async Task Muse_writes_articles_and_reaches_nothing_else()
    {
        var id = await GuestWritesAsync();
        var form = AuthorizeRequest("https://agent.meta.ai/api/hatch/oauth/callback");
        // Registers itself first, with the metadata Muse sends.
        using (var r = await _browser.PostAsync("/oauth/register", new StringContent("""
            {"client_name":"Muse","redirect_uris":["https://agent.meta.ai/api/hatch/oauth/callback"],"grant_types":["authorization_code","refresh_token"],
             "response_types":["code"],"token_endpoint_auth_method":"none","scope":"mcp offline_access","something_new":1}
            """, new MediaTypeHeaderValue("application/json"))))
        {
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
            form["client_id"] = S(JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement, "client_id");
        }
        await _browser.GetAsync($"/test-login?email={Staff}&role=Admin");
        var html = await _browser.GetStringAsync(QueryHelpers.AddQueryString("/oauth/authorize", form));
        Assert.Contains("write blog articles", html);
        Assert.DoesNotContain("read the messages guests leave", html);
        var fields = Regex.Matches(html, "<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\"")
            .ToDictionary(m => WebUtility.HtmlDecode(m.Groups[1].Value), m => WebUtility.HtmlDecode(m.Groups[2].Value));
        fields["decision"] = "approve";
        var back = (await _browser.PostAsync("/oauth/authorize", new FormUrlEncodedContent(fields))).Headers.Location!;
        Assert.StartsWith("https://agent.meta.ai/api/hatch/oauth/callback?code=", back.ToString());
        var token = await TokenAsync(("grant_type", "authorization_code"), ("code", QueryHelpers.ParseQuery(back.Query)["code"]!),
            ("redirect_uri", "https://agent.meta.ai/api/hatch/oauth/callback"), ("client_id", "muse"), ("code_verifier", Verifier));

        await using var muse = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(_url + "/mcp"), TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + S(token, "access_token") },
        }));
        Assert.Equal(["get_blog_post", "list_blog_posts", "publish_blog_post", "save_blog_post"], (await muse.ListToolsAsync()).Select(t => t.Name).Order());
        Assert.False((await CallAsync(muse, "save_blog_post", ("slug", "by-muse"), ("title", "T"), ("summary", "S."), ("body", "B."))).Error);
        // Named anyway, a hidden tool is refused.
        foreach (var (tool, args) in new (string, (string, object?)[])[]
        {
            ("list_guest_messages", []), ("get_guest_message", [("id", id)]), ("reply_to_guest", [("id", id), ("text", "Hi")]),
            ("list_blog_comments", []), ("email_blog_post", [("slug", "by-muse")]),
        })
        {
            string said;
            try { var r = await CallAsync(muse, tool, args); Assert.True(r.Error); said = r.Text; }
            catch (ModelContextProtocol.McpException e) { said = e.Message; }
            Assert.DoesNotContain("lan@example.com", said);
        }
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task Muse_can_only_return_to_its_own_address()
    {
        await _browser.GetAsync($"/test-login?email={Staff}&role=Admin");
        var form = AuthorizeRequest("https://evil.example/api/hatch/oauth/callback");
        form["client_id"] = "muse";
        using var r = await _browser.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", form));
        Assert.Null(r.Headers.Location);
        Assert.Contains("redirect URI is not one", await r.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("{\"redirect_uris\":[\"https://agent.meta.ai/api/hatch/oauth/callback\"],\"client_name\":\"Muse\"}", true)]
    [InlineData("{\"redirect_uris\":[\"https://agent.meta.ai/api/hatch/oauth/callback\",\"https://evil.example/cb\"]}", false)]
    [InlineData("{\"redirect_uris\":[\"https://claude.ai/api/mcp/auth_callback\"]}", false)]
    [InlineData("{\"redirect_uris\":[]}", false)]
    [InlineData("[1]", false)]
    [InlineData("not json", false)]
    public async Task Only_Muse_can_register_itself(string body, bool welcome)
    {
        var server = JsonDocument.Parse(await _browser.GetStringAsync("/.well-known/oauth-authorization-server")).RootElement;
        using var r = await _browser.PostAsync(S(server, "registration_endpoint"), new StringContent(body, new MediaTypeHeaderValue("application/json")));
        Assert.Equal(welcome ? HttpStatusCode.Created : HttpStatusCode.BadRequest, r.StatusCode);
        var answer = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
        if (welcome) Assert.Equal(("muse", "none"), (S(answer, "client_id"), S(answer, "token_endpoint_auth_method")));
        else Assert.False(answer.TryGetProperty("client_id", out _));
    }
}
