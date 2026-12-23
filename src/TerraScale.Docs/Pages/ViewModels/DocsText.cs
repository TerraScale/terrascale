using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using TerraScale.Docs.Pages.Models;

namespace TerraScale.Docs.Pages.ViewModels;

public static partial class DocsText
{
    private static readonly string[] InlineTags = ["a", "abbr", "b", "code", "em", "i", "kbd", "small", "span", "strong", "sub", "sup"];

    private static readonly string[] SkippedTags = ["button", "script", "style", "svg"];

    public static (IReadOnlyList<DocsHeading> Headings, string Text, IReadOnlyList<DocsPart> Parts) Extract(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var text = new StringBuilder(html.Length / 2);
        var headings = new List<DocsHeading>();
        var parts = new List<DocsPart>();
        DocsHeading? partHeading = null;
        var partStart = 0;
        StringBuilder? heading = null;
        var headingLevel = 0;
        var headingId = string.Empty;
        var skipDepth = 0;
        var i = 0;
        while (i < html.Length)
        {
            if (html[i] != '<')
            {
                var next = html.IndexOf('<', i);
                var end = next < 0 ? html.Length : next;
                if (skipDepth == 0)
                {
                    var segment = WebUtility.HtmlDecode(html[i..end]);
                    text.Append(segment);
                    heading?.Append(segment);
                }

                i = end;
                continue;
            }

            if (html.AsSpan(i).StartsWith("<!--", StringComparison.Ordinal))
            {
                var commentEnd = html.IndexOf("-->", i, StringComparison.Ordinal);
                i = commentEnd < 0 ? html.Length : commentEnd + 3;
                continue;
            }

            var close = html.IndexOf('>', i);
            if (close < 0)
            {
                break;
            }

            var tag = html[(i + 1)..close];
            i = close + 1;
            var closing = tag.StartsWith('/');
            var name = TagName(closing ? tag[1..] : tag);
            if (name.Length == 0)
            {
                continue;
            }

            if (SkippedTags.Contains(name, StringComparer.Ordinal))
            {
                skipDepth = closing ? Math.Max(0, skipDepth - 1) : tag.EndsWith('/') ? skipDepth : skipDepth + 1;
                continue;
            }

            if (!InlineTags.Contains(name, StringComparer.Ordinal))
            {
                text.Append(' ');
            }

            var level = name switch
            {
                "h2" => 2,
                "h3" => 3,
                "h4" => 4,
                _ => 0,
            };
            if (level == 0)
            {
                continue;
            }

            if (!closing && IdAttribute().Match(tag) is { Success: true } id)
            {
                heading = new StringBuilder();
                headingLevel = level;
                headingId = WebUtility.HtmlDecode(id.Groups[1].Value);
                parts.Add(new DocsPart(partHeading, Collapse(text.ToString(partStart, text.Length - partStart))));
            }
            else if (closing && heading is not null && level == headingLevel)
            {
                partHeading = new DocsHeading(headingLevel, headingId, Collapse(heading.ToString()).TrimEnd('#').TrimEnd());
                partStart = text.Length;
                headings.Add(partHeading);
                heading = null;
            }
        }

        parts.Add(new DocsPart(partHeading, Collapse(text.ToString(partStart, text.Length - partStart))));
        return (headings, Collapse(text.ToString()), parts);
    }

    private static string TagName(string tag)
    {
        var length = 0;
        while (length < tag.Length && char.IsAsciiLetterOrDigit(tag[length]))
        {
            length++;
        }

        return tag[..length].ToLowerInvariant();
    }

    private static string Collapse(string value) => Whitespace().Replace(value, " ").Trim();

    [GeneratedRegex(@"\sid=""([^""]+)""")]
    private static partial Regex IdAttribute();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
