namespace DotBrowser.Core.Dom;

public static class HtmlParser
{
    internal static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input",
        "link", "meta", "param", "source", "track", "wbr"
    };

    private static readonly HashSet<string> HeadElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "base", "basefont", "bgsound", "link", "meta", "noframes", "script", "style", "template", "title"
    };

    private static readonly HashSet<string> BlockClosingP = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "details", "dialog", "dd", "div", "dl", "dt",
        "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6",
        "header", "hgroup", "hr", "li", "main", "nav", "ol", "p", "pre", "search", "section", "table", "ul"
    };

    private static readonly HashSet<string> Headings = new(StringComparer.OrdinalIgnoreCase)
    {
        "h1", "h2", "h3", "h4", "h5", "h6"
    };

    private static readonly HashSet<string> ScopeBoundaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "html", "body", "table", "tbody", "thead", "tfoot", "tr", "td", "th", "caption", "template", "object", "applet"
    };

    private static readonly HashSet<string> SelfClosingSvgHtml = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "circle", "rect", "line", "polyline", "polygon", "ellipse", "use", "stop", "animate"
    };

    public static DomDocument Parse(string html, string url = "about:blank", int maxNodes = 100_000)
    {
        var doc = new DomDocument(url);
        var maxNodesEffective = maxNodes > 0 ? maxNodes : 100_000;
        var nodeCount = 0;
        var tokens = new HtmlTokenizer(html ?? string.Empty).Tokenize();

        DomElement? htmlEl = null;
        DomElement? headEl = null;
        DomElement? bodyEl = null;
        var openStack = new List<DomElement>();
        var seenHeadClose = false;
        var inBody = false;

        DomElement EnsureHtml()
        {
            if (htmlEl is null)
            {
                htmlEl = doc.CreateElement("html");
                nodeCount++;
                doc.AppendChildFast(htmlEl);
                openStack.Add(htmlEl);
            }
            return htmlEl;
        }

        DomElement EnsureHead()
        {
            if (headEl is null)
            {
                var h = EnsureHtml();
                headEl = doc.CreateElement("head");
                nodeCount++;
                h.AppendChildFast(headEl);
            }
            return headEl;
        }

        DomElement EnsureBody()
        {
            if (bodyEl is null)
            {
                EnsureHead();
                var h = EnsureHtml();
                // Pop head if still open
                PopToTag(openStack, "html");
                bodyEl = doc.CreateElement("body");
                nodeCount++;
                h.AppendChildFast(bodyEl);
                openStack.Add(bodyEl);
                inBody = true;
            }
            return bodyEl;
        }

        DomNode CurrentParent()
        {
            if (openStack.Count > 0)
            {
                return openStack[^1];
            }
            return doc;
        }

        void AppendText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }
            var isWhitespace = IsAllWhitespace(text);
            if (!inBody && openStack.Count == 0 && isWhitespace)
            {
                return;
            }
            if (!inBody && CurrentParent() is DomElement cur && (cur.TagName == "html" || cur.TagName == "head"))
            {
                if (isWhitespace)
                {
                    if (cur.TagName == "head")
                    {
                        var addedHeadWs = AppendTextToNode(cur, text, doc);
                        if (addedHeadWs) nodeCount++;
                    }
                    return;
                }
                if (cur.TagName == "head" && !seenHeadClose)
                {
                    seenHeadClose = true;
                    EnsureBody();
                }
                else
                {
                    EnsureBody();
                }
            }
            else if (!inBody && openStack.Count == 0)
            {
                EnsureBody();
            }

            if (CurrentParent().LastChild is DomText || nodeCount < maxNodesEffective)
            {
                if (AppendTextToNode(CurrentParent(), text, doc))
                {
                    nodeCount++;
                }
            }
        }

        foreach (var token in tokens)
        {
            if (nodeCount >= maxNodesEffective)
            {
                break;
            }

            switch (token.Kind)
            {
                case HtmlTokenKind.Doctype:
                    if (doc.DocumentType is null && doc.DocumentElement is null)
                    {
                        doc.AppendChildFast(doc.CreateDocumentType(token.Name, token.PublicId, token.SystemId));
                        nodeCount++;
                    }
                    break;

                case HtmlTokenKind.Comment:
                    CurrentParent().AppendChildFast(doc.CreateComment(token.Text));
                    nodeCount++;
                    break;

                case HtmlTokenKind.Text:
                    AppendText(token.Text);
                    break;

                case HtmlTokenKind.StartTag:
                {
                    var tag = token.Name;
                    if (tag == "html")
                    {
                        var h = EnsureHtml();
                        MergeAttributes(h, token.Attributes);
                        break;
                    }
                    if (tag == "head")
                    {
                        if (headEl is null && !inBody)
                        {
                            var h = EnsureHtml();
                            headEl = doc.CreateElement("head");
                            nodeCount++;
                            MergeAttributes(headEl, token.Attributes);
                            h.AppendChildFast(headEl);
                            openStack.Add(headEl);
                        }
                        else if (headEl is not null)
                        {
                            MergeAttributes(headEl, token.Attributes);
                        }
                        break;
                    }
                    if (tag == "body")
                    {
                        if (bodyEl is null)
                        {
                            EnsureHead();
                            PopToTag(openStack, "html");
                            bodyEl = doc.CreateElement("body");
                            nodeCount++;
                            MergeAttributes(bodyEl, token.Attributes);
                            EnsureHtml().AppendChildFast(bodyEl);
                            openStack.Add(bodyEl);
                            inBody = true;
                        }
                        else
                        {
                            MergeAttributes(bodyEl, token.Attributes);
                        }
                        break;
                    }

                    // Route head elements before body opens
                    if (!inBody && !seenHeadClose && HeadElements.Contains(tag))
                    {
                        var h = EnsureHead();
                        if (nodeCount >= maxNodesEffective)
                        {
                            break;
                        }
                        if (!openStack.Contains(h))
                        {
                            openStack.Add(h);
                        }
                        var el = CreateElement(doc, tag, token.Attributes);
                        nodeCount++;
                        h.AppendChildFast(el);
                        if (!VoidElements.Contains(tag) && !token.SelfClosing)
                        {
                            openStack.Add(el);
                        }
                        break;
                    }

                    // Transition to body for non-head content
                    if (!inBody)
                    {
                        EnsureBody();
                        if (nodeCount >= maxNodesEffective)
                        {
                            break;
                        }
                    }

                    // Implicit auto-closing rules
                    ApplyImplicitCloses(openStack, tag);

                    var element = CreateElement(doc, tag, token.Attributes);
                    nodeCount++;
                    CurrentParent().AppendChildFast(element);

                    var inSvgOrMath = IsInsideForeign(openStack);
                    var isSelfClosing = VoidElements.Contains(tag) || (token.SelfClosing && (inSvgOrMath || SelfClosingSvgHtml.Contains(tag)));
                    if (!isSelfClosing)
                    {
                        openStack.Add(element);
                    }
                    break;
                }

                case HtmlTokenKind.EndTag:
                {
                    var tag = token.Name;
                    if (tag == "head")
                    {
                        seenHeadClose = true;
                        if (headEl is not null && openStack.Contains(headEl))
                        {
                            PopIncluding(openStack, headEl);
                        }
                        break;
                    }
                    if (tag == "body")
                    {
                        PopToTag(openStack, "html");
                        break;
                    }
                    if (tag == "html")
                    {
                        // Leave html open so trailing tags still attach cleanly.
                        break;
                    }
                    if (tag == "p" && !HasOpenInScope(openStack, "p"))
                    {
                        // HTML5 spec: stray </p> creates an empty <p></p>
                        if (!inBody)
                        {
                            EnsureBody();
                        }
                        if (nodeCount < maxNodesEffective)
                        {
                            CurrentParent().AppendChildFast(doc.CreateElement("p"));
                            nodeCount++;
                        }
                        break;
                    }
                    if (tag == "br")
                    {
                        // HTML5 spec: </br> behaves as <br>
                        if (!inBody)
                        {
                            EnsureBody();
                        }
                        if (nodeCount < maxNodesEffective)
                        {
                            CurrentParent().AppendChildFast(doc.CreateElement("br"));
                            nodeCount++;
                        }
                        break;
                    }

                    // Find matching open tag in stack
                    var matchIdx = -1;
                    for (var i = openStack.Count - 1; i >= 0; i--)
                    {
                        var openTag = openStack[i].TagName;
                        if (openTag == tag)
                        {
                            matchIdx = i;
                            break;
                        }
                        if (openTag is "html" or "body" && tag is not ("html" or "body"))
                        {
                            break;
                        }
                        // Don't cross table boundaries when closing non-table tags
                        if (ScopeBoundaries.Contains(openTag) && tag != openTag &&
                            !(Headings.Contains(tag) && Headings.Contains(openTag)))
                        {
                            break;
                        }
                    }
                    if (matchIdx >= 0)
                    {
                        openStack.RemoveRange(matchIdx, openStack.Count - matchIdx);
                    }
                    break;
                }
            }
        }

        // Guarantee html, head, body always exist
        EnsureHtml();
        EnsureHead();
        if (bodyEl is null)
        {
            bodyEl = doc.CreateElement("body");
            htmlEl!.AppendChildFast(bodyEl);
        }

        return doc;
    }

    public static DomDocumentFragment ParseFragment(string html, DomDocument owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var fragment = owner.CreateDocumentFragment();
        var tokens = new HtmlTokenizer(html ?? string.Empty).Tokenize();
        var openStack = new List<DomElement>();

        DomNode CurrentParent() => openStack.Count > 0 ? openStack[^1] : fragment;

        foreach (var token in tokens)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Comment:
                    CurrentParent().AppendChildFast(owner.CreateComment(token.Text));
                    break;

                case HtmlTokenKind.Text:
                    AppendTextToNode(CurrentParent(), token.Text, owner);
                    break;

                case HtmlTokenKind.StartTag:
                {
                    var tag = token.Name;
                    ApplyImplicitCloses(openStack, tag);
                    var el = CreateElement(owner, tag, token.Attributes);
                    CurrentParent().AppendChildFast(el);
                    var inSvgOrMath = IsInsideForeign(openStack);
                    var isSelfClosing = VoidElements.Contains(tag) || (token.SelfClosing && (inSvgOrMath || SelfClosingSvgHtml.Contains(tag)));
                    if (!isSelfClosing)
                    {
                        openStack.Add(el);
                    }
                    break;
                }

                case HtmlTokenKind.EndTag:
                {
                    var tag = token.Name;
                    for (var i = openStack.Count - 1; i >= 0; i--)
                    {
                        if (openStack[i].TagName == tag)
                        {
                            openStack.RemoveRange(i, openStack.Count - i);
                            break;
                        }
                    }
                    break;
                }
            }
        }

        return fragment;
    }

    private static void ApplyImplicitCloses(List<DomElement> openStack, string newTag)
    {
        if (openStack.Count == 0)
        {
            return;
        }

        // Block element implicitly closes an open <p>
        if (BlockClosingP.Contains(newTag) && HasOpenInScope(openStack, "p"))
        {
            CloseTagInScope(openStack, "p");
        }

        // Headings implicitly close any other open heading
        if (Headings.Contains(newTag))
        {
            var top = openStack[^1].TagName;
            if (Headings.Contains(top))
            {
                openStack.RemoveAt(openStack.Count - 1);
            }
        }

        // <li> closes previous open <li>
        if (newTag == "li")
        {
            CloseIfBeforeListBoundary(openStack, "li");
        }

        // <dt>/<dd> close previous open <dt>/<dd>
        if (newTag is "dt" or "dd")
        {
            for (var i = openStack.Count - 1; i >= 0; i--)
            {
                var t = openStack[i].TagName;
                if (t is "dt" or "dd")
                {
                    openStack.RemoveRange(i, openStack.Count - i);
                    break;
                }
                if (t == "dl" || ScopeBoundaries.Contains(t))
                {
                    break;
                }
            }
        }

        // <option> closes previous open <option>
        if (newTag == "option")
        {
            if (openStack.Count > 0 && openStack[^1].TagName == "option")
            {
                openStack.RemoveAt(openStack.Count - 1);
            }
        }
        // <optgroup> closes open <option> and <optgroup>
        if (newTag == "optgroup")
        {
            if (openStack.Count > 0 && openStack[^1].TagName == "option")
            {
                openStack.RemoveAt(openStack.Count - 1);
            }
            if (openStack.Count > 0 && openStack[^1].TagName == "optgroup")
            {
                openStack.RemoveAt(openStack.Count - 1);
            }
        }

        // Table implicit closes
        if (newTag is "td" or "th")
        {
            for (var i = openStack.Count - 1; i >= 0; i--)
            {
                var t = openStack[i].TagName;
                if (t is "td" or "th")
                {
                    openStack.RemoveRange(i, openStack.Count - i);
                    break;
                }
                if (t is "tr" or "table" or "tbody" or "thead" or "tfoot")
                {
                    break;
                }
            }
        }
        else if (newTag == "tr")
        {
            for (var i = openStack.Count - 1; i >= 0; i--)
            {
                var t = openStack[i].TagName;
                if (t == "tr")
                {
                    openStack.RemoveRange(i, openStack.Count - i);
                    break;
                }
                if (t is "table" or "tbody" or "thead" or "tfoot")
                {
                    break;
                }
            }
        }
        else if (newTag is "thead" or "tbody" or "tfoot")
        {
            for (var i = openStack.Count - 1; i >= 0; i--)
            {
                var t = openStack[i].TagName;
                if (t is "thead" or "tbody" or "tfoot")
                {
                    openStack.RemoveRange(i, openStack.Count - i);
                    break;
                }
                if (t == "table")
                {
                    break;
                }
            }
        }
    }

    private static void CloseIfBeforeListBoundary(List<DomElement> openStack, string tag)
    {
        for (var i = openStack.Count - 1; i >= 0; i--)
        {
            var t = openStack[i].TagName;
            if (t == tag)
            {
                openStack.RemoveRange(i, openStack.Count - i);
                return;
            }
            if (t is "ul" or "ol" or "menu" || ScopeBoundaries.Contains(t))
            {
                return;
            }
        }
    }

    private static bool HasOpenInScope(List<DomElement> openStack, string tag)
    {
        for (var i = openStack.Count - 1; i >= 0; i--)
        {
            var t = openStack[i].TagName;
            if (t == tag)
            {
                return true;
            }
            if (ScopeBoundaries.Contains(t))
            {
                return false;
            }
        }
        return false;
    }

    private static void CloseTagInScope(List<DomElement> openStack, string tag)
    {
        for (var i = openStack.Count - 1; i >= 0; i--)
        {
            var t = openStack[i].TagName;
            if (t == tag)
            {
                openStack.RemoveRange(i, openStack.Count - i);
                return;
            }
            if (ScopeBoundaries.Contains(t))
            {
                return;
            }
        }
    }

    private static void PopToTag(List<DomElement> openStack, string tag)
    {
        for (var i = openStack.Count - 1; i >= 0; i--)
        {
            if (openStack[i].TagName == tag)
            {
                if (i + 1 < openStack.Count)
                {
                    openStack.RemoveRange(i + 1, openStack.Count - (i + 1));
                }
                return;
            }
        }
    }

    private static void PopIncluding(List<DomElement> openStack, DomElement el)
    {
        var idx = openStack.IndexOf(el);
        if (idx >= 0)
        {
            openStack.RemoveRange(idx, openStack.Count - idx);
        }
    }

    private static bool IsInsideForeign(List<DomElement> openStack)
    {
        for (var i = openStack.Count - 1; i >= 0; i--)
        {
            var t = openStack[i].TagName;
            if (t is "svg" or "math")
            {
                return true;
            }
            if (t is "foreignobject" or "body" or "html")
            {
                return false;
            }
        }
        return false;
    }

    private static DomElement CreateElement(DomDocument owner, string tagName, List<KeyValuePair<string, string>>? attrs)
    {
        var el = owner.CreateElement(tagName);
        MergeAttributes(el, attrs);
        return el;
    }

    private static void MergeAttributes(DomElement el, List<KeyValuePair<string, string>>? attrs)
    {
        if (attrs is null)
        {
            return;
        }
        for (var i = 0; i < attrs.Count; i++)
        {
            var kv = attrs[i];
            if (!el.Attributes.ContainsKey(kv.Key))
            {
                el.Attributes[kv.Key] = kv.Value;
            }
        }
    }

    private static bool AppendTextToNode(DomNode parent, string text, DomDocument owner)
    {
        if (parent.LastChild is DomText existing)
        {
            existing.Data += text;
            return false;
        }
        parent.AppendChildFast(owner.CreateTextNode(text));
        return true;
    }

    private static bool IsAllWhitespace(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not (' ' or '\t' or '\n' or '\r' or '\f'))
            {
                return false;
            }
        }
        return true;
    }
}
