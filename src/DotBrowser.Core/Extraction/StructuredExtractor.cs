using System.Text;
using System.Text.Json;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Network;

namespace DotBrowser.Core.Extraction;

public static class StructuredExtractor
{
    private static readonly HashSet<string> UrlAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "href", "src", "action", "poster", "cite", "data",
    };

    private static readonly HashSet<string> SpecKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "selector", "all", "attr", "html", "outerHtml", "innerHtml", "text", "trim", "default", "fields",
    };

    public static string ExtractJson(DomDocument document, string specJson, string? baseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (string.IsNullOrWhiteSpace(specJson))
        {
            throw new ArgumentException("Extraction spec JSON cannot be empty.", nameof(specJson));
        }

        var effectiveBase = string.IsNullOrWhiteSpace(baseUrl) ? document.Url : baseUrl;
        using var specDoc = JsonDocument.Parse(specJson);
        var rootSpec = specDoc.RootElement;

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            WriteSpecResult(writer, document, rootSpec, effectiveBase, isTopLevel: true);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteSpecResult(
        Utf8JsonWriter writer,
        DomNode context,
        JsonElement spec,
        string? baseUrl,
        bool isTopLevel = false)
    {
        switch (spec.ValueKind)
        {
            case JsonValueKind.String:
                WriteShorthandValue(writer, context, spec.GetString() ?? string.Empty, baseUrl);
                break;

            case JsonValueKind.Object:
                if (IsSelectorObjectSpec(spec))
                {
                    WriteObjectSpec(writer, context, spec, baseUrl);
                }
                else
                {
                    writer.WriteStartObject();
                    foreach (var prop in spec.EnumerateObject())
                    {
                        writer.WritePropertyName(prop.Name);
                        WriteSpecResult(writer, context, prop.Value, baseUrl);
                    }
                    writer.WriteEndObject();
                }
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in spec.EnumerateArray())
                {
                    WriteSpecResult(writer, context, item, baseUrl);
                }
                writer.WriteEndArray();
                break;

            default:
                if (isTopLevel)
                {
                    writer.WriteStartObject();
                    writer.WriteEndObject();
                }
                else
                {
                    writer.WriteNullValue();
                }
                break;
        }
    }

    private static bool IsSelectorObjectSpec(JsonElement obj)
    {
        if (!obj.TryGetProperty("selector", out var selProp) || selProp.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (!SpecKeywords.Contains(prop.Name))
            {
                return false;
            }
        }

        return true;
    }

    private static void WriteShorthandValue(
        Utf8JsonWriter writer,
        DomNode context,
        string shorthand,
        string? baseUrl)
    {
        var (selector, attr) = ParseShorthand(shorthand);
        var match = string.IsNullOrEmpty(selector)
            ? context as DomElement
            : CssSelector.QuerySelector(context, selector);

        if (match is null)
        {
            writer.WriteNullValue();
            return;
        }

        var value = ExtractFromElement(match, attr, html: false, outerHtml: false, trim: true, baseUrl);
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }

    private static void WriteObjectSpec(
        Utf8JsonWriter writer,
        DomNode context,
        JsonElement spec,
        string? baseUrl)
    {
        var rawSelector = spec.GetProperty("selector").GetString() ?? string.Empty;
        var (parsedSelector, shorthandAttr) = ParseShorthand(rawSelector);

        var all = spec.TryGetProperty("all", out var allProp) && allProp.ValueKind == JsonValueKind.True;
        var html = spec.TryGetProperty("html", out var htmlProp) && htmlProp.ValueKind == JsonValueKind.True;
        var outerHtml = spec.TryGetProperty("outerHtml", out var outerProp) && outerProp.ValueKind == JsonValueKind.True;
        var trim = !spec.TryGetProperty("trim", out var trimProp) || trimProp.ValueKind != JsonValueKind.False;
        var attr = spec.TryGetProperty("attr", out var attrProp) && attrProp.ValueKind == JsonValueKind.String
            ? attrProp.GetString()
            : shorthandAttr;

        var hasFields = spec.TryGetProperty("fields", out var fieldsProp) && fieldsProp.ValueKind == JsonValueKind.Object;
        var hasDefault = spec.TryGetProperty("default", out var defaultProp);

        if (all)
        {
            var matches = string.IsNullOrEmpty(parsedSelector)
                ? []
                : CssSelector.QuerySelectorAll(context, parsedSelector);

            writer.WriteStartArray();
            foreach (var match in matches)
            {
                if (hasFields)
                {
                    writer.WriteStartObject();
                    foreach (var field in fieldsProp.EnumerateObject())
                    {
                        writer.WritePropertyName(field.Name);
                        WriteSpecResult(writer, match, field.Value, baseUrl);
                    }
                    writer.WriteEndObject();
                }
                else
                {
                    WriteSingleValue(writer, match, attr, html, outerHtml, trim, baseUrl, hasDefault, defaultProp);
                }
            }
            writer.WriteEndArray();
            return;
        }

        var singleMatch = string.IsNullOrEmpty(parsedSelector)
            ? context as DomElement
            : CssSelector.QuerySelector(context, parsedSelector);

        if (singleMatch is null)
        {
            if (hasDefault)
            {
                defaultProp.WriteTo(writer);
            }
            else
            {
                writer.WriteNullValue();
            }
            return;
        }

        if (hasFields)
        {
            writer.WriteStartObject();
            foreach (var field in fieldsProp.EnumerateObject())
            {
                writer.WritePropertyName(field.Name);
                WriteSpecResult(writer, singleMatch, field.Value, baseUrl);
            }
            writer.WriteEndObject();
        }
        else
        {
            WriteSingleValue(writer, singleMatch, attr, html, outerHtml, trim, baseUrl, hasDefault, defaultProp);
        }
    }

    private static void WriteSingleValue(
        Utf8JsonWriter writer,
        DomElement element,
        string? attr,
        bool html,
        bool outerHtml,
        bool trim,
        string? baseUrl,
        bool hasDefault,
        JsonElement defaultProp)
    {
        var value = ExtractFromElement(element, attr, html, outerHtml, trim, baseUrl);
        if (value is null)
        {
            if (hasDefault)
            {
                defaultProp.WriteTo(writer);
            }
            else
            {
                writer.WriteNullValue();
            }
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }

    private static string? ExtractFromElement(
        DomElement element,
        string? attr,
        bool html,
        bool outerHtml,
        bool trim,
        string? baseUrl)
    {
        if (outerHtml)
        {
            var outer = element.OuterHtml;
            return trim ? outer.Trim() : outer;
        }

        if (html)
        {
            var inner = element.InnerHtml;
            return trim ? inner.Trim() : inner;
        }

        if (!string.IsNullOrWhiteSpace(attr))
        {
            var trimmedAttr = attr.Trim();
            if (trimmedAttr.Equals("text", StringComparison.OrdinalIgnoreCase) ||
                trimmedAttr.Equals("textContent", StringComparison.OrdinalIgnoreCase))
            {
                var txt = element.TextContent;
                return trim ? NormalizeText(txt) : txt;
            }

            if (trimmedAttr.Equals("html", StringComparison.OrdinalIgnoreCase) ||
                trimmedAttr.Equals("innerHTML", StringComparison.OrdinalIgnoreCase))
            {
                var inner = element.InnerHtml;
                return trim ? inner.Trim() : inner;
            }

            if (trimmedAttr.Equals("outerHTML", StringComparison.OrdinalIgnoreCase))
            {
                var outer = element.OuterHtml;
                return trim ? outer.Trim() : outer;
            }

            if (trimmedAttr.Equals("value", StringComparison.OrdinalIgnoreCase) &&
                element.TagName is "input" or "textarea" or "select")
            {
                return trim ? element.Value.Trim() : element.Value;
            }

            var attrVal = element.GetAttribute(trimmedAttr);
            if (attrVal is null)
            {
                return null;
            }

            if (UrlAttributes.Contains(trimmedAttr) && !string.IsNullOrWhiteSpace(baseUrl))
            {
                return BrowserNetworkClient.ResolveUrl(baseUrl, attrVal);
            }

            return trim ? attrVal.Trim() : attrVal;
        }

        var visibleText = element.TextContent;
        return trim ? NormalizeText(visibleText) : visibleText;
    }

    private static (string Selector, string? Attr) ParseShorthand(string raw)
    {
        var trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return (string.Empty, null);
        }

        // Only split on '@' when it is outside [...] attribute selectors and (...) pseudo-classes.
        var bracketDepth = 0;
        var parenDepth = 0;
        var atIndex = -1;

        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (ch == '[') bracketDepth++;
            else if (ch == ']' && bracketDepth > 0) bracketDepth--;
            else if (ch == '(') parenDepth++;
            else if (ch == ')' && parenDepth > 0) parenDepth--;
            else if (ch == '@' && bracketDepth == 0 && parenDepth == 0)
            {
                atIndex = i;
            }
        }

        if (atIndex < 0)
        {
            return (trimmed, null);
        }

        var selector = trimmed[..atIndex].Trim();
        var attr = trimmed[(atIndex + 1)..].Trim();
        return (selector, string.IsNullOrEmpty(attr) ? null : attr);
    }

    private static string NormalizeText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var lastSpace = true;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                lastSpace = false;
            }
        }
        return sb.ToString().Trim();
    }
}
