using System.Text;
using System.Text.Json;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;

namespace DotBrowser.Core.Extraction;

public sealed class AccessibilityNode
{
    public required string Role { get; init; }
    public string Name { get; set; } = string.Empty;
    public string? Ref { get; set; }
    public string? Value { get; set; }
    public string? Description { get; set; }
    public int? Level { get; set; }
    public bool? Checked { get; set; }
    public bool? Disabled { get; set; }
    public bool? Selected { get; set; }
    public bool? Expanded { get; set; }
    public bool? Required { get; set; }
    public string? Placeholder { get; set; }
    public string? Href { get; set; }
    public string? TagName { get; set; }
    public DomElement? Element { get; set; }
    public List<AccessibilityNode> Children { get; } = [];
}

public sealed record AccessibilitySnapshot(
    string TextTree,
    string Json,
    Dictionary<string, DomElement> ElementRefs);

public static class AccessibilityTree
{
    private static readonly HashSet<string> SkippedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template", "head", "meta", "link", "title", "base",
    };

    private static readonly HashSet<string> InteractiveRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "link", "button", "textbox", "searchbox", "checkbox", "radio", "combobox",
        "listbox", "option", "switch", "tab", "menuitem", "menuitemcheckbox",
        "menuitemradio", "slider", "spinbutton",
    };

    private static readonly HashSet<string> StructuralRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "document", "heading", "navigation", "main", "banner", "contentinfo",
        "complementary", "region", "article", "form", "list", "listitem", "img",
        "table", "row", "columnheader", "rowheader", "cell", "dialog", "separator",
    };

    public static AccessibilitySnapshot Capture(
        DomDocument document,
        Dictionary<DomElement, ComputedStyle>? styles = null,
        bool interactiveOnly = false)
    {
        ArgumentNullException.ThrowIfNull(document);

        var elementRefs = new Dictionary<string, DomElement>(StringComparer.Ordinal);
        var labelMap = BuildLabelMap(document);
        var idMap = BuildIdMap(document);
        var refCounter = 0;

        var docNode = new AccessibilityNode
        {
            Role = "document",
            Name = NormalizeWhitespace(document.Title),
            TagName = "document",
            Element = document.DocumentElement,
        };

        var startNode = (DomNode?)document.Body ?? document.DocumentElement;
        if (startNode is not null)
        {
            foreach (var child in startNode.ChildNodes)
            {
                if (child is DomElement childEl)
                {
                    VisitElement(childEl, docNode.Children, document, styles, labelMap, idMap, elementRefs, ref refCounter, interactiveOnly);
                }
            }
        }

        var textTree = RenderTextTree(docNode, interactiveOnly);
        var json = RenderJson(docNode, interactiveOnly);
        return new AccessibilitySnapshot(textTree, json, elementRefs);
    }

    public static string Diff(AccessibilitySnapshot? previous, AccessibilitySnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);

        var currLines = SplitLines(current.TextTree);
        if (previous is null)
        {
            var sbAll = new StringBuilder();
            foreach (var line in currLines)
            {
                sbAll.Append("+ ").AppendLine(line);
            }
            return sbAll.ToString().TrimEnd();
        }

        var prevLines = SplitLines(previous.TextTree);
        if (prevLines.Length == currLines.Length)
        {
            var identical = true;
            for (var i = 0; i < prevLines.Length; i++)
            {
                if (!string.Equals(prevLines[i], currLines[i], StringComparison.Ordinal))
                {
                    identical = false;
                    break;
                }
            }
            if (identical)
            {
                return "(no changes)";
            }
        }

        // Guard against quadratic memory on huge snapshots.
        var sb = new StringBuilder();
        if (prevLines.Length * currLines.Length > 250_000)
        {
            var prevSet = new HashSet<string>(prevLines, StringComparer.Ordinal);
            var currSet = new HashSet<string>(currLines, StringComparer.Ordinal);
            foreach (var line in prevLines)
            {
                if (!currSet.Contains(line))
                {
                    sb.Append("- ").AppendLine(line);
                }
            }
            foreach (var line in currLines)
            {
                if (!prevSet.Contains(line))
                {
                    sb.Append("+ ").AppendLine(line);
                }
            }
            var largeResult = sb.ToString().TrimEnd();
            return string.IsNullOrEmpty(largeResult) ? "(no changes)" : largeResult;
        }

        var n = prevLines.Length;
        var m = currLines.Length;
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                if (string.Equals(prevLines[i], currLines[j], StringComparison.Ordinal))
                {
                    lcs[i, j] = lcs[i + 1, j + 1] + 1;
                }
                else
                {
                    lcs[i, j] = Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
                }
            }
        }

        var pi = 0;
        var ci = 0;
        while (pi < n || ci < m)
        {
            if (pi < n && ci < m && string.Equals(prevLines[pi], currLines[ci], StringComparison.Ordinal))
            {
                pi++;
                ci++;
            }
            else if (pi < n && (ci == m || lcs[pi + 1, ci] >= lcs[pi, ci + 1]))
            {
                sb.Append("- ").AppendLine(prevLines[pi]);
                pi++;
            }
            else
            {
                sb.Append("+ ").AppendLine(currLines[ci]);
                ci++;
            }
        }

        var result = sb.ToString().TrimEnd();
        return string.IsNullOrEmpty(result) ? "(no changes)" : result;
    }

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }
        return text.Replace("\r\n", "\n").Split('\n');
    }

    private static void VisitElement(
        DomElement el,
        List<AccessibilityNode> parentChildren,
        DomDocument document,
        Dictionary<DomElement, ComputedStyle>? styles,
        Dictionary<string, string> labelMap,
        Dictionary<string, DomElement> idMap,
        Dictionary<string, DomElement> elementRefs,
        ref int refCounter,
        bool interactiveOnly)
    {
        if (IsHidden(el, styles))
        {
            return;
        }

        var role = DetermineRole(el);
        var isInteractive = IsInteractive(el, role);
        var shouldEmit = role is not null && (interactiveOnly ? isInteractive : (isInteractive || StructuralRoles.Contains(role) || el.HasAttribute("role")));

        if (!shouldEmit)
        {
            foreach (var child in el.ElementChildren)
            {
                VisitElement(child, parentChildren, document, styles, labelMap, idMap, elementRefs, ref refCounter, interactiveOnly);
            }
            return;
        }

        var node = new AccessibilityNode
        {
            Role = role!,
            TagName = el.TagName,
            Element = el,
            Name = ComputeAccessibleName(el, role!, labelMap, idMap),
            Description = NullIfEmpty(el.GetAttribute("aria-description") ?? el.GetAttribute("title")),
        };

        if (isInteractive)
        {
            refCounter++;
            var refId = $"@e{refCounter}";
            node.Ref = refId;
            elementRefs[refId] = el;
        }

        if (role == "heading")
        {
            if (el.TagName.Length == 2 && el.TagName[0] == 'h' && el.TagName[1] is >= '1' and <= '6')
            {
                node.Level = el.TagName[1] - '0';
            }
            else if (int.TryParse(el.GetAttribute("aria-level"), out var ariaLevel))
            {
                node.Level = Math.Clamp(ariaLevel, 1, 6);
            }
        }

        if (role == "link")
        {
            node.Href = NullIfEmpty(el.GetAttribute("href"));
        }

        if (role is "textbox" or "searchbox" or "combobox")
        {
            node.Value = el.TagName is "input" or "textarea" or "select"
                ? el.Value
                : NullIfEmpty(el.GetAttribute("aria-valuenow") ?? el.GetAttribute("value"));
            node.Placeholder = NullIfEmpty(el.GetAttribute("placeholder"));
        }

        if (role is "checkbox" or "radio" or "switch")
        {
            var ariaChecked = el.GetAttribute("aria-checked");
            if (!string.IsNullOrEmpty(ariaChecked))
            {
                node.Checked = ariaChecked.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            else if (el.TagName == "input")
            {
                node.Checked = el.Checked;
            }
        }

        if (el.Disabled || string.Equals(el.GetAttribute("aria-disabled"), "true", StringComparison.OrdinalIgnoreCase))
        {
            node.Disabled = true;
        }

        if (el.HasAttribute("required") || string.Equals(el.GetAttribute("aria-required"), "true", StringComparison.OrdinalIgnoreCase))
        {
            node.Required = true;
        }

        var ariaExpanded = el.GetAttribute("aria-expanded");
        if (!string.IsNullOrEmpty(ariaExpanded))
        {
            node.Expanded = ariaExpanded.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        if (el.HasAttribute("selected") || string.Equals(el.GetAttribute("aria-selected"), "true", StringComparison.OrdinalIgnoreCase))
        {
            node.Selected = true;
        }

        var targetList = interactiveOnly ? parentChildren : node.Children;

        if (role is not ("button" or "link" or "heading" or "img" or "textbox" or "searchbox" or "checkbox" or "radio" or "option"))
        {
            foreach (var child in el.ElementChildren)
            {
                VisitElement(child, targetList, document, styles, labelMap, idMap, elementRefs, ref refCounter, interactiveOnly);
            }
        }
        else if (role == "link")
        {
            // Keep nested interactive elements or images only if helpful.
            foreach (var child in el.ElementChildren)
            {
                if (child.TagName == "img" && string.IsNullOrEmpty(node.Name))
                {
                    var alt = NormalizeWhitespace(child.GetAttribute("alt"));
                    if (!string.IsNullOrEmpty(alt))
                    {
                        node.Name = alt;
                    }
                }
            }
        }

        if (role == "region" && string.IsNullOrEmpty(node.Name) && !el.HasAttribute("role"))
        {
            // Anonymous <section> is not a landmark per ARIA spec; lift children.
            if (!interactiveOnly)
            {
                parentChildren.AddRange(node.Children);
            }
            return;
        }

        parentChildren.Add(node);
    }

    private static string? DetermineRole(DomElement el)
    {
        var explicitRole = el.GetAttribute("role");
        if (!string.IsNullOrWhiteSpace(explicitRole))
        {
            var first = explicitRole.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrEmpty(first))
            {
                return first.ToLowerInvariant();
            }
        }

        return el.TagName switch
        {
            "h1" or "h2" or "h3" or "h4" or "h5" or "h6" => "heading",
            "a" => el.HasAttribute("href") ? "link" : null,
            "area" => el.HasAttribute("href") ? "link" : null,
            "button" or "summary" => "button",
            "input" => (el.GetAttribute("type") ?? "text").ToLowerInvariant() switch
            {
                "hidden" => null,
                "button" or "submit" or "reset" or "image" => "button",
                "checkbox" => "checkbox",
                "radio" => "radio",
                "search" => "searchbox",
                "range" => "slider",
                "number" => "spinbutton",
                _ => "textbox",
            },
            "textarea" => "textbox",
            "select" => "combobox",
            "option" => "option",
            "nav" => "navigation",
            "main" => "main",
            "header" => "banner",
            "footer" => "contentinfo",
            "aside" => "complementary",
            "ul" or "ol" => "list",
            "li" => "listitem",
            "img" => "img",
            "table" => "table",
            "tr" => "row",
            "th" => "columnheader",
            "td" => "cell",
            "form" => "form",
            "section" => "region",
            "article" => "article",
            "dialog" => "dialog",
            "hr" => "separator",
            _ => null,
        };
    }

    private static bool IsInteractive(DomElement el, string? role)
    {
        if (role is not null && InteractiveRoles.Contains(role))
        {
            return true;
        }

        if (el.HasAttribute("onclick") || el.HasAttribute("contenteditable"))
        {
            return true;
        }

        var tabIndex = el.GetAttribute("tabindex");
        if (!string.IsNullOrEmpty(tabIndex) && int.TryParse(tabIndex, out var ti) && ti >= 0)
        {
            return true;
        }

        return false;
    }

    private static bool IsHidden(DomElement el, Dictionary<DomElement, ComputedStyle>? styles)
    {
        if (SkippedTags.Contains(el.TagName))
        {
            return true;
        }

        if (el.TagName == "input" &&
            string.Equals(el.GetAttribute("type"), "hidden", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (el.HasAttribute("hidden") ||
            string.Equals(el.GetAttribute("aria-hidden"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (styles is not null && styles.TryGetValue(el, out var style))
        {
            if (style.Display == CssDisplay.None)
            {
                return true;
            }
        }
        else
        {
            var inlineStyle = el.GetAttribute("style");
            if (!string.IsNullOrEmpty(inlineStyle))
            {
                var compact = inlineStyle.Replace(" ", string.Empty).ToLowerInvariant();
                if (compact.Contains("display:none", StringComparison.Ordinal) ||
                    compact.Contains("visibility:hidden", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string ComputeAccessibleName(
        DomElement el,
        string role,
        Dictionary<string, string> labelMap,
        Dictionary<string, DomElement> idMap)
    {
        var labelledBy = el.GetAttribute("aria-labelledby");
        if (!string.IsNullOrWhiteSpace(labelledBy))
        {
            var parts = new List<string>();
            foreach (var id in labelledBy.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (idMap.TryGetValue(id, out var target))
                {
                    var txt = NormalizeWhitespace(target.TextContent);
                    if (!string.IsNullOrEmpty(txt))
                    {
                        parts.Add(txt);
                    }
                }
            }
            if (parts.Count > 0)
            {
                return string.Join(' ', parts);
            }
        }

        var ariaLabel = NormalizeWhitespace(el.GetAttribute("aria-label"));
        if (!string.IsNullOrEmpty(ariaLabel))
        {
            return ariaLabel;
        }

        if (el.TagName is "input" or "textarea" or "select")
        {
            if (!string.IsNullOrEmpty(el.Id) && labelMap.TryGetValue(el.Id, out var associatedLabel))
            {
                return associatedLabel;
            }

            var parent = el.ParentNode;
            while (parent is DomElement parentEl)
            {
                if (parentEl.TagName == "label")
                {
                    var labelText = NormalizeWhitespace(parentEl.TextContent);
                    if (!string.IsNullOrEmpty(labelText))
                    {
                        return labelText;
                    }
                    break;
                }
                parent = parentEl.ParentNode;
            }

            var inputType = (el.GetAttribute("type") ?? "text").ToLowerInvariant();
            if (inputType is "submit" or "reset" or "button")
            {
                var btnVal = NormalizeWhitespace(el.Value);
                if (!string.IsNullOrEmpty(btnVal))
                {
                    return btnVal;
                }
                if (inputType == "submit") return "Submit";
                if (inputType == "reset") return "Reset";
            }

            var placeholder = NormalizeWhitespace(el.GetAttribute("placeholder"));
            if (!string.IsNullOrEmpty(placeholder))
            {
                return placeholder;
            }

            var titleAttr = NormalizeWhitespace(el.GetAttribute("title"));
            if (!string.IsNullOrEmpty(titleAttr))
            {
                return titleAttr;
            }

            return NormalizeWhitespace(el.GetAttribute("name"));
        }

        if (el.TagName == "img")
        {
            return NormalizeWhitespace(el.GetAttribute("alt") ?? el.GetAttribute("title"));
        }

        if (role is "heading" or "link" or "button" or "listitem" or "option" or "columnheader" or "rowheader" or "cell" or "tab" or "menuitem")
        {
            var text = NormalizeWhitespace(GetVisibleNodeText(el));
            if (!string.IsNullOrEmpty(text))
            {
                return Truncate(text, 200);
            }
        }

        return NormalizeWhitespace(el.GetAttribute("title"));
    }

    private static string GetVisibleNodeText(DomElement el)
    {
        var sb = new StringBuilder();
        AppendVisibleText(el, sb);
        return sb.ToString();
    }

    private static void AppendVisibleText(DomNode node, StringBuilder sb)
    {
        if (node is DomText t)
        {
            sb.Append(t.TextContent);
            return;
        }

        if (node is not DomElement el || SkippedTags.Contains(el.TagName) || el.HasAttribute("hidden"))
        {
            return;
        }

        if (el.TagName == "img")
        {
            var alt = el.GetAttribute("alt");
            if (!string.IsNullOrEmpty(alt))
            {
                sb.Append(' ').Append(alt).Append(' ');
            }
            return;
        }

        foreach (var child in el.ChildNodes)
        {
            AppendVisibleText(child, sb);
        }
    }

    private static Dictionary<string, string> BuildLabelMap(DomDocument document)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var label in document.QuerySelectorAll("label[for]"))
        {
            var forId = label.GetAttribute("for");
            if (!string.IsNullOrEmpty(forId))
            {
                var text = NormalizeWhitespace(label.TextContent);
                if (!string.IsNullOrEmpty(text))
                {
                    map[forId] = text;
                }
            }
        }
        return map;
    }

    private static Dictionary<string, DomElement> BuildIdMap(DomDocument document)
    {
        var map = new Dictionary<string, DomElement>(StringComparer.Ordinal);
        WalkIds(document, map);
        return map;
    }

    private static void WalkIds(DomNode node, Dictionary<string, DomElement> map)
    {
        if (node is DomElement el && !string.IsNullOrEmpty(el.Id))
        {
            map.TryAdd(el.Id, el);
        }

        foreach (var child in node.ChildNodes)
        {
            WalkIds(child, map);
        }
    }

    private static string RenderTextTree(AccessibilityNode root, bool interactiveOnly)
    {
        var sb = new StringBuilder();
        if (interactiveOnly)
        {
            foreach (var child in root.Children)
            {
                AppendNodeText(child, sb, depth: 0);
            }
        }
        else
        {
            AppendNodeText(root, sb, depth: 0);
        }
        return sb.ToString().TrimEnd('\n');
    }

    private static void AppendNodeText(AccessibilityNode node, StringBuilder sb, int depth)
    {
        sb.Append(' ', depth * 2);
        sb.Append("- ");
        sb.Append(node.Role);

        if (!string.IsNullOrEmpty(node.Name))
        {
            sb.Append(" \"");
            sb.Append(node.Name.Replace("\"", "\\\""));
            sb.Append('"');
        }

        var attrs = new List<string>();
        if (node.Ref is not null) attrs.Add($"ref={node.Ref}");
        if (node.Level.HasValue) attrs.Add($"level={node.Level.Value}");
        if (node.Checked == true) attrs.Add("checked");
        if (node.Disabled == true) attrs.Add("disabled");
        if (node.Required == true) attrs.Add("required");
        if (node.Expanded.HasValue) attrs.Add($"expanded={node.Expanded.Value.ToString().ToLowerInvariant()}");
        if (node.Selected == true) attrs.Add("selected");
        if (!string.IsNullOrEmpty(node.Value)) attrs.Add($"value=\"{node.Value}\"");
        if (!string.IsNullOrEmpty(node.Href)) attrs.Add($"href=\"{node.Href}\"");

        if (attrs.Count > 0)
        {
            sb.Append(" [");
            sb.Append(string.Join(' ', attrs));
            sb.Append(']');
        }

        sb.Append('\n');

        foreach (var child in node.Children)
        {
            AppendNodeText(child, sb, depth + 1);
        }
    }

    private static string RenderJson(AccessibilityNode root, bool interactiveOnly)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            if (interactiveOnly)
            {
                writer.WriteStartArray();
                foreach (var child in root.Children)
                {
                    WriteNodeJson(writer, child);
                }
                writer.WriteEndArray();
            }
            else
            {
                WriteNodeJson(writer, root);
            }
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteNodeJson(Utf8JsonWriter writer, AccessibilityNode node)
    {
        writer.WriteStartObject();
        writer.WriteString("role", node.Role);
        if (!string.IsNullOrEmpty(node.Name)) writer.WriteString("name", node.Name);
        if (node.Ref is not null) writer.WriteString("ref", node.Ref);
        if (node.Level.HasValue) writer.WriteNumber("level", node.Level.Value);
        if (node.Value is not null) writer.WriteString("value", node.Value);
        if (node.Placeholder is not null) writer.WriteString("placeholder", node.Placeholder);
        if (node.Description is not null) writer.WriteString("description", node.Description);
        if (node.Href is not null) writer.WriteString("href", node.Href);
        if (node.Checked.HasValue) writer.WriteBoolean("checked", node.Checked.Value);
        if (node.Disabled.HasValue) writer.WriteBoolean("disabled", node.Disabled.Value);
        if (node.Required.HasValue) writer.WriteBoolean("required", node.Required.Value);
        if (node.Expanded.HasValue) writer.WriteBoolean("expanded", node.Expanded.Value);
        if (node.Selected.HasValue) writer.WriteBoolean("selected", node.Selected.Value);
        if (node.TagName is not null) writer.WriteString("tag", node.TagName);

        if (node.Children.Count > 0)
        {
            writer.WriteStartArray("children");
            foreach (var child in node.Children)
            {
                WriteNodeJson(writer, child);
            }
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static string NormalizeWhitespace(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        var lastSpace = true;
        foreach (var ch in input)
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

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : string.Concat(value.AsSpan(0, maxLength - 3), "...");
}
