using System.Text;

namespace DotBrowser.Core.Dom;

public static class HtmlSerializer
{
    private static readonly HashSet<string> SkippedTextTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template", "head", "svg"
    };

    private static readonly HashSet<string> BlockTextTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "dd", "div", "dl", "dt",
        "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6",
        "header", "hgroup", "hr", "li", "main", "nav", "ol", "p", "pre", "section", "table", "tr", "ul"
    };

    private static readonly HashSet<string> RawTextSerializationTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "xmp", "iframe", "noembed", "noframes"
    };

    public static string SerializeOuterHtml(DomNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var sb = new StringBuilder();
        WriteNode(node, sb);
        return sb.ToString();
    }

    public static string SerializeInnerHtml(DomNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var sb = new StringBuilder();
        for (var i = 0; i < node.ChildNodes.Count; i++)
        {
            WriteNode(node.ChildNodes[i], sb);
        }
        return sb.ToString();
    }

    public static string GetVisibleText(DomNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var sb = new StringBuilder();
        WriteVisibleText(node, sb, inPre: false);
        return NormalizeVisibleText(sb.ToString());
    }

    private static void WriteNode(DomNode node, StringBuilder sb)
    {
        switch (node)
        {
            case DomDocument doc:
                for (var i = 0; i < doc.ChildNodes.Count; i++)
                {
                    WriteNode(doc.ChildNodes[i], sb);
                }
                break;

            case DomDocumentFragment frag:
                for (var i = 0; i < frag.ChildNodes.Count; i++)
                {
                    WriteNode(frag.ChildNodes[i], sb);
                }
                break;

            case DomDocumentType dt:
                sb.Append("<!DOCTYPE ");
                sb.Append(dt.Name);
                sb.Append('>');
                break;

            case DomComment comment:
                sb.Append("<!--");
                sb.Append(comment.Data);
                sb.Append("-->");
                break;

            case DomText text:
                if (text.ParentElement is { } parent && RawTextSerializationTags.Contains(parent.TagName))
                {
                    sb.Append(text.Data);
                }
                else
                {
                    EscapeText(text.Data, sb);
                }
                break;

            case DomElement el:
                sb.Append('<');
                sb.Append(el.TagName);
                foreach (var kv in el.Attributes)
                {
                    sb.Append(' ');
                    sb.Append(kv.Key);
                    sb.Append("=\"");
                    EscapeAttribute(kv.Value, sb);
                    sb.Append('"');
                }
                sb.Append('>');
                if (HtmlParser.VoidElements.Contains(el.TagName))
                {
                    break;
                }
                for (var i = 0; i < el.ChildNodes.Count; i++)
                {
                    WriteNode(el.ChildNodes[i], sb);
                }
                sb.Append("</");
                sb.Append(el.TagName);
                sb.Append('>');
                break;
        }
    }

    private static void WriteVisibleText(DomNode node, StringBuilder sb, bool inPre)
    {
        switch (node)
        {
            case DomText text:
                if (inPre)
                {
                    sb.Append(text.Data);
                }
                else
                {
                    for (var i = 0; i < text.Data.Length; i++)
                    {
                        var ch = text.Data[i];
                        if (ch is ' ' or '\t' or '\n' or '\r' or '\f')
                        {
                            if (sb.Length > 0 && sb[^1] is not (' ' or '\n'))
                            {
                                sb.Append(' ');
                            }
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                    }
                }
                break;

            case DomElement el:
                if (SkippedTextTags.Contains(el.TagName) || el.HasAttribute("hidden"))
                {
                    return;
                }
                if (IsDisplayNoneInline(el))
                {
                    return;
                }
                if (el.TagName == "br")
                {
                    sb.Append('\n');
                    return;
                }
                if (el.TagName == "hr")
                {
                    EnsureNewline(sb);
                    return;
                }

                var isBlock = BlockTextTags.Contains(el.TagName);
                if (isBlock)
                {
                    EnsureNewline(sb);
                }

                var childInPre = inPre || el.TagName == "pre";
                for (var i = 0; i < el.ChildNodes.Count; i++)
                {
                    WriteVisibleText(el.ChildNodes[i], sb, childInPre);
                }

                if (el.TagName is "td" or "th")
                {
                    sb.Append(' ');
                }
                if (isBlock)
                {
                    EnsureNewline(sb);
                }
                break;

            case DomDocument doc:
                if (doc.Body is not null)
                {
                    WriteVisibleText(doc.Body, sb, inPre);
                }
                else
                {
                    for (var i = 0; i < doc.ChildNodes.Count; i++)
                    {
                        WriteVisibleText(doc.ChildNodes[i], sb, inPre);
                    }
                }
                break;

            case DomDocumentFragment frag:
                for (var i = 0; i < frag.ChildNodes.Count; i++)
                {
                    WriteVisibleText(frag.ChildNodes[i], sb, inPre);
                }
                break;
        }
    }

    private static bool IsDisplayNoneInline(DomElement el)
    {
        var style = el.GetAttribute("style");
        if (string.IsNullOrEmpty(style))
        {
            return false;
        }
        var lower = style.ToLowerInvariant().Replace(" ", string.Empty);
        return lower.Contains("display:none", StringComparison.Ordinal) ||
               lower.Contains("visibility:hidden", StringComparison.Ordinal);
    }

    private static void EnsureNewline(StringBuilder sb)
    {
        while (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }
        if (sb.Length > 0 && sb[^1] != '\n')
        {
            sb.Append('\n');
        }
    }

    private static string NormalizeVisibleText(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }
        var lines = raw.Split('\n');
        var sb = new StringBuilder(raw.Length);
        var lastWasBlank = true;
        foreach (var line in lines)
        {
            var trimmed = line.TrimEnd(' ', '\t', '\r');
            if (trimmed.Length == 0)
            {
                if (!lastWasBlank)
                {
                    sb.Append('\n');
                    lastWasBlank = true;
                }
            }
            else
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }
                sb.Append(trimmed);
                lastWasBlank = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static void EscapeText(string data, StringBuilder sb)
    {
        for (var i = 0; i < data.Length; i++)
        {
            var ch = data[i];
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                default: sb.Append(ch); break;
            }
        }
    }

    private static void EscapeAttribute(string data, StringBuilder sb)
    {
        for (var i = 0; i < data.Length; i++)
        {
            var ch = data[i];
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '"': sb.Append("&quot;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                default: sb.Append(ch); break;
            }
        }
    }
}
