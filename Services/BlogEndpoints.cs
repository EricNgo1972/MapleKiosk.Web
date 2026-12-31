using System.Security;
using System.Text;
using MapleKiosk.Web.Assistant;
using MapleKiosk.Web.Components;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MapleKiosk.Web.Services;

/// <summary>
/// The blog's addresses that aren't articles: the sitemap of stored ones (robots.txt names it) and the confirm and
/// unsubscribe links of its emails. Opening a link only shows a button, because mail scanners open every link; the button,
/// or a mail program's own Unsubscribe (RFC 8058, a POST to the same address), does it.
/// </summary>
public static class BlogEndpoints
{
    public static IServiceCollection AddBlog(this IServiceCollection services) =>
        services.AddSingleton<BlogReaders>().AddSingleton(sp => new BlogService(
            new SiteDb(Path.Combine(ChatLog.DataFolder(sp.GetRequiredService<IWebHostEnvironment>()), "maplekiosk.db")),
            sp.GetRequiredService<Mcp.IGuestSender>(), sp.GetRequiredService<ILogger<BlogService>>()));

    public static void MapBlog(this IEndpointRouteBuilder app)
    {
        app.MapGet("/blog/sitemap.xml", async (BlogService blog, CancellationToken ct) =>
        {
            var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n");
            foreach (var p in await blog.StoredAsync(drafts: false, ct))
                xml.Append($"  <url><loc>{SecurityElement.Escape(BlogService.Url(p.Slug))}</loc><lastmod>{p.UpdatedAt:yyyy-MM-dd}</lastmod></url>\n");
            return Results.Text(xml.Append("</urlset>\n").ToString(), "application/xml", Encoding.UTF8);
        }).AllowAnonymous();

        // The key in the link is the only credential, and no cookie is read: nothing for antiforgery to protect.
        app.MapGet("/blog/confirm", (string? key) => Page("Subscribe to the MapleKiosk blog?", "We'll email you when there is a new article. You can stop any time.", "Yes, subscribe me", "/blog/confirm", key)).AllowAnonymous();
        app.MapPost("/blog/confirm", async (string? key, BlogService blog, CancellationToken ct) => await blog.ConfirmAsync(key ?? "", ct)
            ? Page("You're subscribed", "Thank you! The next article will come to your inbox.")
            : Page("This link is no longer good", "Subscribe again at the bottom of any article.")).AllowAnonymous().DisableAntiforgery();
        app.MapGet("/blog/unsubscribe", (string? key) => Page("Stop the blog emails?", "You won't get new articles by email any more.", "Unsubscribe", "/blog/unsubscribe", key)).AllowAnonymous();
        app.MapPost("/blog/unsubscribe", async (string? key, BlogService blog, CancellationToken ct) =>
        {
            await blog.UnsubscribeAsync(key ?? "", ct);
            return Page("You're unsubscribed", "You won't get blog emails any more.");
        }).AllowAnonymous().DisableAntiforgery();
    }

    private static IResult Page(string title, string text, string? button = null, string? path = null, string? key = null) =>
        new RazorComponentResult<BlogSubscriptionPage>(new Dictionary<string, object?>
        { ["Title"] = title, ["Text"] = text, ["Button"] = button, ["Action"] = path is null ? null : $"{path}?key={Uri.EscapeDataString(key ?? "")}" });
}

/// <summary>Holds back a visitor who sends too much from the blog's forms (apart from the assistant's own limits).</summary>
public sealed class BlogReaders
{
    private readonly VisitorLimiter _limiter = new();

    public bool TooMany(HttpContext? http) => http is not null && _limiter.OverLimit(AssistantEndpoints.Visitor(http), perMinute: 4, perDay: 20, sitePerDay: 500);
}
