using System.Globalization;
using System.Text;

namespace DotBrowser.Core.Css;

public sealed record CssDeclaration(string Property, string Value, bool Important = false);

public sealed class CssRule
{
    public CssRule(string selector, List<CssDeclaration> declarations)
    {
        Selector = selector;
        Declarations = declarations;
    }

    public string Selector { get; }
    public List<CssDeclaration> Declarations { get; }
    internal List<ParsedSelector>? ParsedSelectors { get; set; }
}

public sealed class CssMediaRule
{
    public CssMediaRule(string condition, List<CssRule> rules)
    {
        Condition = condition;
        Rules = rules;
    }

    public string Condition { get; }
    public List<CssRule> Rules { get; }
}

public sealed class CssStylesheet
{
    public List<CssRule> Rules { get; } = [];
    public List<CssMediaRule> MediaRules { get; } = [];

    public List<CssRule> GetMatchingRules(int viewportWidth, int viewportHeight)
    {
        var result = new List<CssRule>(Rules);
        for (var i = 0; i < MediaRules.Count; i++)
        {
            var mr = MediaRules[i];
            if (CssParser.EvaluateMediaCondition(mr.Condition, viewportWidth, viewportHeight))
            {
                result.AddRange(mr.Rules);
            }
        }
        return result;
    }
}

public static class CssParser
{
    public static CssStylesheet ParseStylesheet(string css)
    {
        var sheet = new CssStylesheet();
        if (string.IsNullOrWhiteSpace(css))
        {
            return sheet;
        }
        var stripped = StripComments(css);
        ParseBlockList(stripped, sheet.Rules, sheet.MediaRules, activeMedia: null);
        return sheet;
    }

    public static List<CssDeclaration> ParseInlineStyle(string style)
    {
        var result = new List<CssDeclaration>();
        if (string.IsNullOrWhiteSpace(style))
        {
            return result;
        }
        var stripped = StripComments(style);
        ParseDeclarations(stripped, result);
        return result;
    }

    public static bool EvaluateMediaCondition(string condition, int viewportWidth, int viewportHeight)
    {
        if (string.IsNullOrWhiteSpace(condition))
        {
            return true;
        }

        // Comma-separated OR list
        var orBranches = condition.Split(',');
        foreach (var branch in orBranches)
        {
            if (EvaluateSingleMediaBranch(branch.Trim(), viewportWidth, viewportHeight))
            {
                return true;
            }
        }
        return false;
    }

    private static bool EvaluateSingleMediaBranch(string branch, int viewportWidth, int viewportHeight)
    {
        if (string.IsNullOrWhiteSpace(branch))
        {
            return true;
        }

        var lower = branch.ToLowerInvariant();
        var negate = false;
        if (lower.StartsWith("not ", StringComparison.Ordinal))
        {
            negate = true;
            lower = lower[4..].TrimStart();
        }
        else if (lower.StartsWith("only ", StringComparison.Ordinal))
        {
            lower = lower[5..].TrimStart();
        }

        var matched = true;
        // Split on " and "
        var parts = SplitByAnd(lower);
        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim();
            if (part.Length == 0 || part is "all" or "screen")
            {
                continue;
            }
            if (part is "print" or "speech" or "aural" or "braille" or "tty")
            {
                matched = false;
                break;
            }
            if (part.StartsWith('(') && part.EndsWith(')'))
            {
                var expr = part[1..^1].Trim();
                if (!EvaluateMediaFeature(expr, viewportWidth, viewportHeight))
                {
                    matched = false;
                    break;
                }
            }
        }

        return negate ? !matched : matched;
    }

    private static bool EvaluateMediaFeature(string expr, int viewportWidth, int viewportHeight)
    {
        var colon = expr.IndexOf(':');
        if (colon < 0)
        {
            if (expr == "color")
            {
                return true;
            }
            return true;
        }

        var key = expr[..colon].Trim();
        var val = expr[(colon + 1)..].Trim();

        switch (key)
        {
            case "min-width":
                return TryParseLengthPx(val, out var minW) && viewportWidth >= minW;
            case "max-width":
                return TryParseLengthPx(val, out var maxW) && viewportWidth <= maxW;
            case "width":
                return TryParseLengthPx(val, out var eqW) && viewportWidth == eqW;
            case "min-height":
                return TryParseLengthPx(val, out var minH) && viewportHeight >= minH;
            case "max-height":
                return TryParseLengthPx(val, out var maxH) && viewportHeight <= maxH;
            case "height":
                return TryParseLengthPx(val, out var eqH) && viewportHeight == eqH;
            case "orientation":
                return val == "landscape" ? viewportWidth >= viewportHeight : viewportHeight > viewportWidth;
            case "prefers-color-scheme":
                return val == "light";
            case "prefers-reduced-motion":
                return val == "no-preference";
            case "hover":
                return val == "hover";
            case "pointer":
                return val == "fine";
            default:
                return false;
        }
    }

    private static bool TryParseLengthPx(string value, out float px)
    {
        px = 0;
        var s = value.Trim().ToLowerInvariant();
        if (s.EndsWith("px", StringComparison.Ordinal))
        {
            return float.TryParse(s[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out px);
        }
        if (s.EndsWith("em", StringComparison.Ordinal) || s.EndsWith("rem", StringComparison.Ordinal))
        {
            var suffixLen = s.EndsWith("rem", StringComparison.Ordinal) ? 3 : 2;
            if (float.TryParse(s[..^suffixLen], NumberStyles.Float, CultureInfo.InvariantCulture, out var em))
            {
                px = em * 16f;
                return true;
            }
            return false;
        }
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out px);
    }

    private static List<string> SplitByAnd(string input)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch == '(') depth++;
            else if (ch == ')') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && i + 5 <= input.Length &&
                     string.Compare(input, i, " and ", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
            {
                result.Add(input[start..i]);
                i += 4;
                start = i + 1;
            }
        }
        if (start <= input.Length)
        {
            result.Add(input[start..]);
        }
        return result;
    }

    private static void ParseBlockList(string css, List<CssRule> targetRules, List<CssMediaRule> mediaRules, string? activeMedia)
    {
        var i = 0;
        var len = css.Length;

        while (i < len)
        {
            SkipWhitespace(css, ref i);
            if (i >= len)
            {
                break;
            }

            if (css[i] == '@')
            {
                i++;
                var nameStart = i;
                while (i < len && (char.IsLetterOrDigit(css[i]) || css[i] == '-'))
                {
                    i++;
                }
                var atName = css[nameStart..i].ToLowerInvariant();
                var preludeStart = i;
                while (i < len && css[i] != '{' && css[i] != ';')
                {
                    SkipQuotedIfAny(css, ref i);
                    if (i < len && css[i] != '{' && css[i] != ';')
                    {
                        i++;
                    }
                }
                if (i >= len)
                {
                    break;
                }
                if (css[i] == ';')
                {
                    i++;
                    continue;
                }
                var prelude = css[preludeStart..i].Trim();
                var body = ReadBalancedBraces(css, ref i);

                if (atName == "media")
                {
                    var combinedCondition = string.IsNullOrEmpty(activeMedia)
                        ? prelude
                        : $"({activeMedia}) and ({prelude})";
                    var nestedRules = new List<CssRule>();
                    ParseBlockList(body, nestedRules, mediaRules, combinedCondition);
                    if (nestedRules.Count > 0)
                    {
                        mediaRules.Add(new CssMediaRule(combinedCondition, nestedRules));
                    }
                }
                else if (atName == "supports")
                {
                    // Parse rules inside @supports optimistically.
                    ParseBlockList(body, targetRules, mediaRules, activeMedia);
                }
                // Other at-rules (@keyframes, @font-face, @layer, etc.) are skipped cleanly.
                continue;
            }

            // Read selector up to '{'
            var selStart = i;
            while (i < len && css[i] != '{')
            {
                if (css[i] == ';')
                {
                    // Stray semicolon before block; reset selector start.
                    i++;
                    selStart = i;
                    continue;
                }
                if (!SkipQuotedIfAny(css, ref i))
                {
                    i++;
                }
            }
            if (i >= len)
            {
                break;
            }

            var selector = css[selStart..i].Trim();
            var block = ReadBalancedBraces(css, ref i);
            if (selector.Length == 0)
            {
                continue;
            }

            var declarations = new List<CssDeclaration>();
            ParseDeclarations(block, declarations);
            if (declarations.Count > 0)
            {
                targetRules.Add(new CssRule(selector, declarations));
            }
        }
    }

    private static void ParseDeclarations(string block, List<CssDeclaration> output)
    {
        var i = 0;
        var len = block.Length;
        while (i < len)
        {
            SkipWhitespace(block, ref i);
            if (i >= len)
            {
                break;
            }

            // Read single declaration until top-level ';'
            var start = i;
            var parenDepth = 0;
            while (i < len)
            {
                var ch = block[i];
                if (ch is '"' or '\'')
                {
                    SkipQuotedIfAny(block, ref i);
                    continue;
                }
                if (ch == '(') parenDepth++;
                else if (ch == ')') parenDepth = Math.Max(0, parenDepth - 1);
                else if (ch == ';' && parenDepth == 0)
                {
                    break;
                }
                i++;
            }

            var declText = block[start..i].Trim();
            if (i < len && block[i] == ';')
            {
                i++;
            }
            if (declText.Length == 0)
            {
                continue;
            }

            var colon = declText.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var rawProp = declText[..colon].Trim();
            string prop;
            if (rawProp.StartsWith("--", StringComparison.Ordinal))
            {
                prop = rawProp;
            }
            else
            {
                var needsLower = false;
                for (var p = 0; p < rawProp.Length; p++)
                {
                    var c = rawProp[p];
                    if (c >= 'A' && c <= 'Z') { needsLower = true; break; }
                }
                prop = needsLower ? rawProp.ToLowerInvariant() : rawProp;
            }
            var value = declText[(colon + 1)..].Trim();
            if (value.Length == 0)
            {
                continue;
            }

            var important = false;
            var bangIdx = value.LastIndexOf("!important", StringComparison.OrdinalIgnoreCase);
            if (bangIdx >= 0)
            {
                var trailing = value[(bangIdx + 10)..].Trim();
                if (trailing.Length == 0)
                {
                    important = true;
                    value = value[..bangIdx].Trim();
                }
            }

            if (value.Length > 0)
            {
                output.Add(new CssDeclaration(prop, value, important));
            }
        }
    }

    private static string ReadBalancedBraces(string input, ref int i)
    {
        i++; // skip '{'
        var depth = 1;
        var start = i;
        while (i < input.Length && depth > 0)
        {
            var ch = input[i];
            if (ch is '"' or '\'')
            {
                SkipQuotedIfAny(input, ref i);
                continue;
            }
            if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    var result = input[start..i];
                    i++;
                    return result;
                }
            }
            i++;
        }
        return input[start..i];
    }

    private static bool SkipQuotedIfAny(string input, ref int i)
    {
        if (i >= input.Length || input[i] is not ('"' or '\''))
        {
            return false;
        }
        var quote = input[i++];
        while (i < input.Length && input[i] != quote)
        {
            if (input[i] == '\\' && i + 1 < input.Length)
            {
                i++;
            }
            i++;
        }
        if (i < input.Length)
        {
            i++;
        }
        return true;
    }

    private static void SkipWhitespace(string input, ref int i)
    {
        while (i < input.Length && char.IsWhiteSpace(input[i]))
        {
            i++;
        }
    }

    internal static string StripComments(string css)
    {
        if (!css.Contains("/*", StringComparison.Ordinal))
        {
            return css;
        }
        var sb = new StringBuilder(css.Length);
        var i = 0;
        while (i < css.Length)
        {
            var ch = css[i];
            if (ch is '"' or '\'')
            {
                var quote = ch;
                sb.Append(css[i++]);
                while (i < css.Length && css[i] != quote)
                {
                    if (css[i] == '\\' && i + 1 < css.Length)
                    {
                        sb.Append(css[i++]);
                    }
                    sb.Append(css[i++]);
                }
                if (i < css.Length)
                {
                    sb.Append(css[i++]);
                }
                continue;
            }
            if (ch == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                var end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    break;
                }
                i = end + 2;
                continue;
            }
            sb.Append(ch);
            i++;
        }
        return sb.ToString();
    }
}
