using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MapleKiosk.Web.Assistant;
using MapleKiosk.Web.Mcp;
using Microsoft.Data.Sqlite;

namespace MapleKiosk.Web.Services;

/// <summary>An article kept in the site database. <see cref="PublishedAt"/> null = a draft, seen only by the team.</summary>
public sealed record StoredPost(string Slug, string Title, string Summary, string Body, string ProductSlug, string? Image,
    DateTimeOffset? PublishedAt, DateTimeOffset UpdatedAt, string UpdatedBy, string Language)
{
    public BlogPost Card => new(Slug, Title, Summary,
        DateOnly.FromDateTime(LocalClock.Now(PublishedAt ?? UpdatedAt).DateTime),
        SiteProducts.All.FirstOrDefault(p => p.Slug == ProductSlug)?.Name ?? "MapleKiosk", ProductSlug,
        Math.Max(1, (int)Math.Round(Body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length / 200.0)), Language, Image);
}

public static class CommentStatus
{
    public const string Pending = "pending", Approved = "approved", Rejected = "rejected";
    public static readonly string[] All = [Pending, Approved, Rejected];
}

/// <summary>A reader's comment, or the team's answer to one (<see cref="IsTeam"/>, <see cref="ParentId"/>).</summary>
public sealed record BlogComment(string Id, string Slug, string? ParentId, string Name, string? Email, string Body,
    string Status, bool IsTeam, DateTimeOffset At);

public sealed record MailingResult(int Subscribers, int Sent, int Failed, int AlreadyHadIt);

/// <summary>
/// The blog's articles, comments and email subscribers (tables <c>blog_*</c> of <see cref="SiteDb"/>). Articles written
/// as pages (<see cref="BlogPosts"/>) appear beside the stored ones and take comments too, but can't be edited here.
/// <para>Subscribers are emailed only after confirming by email, every mailing carries an unsubscribe link and the
/// company's address (Canada's anti-spam law), and nobody gets the same article twice.</para>
/// </summary>
public sealed partial class BlogService(SiteDb db, IGuestSender sender, ILogger<BlogService> logger)
{
    public const int MaxComment = 2000;
    public static readonly string[] Languages = ["en", "fr", "vi", "ru"];
    private static readonly string[] ReservedSlugs = ["confirm", "unsubscribe", "sitemap"];
    private static readonly TimeSpan ConfirmAgainAfter = TimeSpan.FromHours(1);

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SlugShape();

    private readonly SemaphoreSlim _mailing = new(1, 1);
    private readonly SemaphoreSlim _replying = new(1, 1);

    // ---- articles ----

    private const string PostColumns = "slug, title, summary, body, product, image, published_at, updated_at, updated_by, lang";

    /// <summary>Stored articles, newest first (drafts by last change).</summary>
    public Task<List<StoredPost>> StoredAsync(bool drafts, CancellationToken ct = default) => db.QueryAsync(
        $"SELECT {PostColumns} FROM blog_posts {(drafts ? "" : "WHERE published_at IS NOT NULL")} ORDER BY COALESCE(published_at, updated_at) DESC;",
        ReadPost, ct);

    public async Task<StoredPost?> GetAsync(string slug, CancellationToken ct = default) =>
        (await db.QueryAsync($"SELECT {PostColumns} FROM blog_posts WHERE slug = $slug;", ReadPost, ct, ("$slug", slug))).FirstOrDefault();

    /// <summary>What /blog lists: published articles of both kinds, newest first.</summary>
    public async Task<List<BlogPost>> PublishedAsync(CancellationToken ct = default) =>
        (await StoredAsync(false, ct)).Select(p => p.Card).Concat(BlogPosts.All).OrderByDescending(p => p.Published).ToList();

    /// <summary>The published article, or an error the caller can read.</summary>
    private async Task<BlogPost> LiveAsync(string slug, CancellationToken ct) =>
        BlogPosts.All.FirstOrDefault(p => p.Slug == slug)
        ?? (await GetAsync(slug, ct) is { PublishedAt: not null } p ? p.Card
            : throw new ToolRequestException("No published article with that slug. See list_blog_posts."));

    /// <summary>Creates a draft, or changes an article: fields left null stay as they are. A published one changes at once.</summary>
    public async Task<StoredPost> SaveAsync(string slug, string? title, string? summary, string? body, string? product, string? image,
        string? language, string by, CancellationToken ct)
    {
        slug = slug.Trim();
        if (slug.Length > 80 || !SlugShape().IsMatch(slug)) throw new ToolRequestException("slug: lower-case words joined by dashes, at most 80 characters, e.g. fewer-no-shows.");
        if (ReservedSlugs.Contains(slug)) throw new ToolRequestException("That slug is used by the site. Pick another.");
        if (BlogPosts.All.Any(p => p.Slug == slug)) throw new ToolRequestException("That article is a hand-made page and can't be edited here. Pick another slug.");

        var old = await GetAsync(slug, ct);
        var p = new StoredPost(slug,
            Text("title", title ?? old?.Title, 120), Text("summary", summary ?? old?.Summary, 300), Text("body", body ?? old?.Body, 60_000),
            (product ?? old?.ProductSlug ?? "").Trim(), (image ?? old?.Image)?.Trim() is { Length: > 0 } i ? i : null,
            old?.PublishedAt, DateTimeOffset.UtcNow, by, (language ?? old?.Language ?? "en").Trim().ToLowerInvariant());
        if (!Languages.Contains(p.Language)) throw new ToolRequestException($"language is one of: {string.Join(", ", Languages)}.");
        if (p.ProductSlug != "" && SiteProducts.All.All(x => x.Slug != p.ProductSlug))
            throw new ToolRequestException($"product is blank or one of: {string.Join(", ", SiteProducts.All.Select(x => x.Slug))}.");
        if (p.Image is not null && !BlogMarkdown.OnThisSite(p.Image))
            throw new ToolRequestException("image is a path on this site, such as /img/blog/card-disputes.png.");

        await db.ExecAsync("""
            INSERT INTO blog_posts (slug, title, summary, body, product, image, created_at, updated_at, updated_by, lang)
            VALUES ($slug, $title, $summary, $body, $product, $image, $now, $now, $by, $lang)
            ON CONFLICT(slug) DO UPDATE SET title = $title, summary = $summary, body = $body, product = $product, image = $image,
                updated_at = $now, updated_by = $by, lang = $lang;
            """, ct, ("$slug", slug), ("$title", p.Title), ("$summary", p.Summary), ("$body", p.Body), ("$product", p.ProductSlug),
            ("$image", (object?)p.Image ?? DBNull.Value), ("$now", Iso(p.UpdatedAt)), ("$by", by), ("$lang", p.Language));
        return p;
    }

    /// <summary>Puts an article on /blog, or takes it back to a draft. The first publication's date is not kept once taken back.</summary>
    public async Task PublishAsync(string slug, bool publish, CancellationToken ct)
    {
        var n = await db.ExecAsync(publish
            ? "UPDATE blog_posts SET published_at = COALESCE(published_at, $now) WHERE slug = $slug;"
            : "UPDATE blog_posts SET published_at = NULL WHERE slug = $slug;", ct, ("$slug", slug), ("$now", Iso(DateTimeOffset.UtcNow)));
        if (n == 0) throw new ToolRequestException("No article with that slug that can be changed here. See list_blog_posts.");
        logger.LogInformation("Blog: {Slug} {Change}.", slug, publish ? "published" : "taken back to a draft");
    }

    private static string Text(string what, string? value, int max)
    {
        var v = value?.Trim() ?? "";
        if (v.Length == 0) throw new ToolRequestException($"{what} is required for a new article.");
        return v.Length <= max ? v : throw new ToolRequestException($"{what} is too long: {v.Length} characters, at most {max}.");
    }

    private static StoredPost ReadPost(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
        r.GetString(4), Str(r, 5), Str(r, 6) is { } at ? Time(at) : null, Time(r.GetString(7)), r.GetString(8), r.GetString(9));

    // ---- comments ----

    private const string CommentColumns = "id, slug, parent_id, name, email, body, status, is_team, at";

    /// <summary>What readers see under an article, oldest first.</summary>
    public Task<List<BlogComment>> ApprovedAsync(string slug, CancellationToken ct = default) => db.QueryAsync(
        $"SELECT {CommentColumns} FROM blog_comments WHERE slug = $slug AND status = 'approved' ORDER BY at;", ReadComment, ct, ("$slug", slug));

    /// <summary>Comments for the team, newest first; every article and status when null.</summary>
    public Task<List<BlogComment>> CommentsAsync(string? status, string? slug, int limit, CancellationToken ct = default) => db.QueryAsync(
        $"""
        SELECT {CommentColumns} FROM blog_comments
        WHERE ($status = '' OR status = $status) AND ($slug = '' OR slug = $slug) ORDER BY at DESC LIMIT $limit;
        """, ReadComment, ct, ("$status", status ?? ""), ("$slug", slug ?? ""), ("$limit", limit));

    /// <summary>Keeps a reader's comment, hidden until approved.</summary>
    public async Task AddCommentAsync(string slug, string name, string? email, string body, CancellationToken ct = default)
    {
        await LiveAsync(slug, ct);
        await InsertAsync(new(NewId(), slug, null, name.Trim(), string.IsNullOrWhiteSpace(email) ? null : email.Trim(), body.Trim(),
            CommentStatus.Pending, false, DateTimeOffset.UtcNow), ct);
    }

    public async Task ModerateAsync(string id, bool approve, CancellationToken ct)
    {
        if (await db.ExecAsync("UPDATE blog_comments SET status = $status WHERE id = $id;", ct,
                ("$id", id.Trim()), ("$status", approve ? CommentStatus.Approved : CommentStatus.Rejected)) == 0)
            throw new ToolRequestException("No comment with that id. See list_blog_comments.");
    }

    /// <summary>Answers a comment publicly as MapleKiosk (approving it), and emails the reader when they left an address.</summary>
    public async Task<string> ReplyAsync(string id, string? text, CancellationToken ct)
    {
        text = (text ?? "").Trim();
        if (text.Length is 0 or > MaxComment) throw new ToolRequestException($"The reply must be 1 to {MaxComment} characters.");
        await _replying.WaitAsync(ct);
        try
        {
            var c = (await db.QueryAsync($"SELECT {CommentColumns} FROM blog_comments WHERE id = $id;", ReadComment, ct, ("$id", id.Trim()))).FirstOrDefault();
            if (c is null || c.IsTeam) throw new ToolRequestException("No reader's comment with that id. See list_blog_comments.");
            var post = await LiveAsync(c.Slug, ct);
            if ((await db.QueryAsync("SELECT 1 FROM blog_comments WHERE parent_id = $id AND body = $body;", _ => true, ct, ("$id", c.Id), ("$body", text))).Count > 0)
                return "That reply is already posted; not posted again.";

            await ModerateAsync(c.Id, true, ct);
            await InsertAsync(new(NewId(), c.Slug, c.Id, "MapleKiosk", null, text, CommentStatus.Approved, true, DateTimeOffset.UtcNow), ct);

            if (!MailAddress.TryCreate(c.Email, out var to)) return "Reply posted under the article. The reader left no email, so they were not notified.";
            var url = Url(c.Slug);
            var error = await sender.EmailAsync(to.Address, $"MapleKiosk answered your comment on “{post.Title}”", Page($"""
                <div style="white-space:pre-wrap">{E(text)}</div>
                <blockquote style="font-size:13px;color:#666;border-left:3px solid #ddd;margin:24px 0;padding:4px 12px;white-space:pre-wrap">{E(c.Body)}</blockquote>
                <p><a href="{url}#comments">See it under the article</a></p>
                """, "You get this one email because you left your address with your comment."), "sales@maplekiosk.ca");
            return error is null ? "Reply posted under the article, and the reader was emailed." : $"Reply posted under the article, but the email to the reader failed: {error}";
        }
        finally { _replying.Release(); }
    }

    private Task InsertAsync(BlogComment c, CancellationToken ct) => db.ExecAsync($"""
        INSERT INTO blog_comments ({CommentColumns}) VALUES ($id, $slug, $parent, $name, $email, $body, $status, $team, $at);
        """, ct, ("$id", c.Id), ("$slug", c.Slug), ("$parent", (object?)c.ParentId ?? DBNull.Value), ("$name", c.Name),
        ("$email", (object?)c.Email ?? DBNull.Value), ("$body", c.Body), ("$status", c.Status), ("$team", c.IsTeam ? 1 : 0), ("$at", Iso(c.At)));

    private static BlogComment ReadComment(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), Str(r, 2), r.GetString(3), Str(r, 4),
        r.GetString(5), r.GetString(6), r.GetInt32(7) == 1, Time(r.GetString(8)));

    // ---- subscribers ----

    public async Task<int> SubscriberCountAsync(CancellationToken ct = default) =>
        (await db.QueryAsync("SELECT COUNT(*) FROM blog_subscribers WHERE status = 'active';", r => r.GetInt32(0), ct)).Single();

    /// <summary>
    /// Asks the address to confirm. True as well when it is already subscribed, or was asked within the hour: the page
    /// says the same thing, so nobody can test who reads the blog or flood an inbox. False when the email failed.
    /// </summary>
    public async Task<bool> SubscribeAsync(string address, string page, CancellationToken ct = default)
    {
        if (!MailAddress.TryCreate(address.Trim(), out var parsed)) return false;
        var email = parsed.Address.ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        // One statement decides who sends, so two requests at once send one email.
        var due = await db.ExecAsync("""
            INSERT INTO blog_subscribers (email, key, status, page, asked_at) VALUES ($email, $key, 'pending', $page, $now)
            ON CONFLICT(email) DO UPDATE SET key = $key, status = 'pending', page = $page, asked_at = $now
            WHERE status <> 'active' AND asked_at < $before;
            """, ct, ("$email", email), ("$key", key), ("$page", page), ("$now", Iso(now)), ("$before", Iso(now - ConfirmAgainAfter)));
        if (due == 0) return true;

        var error = await sender.EmailAsync(email, "Confirm your subscription to the MapleKiosk blog", Page($"""
            <p>Someone, hopefully you, asked to get new MapleKiosk blog articles at this address.</p>
            <p><a href="{SiteHost.Root}blog/confirm?key={key}" style="display:inline-block;padding:12px 20px;background:#c0392b;color:#fff;text-decoration:none;border-radius:8px">Yes, subscribe me</a></p>
            """, "If it wasn't you, ignore this email: you won't get another."), "sales@maplekiosk.ca");
        if (error is null) return true;
        logger.LogWarning("Blog: a confirmation email failed: {Error}", error);
        await db.ExecAsync("UPDATE blog_subscribers SET asked_at = '' WHERE email = $email;", ct, ("$email", email)); // may try again now
        return false;
    }

    /// <summary>Confirms a pending subscription; false for a link that is no longer good.</summary>
    public async Task<bool> ConfirmAsync(string key, CancellationToken ct = default)
    {
        await db.ExecAsync("UPDATE blog_subscribers SET status = 'active', confirmed_at = $now WHERE key = $key AND status = 'pending';",
            ct, ("$key", key), ("$now", Iso(DateTimeOffset.UtcNow)));
        return (await db.QueryAsync("SELECT 1 FROM blog_subscribers WHERE key = $key AND status = 'active';", _ => true, ct, ("$key", key))).Count > 0;
    }

    /// <summary>Ends a subscription at once. Repeating it, or an unknown link, is harmless.</summary>
    public Task UnsubscribeAsync(string key, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE blog_subscribers SET status = 'unsubscribed', ended_at = $now WHERE key = $key AND status <> 'unsubscribed';",
        ct, ("$key", key), ("$now", Iso(DateTimeOffset.UtcNow)));

    /// <summary>
    /// Emails a published article to the confirmed subscribers who haven't had it. Each address is claimed before its
    /// email goes out, so a repeat (or a crash halfway) never sends it twice; addresses that failed are tried again.
    /// </summary>
    public async Task<MailingResult> MailAsync(string slug, string? note, CancellationToken ct)
    {
        var post = await LiveAsync(slug.Trim(), ct);
        note = note?.Trim();
        if (note?.Length > 1000) throw new ToolRequestException("The note is too long: at most 1000 characters.");
        if (!await _mailing.WaitAsync(0, ct)) throw new ToolRequestException("A mailing is going out now. Try again in a few minutes.");
        try
        {
            var all = await db.QueryAsync("SELECT email, key FROM blog_subscribers WHERE status = 'active';", r => (Email: r.GetString(0), Key: r.GetString(1)), ct);
            int sent = 0, failed = 0, had = 0;
            foreach (var (email, _) in all)
            {
                // Claimed only while still subscribed: someone may unsubscribe during the mailing.
                var claimed = await db.ExecAsync("""
                    INSERT INTO blog_mailings (slug, email, at) SELECT $slug, email, $now FROM blog_subscribers WHERE email = $email AND status = 'active'
                    ON CONFLICT(slug, email) DO UPDATE SET at = $now, error = NULL WHERE error IS NOT NULL;
                    """, CancellationToken.None, ("$slug", post.Slug), ("$email", email), ("$now", Iso(DateTimeOffset.UtcNow)));
                if (claimed == 0) { had++; continue; }

                var key = (await db.QueryAsync("SELECT key FROM blog_subscribers WHERE email = $email;", r => r.GetString(0), CancellationToken.None, ("$email", email))).Single();
                var stop = $"{SiteHost.Root}blog/unsubscribe?key={key}";
                var error = await sender.EmailAsync(email, post.Title, Page($"""
                    {(string.IsNullOrEmpty(note) ? "" : $"<p style=\"white-space:pre-wrap\">{E(note)}</p>")}
                    <h2 style="font-size:22px">{E(post.Title)}</h2>
                    <p>{E(post.Summary)}</p>
                    <p><a href="{Url(post.Slug)}">Read the article</a> ({post.ReadMinutes} min)</p>
                    """, $"You get this because you subscribed to the MapleKiosk blog. <a href=\"{stop}\">Unsubscribe</a>"), "sales@maplekiosk.ca", stop);
                if (error is null) { sent++; continue; }
                failed++;
                await db.ExecAsync("UPDATE blog_mailings SET error = $error WHERE slug = $slug AND email = $email;", CancellationToken.None,
                    ("$slug", post.Slug), ("$email", email), ("$error", error));
            }
            logger.LogInformation("Blog: {Slug} emailed to {Sent} subscribers, {Failed} failed.", post.Slug, sent, failed);
            return new(all.Count, sent, failed, had);
        }
        finally { _mailing.Release(); }
    }

    // ---- shared ----

    private static string Page(string body, string why) => $"""
        <div style="font-family:Arial,sans-serif;font-size:15px;max-width:600px">{body}
        <p style="font-size:12px;color:#777;margin-top:32px;border-top:1px solid #ddd;padding-top:12px">{why}<br />
        Kiosque Érable Inc. (MapleKiosk), 507 Rue Montcalm, Longueuil, QC J4J 2L3, Canada · sales@maplekiosk.ca</p></div>
        """;

    public static string Url(string slug) => $"{SiteHost.Root}blog/{slug}";
    private static string E(string s) => WebUtility.HtmlEncode(s);
    private static string NewId() => Guid.NewGuid().ToString("N")[..12];
    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Time(string s) =>
        DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
