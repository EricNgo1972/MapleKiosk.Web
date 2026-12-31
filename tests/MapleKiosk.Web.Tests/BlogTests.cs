using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using MapleKiosk.Web.Assistant;
using MapleKiosk.Web.Components;
using MapleKiosk.Web.Mcp;
using MapleKiosk.Web.Services;
using MapleShop.UI;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MapleKiosk.Web.Tests;

/// <summary>The blog: the rules in <see cref="BlogService"/>, and the real pages and forms over HTTP. No live storage, no real email.</summary>
public sealed class BlogTests : IAsyncLifetime
{
    private const string By = "agent@example.com";
    private const string HandMade = "card-disputes-nail-salons";

    private sealed class Mail : IGuestSender
    {
        public readonly List<(string To, string Subject, string Html, string? Stop)> Sent = [];
        public Func<string, string?> Error = _ => null;

        public Task<string?> EmailAsync(string to, string subject, string html, string replyTo, string? unsubscribeUrl = null)
        {
            var error = Error(to);
            if (error is null) Sent.Add((to, subject, html, unsubscribeUrl));
            return Task.FromResult(error);
        }

        public Task<string?> SmsAsync(string phone, string text, CancellationToken ct) => throw new InvalidOperationException();
    }

    static BlogTests()
    {
        foreach (var name in new[] { "STORAGE_CONNECTION_STRING", "SENDGRID_API_KEY", "TWILIO_ACCOUNT_SID", "TWILIO_AUTH_TOKEN" })
            Environment.SetEnvironmentVariable(name, null); // this process only
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"blog-{Guid.NewGuid():N}");
    private readonly Mail _mail = new();
    private WebApplication _app = null!;
    private HttpClient _reader = null!;
    private BlogService Blog => _app.Services.GetRequiredService<BlogService>();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        var b = WebApplication.CreateBuilder(new WebApplicationOptions
        { ContentRootPath = _root, ApplicationName = typeof(SiteMcp).Assembly.GetName().Name, EnvironmentName = "Test" });
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddRazorComponents().AddInteractiveServerComponents();
        b.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        b.Services.AddAuthorization();
        b.Services.AddCascadingAuthenticationState();
        b.Services.AddHttpContextAccessor();
        b.Services.AddScoped<CartService>().AddScoped<LocalizationService>();
        b.Services.AddSingleton<DemoLinkStore>().AddSingleton<UserDirectory>().AddSingleton<TrialSignupService>().AddSingleton<EmailService>().AddSingleton<FamilyAppCatalog>();
        b.Services.AddSingleton<MapleKiosk.Web.Shop.Payments.StripeTestMode>();
        b.Services.AddMapleShopUi(_ => { });
        b.Services.AddWebsiteAssistant();
        b.Services.AddSingleton<IGuestSender>(_mail);

        _app = b.Build();
        // A page that breaks says why in the test's output, not just "500".
        _app.Use(async (http, next) =>
        {
            try { await next(); }
            catch (Exception ex) when (!http.Response.HasStarted) { http.Response.StatusCode = 500; await http.Response.WriteAsync(ex.ToString()); }
        });
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.UseAntiforgery();
        _app.MapGet("/test-login", (HttpContext http) => http.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.Email, "x@spc-technology.com"), new(ClaimTypes.Role, "Admin")], CookieAuthenticationDefaults.AuthenticationScheme))));
        _app.MapBlog();
        _app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        await _app.StartAsync();
        _reader = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        _reader.Dispose();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private SiteDb Db() => new(Path.Combine(ChatLog.DataFolder(_app.Services.GetRequiredService<IWebHostEnvironment>()), "maplekiosk.db"));

    private Task<StoredPost> WriteAsync(string slug = "fewer-no-shows", string body = "## Why\n\nBecause **deposits** work.", string? language = null) =>
        Blog.SaveAsync(slug, "Fewer <no-shows>", "How deposits help.", body, "nails", null, language, By, default);

    private async Task PublishedAsync(string slug = "fewer-no-shows") { await WriteAsync(slug); await Blog.PublishAsync(slug, true, default); }

    private async Task<string> SubscriberAsync(string email)
    {
        Assert.True(await Blog.SubscribeAsync(email, "/blog"));
        var key = Regex.Match(_mail.Sent.Last(m => m.To == email).Html, "confirm\\?key=([0-9a-f]+)").Groups[1].Value;
        Assert.True(await Blog.ConfirmAsync(key));
        return key;
    }

    /// <summary>Posts one of the page's forms the way a browser does: its own hidden fields, plus what the reader typed.</summary>
    private async Task<string> SubmitAsync(string page, string form, params (string, string)[] typed)
    {
        using var got = await _reader.GetAsync(page);
        var html = await got.Content.ReadAsStringAsync();
        Assert.True(got.IsSuccessStatusCode, html);
        var body = Regex.Matches(html, "<form.*?</form>", RegexOptions.Singleline).Select(m => m.Value).Single(f => f.Contains($"value=\"{form}\""));
        var fields = Regex.Matches(body, "<input[^>]*type=\"hidden\"[^>]*>").Select(m => m.Value)
            .ToDictionary(i => Regex.Match(i, "name=\"([^\"]*)\"").Groups[1].Value, i => WebUtility.HtmlDecode(Regex.Match(i, "value=\"([^\"]*)\"").Groups[1].Value));
        foreach (var (name, value) in typed) fields["Model." + name] = value;
        using var r = await _reader.PostAsync(page, new FormUrlEncodedContent(fields));
        return WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync());
    }

    // ---- articles ----

    [Fact]
    public async Task A_draft_is_for_the_team_and_a_published_article_for_everyone()
    {
        await WriteAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await _reader.GetAsync("/blog/fewer-no-shows")).StatusCode);
        Assert.DoesNotContain("fewer-no-shows", await _reader.GetStringAsync("/blog"));
        Assert.DoesNotContain("fewer-no-shows", await _reader.GetStringAsync("/blog/sitemap.xml"));

        using (var team = new HttpClient { BaseAddress = _reader.BaseAddress })
        {
            await team.GetAsync("/test-login");
            Assert.Contains("Draft: only the team", await team.GetStringAsync("/blog/fewer-no-shows"));
        }

        await Blog.PublishAsync("fewer-no-shows", true, default);
        var page = await _reader.GetStringAsync("/blog/fewer-no-shows");
        Assert.Contains("<strong>deposits</strong>", page);
        Assert.Contains("Fewer &lt;no-shows&gt;", page);
        Assert.Contains("/blog/fewer-no-shows", await _reader.GetStringAsync("/blog"));
        Assert.Contains("https://www.maplekiosk.ca/blog/fewer-no-shows", await _reader.GetStringAsync("/blog/sitemap.xml"));

        await Blog.PublishAsync("fewer-no-shows", false, default);
        Assert.Equal(HttpStatusCode.NotFound, (await _reader.GetAsync("/blog/fewer-no-shows")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _reader.GetAsync("/blog/never-written")).StatusCode);
    }

    [Fact]
    public async Task Each_language_lists_its_own_articles()
    {
        await PublishedAsync();
        await WriteAsync("khach-goi", language: "vi");
        await Blog.PublishAsync("khach-goi", true, default);
        await Blog.SaveAsync("khach-goi", "Tiêu đề", null, null, null, null, null, By, default); // a change keeps the language

        var en = await _reader.GetStringAsync("/blog");
        Assert.Contains("/blog/fewer-no-shows", en);
        Assert.DoesNotContain("khach-goi", en);
        var vi = await _reader.GetStringAsync("/vi/blog");
        Assert.Contains("/blog/khach-goi", vi);
        Assert.DoesNotContain("fewer-no-shows", vi);
        var fr = WebUtility.HtmlDecode(await _reader.GetStringAsync("/fr/blog"));
        Assert.Contains("Pas encore d'articles", fr);
        Assert.DoesNotContain("blog-card", fr);

        var article = await _reader.GetStringAsync("/blog/khach-goi");
        Assert.Contains("lang=\"vi\"", article);
        Assert.Contains("href=\"/vi/blog\"", article);
        Assert.Contains("href=\"/fr/blog\"", article); // the language switch stays on the blog
        await Assert.ThrowsAsync<ToolRequestException>(() => WriteAsync("hallo", language: "de"));
    }

    [Fact]
    public async Task Articles_from_before_languages_were_kept_are_English()
    {
        await PublishedAsync();
        await Db().ExecAsync("ALTER TABLE blog_posts DROP COLUMN lang; PRAGMA user_version=4;", default);
        Db(); // opening it upgrades it
        Assert.Equal("en", (await Blog.GetAsync("fewer-no-shows"))!.Language);
    }

    [Fact]
    public async Task A_month_lists_only_its_articles()
    {
        await PublishedAsync(); // this month; the hand-made one is from December 2026
        await Db().ExecAsync("UPDATE blog_posts SET published_at = '2026-11-15T12:00:00.0000000Z';", default);

        var all = await _reader.GetStringAsync("/blog");
        Assert.Contains("src=\"/img/blog/card-disputes.png\"", all); // the card's picture
        Assert.Contains("month=2026-11", all);
        Assert.Contains("month=2026-12", all);
        var november = await _reader.GetStringAsync("/blog?month=2026-11");
        Assert.Contains("/blog/fewer-no-shows", november);
        Assert.DoesNotContain(HandMade, november);
        Assert.Contains(HandMade, await _reader.GetStringAsync("/blog?month=nonsense")); // an unknown month lists all
    }

    [Fact]
    public async Task Changing_one_field_keeps_the_others_and_stays_published()
    {
        await PublishedAsync();
        var p = await Blog.SaveAsync("fewer-no-shows", "New title", null, null, null, null, null, By, default);
        Assert.Equal(("New title", "How deposits help.", "nails"), (p.Title, p.Summary, p.ProductSlug));
        Assert.NotNull((await Blog.GetAsync("fewer-no-shows"))!.PublishedAt);
    }

    [Theory]
    [InlineData("Bad Slug", "nails", null)]
    [InlineData("unsubscribe", "nails", null)]
    [InlineData(HandMade, "nails", null)]
    [InlineData("ok", "no-such-product", null)]
    [InlineData("ok", "nails", "https://evil.example/x.png")]
    [InlineData("ok", "nails", "//evil.example/x.png")]
    public async Task Refuses_what_cannot_be_an_article(string slug, string product, string? image) =>
        await Assert.ThrowsAsync<ToolRequestException>(() => Blog.SaveAsync(slug, "t", "s", "b", product, image, null, By, default));

    [Theory]
    [InlineData("<script>alert(1)</script>", "<script")]
    [InlineData("a <img src=x onerror=alert(1)>", "<img")]
    [InlineData("[x](javascript:alert(1))", "javascript:")]
    [InlineData("[x][r]\n\n[r]: javascript:alert(1)", "javascript:")]
    [InlineData("<javascript:alert(1)>", "href=\"javascript:")]
    [InlineData("[x](data:text/html,hi)", "data:")]
    [InlineData("![x](https://evil.example/p.png)", "evil.example")]
    [InlineData("# Big", "<h1")]
    public void Markdown_cannot_carry_code_or_outside_pictures(string markdown, string never) =>
        Assert.DoesNotContain(never, BlogMarkdown.ToHtml(markdown));

    [Fact]
    public void Markdown_keeps_ordinary_links() =>
        Assert.Contains("href=\"https://example.com/a\"", BlogMarkdown.ToHtml("[x](https://example.com/a) ![y](/img/blog/card-disputes.png)"));

    // ---- comments and questions ----

    [Theory]
    [InlineData("/blog/fewer-no-shows")]
    [InlineData("/blog/" + HandMade)]
    public async Task A_comment_waits_for_approval_then_shows_with_our_answer(string page)
    {
        await PublishedAsync();
        Assert.Contains("once we've read it", await SubmitAsync(page, "blog-talk", ("Kind", "comment"), ("Name", "Lan"), ("Email", "lan@example.com"), ("Text", "Does it <b>work</b>?")));
        Assert.DoesNotContain("Does it", await _reader.GetStringAsync(page));

        var c = Assert.Single(await Blog.CommentsAsync(CommentStatus.Pending, null, 10));
        Assert.Contains("reader was emailed", await Blog.ReplyAsync(c.Id, "Yes, it does.", default));
        Assert.Contains("already posted", await Blog.ReplyAsync(c.Id, "Yes, it does.", default));
        Assert.Equal("lan@example.com", Assert.Single(_mail.Sent).To);

        var html = await _reader.GetStringAsync(page);
        Assert.Contains("Does it &lt;b&gt;work&lt;/b&gt;?", html);
        Assert.Contains("Yes, it does.", html);
        Assert.DoesNotContain("lan@example.com", html);

        await Blog.ModerateAsync(c.Id, false, default);
        html = await _reader.GetStringAsync(page);
        Assert.DoesNotContain("Yes, it does.", html); // the answer goes with its comment
    }

    [Fact]
    public async Task A_private_question_joins_the_guest_messages_and_is_not_shown()
    {
        await PublishedAsync();
        const string page = "/blog/fewer-no-shows";
        Assert.Contains("leave your email", await SubmitAsync(page, "blog-talk", ("Kind", "question"), ("Name", "Lan"), ("Text", "How much is it?")));
        Assert.Contains("answer you by email", await SubmitAsync(page, "blog-talk", ("Kind", "question"), ("Name", "Lan"), ("Email", "lan@example.com"), ("Text", "How much is it?")));

        var m = Assert.Single(await _app.Services.GetRequiredService<GuestInbox>().ListAsync(1, GuestInbox.Waiting, default));
        Assert.Equal(("lan@example.com", "How much is it?", page), (m.Contact!.Email, m.TakenMessages[0].Text, m.LastPage));
        Assert.Empty(await Blog.CommentsAsync(null, null, 10));
    }

    [Fact]
    public async Task The_forms_answer_in_the_articles_language()
    {
        await WriteAsync("khach-goi", language: "vi");
        await Blog.PublishAsync("khach-goi", true, default);
        const string page = "/blog/khach-goi";
        var html = WebUtility.HtmlDecode(await _reader.GetStringAsync(page));
        Assert.Contains("Bình luận hoặc hỏi chúng tôi", html);
        Assert.Contains("Nhận bài mới qua email", html);

        var refused = await SubmitAsync(page, "blog-talk", ("Kind", "comment"), ("Name", ""), ("Email", "x"), ("Text", "a"));
        foreach (var error in new[] { "Vui lòng nhập tên", "Vui lòng nhập đúng địa chỉ email", "Vui lòng viết từ 3" }) Assert.Contains(error, refused);
        Assert.Contains("Vui lòng nhập đúng địa chỉ email", await SubmitAsync("/vi/blog", "blog-subscribe", ("Email", "x")));
        Assert.Contains("link để xác nhận", await SubmitAsync("/vi/blog", "blog-subscribe", ("Email", "lan@example.com")));

        Assert.Contains("trả lời qua email", await SubmitAsync(page, "blog-talk", ("Kind", "question"), ("Name", "Lan"), ("Email", "lan@example.com"), ("Text", "Giá bao nhiêu?")));
        Assert.Equal("vi", Assert.Single(await _app.Services.GetRequiredService<GuestInbox>().ListAsync(1, GuestInbox.Waiting, default)).Lang);
    }

    [Fact]
    public async Task A_bot_and_a_flood_are_held_back()
    {
        await PublishedAsync();
        const string page = "/blog/fewer-no-shows";
        await SubmitAsync(page, "blog-talk", ("Kind", "comment"), ("Name", "Bot"), ("Text", "spam"), ("Website", "http://spam"));
        Assert.Empty(await Blog.CommentsAsync(null, null, 10));
        for (var i = 0; i < 6; i++) await SubmitAsync(page, "blog-talk", ("Kind", "comment"), ("Name", "Lan"), ("Text", $"comment {i}"));
        Assert.Equal(4, (await Blog.CommentsAsync(null, null, 10)).Count);
    }

    // ---- subscribers ----

    [Fact]
    public async Task Subscribing_takes_the_form_the_email_and_the_button()
    {
        Assert.Contains("Check your inbox", await SubmitAsync("/blog", "blog-subscribe", ("Email", "Lan@Example.com")));
        Assert.Contains("Check your inbox", await SubmitAsync("/blog", "blog-subscribe", ("Email", "lan@example.com")));
        var link = Regex.Match(Assert.Single(_mail.Sent).Html, "/blog/confirm\\?key=[0-9a-f]+").Value; // asked twice, emailed once

        Assert.Contains("Yes, subscribe me", await _reader.GetStringAsync(link)); // a mail scanner opening the link
        Assert.Equal(0, await Blog.SubscriberCountAsync());
        await _reader.PostAsync(link, null);
        Assert.Equal(1, await Blog.SubscriberCountAsync());

        var stop = link.Replace("confirm", "unsubscribe");
        await _reader.GetStringAsync(stop);
        Assert.Equal(1, await Blog.SubscriberCountAsync());
        using var oneClick = await _reader.PostAsync(stop, new FormUrlEncodedContent(new Dictionary<string, string> { ["List-Unsubscribe"] = "One-Click" }));
        Assert.Equal(HttpStatusCode.OK, oneClick.StatusCode);
        Assert.Equal(0, await Blog.SubscriberCountAsync());
        Assert.False(await Blog.ConfirmAsync(link.Split('=')[1])); // the old link can't bring them back
    }

    [Fact]
    public async Task An_article_goes_once_to_each_confirmed_subscriber()
    {
        await PublishedAsync();
        await SubscriberAsync("a@example.com");
        var gone = await SubscriberAsync("b@example.com");
        await SubscriberAsync("c@example.com");
        await Blog.UnsubscribeAsync(gone);
        await Blog.SubscribeAsync("unconfirmed@example.com", "/blog");
        _mail.Sent.Clear();

        _mail.Error = to => to.StartsWith("c@") ? "refused" : null;
        Assert.Equal(new MailingResult(2, 1, 1, 0), await Blog.MailAsync("fewer-no-shows", "Hi <all>", default));
        _mail.Error = _ => null;
        Assert.Equal(new MailingResult(2, 1, 0, 1), await Blog.MailAsync("fewer-no-shows", null, default));
        Assert.Equal(new MailingResult(2, 0, 0, 2), await Blog.MailAsync("fewer-no-shows", null, default));

        Assert.Equal(["a@example.com", "c@example.com"], _mail.Sent.Select(m => m.To));
        Assert.Contains("Hi &lt;all&gt;", _mail.Sent[0].Html);
        Assert.All(_mail.Sent, m =>
        {
            Assert.StartsWith("https://www.maplekiosk.ca/blog/unsubscribe?key=", m.Stop);
            Assert.Contains(m.Stop!, m.Html);
            Assert.Contains("507 Rue Montcalm", m.Html);
        });
    }

    [Fact]
    public async Task A_draft_is_never_emailed()
    {
        await WriteAsync();
        await SubscriberAsync("a@example.com");
        await Assert.ThrowsAsync<ToolRequestException>(() => Blog.MailAsync("fewer-no-shows", null, default));
    }
}
