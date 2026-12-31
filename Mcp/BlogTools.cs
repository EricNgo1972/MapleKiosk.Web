using System.ComponentModel;
using System.Security.Claims;
using MapleKiosk.Web.Services;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace MapleKiosk.Web.Mcp;

public sealed record BlogPostSummary(string Slug, string Title, string Summary, string Status, string? Product, string Language, string Url, bool Editable);
public sealed record BlogPostList(int EmailSubscribers, IReadOnlyList<BlogPostSummary> Posts);
public sealed record BlogPostDetail(string Slug, string Title, string Summary, string Body, string Product, string? Image, string Language, string Status, string Url);
public sealed record BlogCommentList(IReadOnlyList<BlogComment> Comments);

/// <summary>The blog on /mcp: write and publish articles, email them to subscribers, and answer readers' comments. Nothing deletes.</summary>
[McpServerToolType]
public sealed class BlogTools(BlogService blog, IHttpContextAccessor http)
{
    private const string SlugHelp = "The article's slug: the last part of its address.";
    private const string CommentHelp = "The comment's id from list_blog_comments.";

    [McpServerTool(Name = "list_blog_posts", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Every article on the MapleKiosk blog, drafts included, and how many readers subscribe by email.")]
    public Task<BlogPostList> List(CancellationToken ct = default) => McpTools.Run(async () => new BlogPostList(await blog.SubscriberCountAsync(ct),
        (await blog.StoredAsync(drafts: true, ct)).Select(p => new BlogPostSummary(p.Slug, p.Title, p.Summary, Status(p), p.Card.Product, p.Language, BlogService.Url(p.Slug), true))
        .Concat(BlogPosts.All.Select(p => new BlogPostSummary(p.Slug, p.Title, p.Summary, "published", p.Product, p.Language, BlogService.Url(p.Slug), false))).ToList()));

    [McpServerTool(Name = "get_blog_post", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("One article in full, as Markdown. Read it before changing it.")]
    public Task<BlogPostDetail> Get([Description(SlugHelp)] string slug, CancellationToken ct = default) => McpTools.Run(async () =>
    {
        var p = await blog.GetAsync(slug.Trim(), ct) ?? throw new ToolRequestException("No editable article with that slug. See list_blog_posts.");
        return new BlogPostDetail(p.Slug, p.Title, p.Summary, p.Body, p.ProductSlug, p.Image, p.Language, Status(p), BlogService.Url(p.Slug));
    });

    [McpServerTool(Name = "save_blog_post", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Write a new article (saved as a draft; then publish_blog_post) or change one. When changing, leave out what stays the same; " +
                 "a published article changes at once. For owners of coffee shops, restaurants, nail salons and garages. State only what is " +
                 "true of the product; no invented figures or customer quotes.")]
    public Task<string> Save(
        [Description("Lower-case words joined by dashes, e.g. fewer-no-shows. An existing slug changes that article.")] string slug,
        [Description("At most 120 characters.")] string? title = null,
        [Description("One or two sentences for the list, search engines and the email; at most 300 characters.")] string? summary = null,
        [Description("The article in Markdown, without the title. Use ## for sections. HTML is not allowed.")] string? body = null,
        [Description("The product it is about: coffee, nails, restaurants, garage, ai-agent or gift-cards. Blank for none.")] string? product = null,
        [Description("A picture already on this site, as a path: /img/… or /media/…")] string? image = null,
        [Description("The language it is written in: en (default for a new article), fr, vi or ru. It is listed only on that language's blog page.")] string? language = null,
        CancellationToken ct = default) => McpTools.Run(async () =>
    {
        var p = await blog.SaveAsync(slug, title, summary, body, product, image, language, http.HttpContext?.User.FindFirst(ClaimTypes.Email)?.Value ?? "agent", ct);
        return p.PublishedAt is null ? $"Saved as a draft. The team can read it at {BlogService.Url(p.Slug)} when signed in." : $"Saved; the change is live at {BlogService.Url(p.Slug)}.";
    });

    [McpServerTool(Name = "publish_blog_post", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Put an article on the public blog, or take it back to a draft.")]
    public Task<string> Publish([Description(SlugHelp)] string slug, [Description("false takes it off the blog.")] bool published = true,
        CancellationToken ct = default) => McpTools.Run(async () =>
    {
        await blog.PublishAsync(slug.Trim(), published, ct);
        return published ? $"Published: {BlogService.Url(slug.Trim())}. Subscribers are not emailed until email_blog_post." : "Taken off the blog; it is a draft again.";
    });

    [Authorize(Roles = McpBearerAuthenticationHandler.FullAccess)]
    [McpServerTool(Name = "email_blog_post", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Email a published article to everyone who subscribed. It can't be taken back, so check the article first. Calling it again only " +
                 "reaches subscribers who haven't had this article.")]
    public Task<string> Email([Description(SlugHelp)] string slug,
        [Description("A short personal note above the article's title, plain text.")] string? note = null, CancellationToken ct = default) => McpTools.Run(async () =>
    {
        var r = await blog.MailAsync(slug, note, ct);
        return $"{r.Subscribers} subscribers: sent to {r.Sent}, already had it {r.AlreadyHadIt}, failed {r.Failed}." + (r.Failed > 0 ? " Call again later to retry the failed ones." : "");
    });

    [Authorize(Roles = McpBearerAuthenticationHandler.FullAccess)]
    [McpServerTool(Name = "list_blog_comments", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Readers' comments, newest first. Pending ones are hidden from the public until approved. Private questions from readers are in list_guest_messages.")]
    public Task<BlogCommentList> Comments([Description("pending (default), approved, rejected or all.")] string status = CommentStatus.Pending,
        [Description("Only this article.")] string? slug = null, CancellationToken ct = default) => McpTools.Run(async () =>
    {
        var s = status.Trim().ToLowerInvariant();
        if (s != "all" && !CommentStatus.All.Contains(s)) throw new ToolRequestException("status is pending, approved, rejected or all.");
        return new BlogCommentList(await blog.CommentsAsync(s == "all" ? null : s, slug, 100, ct));
    });

    [Authorize(Roles = McpBearerAuthenticationHandler.FullAccess)]
    [McpServerTool(Name = "moderate_blog_comment", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Show a reader's comment under the article, or keep it hidden. Approve honest comments, critical ones too; reject spam, insults and personal details.")]
    public Task<string> Moderate([Description(CommentHelp)] string id, [Description("true shows it, false hides it.")] bool approve, CancellationToken ct = default) =>
        McpTools.Run(async () => { await blog.ModerateAsync(id, approve, ct); return approve ? "Approved: it shows under the article." : "Rejected: it stays hidden."; });

    [Authorize(Roles = McpBearerAuthenticationHandler.FullAccess)]
    [McpServerTool(Name = "reply_to_blog_comment", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Answer a comment publicly as MapleKiosk. It approves the comment, and emails the reader if they left an address.")]
    public Task<string> Reply([Description(CommentHelp)] string id, [Description("The answer, plain text, at most 2000 characters.")] string text, CancellationToken ct = default) =>
        McpTools.Run(() => blog.ReplyAsync(id, text, ct));

    private static string Status(StoredPost p) => p.PublishedAt is null ? "draft" : "published";
}
