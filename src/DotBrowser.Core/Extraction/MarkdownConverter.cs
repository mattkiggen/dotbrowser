using System.Text;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Network;

namespace DotBrowser.Core.Extraction;

public static class MarkdownConverter
{
    private static readonly HashSet<string> IgnoredTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template", "head", "iframe", "object", "embed", "meta", "link", "title", "base",
    };

    private static readonly HashSet<string> BlockTags =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "address", "article", "aside", "blockquote", "details", "dialog", "dd", "div", "dl", "dt",
        "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6",
        "header", "hgroup", "hr", "li", "main", "nav", "ol", "p", "pre", "section", "table", "ul",
    ];

    private static readonly HashSet<string> BoilerplateTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "nav", "header", "footer", "aside", "dialog",
    };

    private static readonly HashSet<string> BoilerplateRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "navigation", "banner", "contentinfo", "complementary", "dialog", "alertdialog",
    };

    private static readonly string[] BoilerplateHints =
    [
        "cookie", "consent", "gdpr", "newsletter", "sidebar", "navbar", "masthead",
        "breadcrumb", "social-share", "modal", "popup", "advert", "banner", "menu",
    ];

    public static string Convert(DomDocument document, string? baseUrl = null, bool mainContentOnly = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        var effectiveBase = string.IsNullOrWhiteSpace(baseUrl) ? document.Url : baseUrl;
        var root = mainContentOnly
            ? SelectMainContentRoot(document)
            : (DomNode?)document.Body ?? (DomNode?)document.DocumentElement ?? document;

        var ctx = new ConversionContext(effectiveBase, mainContentOnly);
        var sb = new StringBuilder();
        RenderBlocks(root, sb, ctx, listDepth: 0, blockquoteDepth: 0);
        return NormalizeOutput(sb.ToString());
    }

    private sealed class ConversionContext(string? baseUrl, bool mainContentOnly)
    {
        public string? BaseUrl { get; } = baseUrl;
        public bool MainContentOnly { get; } = mainContentOnly;

        public string Resolve(string? url) =>
            string.IsNullOrWhiteSpace(url)
                ? string.Empty
                : BrowserNetworkClient.ResolveUrl(BaseUrl, url);
    }

    private static DomNode SelectMainContentRoot(DomDocument document)
    {
        var main = document.QuerySelector("main") ?? document.QuerySelector("[role=\"main\"]");
        if (main is not null && !string.IsNullOrWhiteSpace(main.TextContent))
        {
            return main;
        }

        var articles = document.QuerySelectorAll("article");
        DomElement? bestArticle = null;
        var bestArticleLen = 0;
        foreach (var article in articles)
        {
            var len = article.TextContent.Trim().Length;
            if (len > bestArticleLen)
            {
                bestArticleLen = len;
                bestArticle = article;
            }
        }
        if (bestArticle is not null && bestArticleLen > 0)
        {
            return bestArticle;
        }

        var body = document.Body;
        if (body is null)
        {
            return (DomNode?)document.DocumentElement ?? document;
        }

        DomElement? bestBlock = null;
        double bestScore = 0;
        foreach (var candidate in body.DescendantElements())
        {
            if (candidate.TagName is not ("div" or "section"))
            {
                continue;
            }
            if (IsBoilerplateElement(candidate))
            {
                continue;
            }

            var textLen = MeasureNonBoilerplateTextLength(candidate);
            if (textLen < 40)
            {
                continue;
            }

            var linkTextLen = 0;
            foreach (var link in candidate.QuerySelectorAll("a"))
            {
                linkTextLen += link.TextContent.Trim().Length;
            }

            var linkDensity = Math.Min(1.0, (double)linkTextLen / Math.Max(1, textLen));
            var score = textLen * (1.0 - linkDensity * 0.7);
            if (candidate.TagName == "section")
            {
                score *= 1.1;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestBlock = candidate;
            }
        }

        return (DomNode?)bestBlock ?? body;
    }

    private static int MeasureNonBoilerplateTextLength(DomElement el)
    {
        var total = 0;
        foreach (var child in el.ChildNodes)
        {
            if (child is DomText t)
            {
                total += t.Data.Trim().Length;
            }
            else if (child is DomElement childEl && !ShouldSkipElement(childEl) && !IsBoilerplateElement(childEl))
            {
                total += MeasureNonBoilerplateTextLength(childEl);
            }
        }
        return total;
    }

    private static bool IsBoilerplateElement(DomElement el)
    {
        if (el.TagName is "html" or "body" or "main" or "article")
        {
            return false;
        }

        if (BoilerplateTags.Contains(el.TagName))
        {
            return true;
        }

        var role = el.GetAttribute("role");
        if (!string.IsNullOrWhiteSpace(role) && BoilerplateRoles.Contains(role.Trim()))
        {
            return true;
        }

        var marker = $"{el.Id} {el.ClassName}".ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(marker))
        {
            foreach (var hint in BoilerplateHints)
            {
                if (marker.Contains(hint, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void RenderBlocks(
        DomNode parent,
        StringBuilder sb,
        ConversionContext ctx,
        int listDepth,
        int blockquoteDepth)
    {
        var inlineBuffer = new StringBuilder();

        void FlushInline()
        {
            var text = NormalizeInlineText(inlineBuffer.ToString());
            inlineBuffer.Clear();
            if (!string.IsNullOrEmpty(text))
            {
                AppendBlock(sb, text, blockquoteDepth);
            }
        }

        foreach (var child in parent.ChildNodes)
        {
            if (child is DomText textNode)
            {
                inlineBuffer.Append(textNode.TextContent);
                continue;
            }

            if (child is not DomElement el || ShouldSkipElement(el) || (ctx.MainContentOnly && IsBoilerplateElement(el)))
            {
                continue;
            }

            var tag = el.TagName;

            if (IsBlockElement(tag))
            {
                FlushInline();
                RenderBlockElement(el, sb, ctx, listDepth, blockquoteDepth);
            }
            else
            {
                RenderInlineNode(el, inlineBuffer, ctx);
            }
        }

        FlushInline();
    }

    private static void RenderBlockElement(
        DomElement el,
        StringBuilder sb,
        ConversionContext ctx,
        int listDepth,
        int blockquoteDepth)
    {
        var tag = el.TagName;

        switch (tag)
        {
            case "h1":
            case "h2":
            case "h3":
            case "h4":
            case "h5":
            case "h6":
            {
                var level = tag[1] - '0';
                var content = RenderInlineChildren(el, ctx);
                if (!string.IsNullOrEmpty(content))
                {
                    AppendBlock(sb, $"{new string('#', level)} {content}", blockquoteDepth);
                }
                break;
            }

            case "p":
            {
                var content = RenderInlineChildren(el, ctx);
                if (!string.IsNullOrEmpty(content))
                {
                    AppendBlock(sb, content, blockquoteDepth);
                }
                break;
            }

            case "hr":
                AppendBlock(sb, "---", blockquoteDepth);
                break;

            case "pre":
                RenderCodeBlock(el, sb, blockquoteDepth);
                break;

            case "blockquote":
            {
                var inner = new StringBuilder();
                RenderBlocks(el, inner, ctx, listDepth: 0, blockquoteDepth: blockquoteDepth + 1);
                var blockText = inner.ToString().TrimEnd();
                if (!string.IsNullOrEmpty(blockText))
                {
                    EnsureBlankLine(sb);
                    sb.Append(blockText);
                    sb.Append("\n\n");
                }
                break;
            }

            case "ul":
            case "ol":
                RenderList(el, sb, ctx, ordered: tag == "ol", listDepth, blockquoteDepth);
                break;

            case "table":
                RenderTable(el, sb, ctx, blockquoteDepth);
                break;

            case "figure":
            {
                RenderBlocks(el, sb, ctx, listDepth, blockquoteDepth);
                break;
            }

            case "figcaption":
            {
                var caption = RenderInlineChildren(el, ctx);
                if (!string.IsNullOrEmpty(caption))
                {
                    AppendBlock(sb, $"*{caption}*", blockquoteDepth);
                }
                break;
            }

            case "dt":
            {
                var term = RenderInlineChildren(el, ctx);
                if (!string.IsNullOrEmpty(term))
                {
                    AppendBlock(sb, $"**{term}**", blockquoteDepth);
                }
                break;
            }

            case "dd":
            {
                var def = RenderInlineChildren(el, ctx);
                if (!string.IsNullOrEmpty(def))
                {
                    AppendBlock(sb, $": {def}", blockquoteDepth);
                }
                break;
            }

            default:
                RenderBlocks(el, sb, ctx, listDepth, blockquoteDepth);
                break;
        }
    }

    private static void RenderCodeBlock(DomElement pre, StringBuilder sb, int blockquoteDepth)
    {
        var language = string.Empty;
        DomElement? codeEl = null;

        foreach (var child in pre.ElementChildren)
        {
            if (child.TagName == "code")
            {
                codeEl = child;
                break;
            }
        }

        if (codeEl is not null)
        {
            var cls = codeEl.ClassName;
            if (!string.IsNullOrEmpty(cls))
            {
                foreach (var token in cls.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.StartsWith("language-", StringComparison.OrdinalIgnoreCase))
                    {
                        language = token["language-".Length..];
                        break;
                    }
                    if (token.StartsWith("lang-", StringComparison.OrdinalIgnoreCase))
                    {
                        language = token["lang-".Length..];
                        break;
                    }
                }
            }
        }

        var raw = (codeEl ?? pre).TextContent.Replace("\r\n", "\n").Replace('\r', '\n');
        raw = raw.TrimEnd('\n');

        var fenceLen = 3;
        var currentRun = 0;
        foreach (var ch in raw)
        {
            if (ch == '`')
            {
                currentRun++;
                if (currentRun >= fenceLen)
                {
                    fenceLen = currentRun + 1;
                }
            }
            else
            {
                currentRun = 0;
            }
        }

        var fence = new string('`', fenceLen);
        var codeBlock = $"{fence}{language}\n{raw}\n{fence}";
        AppendBlock(sb, codeBlock, blockquoteDepth);
    }

    private static void RenderList(
        DomElement listEl,
        StringBuilder sb,
        ConversionContext ctx,
        bool ordered,
        int listDepth,
        int blockquoteDepth)
    {
        var startNum = 1;
        if (ordered && int.TryParse(listEl.GetAttribute("start"), out var parsedStart))
        {
            startNum = parsedStart;
        }

        if (listDepth == 0)
        {
            EnsureBlankLine(sb);
        }

        var index = startNum;
        var prefixQuote = blockquoteDepth > 0 ? string.Concat(Enumerable.Repeat("> ", blockquoteDepth)) : string.Empty;
        var indent = new string(' ', listDepth * 2);

        foreach (var child in listEl.ElementChildren)
        {
            if (child.TagName != "li" || ShouldSkipElement(child) || (ctx.MainContentOnly && IsBoilerplateElement(child)))
            {
                continue;
            }

            var marker = ordered ? $"{index}. " : "- ";
            index++;

            var inlineContent = new StringBuilder();
            var nestedLists = new List<DomElement>();
            var taskPrefix = string.Empty;

            foreach (var liChild in child.ChildNodes)
            {
                if (liChild is DomElement subEl)
                {
                    if (ShouldSkipElement(subEl) || (ctx.MainContentOnly && IsBoilerplateElement(subEl)))
                    {
                        continue;
                    }

                    if (subEl.TagName is "ul" or "ol")
                    {
                        nestedLists.Add(subEl);
                        continue;
                    }

                    if (subEl.TagName == "input" &&
                        string.Equals(subEl.GetAttribute("type"), "checkbox", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrEmpty(taskPrefix) &&
                        string.IsNullOrWhiteSpace(inlineContent.ToString()))
                    {
                        taskPrefix = subEl.Checked ? "[x] " : "[ ] ";
                        continue;
                    }

                    if (subEl.TagName == "p")
                    {
                        var pText = RenderInlineChildren(subEl, ctx);
                        if (!string.IsNullOrEmpty(pText))
                        {
                            if (inlineContent.Length > 0)
                            {
                                inlineContent.Append(' ');
                            }
                            inlineContent.Append(pText);
                        }
                        continue;
                    }
                }

                RenderInlineNode(liChild, inlineContent, ctx);
            }

            var itemText = NormalizeInlineText(inlineContent.ToString());
            if (!string.IsNullOrEmpty(itemText) || !string.IsNullOrEmpty(taskPrefix))
            {
                sb.Append(prefixQuote);
                sb.Append(indent);
                sb.Append(marker);
                sb.Append(taskPrefix);
                sb.Append(itemText);
                sb.Append('\n');
            }
            else if (nestedLists.Count > 0)
            {
                sb.Append(prefixQuote);
                sb.Append(indent);
                sb.Append(marker.TrimEnd());
                sb.Append('\n');
            }

            foreach (var nested in nestedLists)
            {
                RenderList(nested, sb, ctx, ordered: nested.TagName == "ol", listDepth + 1, blockquoteDepth);
            }
        }

        if (listDepth == 0)
        {
            sb.Append('\n');
        }
    }

    private static void RenderTable(
        DomElement tableEl,
        StringBuilder sb,
        ConversionContext ctx,
        int blockquoteDepth)
    {
        var rows = new List<(List<string> Cells, List<string> Aligns, bool IsHeader)>();
        CollectTableRows(tableEl, rows, ctx, inThead: false);

        if (rows.Count == 0)
        {
            return;
        }

        var colCount = 0;
        foreach (var row in rows)
        {
            if (row.Cells.Count > colCount)
            {
                colCount = row.Cells.Count;
            }
        }

        if (colCount == 0)
        {
            return;
        }

        var prefixQuote = blockquoteDepth > 0 ? string.Concat(Enumerable.Repeat("> ", blockquoteDepth)) : string.Empty;
        EnsureBlankLine(sb);

        var headerRow = rows[0];
        WriteTableRow(sb, prefixQuote, headerRow.Cells, colCount);

        sb.Append(prefixQuote);
        sb.Append('|');
        for (var i = 0; i < colCount; i++)
        {
            var align = i < headerRow.Aligns.Count ? headerRow.Aligns[i] : string.Empty;
            var sep = align switch
            {
                "center" => " :---: ",
                "right" => " ---: ",
                "left" => " :--- ",
                _ => " --- ",
            };
            sb.Append(sep);
            sb.Append('|');
        }
        sb.Append('\n');

        for (var r = 1; r < rows.Count; r++)
        {
            WriteTableRow(sb, prefixQuote, rows[r].Cells, colCount);
        }

        sb.Append('\n');
    }

    private static void CollectTableRows(
        DomElement container,
        List<(List<string> Cells, List<string> Aligns, bool IsHeader)> rows,
        ConversionContext ctx,
        bool inThead)
    {
        foreach (var child in container.ElementChildren)
        {
            if (ShouldSkipElement(child))
            {
                continue;
            }

            switch (child.TagName)
            {
                case "thead":
                    CollectTableRows(child, rows, ctx, inThead: true);
                    break;
                case "tbody":
                case "tfoot":
                    CollectTableRows(child, rows, ctx, inThead: false);
                    break;
                case "tr":
                {
                    var cells = new List<string>();
                    var aligns = new List<string>();
                    var hasTh = inThead;
                    foreach (var cell in child.ElementChildren)
                    {
                        if (cell.TagName is not ("th" or "td"))
                        {
                            continue;
                        }
                        if (cell.TagName == "th")
                        {
                            hasTh = true;
                        }

                        var text = RenderInlineChildren(cell, ctx)
                            .Replace("\r\n", " ")
                            .Replace('\n', ' ')
                            .Replace("|", "\\|");
                        cells.Add(text);
                        aligns.Add(GetCellAlignment(cell));
                    }

                    if (cells.Count > 0)
                    {
                        rows.Add((cells, aligns, hasTh));
                    }
                    break;
                }
            }
        }
    }

    private static string GetCellAlignment(DomElement cell)
    {
        var align = cell.GetAttribute("align");
        if (!string.IsNullOrEmpty(align))
        {
            return align.Trim().ToLowerInvariant();
        }

        var style = cell.GetAttribute("style");
        if (!string.IsNullOrEmpty(style))
        {
            var idx = style.IndexOf("text-align", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var colon = style.IndexOf(':', idx);
                if (colon >= 0)
                {
                    var end = style.IndexOf(';', colon);
                    var value = (end >= 0 ? style[(colon + 1)..end] : style[(colon + 1)..])
                        .Trim()
                        .ToLowerInvariant();
                    if (value is "left" or "center" or "right")
                    {
                        return value;
                    }
                }
            }
        }

        return string.Empty;
    }

    private static void WriteTableRow(StringBuilder sb, string prefixQuote, List<string> cells, int colCount)
    {
        sb.Append(prefixQuote);
        sb.Append('|');
        for (var i = 0; i < colCount; i++)
        {
            var cell = i < cells.Count ? cells[i] : string.Empty;
            sb.Append(' ');
            sb.Append(cell);
            sb.Append(" |");
        }
        sb.Append('\n');
    }

    private static string RenderInlineChildren(DomNode parent, ConversionContext ctx)
    {
        var sb = new StringBuilder();
        foreach (var child in parent.ChildNodes)
        {
            RenderInlineNode(child, sb, ctx);
        }
        return NormalizeInlineText(sb.ToString());
    }

    private static void RenderInlineNode(DomNode node, StringBuilder sb, ConversionContext ctx)
    {
        if (node is DomText text)
        {
            sb.Append(text.TextContent);
            return;
        }

        if (node is not DomElement el || ShouldSkipElement(el) || (ctx.MainContentOnly && IsBoilerplateElement(el)))
        {
            return;
        }

        switch (el.TagName)
        {
            case "br":
                sb.Append('\n');
                break;

            case "strong":
            case "b":
            {
                var inner = RenderInlineChildren(el, ctx);
                if (!string.IsNullOrEmpty(inner))
                {
                    sb.Append("**").Append(inner).Append("**");
                }
                break;
            }

            case "em":
            case "i":
            {
                var inner = RenderInlineChildren(el, ctx);
                if (!string.IsNullOrEmpty(inner))
                {
                    sb.Append('*').Append(inner).Append('*');
                }
                break;
            }

            case "del":
            case "s":
            case "strike":
            {
                var inner = RenderInlineChildren(el, ctx);
                if (!string.IsNullOrEmpty(inner))
                {
                    sb.Append("~~").Append(inner).Append("~~");
                }
                break;
            }

            case "code":
            case "kbd":
            case "samp":
            case "tt":
            {
                var raw = el.TextContent.Replace('\n', ' ');
                if (!string.IsNullOrEmpty(raw))
                {
                    sb.Append(WrapInlineCode(raw));
                }
                break;
            }

            case "a":
            {
                var href = el.GetAttribute("href");
                var linkText = RenderInlineChildren(el, ctx);
                if (string.IsNullOrEmpty(href))
                {
                    sb.Append(linkText);
                }
                else
                {
                    var resolved = ctx.Resolve(href);
                    var label = string.IsNullOrEmpty(linkText) ? resolved : linkText;
                    sb.Append('[').Append(label).Append("](").Append(resolved).Append(')');
                }
                break;
            }

            case "img":
            {
                var src = el.GetAttribute("src");
                var alt = el.GetAttribute("alt") ?? string.Empty;
                if (!string.IsNullOrEmpty(src))
                {
                    var resolved = ctx.Resolve(src);
                    sb.Append("![").Append(alt).Append("](").Append(resolved).Append(')');
                }
                else if (!string.IsNullOrEmpty(alt))
                {
                    sb.Append(alt);
                }
                break;
            }

            default:
                foreach (var child in el.ChildNodes)
                {
                    RenderInlineNode(child, sb, ctx);
                }
                break;
        }
    }

    private static string WrapInlineCode(string raw)
    {
        var maxRun = 0;
        var run = 0;
        foreach (var ch in raw)
        {
            if (ch == '`')
            {
                run++;
                if (run > maxRun)
                {
                    maxRun = run;
                }
            }
            else
            {
                run = 0;
            }
        }

        var fence = new string('`', maxRun + 1);
        var needsPad = raw.StartsWith('`') || raw.EndsWith('`') || (raw.StartsWith(' ') && raw.EndsWith(' ') && raw.Length > 1);
        return needsPad ? $"{fence} {raw} {fence}" : $"{fence}{raw}{fence}";
    }

    private static bool IsBlockElement(string tag) => BlockTags.Contains(tag);

    private static bool ShouldSkipElement(DomElement el)
    {
        if (IgnoredTags.Contains(el.TagName))
        {
            return true;
        }

        if (el.HasAttribute("hidden"))
        {
            return true;
        }

        if (string.Equals(el.GetAttribute("aria-hidden"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var style = el.GetAttribute("style");
        if (!string.IsNullOrEmpty(style))
        {
            var compact = style.Replace(" ", string.Empty).ToLowerInvariant();
            if (compact.Contains("display:none", StringComparison.Ordinal) ||
                compact.Contains("visibility:hidden", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void AppendBlock(StringBuilder sb, string content, int blockquoteDepth)
    {
        EnsureBlankLine(sb);
        if (blockquoteDepth > 0)
        {
            var prefix = string.Concat(Enumerable.Repeat("> ", blockquoteDepth));
            var lines = content.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                sb.Append(prefix);
                sb.Append(lines[i]);
                sb.Append('\n');
            }
            sb.Append('\n');
        }
        else
        {
            sb.Append(content);
            sb.Append("\n\n");
        }
    }

    private static void EnsureBlankLine(StringBuilder sb)
    {
        if (sb.Length == 0)
        {
            return;
        }

        if (sb[^1] != '\n')
        {
            sb.Append("\n\n");
        }
        else if (sb.Length >= 2 && sb[^2] != '\n')
        {
            sb.Append('\n');
        }
    }

    private static string NormalizeInlineText(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        var lastWasSpace = false;
        var lastWasNewline = true;

        foreach (var rawCh in input)
        {
            if (rawCh == '\r')
            {
                continue;
            }

            if (rawCh == '\n')
            {
                while (sb.Length > 0 && sb[^1] == ' ')
                {
                    sb.Length--;
                }
                if (sb.Length > 0 && sb[^1] != '\n')
                {
                    sb.Append('\n');
                }
                lastWasNewline = true;
                lastWasSpace = false;
                continue;
            }

            if (char.IsWhiteSpace(rawCh))
            {
                if (!lastWasSpace && !lastWasNewline)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                sb.Append(rawCh);
                lastWasSpace = false;
                lastWasNewline = false;
            }
        }

        return sb.ToString().Trim();
    }

    private static string NormalizeOutput(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var lines = raw.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder(raw.Length);
        var consecutiveBlanks = 0;

        foreach (var line in lines)
        {
            var trimmedEnd = line.TrimEnd();
            if (trimmedEnd.Length == 0)
            {
                consecutiveBlanks++;
                if (consecutiveBlanks <= 1 && sb.Length > 0)
                {
                    sb.Append('\n');
                }
            }
            else
            {
                consecutiveBlanks = 0;
                sb.Append(trimmedEnd);
                sb.Append('\n');
            }
        }

        return sb.ToString().TrimEnd('\n');
    }
}
