using System.Collections;
using DotBrowser.Core.Css;

namespace DotBrowser.Core.Dom;

public enum DomNodeType
{
    Element = 1,
    Text = 3,
    Comment = 8,
    Document = 9,
    DocumentType = 10,
    DocumentFragment = 11
}

public abstract class DomNode
{
    private readonly List<DomNode> _childNodes = [];
    private DomDocument? _ownerDocument;

    protected DomNode(DomDocument? ownerDocument)
    {
        _ownerDocument = ownerDocument;
    }

    public abstract DomNodeType NodeType { get; }
    public abstract string NodeName { get; }

    public DomDocument? OwnerDocument
    {
        get
        {
            if (this is DomDocument doc)
            {
                return doc;
            }
            return _ownerDocument ?? ParentNode?.OwnerDocument;
        }
        internal set => _ownerDocument = value;
    }

    public DomNode? ParentNode { get; internal set; }

    public DomElement? ParentElement => ParentNode as DomElement;

    public IReadOnlyList<DomNode> ChildNodes => _childNodes;

    public bool HasChildNodes => _childNodes.Count > 0;

    public DomNode? FirstChild => _childNodes.Count > 0 ? _childNodes[0] : null;

    public DomNode? LastChild => _childNodes.Count > 0 ? _childNodes[^1] : null;

    public DomNode? PreviousSibling
    {
        get
        {
            if (ParentNode is null)
            {
                return null;
            }
            var siblings = ParentNode._childNodes;
            var index = siblings.IndexOf(this);
            return index > 0 ? siblings[index - 1] : null;
        }
    }

    public DomNode? NextSibling
    {
        get
        {
            if (ParentNode is null)
            {
                return null;
            }
            var siblings = ParentNode._childNodes;
            var index = siblings.IndexOf(this);
            return index >= 0 && index + 1 < siblings.Count ? siblings[index + 1] : null;
        }
    }

    public virtual string TextContent
    {
        get
        {
            if (_childNodes.Count == 0)
            {
                return string.Empty;
            }
            if (_childNodes.Count == 1)
            {
                return _childNodes[0].TextContent;
            }
            var sb = new System.Text.StringBuilder();
            AppendTextContent(sb);
            return sb.ToString();
        }
        set
        {
            ClearChildren();
            if (!string.IsNullOrEmpty(value))
            {
                AppendChild(new DomText(value, OwnerDocument));
            }
        }
    }

    protected virtual void AppendTextContent(System.Text.StringBuilder sb)
    {
        for (var i = 0; i < _childNodes.Count; i++)
        {
            _childNodes[i].AppendTextContent(sb);
        }
    }

    public bool Contains(DomNode? other)
    {
        var current = other;
        while (current is not null)
        {
            if (ReferenceEquals(current, this))
            {
                return true;
            }
            current = current.ParentNode;
        }
        return false;
    }

    public DomNode AppendChild(DomNode child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (child is DomDocumentFragment fragment)
        {
            while (fragment._childNodes.Count > 0)
            {
                AppendChild(fragment._childNodes[0]);
            }
            return fragment;
        }
        if (child.Contains(this))
        {
            throw new InvalidOperationException("Cannot insert a node as a descendant of itself.");
        }
        child.ParentNode?.RemoveChild(child);
        child.ParentNode = this;
        if (OwnerDocument is not null)
        {
            child.SetOwnerDocumentRecursive(OwnerDocument);
        }
        _childNodes.Add(child);
        return child;
    }

    public DomNode InsertBefore(DomNode newChild, DomNode? referenceNode)
    {
        ArgumentNullException.ThrowIfNull(newChild);
        if (referenceNode is null)
        {
            return AppendChild(newChild);
        }
        var refIndex = _childNodes.IndexOf(referenceNode);
        if (refIndex < 0)
        {
            throw new InvalidOperationException("Reference node is not a child of this node.");
        }
        if (newChild is DomDocumentFragment fragment)
        {
            while (fragment._childNodes.Count > 0)
            {
                var moved = fragment._childNodes[0];
                InsertBefore(moved, referenceNode);
            }
            return fragment;
        }
        if (newChild.Contains(this))
        {
            throw new InvalidOperationException("Cannot insert a node as a descendant of itself.");
        }
        if (newChild.ParentNode == this)
        {
            var oldIndex = _childNodes.IndexOf(newChild);
            if (oldIndex == refIndex)
            {
                return newChild;
            }
            _childNodes.RemoveAt(oldIndex);
            if (oldIndex < refIndex)
            {
                refIndex--;
            }
        }
        else
        {
            newChild.ParentNode?.RemoveChild(newChild);
            newChild.ParentNode = this;
            if (OwnerDocument is not null)
            {
                newChild.SetOwnerDocumentRecursive(OwnerDocument);
            }
        }
        _childNodes.Insert(refIndex, newChild);
        return newChild;
    }

    public DomNode RemoveChild(DomNode child)
    {
        ArgumentNullException.ThrowIfNull(child);
        var index = _childNodes.IndexOf(child);
        if (index < 0)
        {
            throw new InvalidOperationException("Node is not a child of this node.");
        }
        _childNodes.RemoveAt(index);
        child.ParentNode = null;
        return child;
    }

    public DomNode ReplaceChild(DomNode newChild, DomNode oldChild)
    {
        ArgumentNullException.ThrowIfNull(newChild);
        ArgumentNullException.ThrowIfNull(oldChild);
        if (ReferenceEquals(newChild, oldChild))
        {
            return oldChild;
        }
        var index = _childNodes.IndexOf(oldChild);
        if (index < 0)
        {
            throw new InvalidOperationException("Old node is not a child of this node.");
        }
        InsertBefore(newChild, oldChild);
        RemoveChild(oldChild);
        return oldChild;
    }

    public void Remove()
    {
        ParentNode?.RemoveChild(this);
    }

    public void ClearChildren()
    {
        for (var i = 0; i < _childNodes.Count; i++)
        {
            _childNodes[i].ParentNode = null;
        }
        _childNodes.Clear();
    }

    internal void AppendChildFast(DomNode child)
    {
        child.ParentNode = this;
        _childNodes.Add(child);
    }

    private void SetOwnerDocumentRecursive(DomDocument owner)
    {
        if (this is DomDocument)
        {
            return;
        }
        _ownerDocument = owner;
        for (var i = 0; i < _childNodes.Count; i++)
        {
            _childNodes[i].SetOwnerDocumentRecursive(owner);
        }
    }

    public abstract DomNode CloneNode(bool deep = false);

    protected void CloneChildrenInto(DomNode target)
    {
        for (var i = 0; i < _childNodes.Count; i++)
        {
            target.AppendChildFast(_childNodes[i].CloneNode(true));
        }
    }

    public IEnumerable<DomElement> DescendantElements()
    {
        var stack = new Stack<DomNode>();
        for (var i = _childNodes.Count - 1; i >= 0; i--)
        {
            stack.Push(_childNodes[i]);
        }
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is DomElement el)
            {
                yield return el;
            }
            var children = node._childNodes;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }
    }
}

public sealed class DomTokenList : IReadOnlyList<string>
{
    private readonly DomElement _element;
    private readonly string _attributeName;

    public DomTokenList(DomElement element, string attributeName = "class")
    {
        _element = element;
        _attributeName = attributeName;
    }

    private List<string> ReadTokens()
    {
        var raw = _element.GetAttribute(_attributeName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }
        var result = new List<string>();
        var parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (!result.Contains(part, StringComparer.Ordinal))
            {
                result.Add(part);
            }
        }
        return result;
    }

    private void WriteTokens(List<string> tokens)
    {
        if (tokens.Count == 0)
        {
            _element.RemoveAttribute(_attributeName);
        }
        else
        {
            _element.SetAttribute(_attributeName, string.Join(' ', tokens));
        }
    }

    public int Count => ReadTokens().Count;

    public string this[int index] => ReadTokens()[index];

    public bool Contains(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }
        return ReadTokens().Contains(token, StringComparer.Ordinal);
    }

    public void Add(params string[] tokens)
    {
        var list = ReadTokens();
        var changed = false;
        foreach (var token in tokens)
        {
            if (!string.IsNullOrWhiteSpace(token) && !list.Contains(token, StringComparer.Ordinal))
            {
                list.Add(token);
                changed = true;
            }
        }
        if (changed)
        {
            WriteTokens(list);
        }
    }

    public void Remove(params string[] tokens)
    {
        var list = ReadTokens();
        var changed = false;
        foreach (var token in tokens)
        {
            if (list.Remove(token))
            {
                changed = true;
            }
        }
        if (changed)
        {
            WriteTokens(list);
        }
    }

    public bool Toggle(string token, bool? force = null)
    {
        var list = ReadTokens();
        var exists = list.Contains(token, StringComparer.Ordinal);
        var shouldExist = force ?? !exists;
        if (shouldExist && !exists)
        {
            list.Add(token);
            WriteTokens(list);
        }
        else if (!shouldExist && exists)
        {
            list.Remove(token);
            WriteTokens(list);
        }
        return shouldExist;
    }

    public bool Replace(string oldToken, string newToken)
    {
        var list = ReadTokens();
        var index = list.IndexOf(oldToken);
        if (index < 0)
        {
            return false;
        }
        list.RemoveAt(index);
        if (!list.Contains(newToken, StringComparer.Ordinal))
        {
            list.Insert(index, newToken);
        }
        WriteTokens(list);
        return true;
    }

    public override string ToString() => _element.GetAttribute(_attributeName) ?? string.Empty;

    public IEnumerator<string> GetEnumerator() => ReadTokens().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public sealed class DomElement : DomNode
{
    private readonly Dictionary<string, string> _attributes = new(StringComparer.OrdinalIgnoreCase);
    private string? _valueOverride;
    private bool? _checkedOverride;
    private bool? _disabledOverride;
    private bool? _selectedOverride;

    public DomElement(string tagName, DomDocument? ownerDocument = null) : base(ownerDocument)
    {
        ArgumentException.ThrowIfNullOrEmpty(tagName);
        TagName = tagName.ToLowerInvariant();
        UpperTagName = TagName.ToUpperInvariant();
        ClassList = new DomTokenList(this, "class");
    }

    public override DomNodeType NodeType => DomNodeType.Element;
    public override string NodeName => UpperTagName;
    public string TagName { get; }
    public string UpperTagName { get; }
    public Dictionary<string, string> Attributes => _attributes;

    public DomTokenList ClassList { get; }

    public DomDocument? ContentDocument { get; set; }
    public DomDocumentFragment? ShadowRoot { get; set; }
    public List<string>? DynamicStyleRules { get; set; }

    public string Id
    {
        get => GetAttribute("id") ?? string.Empty;
        set => SetAttribute("id", value);
    }

    public string ClassName
    {
        get => GetAttribute("class") ?? string.Empty;
        set => SetAttribute("class", value);
    }

    public string? GetAttribute(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
        return _attributes.TryGetValue(name, out var value) ? value : null;
    }

    public void SetAttribute(string name, string value)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }
        _attributes[name.ToLowerInvariant()] = value ?? string.Empty;
    }

    public void RemoveAttribute(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }
        _attributes.Remove(name);
    }

    public bool HasAttribute(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }
        return _attributes.ContainsKey(name);
    }

    public bool HasLiveValue => _valueOverride is not null;
    public bool HasLiveChecked => _checkedOverride.HasValue;
    public bool HasLiveDisabled => _disabledOverride.HasValue;

    public string Value
    {
        get
        {
            if (_valueOverride is not null)
            {
                return _valueOverride;
            }
            if (TagName == "textarea")
            {
                return TextContent;
            }
            if (TagName == "select")
            {
                var options = new List<DomElement>();
                CollectOptions(this, options);
                foreach (var opt in options)
                {
                    if (opt.Selected)
                    {
                        return opt.GetAttribute("value") ?? opt.TextContent;
                    }
                }
                if (options.Count > 0)
                {
                    return options[0].GetAttribute("value") ?? options[0].TextContent;
                }
                return string.Empty;
            }
            if (TagName == "option")
            {
                return GetAttribute("value") ?? TextContent;
            }
            return GetAttribute("value") ?? string.Empty;
        }
        set
        {
            _valueOverride = value ?? string.Empty;
            if (TagName == "select")
            {
                var options = new List<DomElement>();
                CollectOptions(this, options);
                foreach (var opt in options)
                {
                    var optVal = opt.GetAttribute("value") ?? opt.TextContent;
                    opt.Selected = string.Equals(optVal, _valueOverride, StringComparison.Ordinal);
                }
            }
        }
    }

    public bool Checked
    {
        get => _checkedOverride ?? HasAttribute("checked");
        set => _checkedOverride = value;
    }

    public bool Disabled
    {
        get => _disabledOverride ?? HasAttribute("disabled");
        set => _disabledOverride = value;
    }

    public bool Selected
    {
        get => _selectedOverride ?? HasAttribute("selected");
        set => _selectedOverride = value;
    }

    public void ResetFormState()
    {
        _valueOverride = null;
        _checkedOverride = null;
        _disabledOverride = null;
        _selectedOverride = null;
    }

    private static void CollectOptions(DomNode node, List<DomElement> result)
    {
        for (var i = 0; i < node.ChildNodes.Count; i++)
        {
            var child = node.ChildNodes[i];
            if (child is DomElement el)
            {
                if (el.TagName == "option")
                {
                    result.Add(el);
                }
                else if (el.TagName == "optgroup")
                {
                    CollectOptions(el, result);
                }
            }
        }
    }

    public IReadOnlyList<DomElement> ElementChildren
    {
        get
        {
            var list = new List<DomElement>();
            for (var i = 0; i < ChildNodes.Count; i++)
            {
                if (ChildNodes[i] is DomElement el)
                {
                    list.Add(el);
                }
            }
            return list;
        }
    }

    public DomElement? FirstElementChild
    {
        get
        {
            for (var i = 0; i < ChildNodes.Count; i++)
            {
                if (ChildNodes[i] is DomElement el)
                {
                    return el;
                }
            }
            return null;
        }
    }

    public DomElement? LastElementChild
    {
        get
        {
            for (var i = ChildNodes.Count - 1; i >= 0; i--)
            {
                if (ChildNodes[i] is DomElement el)
                {
                    return el;
                }
            }
            return null;
        }
    }

    public DomElement? PreviousElementSibling
    {
        get
        {
            var current = PreviousSibling;
            while (current is not null)
            {
                if (current is DomElement el)
                {
                    return el;
                }
                current = current.PreviousSibling;
            }
            return null;
        }
    }

    public DomElement? NextElementSibling
    {
        get
        {
            var current = NextSibling;
            while (current is not null)
            {
                if (current is DomElement el)
                {
                    return el;
                }
                current = current.NextSibling;
            }
            return null;
        }
    }

    public string InnerHtml
    {
        get => HtmlSerializer.SerializeInnerHtml(this);
        set
        {
            ClearChildren();
            if (!string.IsNullOrEmpty(value))
            {
                var doc = OwnerDocument ?? new DomDocument();
                var fragment = HtmlParser.ParseFragment(value, doc);
                AppendChild(fragment);
            }
        }
    }

    public string OuterHtml => HtmlSerializer.SerializeOuterHtml(this);

    public DomElement? QuerySelector(string selector) => CssSelector.QuerySelector(this, selector);

    public IReadOnlyList<DomElement> QuerySelectorAll(string selector) => CssSelector.QuerySelectorAll(this, selector);

    public bool Matches(string selector) => CssSelector.Matches(this, selector);

    public DomElement? Closest(string selector)
    {
        DomElement? current = this;
        while (current is not null)
        {
            if (CssSelector.Matches(current, selector))
            {
                return current;
            }
            current = current.ParentElement;
        }
        return null;
    }

    public override DomNode CloneNode(bool deep = false)
    {
        var clone = new DomElement(TagName, OwnerDocument);
        foreach (var kv in _attributes)
        {
            clone._attributes[kv.Key] = kv.Value;
        }
        clone._valueOverride = _valueOverride;
        clone._checkedOverride = _checkedOverride;
        clone._disabledOverride = _disabledOverride;
        clone._selectedOverride = _selectedOverride;
        if (deep)
        {
            CloneChildrenInto(clone);
        }
        return clone;
    }

    public override string ToString() => $"<{TagName}>";
}

public sealed class DomText : DomNode
{
    public DomText(string data, DomDocument? ownerDocument = null) : base(ownerDocument)
    {
        Data = data ?? string.Empty;
    }

    public string Data { get; set; }
    public override DomNodeType NodeType => DomNodeType.Text;
    public override string NodeName => "#text";

    public override string TextContent
    {
        get => Data;
        set => Data = value ?? string.Empty;
    }

    protected override void AppendTextContent(System.Text.StringBuilder sb)
    {
        sb.Append(Data);
    }

    public override DomNode CloneNode(bool deep = false) => new DomText(Data, OwnerDocument);

    public override string ToString() => Data;
}

public sealed class DomComment : DomNode
{
    public DomComment(string data, DomDocument? ownerDocument = null) : base(ownerDocument)
    {
        Data = data ?? string.Empty;
    }

    public string Data { get; set; }
    public override DomNodeType NodeType => DomNodeType.Comment;
    public override string NodeName => "#comment";

    public override string TextContent
    {
        get => Data;
        set => Data = value ?? string.Empty;
    }

    protected override void AppendTextContent(System.Text.StringBuilder sb)
    {
        // Comments do not contribute to element textContent.
    }

    public override DomNode CloneNode(bool deep = false) => new DomComment(Data, OwnerDocument);
}

public sealed class DomDocumentType : DomNode
{
    public DomDocumentType(string name, string publicId = "", string systemId = "", DomDocument? ownerDocument = null)
        : base(ownerDocument)
    {
        Name = string.IsNullOrEmpty(name) ? "html" : name.ToLowerInvariant();
        PublicId = publicId ?? string.Empty;
        SystemId = systemId ?? string.Empty;
    }

    public string Name { get; }
    public string PublicId { get; }
    public string SystemId { get; }
    public override DomNodeType NodeType => DomNodeType.DocumentType;
    public override string NodeName => Name;

    public override string TextContent
    {
        get => string.Empty;
        set { }
    }

    protected override void AppendTextContent(System.Text.StringBuilder sb) { }

    public override DomNode CloneNode(bool deep = false) => new DomDocumentType(Name, PublicId, SystemId, OwnerDocument);
}

public sealed class DomDocumentFragment : DomNode
{
    public DomDocumentFragment(DomDocument? ownerDocument = null) : base(ownerDocument) { }

    public override DomNodeType NodeType => DomNodeType.DocumentFragment;
    public override string NodeName => "#document-fragment";

    public DomElement? QuerySelector(string selector) => CssSelector.QuerySelector(this, selector);

    public IReadOnlyList<DomElement> QuerySelectorAll(string selector) => CssSelector.QuerySelectorAll(this, selector);

    public override DomNode CloneNode(bool deep = false)
    {
        var clone = new DomDocumentFragment(OwnerDocument);
        if (deep)
        {
            CloneChildrenInto(clone);
        }
        return clone;
    }
}

public sealed class DomDocument : DomNode
{
    public DomDocument(string url = "about:blank") : base(null)
    {
        Url = string.IsNullOrEmpty(url) ? "about:blank" : url;
        OwnerDocument = this;
    }

    public string Url { get; set; }
    public override DomNodeType NodeType => DomNodeType.Document;
    public override string NodeName => "#document";

    public DomDocumentType? DocumentType
    {
        get
        {
            for (var i = 0; i < ChildNodes.Count; i++)
            {
                if (ChildNodes[i] is DomDocumentType dt)
                {
                    return dt;
                }
            }
            return null;
        }
    }

    public DomElement? DocumentElement
    {
        get
        {
            for (var i = 0; i < ChildNodes.Count; i++)
            {
                if (ChildNodes[i] is DomElement el)
                {
                    return el;
                }
            }
            return null;
        }
    }

    public DomElement? Head
    {
        get
        {
            var html = DocumentElement;
            if (html is null)
            {
                return null;
            }
            for (var i = 0; i < html.ChildNodes.Count; i++)
            {
                if (html.ChildNodes[i] is DomElement el && el.TagName == "head")
                {
                    return el;
                }
            }
            return null;
        }
    }

    public DomElement? Body
    {
        get
        {
            var html = DocumentElement;
            if (html is null)
            {
                return null;
            }
            for (var i = 0; i < html.ChildNodes.Count; i++)
            {
                if (html.ChildNodes[i] is DomElement el && (el.TagName == "body" || el.TagName == "frameset"))
                {
                    return el;
                }
            }
            return null;
        }
    }

    public string Title
    {
        get
        {
            var titleEl = QuerySelector("head > title") ?? QuerySelector("title");
            if (titleEl is null)
            {
                return string.Empty;
            }
            return CollapseWhitespace(titleEl.TextContent).Trim();
        }
        set
        {
            var titleEl = QuerySelector("head > title") ?? QuerySelector("title");
            if (titleEl is null)
            {
                var head = Head;
                if (head is null)
                {
                    return;
                }
                titleEl = CreateElement("title");
                head.AppendChild(titleEl);
            }
            titleEl.TextContent = value ?? string.Empty;
        }
    }

    public override string TextContent
    {
        get => string.Empty;
        set { }
    }

    public DomElement CreateElement(string tagName) => new(tagName, this);

    public DomText CreateTextNode(string data) => new(data, this);

    public DomComment CreateComment(string data) => new(data, this);

    public DomDocumentFragment CreateDocumentFragment() => new(this);

    public DomDocumentType CreateDocumentType(string name, string publicId = "", string systemId = "")
        => new(name, publicId, systemId, this);

    public DomElement? GetElementById(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        foreach (var el in DescendantElements())
        {
            if (string.Equals(el.GetAttribute("id"), id, StringComparison.Ordinal))
            {
                return el;
            }
        }
        return null;
    }

    public IReadOnlyList<DomElement> GetElementsByTagName(string tagName)
    {
        var results = new List<DomElement>();
        if (string.IsNullOrEmpty(tagName))
        {
            return results;
        }
        var wildcard = tagName == "*";
        var lower = tagName.ToLowerInvariant();
        foreach (var el in DescendantElements())
        {
            if (wildcard || el.TagName == lower)
            {
                results.Add(el);
            }
        }
        return results;
    }

    public IReadOnlyList<DomElement> GetElementsByClassName(string classNames)
    {
        var results = new List<DomElement>();
        if (string.IsNullOrWhiteSpace(classNames))
        {
            return results;
        }
        var required = classNames.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var el in DescendantElements())
        {
            var matched = true;
            foreach (var cls in required)
            {
                if (!el.ClassList.Contains(cls))
                {
                    matched = false;
                    break;
                }
            }
            if (matched)
            {
                results.Add(el);
            }
        }
        return results;
    }

    public DomElement? QuerySelector(string selector) => CssSelector.QuerySelector(this, selector);

    public IReadOnlyList<DomElement> QuerySelectorAll(string selector) => CssSelector.QuerySelectorAll(this, selector);

    public override DomNode CloneNode(bool deep = false)
    {
        var clone = new DomDocument(Url);
        if (deep)
        {
            CloneChildrenInto(clone);
        }
        return clone;
    }

    private static string CollapseWhitespace(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }
        var sb = new System.Text.StringBuilder(input.Length);
        var inSpace = false;
        foreach (var ch in input)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inSpace)
                {
                    sb.Append(' ');
                    inSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                inSpace = false;
            }
        }
        return sb.ToString();
    }
}
