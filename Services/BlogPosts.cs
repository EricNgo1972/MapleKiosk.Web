namespace MapleKiosk.Web.Services;

/// <summary>One article on the blog (/blog). The agent's articles live in the site database (<see cref="BlogService"/>);
/// this list holds only hand-made ones, each a page under Components/Pages/Blog plus a line in sitemap.xml.</summary>
/// <param name="Slug">Route under /blog: "card-disputes" → /blog/card-disputes.</param>
/// <param name="Product">The product it is about (MapleSPA, ...), shown as its label.</param>
/// <param name="Language">The language it is written in: en, fr, vi or ru.</param>
/// <param name="Image">Its picture on the list, a path on this site; none when null.</param>
/// <param name="ProductSlug">That product's page ("nails"), linked from the post.</param>
public record BlogPost(string Slug, string Title, string Summary, DateOnly Published, string Product, string ProductSlug, int ReadMinutes, string Language = "en", string? Image = null);

public static class BlogPosts
{
    /// <summary>Newest first.</summary>
    public static readonly IReadOnlyList<BlogPost> All =
    [
        new("card-disputes-nail-salons",
            "When a guest disputes her card payment: how a nail salon keeps the proof",
            "She paid by card, left happy, and three weeks later her bank took the money back. What the bank asks for, and how MapleSPA keeps it on every ticket.",
            new DateOnly(2026, 12, 18), "MapleSPA", "nails", 5, Image: "/img/blog/card-disputes.png"),
    ];

    public static BlogPost Get(string slug) => All.First(p => p.Slug == slug);
}
