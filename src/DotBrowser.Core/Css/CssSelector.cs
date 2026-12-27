using System.Globalization;
using DotBrowser.Core.Dom;

namespace DotBrowser.Core.Css;

public readonly record struct CssSpecificity(int Ids, int Classes, int Elements) : IComparable<CssSpecificity>
{
    public static CssSpecificity Zero => new(0, 0, 0);

    public static CssSpecificity operator +(CssSpecificity a, CssSpecificity b)
        => new(a.Ids + b.Ids, a.Classes + b.Classes, a.Elements + b.Elements);

    public int CompareTo(CssSpecificity other)
    {
        var c = Ids.CompareTo(other.Ids);
        if (c != 0)
        {
            return c;
        }
        c = Classes.CompareTo(other.Classes);
        if (c != 0)
        {
            return c;
        }
        return Elements.CompareTo(other.Elements);
    }

    public static bool operator >(CssSpecificity a, CssSpecificity b) => a.CompareTo(b) > 0;
    public static bool operator <(CssSpecificity a, CssSpecificity b) => a.CompareTo(b) < 0;
    public static bool operator >=(CssSpecificity a, CssSpecificity b) => a.CompareTo(b) >= 0;
    public static bool operator <=(CssSpecificity a, CssSpecificity b) => a.CompareTo(b) <= 0;
}

internal enum Combinator
{
    None,
    Descendant,
    Child,
    NextSibling,
    SubsequentSibling
}

internal enum AttributeOperator
{
    Exists,
    Equals,
    ContainsWord,
    DashPrefix,
    StartsWith,
    EndsWith,
    Contains
}

internal sealed class AttributeSelector
{
    public required string Name { get; init; }
    public AttributeOperator Operator { get; init; }
    public string Value { get; init; } = string.Empty;
    public bool CaseInsensitive { get; init; }
}

internal sealed class PseudoClassSelector
{
    public required string Name { get; init; }
    public string? Argument { get; init; }
    public List<ParsedSelector>? ParsedArgument { get; init; }
}

internal sealed class CompoundSelector
{
    public string? TagName { get; set; }
    public bool Universal { get; set; }
    public List<string> Ids { get; } = [];
    public List<string> Classes { get; } = [];
    public List<AttributeSelector> Attributes { get; } = [];
    public List<PseudoClassSelector> PseudoClasses { get; } = [];
}

internal sealed class ParsedSelector
{
    // Ordered left-to-right; Combinators[i] sits between Compounds[i-1] and Compounds[i].
    public List<CompoundSelector> Compounds { get; } = [];
    public List<Combinator> Combinators { get; } = [];
    public CssSpecificity Specificity { get; set; }
    public Combinator LeadingCombinator { get; set; } = Combinator.None;
}

public static class CssSelector
{
    private const int MaxSelectorCacheSize = 512;
    private static readonly Lock SelectorCacheLock = new();
    private static readonly Dictionary<string, List<ParsedSelector>> SelectorCache = new(StringComparer.Ordinal);

    private static List<ParsedSelector> GetCachedSelectorList(string selector)
    {
        lock (SelectorCacheLock)
        {
            if (SelectorCache.TryGetValue(selector, out var cached))
            {
                return cached;
            }
        }
        var parsed = ParseSelectorList(selector);
        lock (SelectorCacheLock)
        {
            if (SelectorCache.Count >= MaxSelectorCacheSize)
            {
                SelectorCache.Clear();
            }
            SelectorCache[selector] = parsed;
        }
        return parsed;
    }

    public static bool Matches(DomElement element, string selector)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (string.IsNullOrWhiteSpace(selector))
        {
            return false;
        }
        var list = GetCachedSelectorList(selector);
        for (var i = 0; i < list.Count; i++)
        {
            if (MatchesParsed(element, list[i]))
            {
                return true;
            }
        }
        return false;
    }

    public static DomElement? QuerySelector(DomNode root, string selector)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (string.IsNullOrWhiteSpace(selector))
        {
            return null;
        }
        var list = GetCachedSelectorList(selector);
        if (list.Count == 0)
        {
            return null;
        }
        if (list.Count == 1 && list[0].Compounds.Count == 1)
        {
            var c = list[0].Compounds[0];
            if (c.Attributes.Count == 0 && c.PseudoClasses.Count == 0)
            {
                if (c.Ids.Count == 1 && c.Classes.Count == 0 && c.TagName is null)
                {
                    return root is DomDocument doc
                        ? doc.GetElementById(c.Ids[0])
                        : FindFirstById(root, c.Ids[0]);
                }
                if (c.Classes.Count == 1 && c.Ids.Count == 0 && c.TagName is null)
                {
                    return FindFirstByClass(root, c.Classes[0]);
                }
                if (c.TagName is not null && c.Ids.Count == 0 && c.Classes.Count == 0 && !c.Universal)
                {
                    return FindFirstByTag(root, c.TagName);
                }
            }
        }
        return FindFirstMatching(root, list);
    }

    public static IReadOnlyList<DomElement> QuerySelectorAll(DomNode root, string selector)
    {
        ArgumentNullException.ThrowIfNull(root);
        var results = new List<DomElement>();
        if (string.IsNullOrWhiteSpace(selector))
        {
            return results;
        }
        var list = GetCachedSelectorList(selector);
        if (list.Count == 0)
        {
            return results;
        }
        if (list.Count == 1 && list[0].Compounds.Count == 1)
        {
            var c = list[0].Compounds[0];
            if (c.Attributes.Count == 0 && c.PseudoClasses.Count == 0)
            {
                if (c.Ids.Count == 1 && c.Classes.Count == 0 && c.TagName is null && root is DomDocument doc)
                {
                    doc.CollectById(c.Ids[0], results);
                    return results;
                }
                if (c.Classes.Count == 1 && c.Ids.Count == 0 && c.TagName is null)
                {
                    CollectByClass(root, c.Classes[0], results);
                    return results;
                }
                if (c.TagName is not null && c.Ids.Count == 0 && c.Classes.Count == 0 && !c.Universal)
                {
                    CollectByTag(root, c.TagName, results);
                    return results;
                }
            }
        }
        CollectMatching(root, list, results);
        return results;
    }

    private static DomElement? FindFirstById(DomNode node, string id)
    {
        var children = node.InternalChildNodes;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child is DomElement el && string.Equals(el.RawId, id, StringComparison.Ordinal))
            {
                return el;
            }
            if (child.InternalChildNodes.Count > 0)
            {
                var found = FindFirstById(child, id);
                if (found is not null) return found;
            }
        }
        return null;
    }

    private static DomElement? FindFirstByClass(DomNode node, string cls)
    {
        var children = node.InternalChildNodes;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child is DomElement el && el.HasClass(cls.AsSpan()))
            {
                return el;
            }
            if (child.InternalChildNodes.Count > 0)
            {
                var found = FindFirstByClass(child, cls);
                if (found is not null) return found;
            }
        }
        return null;
    }

    private static DomElement? FindFirstByTag(DomNode node, string tag)
    {
        var children = node.InternalChildNodes;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child is DomElement el && string.Equals(el.TagName, tag, StringComparison.Ordinal))
            {
                return el;
            }
            if (child.InternalChildNodes.Count > 0)
            {
                var found = FindFirstByTag(child, tag);
                if (found is not null) return found;
            }
        }
        return null;
    }

    private static DomElement? FindFirstMatching(DomNode node, List<ParsedSelector> list)
    {
        var children = node.InternalChildNodes;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child is DomElement el)
            {
                for (var s = 0; s < list.Count; s++)
                {
                    if (MatchesParsed(el, list[s]))
                    {
                        return el;
                    }
                }
            }
            if (child.InternalChildNodes.Count > 0)
            {
                var found = FindFirstMatching(child, list);
                if (found is not null) return found;
            }
        }
        return null;
    }

    private static void CollectByClass(DomNode node, string cls, List<DomElement> results)
    {
        var children = node.InternalChildNodes;
        var span = cls.AsSpan();
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child is DomElement el && el.HasClass(span))
            {
                results.Add(el);
            }
            if (child.InternalChildNodes.Count > 0)
            {
                CollectByClass(child, cls, results);
            }
        }
    }

    private static void CollectByTag(DomNode node, string tag, List<DomElement> results)
    {
        var children = node.InternalChildNodes;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child is DomElement el && string.Equals(el.TagName, tag, StringComparison.Ordinal))
            {
                results.Add(el);
            }
            if (child.InternalChildNodes.Count > 0)
            {
                CollectByTag(child, tag, results);
            }
        }
    }

    private static void CollectMatching(DomNode node, List<ParsedSelector> list, List<DomElement> results)
    {
        var children = node.InternalChildNodes;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child is DomElement el)
            {
                for (var s = 0; s < list.Count; s++)
                {
                    if (MatchesParsed(el, list[s]))
                    {
                        results.Add(el);
                        break;
                    }
                }
            }
            if (child.InternalChildNodes.Count > 0)
            {
                CollectMatching(child, list, results);
            }
        }
    }

    internal static List<ParsedSelector> ParseSelectorList(string selector, bool allowLeadingCombinator = false)
    {
        var result = new List<ParsedSelector>();
        if (string.IsNullOrWhiteSpace(selector))
        {
            return result;
        }

        foreach (var part in SplitTopLevel(selector, ','))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }
            var parsed = ParseComplexSelector(trimmed, allowLeadingCombinator);
            if (parsed is not null && parsed.Compounds.Count > 0)
            {
                parsed.Specificity = ComputeSpecificity(parsed);
                result.Add(parsed);
            }
        }

        return result;
    }

    internal static bool MatchesParsed(DomElement element, ParsedSelector selector)
    {
        if (selector.Compounds.Count == 0)
        {
            return false;
        }
        return MatchFromRight(element, selector, selector.Compounds.Count - 1);
    }

    private static bool MatchFromRight(DomElement element, ParsedSelector selector, int index)
    {
        if (!MatchesCompound(element, selector.Compounds[index]))
        {
            return false;
        }
        if (index == 0)
        {
            return true;
        }

        var combinator = selector.Combinators[index];
        switch (combinator)
        {
            case Combinator.Descendant:
            {
                var ancestor = element.ParentElement;
                while (ancestor is not null)
                {
                    if (MatchFromRight(ancestor, selector, index - 1))
                    {
                        return true;
                    }
                    ancestor = ancestor.ParentElement;
                }
                return false;
            }
            case Combinator.Child:
            {
                var parent = element.ParentElement;
                return parent is not null && MatchFromRight(parent, selector, index - 1);
            }
            case Combinator.NextSibling:
            {
                var prev = element.PreviousElementSibling;
                return prev is not null && MatchFromRight(prev, selector, index - 1);
            }
            case Combinator.SubsequentSibling:
            {
                var prev = element.PreviousElementSibling;
                while (prev is not null)
                {
                    if (MatchFromRight(prev, selector, index - 1))
                    {
                        return true;
                    }
                    prev = prev.PreviousElementSibling;
                }
                return false;
            }
            default:
                return false;
        }
    }

    private static bool MatchesCompound(DomElement element, CompoundSelector compound)
    {
        if (compound.TagName is not null && !string.Equals(element.TagName, compound.TagName, StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < compound.Ids.Count; i++)
        {
            if (!string.Equals(element.RawId, compound.Ids[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        for (var i = 0; i < compound.Classes.Count; i++)
        {
            if (!element.HasClass(compound.Classes[i].AsSpan()))
            {
                return false;
            }
        }

        for (var i = 0; i < compound.Attributes.Count; i++)
        {
            if (!MatchesAttribute(element, compound.Attributes[i]))
            {
                return false;
            }
        }

        for (var i = 0; i < compound.PseudoClasses.Count; i++)
        {
            if (!MatchesPseudoClass(element, compound.PseudoClasses[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesAttribute(DomElement element, AttributeSelector attr)
    {
        var actual = element.GetAttribute(attr.Name);
        if (actual is null)
        {
            return false;
        }
        if (attr.Operator == AttributeOperator.Exists)
        {
            return true;
        }

        var cmp = attr.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return attr.Operator switch
        {
            AttributeOperator.Equals => string.Equals(actual, attr.Value, cmp),
            AttributeOperator.ContainsWord => MatchesWord(actual, attr.Value, cmp),
            AttributeOperator.DashPrefix => string.Equals(actual, attr.Value, cmp) ||
                                            (actual.Length > attr.Value.Length &&
                                             actual.StartsWith(attr.Value, cmp) &&
                                             actual[attr.Value.Length] == '-'),
            AttributeOperator.StartsWith => attr.Value.Length > 0 && actual.StartsWith(attr.Value, cmp),
            AttributeOperator.EndsWith => attr.Value.Length > 0 && actual.EndsWith(attr.Value, cmp),
            AttributeOperator.Contains => attr.Value.Length > 0 && actual.Contains(attr.Value, cmp),
            _ => false
        };
    }

    private static bool MatchesWord(string actual, string target, StringComparison cmp)
    {
        if (string.IsNullOrEmpty(target))
        {
            return false;
        }
        var words = actual.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            if (string.Equals(words[i], target, cmp))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesPseudoClass(DomElement element, PseudoClassSelector pseudo)
    {
        switch (pseudo.Name)
        {
            case "root":
                return element.ParentNode is DomDocument;

            case "first-child":
                return element.ParentElement is not null && element.PreviousElementSibling is null;

            case "last-child":
                return element.ParentElement is not null && element.NextElementSibling is null;

            case "only-child":
                return element.ParentElement is not null &&
                       element.PreviousElementSibling is null &&
                       element.NextElementSibling is null;

            case "first-of-type":
                return element.ParentElement is not null && GetTypeIndex(element, fromEnd: false) == 1;

            case "last-of-type":
                return element.ParentElement is not null && GetTypeIndex(element, fromEnd: true) == 1;

            case "only-of-type":
                return element.ParentElement is not null &&
                       GetTypeIndex(element, fromEnd: false) == 1 &&
                       GetTypeIndex(element, fromEnd: true) == 1;

            case "nth-child":
                return element.ParentElement is not null &&
                       MatchesAnPlusB(GetChildIndex(element, fromEnd: false), pseudo.Argument);

            case "nth-last-child":
                return element.ParentElement is not null &&
                       MatchesAnPlusB(GetChildIndex(element, fromEnd: true), pseudo.Argument);

            case "nth-of-type":
                return element.ParentElement is not null &&
                       MatchesAnPlusB(GetTypeIndex(element, fromEnd: false), pseudo.Argument);

            case "nth-last-of-type":
                return element.ParentElement is not null &&
                       MatchesAnPlusB(GetTypeIndex(element, fromEnd: true), pseudo.Argument);

            case "empty":
                for (var i = 0; i < element.ChildNodes.Count; i++)
                {
                    var child = element.ChildNodes[i];
                    if (child is DomElement)
                    {
                        return false;
                    }
                    if (child is DomText t && t.Data.Length > 0)
                    {
                        return false;
                    }
                }
                return true;

            case "checked":
                if (element.TagName == "input")
                {
                    var type = element.GetAttribute("type")?.ToLowerInvariant();
                    return (type is "checkbox" or "radio") && element.Checked;
                }
                if (element.TagName == "option")
                {
                    return element.Selected;
                }
                return false;

            case "disabled":
                return IsFormControl(element.TagName) && element.Disabled;

            case "enabled":
                return IsFormControl(element.TagName) && !element.Disabled;

            case "link":
                return element.TagName is "a" or "area" && element.HasAttribute("href");

            case "not":
                if (pseudo.ParsedArgument is null || pseudo.ParsedArgument.Count == 0)
                {
                    return true;
                }
                for (var i = 0; i < pseudo.ParsedArgument.Count; i++)
                {
                    if (MatchesParsed(element, pseudo.ParsedArgument[i]))
                    {
                        return false;
                    }
                }
                return true;

            case "is":
            case "where":
                if (pseudo.ParsedArgument is null || pseudo.ParsedArgument.Count == 0)
                {
                    return false;
                }
                for (var i = 0; i < pseudo.ParsedArgument.Count; i++)
                {
                    if (MatchesParsed(element, pseudo.ParsedArgument[i]))
                    {
                        return true;
                    }
                }
                return false;

            case "has":
                if (pseudo.ParsedArgument is null || pseudo.ParsedArgument.Count == 0)
                {
                    return false;
                }
                for (var i = 0; i < pseudo.ParsedArgument.Count; i++)
                {
                    if (MatchesHas(element, pseudo.ParsedArgument[i]))
                    {
                        return true;
                    }
                }
                return false;

            // Interactive/state pseudo-classes don't match in static snapshot
            case "hover":
            case "active":
            case "focus":
            case "focus-visible":
            case "focus-within":
            case "visited":
            case "target":
                return false;

            default:
                return false;
        }
    }

    private static bool MatchesHas(DomElement anchor, ParsedSelector relSelector)
    {
        var leading = relSelector.LeadingCombinator == Combinator.None
            ? Combinator.Descendant
            : relSelector.LeadingCombinator;

        if (relSelector.Compounds.Count > 1)
        {
            if (leading is Combinator.NextSibling or Combinator.SubsequentSibling)
            {
                var next = anchor.NextElementSibling;
                while (next is not null)
                {
                    if (MatchRelativeLeftmost(next, anchor, relSelector, relSelector.Compounds.Count - 1))
                    {
                        return true;
                    }
                    foreach (var desc in next.DescendantElements())
                    {
                        if (MatchRelativeLeftmost(desc, anchor, relSelector, relSelector.Compounds.Count - 1))
                        {
                            return true;
                        }
                    }
                    next = next.NextElementSibling;
                }
                return false;
            }
            foreach (var desc in anchor.DescendantElements())
            {
                if (MatchRelativeLeftmost(desc, anchor, relSelector, relSelector.Compounds.Count - 1))
                {
                    return true;
                }
            }
            return false;
        }

        switch (leading)
        {
            case Combinator.Descendant:
                foreach (var desc in anchor.DescendantElements())
                {
                    if (MatchesCompound(desc, relSelector.Compounds[0]))
                    {
                        return true;
                    }
                }
                return false;

            case Combinator.Child:
                for (var i = 0; i < anchor.ChildNodes.Count; i++)
                {
                    if (anchor.ChildNodes[i] is DomElement child && MatchesCompound(child, relSelector.Compounds[0]))
                    {
                        return true;
                    }
                }
                return false;

            case Combinator.NextSibling:
            {
                var next = anchor.NextElementSibling;
                return next is not null && MatchesCompound(next, relSelector.Compounds[0]);
            }

            case Combinator.SubsequentSibling:
            {
                var next = anchor.NextElementSibling;
                while (next is not null)
                {
                    if (MatchesCompound(next, relSelector.Compounds[0]))
                    {
                        return true;
                    }
                    next = next.NextElementSibling;
                }
                return false;
            }

            default:
                return false;
        }
    }

    private static bool MatchRelativeLeftmost(DomElement element, DomElement anchor, ParsedSelector selector, int index)
    {
        if (!MatchesCompound(element, selector.Compounds[index]))
        {
            return false;
        }
        if (index == 0)
        {
            var leading = selector.LeadingCombinator == Combinator.None ? Combinator.Descendant : selector.LeadingCombinator;
            return leading switch
            {
                Combinator.Child => element.ParentElement == anchor,
                Combinator.Descendant => anchor.Contains(element) && element != anchor,
                Combinator.NextSibling => anchor.NextElementSibling == element,
                Combinator.SubsequentSibling => IsSubsequentSibling(anchor, element),
                _ => false
            };
        }
        var comb = selector.Combinators[index];
        return comb switch
        {
            Combinator.Child => element.ParentElement is { } p && MatchRelativeLeftmost(p, anchor, selector, index - 1),
            Combinator.Descendant => MatchAnyAncestor(element, anchor, selector, index - 1),
            Combinator.NextSibling => element.PreviousElementSibling is { } prev && MatchRelativeLeftmost(prev, anchor, selector, index - 1),
            Combinator.SubsequentSibling => MatchAnyPrevSibling(element, anchor, selector, index - 1),
            _ => false
        };
    }

    private static bool MatchAnyAncestor(DomElement element, DomElement anchor, ParsedSelector selector, int index)
    {
        var cur = element.ParentElement;
        while (cur is not null && cur != anchor)
        {
            if (MatchRelativeLeftmost(cur, anchor, selector, index))
            {
                return true;
            }
            cur = cur.ParentElement;
        }
        return false;
    }

    private static bool MatchAnyPrevSibling(DomElement element, DomElement anchor, ParsedSelector selector, int index)
    {
        var cur = element.PreviousElementSibling;
        while (cur is not null)
        {
            if (MatchRelativeLeftmost(cur, anchor, selector, index))
            {
                return true;
            }
            cur = cur.PreviousElementSibling;
        }
        return false;
    }

    private static bool IsSubsequentSibling(DomElement anchor, DomElement candidate)
    {
        var cur = anchor.NextElementSibling;
        while (cur is not null)
        {
            if (cur == candidate)
            {
                return true;
            }
            cur = cur.NextElementSibling;
        }
        return false;
    }

    private static bool IsFormControl(string tag)
        => tag is "button" or "input" or "select" or "textarea" or "optgroup" or "option" or "fieldset";

    private static int GetChildIndex(DomElement element, bool fromEnd)
    {
        var index = 1;
        DomElement? cur = fromEnd ? element.NextElementSibling : element.PreviousElementSibling;
        while (cur is not null)
        {
            index++;
            cur = fromEnd ? cur.NextElementSibling : cur.PreviousElementSibling;
        }
        return index;
    }

    private static int GetTypeIndex(DomElement element, bool fromEnd)
    {
        var index = 1;
        DomElement? cur = fromEnd ? element.NextElementSibling : element.PreviousElementSibling;
        while (cur is not null)
        {
            if (string.Equals(cur.TagName, element.TagName, StringComparison.OrdinalIgnoreCase))
            {
                index++;
            }
            cur = fromEnd ? cur.NextElementSibling : cur.PreviousElementSibling;
        }
        return index;
    }

    private static bool MatchesAnPlusB(int index, string? expr)
    {
        if (string.IsNullOrWhiteSpace(expr))
        {
            return false;
        }
        var s = expr.Trim().ToLowerInvariant();
        if (s == "odd")
        {
            return index % 2 == 1;
        }
        if (s == "even")
        {
            return index % 2 == 0;
        }

        // Remove spaces around + and -
        var compact = s.Replace(" ", string.Empty).Replace("\t", string.Empty);
        var nPos = compact.IndexOf('n');
        if (nPos < 0)
        {
            return int.TryParse(compact, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exact) && index == exact;
        }

        var aPart = compact[..nPos];
        var bPart = compact[(nPos + 1)..];
        int a;
        if (aPart.Length == 0 || aPart == "+")
        {
            a = 1;
        }
        else if (aPart == "-")
        {
            a = -1;
        }
        else if (!int.TryParse(aPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out a))
        {
            return false;
        }

        var b = 0;
        if (bPart.Length > 0 && !int.TryParse(bPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out b))
        {
            return false;
        }

        if (a == 0)
        {
            return index == b;
        }
        var diff = index - b;
        if (diff % a != 0)
        {
            return false;
        }
        var k = diff / a;
        return k >= 0;
    }

    private static ParsedSelector? ParseComplexSelector(string input, bool allowLeadingCombinator)
    {
        var parsed = new ParsedSelector();
        var i = 0;
        var len = input.Length;
        var pendingCombinator = Combinator.None;

        if (allowLeadingCombinator && i < len)
        {
            SkipSpaces(input, ref i);
            if (i < len && input[i] is '>' or '+' or '~')
            {
                parsed.LeadingCombinator = input[i] switch
                {
                    '>' => Combinator.Child,
                    '+' => Combinator.NextSibling,
                    '~' => Combinator.SubsequentSibling,
                    _ => Combinator.Descendant
                };
                i++;
                SkipSpaces(input, ref i);
            }
        }

        while (i < len)
        {
            SkipSpaces(input, ref i);
            if (i >= len)
            {
                break;
            }

            if (parsed.Compounds.Count > 0)
            {
                if (input[i] is '>' or '+' or '~')
                {
                    pendingCombinator = input[i] switch
                    {
                        '>' => Combinator.Child,
                        '+' => Combinator.NextSibling,
                        '~' => Combinator.SubsequentSibling,
                        _ => Combinator.Descendant
                    };
                    i++;
                    SkipSpaces(input, ref i);
                }
                else if (pendingCombinator == Combinator.None)
                {
                    pendingCombinator = Combinator.Descendant;
                }
            }

            var compound = ParseCompoundSelector(input, ref i);
            if (compound is null)
            {
                return null;
            }
            parsed.Compounds.Add(compound);
            parsed.Combinators.Add(pendingCombinator);
            pendingCombinator = Combinator.None;

            // Check if whitespace follows before next combinator or compound
            var wsStart = i;
            SkipSpaces(input, ref i);
            if (i < len && parsed.Compounds.Count > 0)
            {
                if (input[i] is '>' or '+' or '~')
                {
                    pendingCombinator = input[i] switch
                    {
                        '>' => Combinator.Child,
                        '+' => Combinator.NextSibling,
                        '~' => Combinator.SubsequentSibling,
                        _ => Combinator.Descendant
                    };
                    i++;
                }
                else if (i > wsStart)
                {
                    pendingCombinator = Combinator.Descendant;
                }
            }
        }

        return parsed;
    }

    private static CompoundSelector? ParseCompoundSelector(string input, ref int i)
    {
        var compound = new CompoundSelector();
        var len = input.Length;
        var parsedAnything = false;

        while (i < len)
        {
            var ch = input[i];
            if (char.IsWhiteSpace(ch) || ch is '>' or '+' or '~')
            {
                break;
            }

            if (ch == '*')
            {
                compound.Universal = true;
                parsedAnything = true;
                i++;
            }
            else if (ch == '#')
            {
                i++;
                var id = ReadIdentifier(input, ref i);
                if (id.Length == 0)
                {
                    return null;
                }
                compound.Ids.Add(id);
                parsedAnything = true;
            }
            else if (ch == '.')
            {
                i++;
                var cls = ReadIdentifier(input, ref i);
                if (cls.Length == 0)
                {
                    return null;
                }
                compound.Classes.Add(cls);
                parsedAnything = true;
            }
            else if (ch == '[')
            {
                var attr = ParseAttributeSelector(input, ref i);
                if (attr is null)
                {
                    return null;
                }
                compound.Attributes.Add(attr);
                parsedAnything = true;
            }
            else if (ch == ':')
            {
                i++;
                var isPseudoElement = false;
                if (i < len && input[i] == ':')
                {
                    isPseudoElement = true;
                    i++;
                }
                var name = ReadIdentifier(input, ref i).ToLowerInvariant();
                if (name.Length == 0)
                {
                    return null;
                }
                string? arg = null;
                if (i < len && input[i] == '(')
                {
                    arg = ReadBalancedParens(input, ref i);
                }
                if (isPseudoElement || name is "before" or "after" or "first-line" or "first-letter" or "placeholder" or "selection" or "marker")
                {
                    // Treat pseudo-elements as non-matching for DOM queries/style rules on the element itself
                    // so rules like a::after { content: "" } do not clobber the element's own styles.
                    compound.PseudoClasses.Add(new PseudoClassSelector { Name = "__pseudo_element__" });
                }
                else
                {
                    List<ParsedSelector>? parsedArg = null;
                    if (arg is not null && name is "not" or "is" or "where" or "has")
                    {
                        parsedArg = ParseSelectorList(arg, allowLeadingCombinator: name == "has");
                    }
                    compound.PseudoClasses.Add(new PseudoClassSelector
                    {
                        Name = name,
                        Argument = arg,
                        ParsedArgument = parsedArg
                    });
                }
                parsedAnything = true;
            }
            else if (IsIdentStart(ch) || ch == '\\')
            {
                var tag = ReadIdentifier(input, ref i);
                if (tag.Length == 0)
                {
                    return null;
                }
                compound.TagName = tag.ToLowerInvariant();
                parsedAnything = true;
            }
            else
            {
                return null;
            }
        }

        return parsedAnything ? compound : null;
    }

    private static AttributeSelector? ParseAttributeSelector(string input, ref int i)
    {
        i++; // skip [
        SkipSpaces(input, ref i);
        var name = ReadIdentifier(input, ref i);
        if (name.Length == 0)
        {
            return null;
        }
        SkipSpaces(input, ref i);

        var op = AttributeOperator.Exists;
        var value = string.Empty;
        var caseInsensitive = false;

        if (i < input.Length && input[i] != ']')
        {
            if (i + 1 < input.Length && input[i + 1] == '=')
            {
                op = input[i] switch
                {
                    '~' => AttributeOperator.ContainsWord,
                    '|' => AttributeOperator.DashPrefix,
                    '^' => AttributeOperator.StartsWith,
                    '$' => AttributeOperator.EndsWith,
                    '*' => AttributeOperator.Contains,
                    _ => AttributeOperator.Exists
                };
                if (op == AttributeOperator.Exists)
                {
                    return null;
                }
                i += 2;
            }
            else if (input[i] == '=')
            {
                op = AttributeOperator.Equals;
                i++;
            }
            else
            {
                return null;
            }

            SkipSpaces(input, ref i);
            if (i < input.Length && input[i] is '"' or '\'')
            {
                var quote = input[i++];
                var sb = new System.Text.StringBuilder();
                while (i < input.Length && input[i] != quote)
                {
                    if (input[i] == '\\' && i + 1 < input.Length)
                    {
                        i++;
                    }
                    sb.Append(input[i++]);
                }
                if (i < input.Length)
                {
                    i++;
                }
                value = sb.ToString();
            }
            else
            {
                var start = i;
                while (i < input.Length && !char.IsWhiteSpace(input[i]) && input[i] != ']')
                {
                    i++;
                }
                value = input[start..i];
            }

            SkipSpaces(input, ref i);
            if (i < input.Length && input[i] is 'i' or 'I')
            {
                caseInsensitive = true;
                i++;
                SkipSpaces(input, ref i);
            }
            else if (i < input.Length && input[i] is 's' or 'S')
            {
                i++;
                SkipSpaces(input, ref i);
            }
        }

        if (i >= input.Length || input[i] != ']')
        {
            return null;
        }
        i++; // skip ]

        return new AttributeSelector
        {
            Name = name.ToLowerInvariant(),
            Operator = op,
            Value = value,
            CaseInsensitive = caseInsensitive
        };
    }

    private static CssSpecificity ComputeSpecificity(ParsedSelector selector)
    {
        var total = CssSpecificity.Zero;
        for (var i = 0; i < selector.Compounds.Count; i++)
        {
            var c = selector.Compounds[i];
            if (c.TagName is not null)
            {
                total += new CssSpecificity(0, 0, 1);
            }
            total += new CssSpecificity(c.Ids.Count, c.Classes.Count + c.Attributes.Count, 0);
            for (var j = 0; j < c.PseudoClasses.Count; j++)
            {
                var p = c.PseudoClasses[j];
                if (p.Name == "where")
                {
                    continue;
                }
                if (p.Name is "not" or "is" or "has")
                {
                    var max = CssSpecificity.Zero;
                    if (p.ParsedArgument is not null)
                    {
                        for (var k = 0; k < p.ParsedArgument.Count; k++)
                        {
                            var s = ComputeSpecificity(p.ParsedArgument[k]);
                            if (s > max)
                            {
                                max = s;
                            }
                        }
                    }
                    total += max;
                }
                else
                {
                    total += new CssSpecificity(0, 1, 0);
                }
            }
        }
        return total;
    }

    private static string ReadIdentifier(string input, ref int i)
    {
        var sb = new System.Text.StringBuilder();
        while (i < input.Length)
        {
            var ch = input[i];
            if (ch == '\\' && i + 1 < input.Length)
            {
                i++;
                sb.Append(input[i++]);
            }
            else if (IsIdentChar(ch))
            {
                sb.Append(ch);
                i++;
            }
            else
            {
                break;
            }
        }
        return sb.ToString();
    }

    private static string ReadBalancedParens(string input, ref int i)
    {
        i++; // skip (
        var depth = 1;
        var start = i;
        while (i < input.Length && depth > 0)
        {
            var ch = input[i];
            if (ch is '"' or '\'')
            {
                var quote = ch;
                i++;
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
                continue;
            }
            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                depth--;
                if (depth == 0)
                {
                    var result = input[start..i];
                    i++; // skip closing )
                    return result;
                }
            }
            i++;
        }
        return input[start..i];
    }

    private static List<string> SplitTopLevel(string input, char separator)
    {
        var parts = new List<string>();
        var depthParen = 0;
        var depthBracket = 0;
        var start = 0;

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch is '"' or '\'')
            {
                var quote = ch;
                i++;
                while (i < input.Length && input[i] != quote)
                {
                    if (input[i] == '\\' && i + 1 < input.Length)
                    {
                        i++;
                    }
                    i++;
                }
                continue;
            }
            if (ch == '(') depthParen++;
            else if (ch == ')') depthParen = Math.Max(0, depthParen - 1);
            else if (ch == '[') depthBracket++;
            else if (ch == ']') depthBracket = Math.Max(0, depthBracket - 1);
            else if (ch == separator && depthParen == 0 && depthBracket == 0)
            {
                parts.Add(input[start..i]);
                start = i + 1;
            }
        }
        if (start <= input.Length)
        {
            parts.Add(input[start..]);
        }
        return parts;
    }

    private static void SkipSpaces(string input, ref int i)
    {
        while (i < input.Length && char.IsWhiteSpace(input[i]))
        {
            i++;
        }
    }

    private static bool IsIdentStart(char c)
        => char.IsLetter(c) || c == '_' || c == '-' || c >= 128;

    private static bool IsIdentChar(char c)
        => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c >= 128;
}
