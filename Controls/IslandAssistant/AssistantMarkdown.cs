using Markdig;
using Markdig.Renderers;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

/// <summary>Offline Markdown to HTML. Model output never becomes executable HTML.</summary>
public static class AssistantMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables().UseTaskLists().UseAutoLinks().UseEmphasisExtras().UseListExtras()
        .DisableHtml().Build();

    public static string Render(string? text)
    {
        using var output = new StringWriter();
        var renderer = new HtmlRenderer(output);
        Pipeline.Setup(renderer);
        renderer.ObjectRenderers.Replace<LinkInlineRenderer>(new WebLinkRenderer());
        renderer.Render(Markdig.Markdown.Parse(SuppressImages(text ?? ""), Pipeline));
        return output.ToString();
    }

    internal static string SuppressImages(string text)
    {
        if (!text.Contains("![", StringComparison.Ordinal)) return text;
        var images = Markdig.Markdown.Parse(text, Pipeline).Descendants<LinkInline>()
            .Where(link => link.IsImage && link.Span.Start >= 0 && link.Span.End < text.Length)
            .Select(link => link.Span).OrderByDescending(span => span.Start);
        foreach (var span in images) text = text.Remove(span.Start, span.Length).Insert(span.Start, "（图片）");
        return text;
    }

    internal static bool TryGetWebUri(object? value, out Uri uri)
    {
        uri = null!;
        return value is string text && Uri.TryCreate(text, UriKind.Absolute, out uri!)
            && uri.Scheme is "https" or "http" && string.IsNullOrEmpty(uri.UserInfo);
    }

    private sealed class WebLinkRenderer : LinkInlineRenderer
    {
        protected override void Write(HtmlRenderer renderer, LinkInline link)
        {
            if (link.IsImage) { renderer.Write("<span class=\"image-placeholder\">（图片）</span>"); return; }
            var url = link.GetDynamicUrl?.Invoke() ?? link.Url;
            if (TryGetWebUri(url, out _))
            {
                renderer.Write("<a href=\"").WriteEscapeUrl(url!).Write("\" rel=\"noreferrer noopener\">");
                renderer.WriteChildren(link);
                renderer.Write("</a>");
            }
            else renderer.WriteChildren(link);
        }
    }
}
