using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace MapleKiosk.Web.Services;

/// <summary>
/// An article's Markdown as HTML. Raw HTML is shown as text, never run; links go to web, email or phone addresses or
/// this site; pictures come only from this site. The page has its own h1, so a "#" heading becomes an h2.
/// </summary>
public static class BlogMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().Build();

    public static string ToHtml(string markdown)
    {
        var doc = Markdown.Parse(markdown, Pipeline);
        foreach (var h in doc.Descendants<HeadingBlock>()) h.Level = Math.Max(2, h.Level);
        foreach (var link in doc.Descendants<LinkInline>())
        {
            var url = link.GetDynamicUrl?.Invoke() ?? link.Url;
            if (link.IsImage ? !OnThisSite(url) : !SafeLink(url)) { link.GetDynamicUrl = null; link.Url = ""; }
        }
        foreach (var auto in doc.Descendants<AutolinkInline>())
            if (!auto.IsEmail && !SafeLink(auto.Url)) auto.Url = "";
        return doc.ToHtml(Pipeline);
    }

    /// <summary>A path on this site ("/img/…"), not "//host" or "/\host".</summary>
    public static bool OnThisSite(string? url) => url is { Length: > 1 } && url[0] == '/' && url[1] is not ('/' or '\\');

    private static bool SafeLink(string? url) =>
        OnThisSite(url) || url is "/" || (url?.StartsWith('#') ?? false)
        || (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is ("https" or "http" or "mailto" or "tel"));
}
