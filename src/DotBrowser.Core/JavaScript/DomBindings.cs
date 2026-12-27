using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;

namespace DotBrowser.Core.JavaScript;

internal sealed record JsEventListenerEntry(JsValue Callback, bool Capture, bool Once);

internal sealed class JsEventState
{
    public string Type { get; }
    public bool Bubbles { get; }
    public bool Cancelable { get; }
    public bool DefaultPrevented { get; set; }
    public bool PropagationStopped { get; set; }
    public bool ImmediatePropagationStopped { get; set; }
    public JsValue Target { get; set; } = JsValue.Null;
    public JsValue CurrentTarget { get; set; } = JsValue.Null;
    public JsValue Detail { get; set; } = JsValue.Null;

    public JsEventState(string type, bool bubbles, bool cancelable, JsValue detail)
    {
        Type = type;
        Bubbles = bubbles;
        Cancelable = cancelable;
        Detail = detail;
    }
}

internal sealed class JsStyleObject : JsObject
{
    private readonly DomElement _element;
    private readonly Action? _onMutated;

    public JsStyleObject(DomElement element, JsObject? prototype, Action? onMutated)
        : base(prototype)
    {
        _element = element;
        _onMutated = onMutated;
        ClassName = "CSSStyleDeclaration";

        DefineMethod("getPropertyValue", (rt, _, args) =>
        {
            if (args.Length == 0) return JsValue.EmptyString;
            return TryGetInlineStyleValue(rt.ToJsString(args[0]).Trim(), out var v) ? JsValue.FromString(v) : JsValue.EmptyString;
        });

        DefineMethod("setProperty", (rt, _, args) =>
        {
            if (args.Length < 2) return JsValue.Undefined;
            var name = rt.ToJsString(args[0]).Trim();
            var val = rt.ToJsString(args[1]).Trim();
            SetStyleProp(name, val);
            return JsValue.Undefined;
        });

        DefineMethod("removeProperty", (rt, _, args) =>
        {
            if (args.Length == 0) return JsValue.EmptyString;
            var name = rt.ToJsString(args[0]).Trim();
            var map = ParseInlineStyles();
            if (map.TryGetValue(name, out var prev))
            {
                map.Remove(name);
                WriteInlineStyles(map);
                return JsValue.FromString(prev);
            }

            return JsValue.EmptyString;
        });
    }

    public override JsValue GetProperty(string key, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        if (key == "cssText")
        {
            return JsValue.FromString(_element.GetAttribute("style") ?? string.Empty);
        }

        if (Properties.ContainsKey(key) || (Prototype?.HasProperty(key) ?? false))
        {
            return base.GetProperty(key, runtime, receiver);
        }

        var cssName = CamelToKebab(key);
        return TryGetInlineStyleValue(cssName, out var v) ? JsValue.FromString(v) : JsValue.EmptyString;
    }

    public override void SetProperty(string key, JsValue value, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        var strVal = runtime is not null ? runtime.ToJsString(value) : value.ToJsString();
        if (key == "cssText")
        {
            _element.SetAttribute("style", strVal);
            _onMutated?.Invoke();
            return;
        }

        var cssName = CamelToKebab(key);
        SetStyleProp(cssName, strVal.Trim());
    }

    private void SetStyleProp(string cssName, string val)
    {
        var map = ParseInlineStyles();
        if (string.IsNullOrEmpty(val))
        {
            map.Remove(cssName);
        }
        else
        {
            map[cssName] = val;
        }

        WriteInlineStyles(map);
    }

    private bool TryGetInlineStyleValue(string propertyName, out string value)
    {
        value = string.Empty;
        var raw = _element.GetAttribute("style");
        if (string.IsNullOrWhiteSpace(raw) || string.IsNullOrEmpty(propertyName))
        {
            return false;
        }
        var target = propertyName.AsSpan();
        var span = raw.AsSpan();
        var found = false;
        var i = 0;
        var len = span.Length;
        while (i < len)
        {
            var semi = span.Slice(i).IndexOf(';');
            var segment = semi >= 0 ? span.Slice(i, semi) : span.Slice(i);
            var colon = segment.IndexOf(':');
            if (colon > 0)
            {
                var name = segment.Slice(0, colon).Trim();
                if (name.Equals(target, StringComparison.OrdinalIgnoreCase))
                {
                    value = segment.Slice(colon + 1).Trim().ToString();
                    found = true;
                }
            }
            if (semi < 0) break;
            i += semi + 1;
        }
        return found;
    }

    private Dictionary<string, string> ParseInlineStyles()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = _element.GetAttribute("style");
        if (string.IsNullOrWhiteSpace(raw)) return map;

        var span = raw.AsSpan();
        var i = 0;
        var len = span.Length;
        while (i < len)
        {
            var semi = span.Slice(i).IndexOf(';');
            var segment = semi >= 0 ? span.Slice(i, semi) : span.Slice(i);
            var colon = segment.IndexOf(':');
            if (colon > 0)
            {
                var name = segment.Slice(0, colon).Trim();
                if (!name.IsEmpty)
                {
                    var val = segment.Slice(colon + 1).Trim();
                    map[name.ToString()] = val.ToString();
                }
            }
            if (semi < 0) break;
            i += semi + 1;
        }

        return map;
    }

    private void WriteInlineStyles(Dictionary<string, string> map)
    {
        if (map.Count == 0)
        {
            _element.RemoveAttribute("style");
        }
        else
        {
            var sb = new StringBuilder();
            foreach (var (k, v) in map)
            {
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(k);
                sb.Append(": ");
                sb.Append(v);
            }

            _element.SetAttribute("style", sb.ToString());
        }

        _onMutated?.Invoke();
    }

    private static string CamelToKebab(string prop)
    {
        if (prop.StartsWith("--", StringComparison.Ordinal)) return prop;
        var sb = new StringBuilder(prop.Length + 4);
        foreach (var ch in prop)
        {
            if (char.IsUpper(ch))
            {
                sb.Append('-');
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }
}

internal sealed class JsDatasetObject : JsObject
{
    private readonly DomElement _element;
    private readonly Action? _onMutated;

    public JsDatasetObject(DomElement element, JsObject? prototype, Action? onMutated)
        : base(prototype)
    {
        _element = element;
        _onMutated = onMutated;
        ClassName = "DOMStringMap";
    }

    public override JsValue GetProperty(string key, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        var attr = "data-" + CamelToKebab(key);
        var val = _element.GetAttribute(attr);
        return val is null ? JsValue.Undefined : JsValue.FromString(val);
    }

    public override void SetProperty(string key, JsValue value, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        var attr = "data-" + CamelToKebab(key);
        var str = runtime is not null ? runtime.ToJsString(value) : value.ToJsString();
        _element.SetAttribute(attr, str);
        _onMutated?.Invoke();
    }

    public override bool DeleteProperty(string key)
    {
        var attr = "data-" + CamelToKebab(key);
        _element.RemoveAttribute(attr);
        _onMutated?.Invoke();
        return true;
    }

    public override bool HasOwnProperty(string key) =>
        _element.HasAttribute("data-" + CamelToKebab(key));

    public override IEnumerable<string> OwnEnumerableKeys()
    {
        foreach (var kv in _element.Attributes)
        {
            if (kv.Key.StartsWith("data-", StringComparison.OrdinalIgnoreCase))
            {
                yield return KebabToCamel(kv.Key[5..]);
            }
        }
    }

    private static string CamelToKebab(string key)
    {
        var sb = new StringBuilder(key.Length + 4);
        foreach (var ch in key)
        {
            if (char.IsUpper(ch))
            {
                sb.Append('-');
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private static string KebabToCamel(string key)
    {
        var sb = new StringBuilder(key.Length);
        var upperNext = false;
        foreach (var ch in key)
        {
            if (ch == '-')
            {
                upperNext = true;
            }
            else
            {
                sb.Append(upperNext ? char.ToUpperInvariant(ch) : ch);
                upperNext = false;
            }
        }

        return sb.ToString();
    }
}

internal sealed class JsComputedStyleObject : JsObject
{
    private readonly DomElement _element;
    private readonly JsHostCallbacks _callbacks;

    public JsComputedStyleObject(DomElement element, JsHostCallbacks callbacks, JsObject? prototype)
        : base(prototype)
    {
        _element = element;
        _callbacks = callbacks;
        ClassName = "CSSStyleDeclaration";

        DefineMethod("getPropertyValue", (rt, _, args) =>
        {
            if (args.Length == 0) return JsValue.EmptyString;
            var name = rt.ToJsString(args[0]).Trim();
            return JsValue.FromString(LookupProperty(name));
        });
    }

    public override JsValue GetProperty(string key, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        if (Properties.ContainsKey(key) || (Prototype?.HasProperty(key) ?? false))
        {
            return base.GetProperty(key, runtime, receiver);
        }

        return JsValue.FromString(LookupProperty(CamelToKebab(key)));
    }

    private string LookupProperty(string kebabName)
    {
        if (string.IsNullOrEmpty(kebabName)) return string.Empty;
        if (_callbacks.GetComputedStyleProperty is not null)
        {
            var computed = _callbacks.GetComputedStyleProperty(_element, kebabName);
            if (!string.IsNullOrEmpty(computed)) return computed;
        }

        var raw = _element.GetAttribute("style");
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (var decl in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = decl.IndexOf(':');
                if (colon <= 0) continue;
                var name = decl[..colon].Trim();
                if (name.Equals(kebabName, StringComparison.OrdinalIgnoreCase))
                {
                    return decl[(colon + 1)..].Trim();
                }
            }
        }

        return string.Empty;
    }

    private static string CamelToKebab(string prop)
    {
        if (prop.StartsWith("--", StringComparison.Ordinal)) return prop;
        var sb = new StringBuilder(prop.Length + 4);
        foreach (var ch in prop)
        {
            if (char.IsUpper(ch))
            {
                sb.Append('-');
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }
}

internal sealed class JsMutationObserverRecord
{
    public string Type { get; init; } = string.Empty;
    public DomNode Target { get; init; } = null!;
    public List<DomNode> AddedNodes { get; init; } = [];
    public List<DomNode> RemovedNodes { get; init; } = [];
    public string? AttributeName { get; init; }
    public string? OldValue { get; init; }
}

internal sealed class JsMutationRegistration
{
    public DomNode Target { get; init; } = null!;
    public bool ChildList { get; init; }
    public bool Attributes { get; init; }
    public bool CharacterData { get; init; }
    public bool Subtree { get; init; }
    public bool AttributeOldValue { get; init; }
    public bool CharacterDataOldValue { get; init; }
}

internal sealed class JsMutationObserverHost
{
    public JsValue Callback { get; }
    public JsObject ObserverObject { get; set; } = null!;
    public List<JsMutationRegistration> Registrations { get; } = [];
    public List<JsMutationObserverRecord> Queue { get; } = [];
    public bool FlushScheduled { get; set; }

    public JsMutationObserverHost(JsValue callback)
    {
        Callback = callback;
    }
}

internal sealed class DomBindingContext
{
    public JsRuntime Runtime { get; }
    public DomDocument Document { get; }
    public JsHostCallbacks Callbacks { get; }

    public JsObject NodePrototype { get; }
    public JsObject ElementPrototype { get; }
    public JsObject DocumentPrototype { get; }
    public JsObject EventPrototype { get; }
    public JsObject CssStyleSheetPrototype { get; }
    public JsObject DocumentWrapper { get; }
    public DomElement? ActiveElement { get; set; }

    private readonly Dictionary<DomNode, JsObject> _nodeWrappers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DomDocument, JsObject> _iframeWindows = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DomElement, JsObject> _styleSheetWrappers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DomDocument, JsValue> _adoptedStyleSheets = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DomElement, (double Left, double Top)> _elementScroll = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DomElement, JsObject> _styleWrappers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DomElement, JsObject> _datasetWrappers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DomElement, JsObject> _classListWrappers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, Dictionary<string, List<JsEventListenerEntry>>> _listeners = new(ReferenceEqualityComparer.Instance);
    private readonly List<JsMutationObserverHost> _mutationObservers = [];

    public DomBindingContext(JsRuntime runtime, DomDocument document, JsHostCallbacks callbacks)
    {
        Runtime = runtime;
        Document = document;
        Callbacks = callbacks;

        NodePrototype = new JsObject(runtime.ObjectPrototype) { ClassName = "Node" };
        ElementPrototype = new JsObject(NodePrototype) { ClassName = "HTMLElement" };
        DocumentPrototype = new JsObject(NodePrototype) { ClassName = "HTMLDocument" };
        EventPrototype = new JsObject(runtime.ObjectPrototype) { ClassName = "Event" };
        CssStyleSheetPrototype = new JsObject(runtime.ObjectPrototype) { ClassName = "CSSStyleSheet", IsPrototypeObject = true };

        ConfigureEventPrototype();
        ConfigureNodePrototype();
        ConfigureElementPrototype();
        ConfigureDocumentPrototype();
        ConfigureCssStyleSheetPrototype();

        DocumentWrapper = WrapNode(document);
    }

    public void RegisterMutationObserver(JsMutationObserverHost host)
    {
        if (!_mutationObservers.Contains(host))
        {
            _mutationObservers.Add(host);
        }
    }

    public void UnregisterMutationObserver(JsMutationObserverHost host)
    {
        host.Registrations.Clear();
        host.Queue.Clear();
        _mutationObservers.Remove(host);
    }

    internal void Clear()
    {
        _nodeWrappers.Clear();
        _iframeWindows.Clear();
        _styleSheetWrappers.Clear();
        _adoptedStyleSheets.Clear();
        _elementScroll.Clear();
        _listeners.Clear();
        foreach (var obs in _mutationObservers)
        {
            obs.Registrations.Clear();
            obs.Queue.Clear();
        }
        _mutationObservers.Clear();
        ActiveElement = null;
    }

    private static bool NodesAreEqual(DomNode a, DomNode b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.NodeType != b.NodeType) return false;

        switch (a)
        {
            case DomElement ea when b is DomElement eb:
                if (!string.Equals(ea.TagName, eb.TagName, StringComparison.OrdinalIgnoreCase)) return false;
                if (ea.Attributes.Count != eb.Attributes.Count) return false;
                foreach (var (k, v) in ea.Attributes)
                {
                    if (!eb.Attributes.TryGetValue(k, out var bv) || bv != v) return false;
                }
                break;
            case DomText ta when b is DomText tb:
                if (ta.Data != tb.Data) return false;
                break;
            case DomComment ca when b is DomComment cb:
                if (ca.Data != cb.Data) return false;
                break;
            case DomDocumentType dta when b is DomDocumentType dtb:
                if (dta.Name != dtb.Name || dta.PublicId != dtb.PublicId || dta.SystemId != dtb.SystemId) return false;
                break;
        }

        if (a.ChildNodes.Count != b.ChildNodes.Count) return false;
        for (var i = 0; i < a.ChildNodes.Count; i++)
        {
            if (!NodesAreEqual(a.ChildNodes[i], b.ChildNodes[i])) return false;
        }

        return true;
    }

    public void NotifyChildListMutation(DomNode target, IReadOnlyList<DomNode>? added = null, IReadOnlyList<DomNode>? removed = null)
    {
        Callbacks.OnDomMutated?.Invoke();
        if (added is not null && Callbacks.OnElementInserted is { } onInserted && Document.Contains(target))
        {
            for (var i = 0; i < added.Count; i++)
            {
                if (added[i] is DomElement el)
                {
                    onInserted(el);
                    foreach (var desc in el.DescendantElements())
                    {
                        onInserted(desc);
                    }
                }
            }
        }

        if (_mutationObservers.Count == 0) return;

        var record = new JsMutationObserverRecord
        {
            Type = "childList",
            Target = target,
            AddedNodes = added is not null ? [.. added] : [],
            RemovedNodes = removed is not null ? [.. removed] : [],
        };
        EnqueueMutationRecord(target, record);
    }

    public void NotifyAttributeMutation(DomElement target, string attributeName, string? oldValue)
    {
        Callbacks.OnDomMutated?.Invoke();
        if (_mutationObservers.Count == 0) return;

        var record = new JsMutationObserverRecord
        {
            Type = "attributes",
            Target = target,
            AttributeName = attributeName,
            OldValue = oldValue,
        };
        EnqueueMutationRecord(target, record);
    }

    public void NotifyCharacterDataMutation(DomNode target, string? oldValue)
    {
        Callbacks.OnDomMutated?.Invoke();
        if (_mutationObservers.Count == 0) return;

        var record = new JsMutationObserverRecord
        {
            Type = "characterData",
            Target = target,
            OldValue = oldValue,
        };
        EnqueueMutationRecord(target, record);
    }

    private void EnqueueMutationRecord(DomNode target, JsMutationObserverRecord record)
    {
        foreach (var obs in _mutationObservers.ToArray())
        {
            var matched = false;
            foreach (var reg in obs.Registrations)
            {
                var typeOk = record.Type switch
                {
                    "childList" => reg.ChildList,
                    "attributes" => reg.Attributes,
                    "characterData" => reg.CharacterData,
                    _ => false,
                };
                if (!typeOk) continue;

                if (ReferenceEquals(reg.Target, target) || (reg.Subtree && reg.Target.Contains(target)))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched) continue;
            obs.Queue.Add(record);
            if (!obs.FlushScheduled)
            {
                obs.FlushScheduled = true;
                var captured = obs;
                Runtime.EnqueueMicrotask(() =>
                {
                    captured.FlushScheduled = false;
                    if (captured.Queue.Count == 0) return;
                    var batch = captured.Queue.ToArray();
                    captured.Queue.Clear();
                    var jsRecords = BuildMutationRecordsArray(batch);
                    Runtime.Call(captured.Callback, JsValue.FromObject(captured.ObserverObject), jsRecords, JsValue.FromObject(captured.ObserverObject));
                });
            }
        }
    }

    public JsValue BuildMutationRecordsArray(IReadOnlyList<JsMutationObserverRecord> records)
    {
        var arr = new JsArray(records.Count, Runtime.ArrayPrototype);
        foreach (var rec in records)
        {
            var obj = new JsObject(Runtime.ObjectPrototype) { ClassName = "MutationRecord" };
            obj.DefineValue("type", JsValue.FromString(rec.Type));
            obj.DefineValue("target", JsValue.FromObject(WrapNode(rec.Target)));
            obj.DefineValue("addedNodes", WrapNodeList(rec.AddedNodes));
            obj.DefineValue("removedNodes", WrapNodeList(rec.RemovedNodes));
            obj.DefineValue("attributeName", rec.AttributeName is null ? JsValue.Null : JsValue.FromString(rec.AttributeName));
            obj.DefineValue("oldValue", rec.OldValue is null ? JsValue.Null : JsValue.FromString(rec.OldValue));
            arr.Items.Add(JsValue.FromObject(obj));
        }

        return JsValue.FromArray(arr);
    }

    public JsObject GetOrCreateIframeWindow(DomDocument subDoc)
    {
        if (_iframeWindows.TryGetValue(subDoc, out var existing))
        {
            return existing;
        }

        var win = new JsObject(Runtime.ObjectPrototype) { ClassName = "Window" };
        win.DefineValue("window", JsValue.FromObject(win));
        win.DefineValue("self", JsValue.FromObject(win));
        win.DefineValue("document", JsValue.FromObject(WrapNode(subDoc)));
        win.DefineValue("parent", JsValue.FromObject(Runtime.GlobalObject));
        win.DefineValue("top", JsValue.FromObject(Runtime.GlobalObject));
        _iframeWindows[subDoc] = win;
        return win;
    }

    public JsObject BuildDomRect(DomElement? el)
    {
        double x = 0, y = 0, w = 0, h = 0;
        if (el is not null && Callbacks.GetBoundingClientRect is not null)
        {
            (x, y, w, h) = Callbacks.GetBoundingClientRect(el);
        }

        var rect = new JsObject(Runtime.ObjectPrototype) { ClassName = "DOMRect" };
        rect.DefineValue("x", JsValue.FromNumber(x));
        rect.DefineValue("y", JsValue.FromNumber(y));
        rect.DefineValue("width", JsValue.FromNumber(w));
        rect.DefineValue("height", JsValue.FromNumber(h));
        rect.DefineValue("left", JsValue.FromNumber(x));
        rect.DefineValue("top", JsValue.FromNumber(y));
        rect.DefineValue("right", JsValue.FromNumber(x + w));
        rect.DefineValue("bottom", JsValue.FromNumber(y + h));
        return rect;
    }

    public JsObject WrapNode(DomNode node)
    {
        if (_nodeWrappers.TryGetValue(node, out var existing))
        {
            return existing;
        }

        JsObject proto = node switch
        {
            DomDocument => DocumentPrototype,
            DomElement => ElementPrototype,
            _ => NodePrototype,
        };

        var wrapper = new JsObject(proto)
        {
            NativeHost = node,
            ClassName = node switch
            {
                DomDocument => "HTMLDocument",
                DomElement => "HTMLElement",
                DomText => "Text",
                DomComment => "Comment",
                DomDocumentFragment => "DocumentFragment",
                _ => "Node",
            },
        };

        _nodeWrappers[node] = wrapper;
        return wrapper;
    }

    public JsValue WrapNodeOrNull(DomNode? node) =>
        node is null ? JsValue.Null : JsValue.FromObject(WrapNode(node));

    public JsValue WrapNodeList(IEnumerable<DomNode> nodes)
    {
        var arr = new JsArray(Runtime.ArrayPrototype);
        foreach (var n in nodes)
        {
            arr.Items.Add(JsValue.FromObject(WrapNode(n)));
        }

        return JsValue.FromArray(arr);
    }

    public void AddEventListener(object targetKey, string eventType, JsValue callback, bool capture, bool once)
    {
        if (!callback.IsCallable || string.IsNullOrEmpty(eventType))
        {
            return;
        }

        if (!_listeners.TryGetValue(targetKey, out var byType))
        {
            byType = new Dictionary<string, List<JsEventListenerEntry>>(StringComparer.OrdinalIgnoreCase);
            _listeners[targetKey] = byType;
        }

        if (!byType.TryGetValue(eventType, out var list))
        {
            list = [];
            byType[eventType] = list;
        }

        foreach (var entry in list)
        {
            if (JsValue.StrictEquals(entry.Callback, callback) && entry.Capture == capture)
            {
                return;
            }
        }

        list.Add(new JsEventListenerEntry(callback, capture, once));
    }

    public void RemoveEventListener(object targetKey, string eventType, JsValue callback, bool capture)
    {
        if (!_listeners.TryGetValue(targetKey, out var byType) ||
            !byType.TryGetValue(eventType, out var list))
        {
            return;
        }

        list.RemoveAll(e => JsValue.StrictEquals(e.Callback, callback) && e.Capture == capture);
    }

    public JsObject CreateEventObject(string type, bool bubbles, bool cancelable, JsValue detail)
    {
        var state = new JsEventState(type, bubbles, cancelable, detail);
        var evt = new JsObject(EventPrototype)
        {
            ClassName = "Event",
            NativeHost = state,
        };
        return evt;
    }

    public bool DispatchEvent(object targetKey, JsValue targetWrapper, JsObject eventObj)
    {
        if (eventObj.NativeHost is not JsEventState state)
        {
            return false;
        }

        state.Target = targetWrapper;
        var evtVal = JsValue.FromObject(eventObj);

        // Build propagation path from target up to document and window
        var path = new List<(object Key, JsValue Wrapper, DomNode? Node)>();
        if (targetKey is DomNode startNode)
        {
            DomNode? current = startNode;
            while (current is not null)
            {
                path.Add((current, JsValue.FromObject(WrapNode(current)), current));
                current = current.ParentNode;
            }

            if (path.Count == 0 || path[^1].Node is not DomDocument)
            {
                path.Add((Document, JsValue.FromObject(DocumentWrapper), Document));
            }

            path.Add((Runtime.GlobalObject, JsValue.FromObject(Runtime.GlobalObject), null));
        }
        else
        {
            path.Add((targetKey, targetWrapper, null));
        }

        // Capture phase (window -> parent of target)
        for (var i = path.Count - 1; i > 0 && !state.PropagationStopped; i--)
        {
            InvokeTargetListeners(path[i].Key, path[i].Wrapper, path[i].Node, state, evtVal, captureOnly: true, runInline: false);
        }

        // Target phase
        if (!state.PropagationStopped && path.Count > 0)
        {
            InvokeTargetListeners(path[0].Key, path[0].Wrapper, path[0].Node, state, evtVal, captureOnly: null, runInline: true);
        }

        // Bubble phase (parent of target -> window)
        if (state.Bubbles)
        {
            for (var i = 1; i < path.Count && !state.PropagationStopped; i++)
            {
                InvokeTargetListeners(path[i].Key, path[i].Wrapper, path[i].Node, state, evtVal, captureOnly: false, runInline: true);
            }
        }
        else if (string.Equals(state.Type, "load", StringComparison.OrdinalIgnoreCase) && targetKey is DomDocument)
        {
            // Also fire window load listeners when Document receives 'load'
            InvokeTargetListeners(Runtime.GlobalObject, JsValue.FromObject(Runtime.GlobalObject), null, state, evtVal, captureOnly: null, runInline: true);
            if (Document.Body is { } bodyEl)
            {
                InvokeInlineAttributeHandler(bodyEl, JsValue.FromObject(WrapNode(bodyEl)), state, evtVal);
            }
        }

        return state.DefaultPrevented;
    }

    private void InvokeTargetListeners(
        object key,
        JsValue wrapper,
        DomNode? node,
        JsEventState state,
        JsValue evtVal,
        bool? captureOnly,
        bool runInline)
    {
        state.CurrentTarget = wrapper;

        if (runInline)
        {
            // 1. JS property handler: e.g. el.onclick = fn / window.onload = fn
            var onProp = "on" + state.Type.ToLowerInvariant();
            if (wrapper.AsObject is { } wObj && wObj.HasOwnProperty(onProp))
            {
                var handler = wObj.GetProperty(onProp, Runtime);
                if (handler.IsCallable)
                {
                    var res = Runtime.Call(handler, wrapper, evtVal);
                    if (res.IsBoolean && !res.BooleanValue && state.Cancelable)
                    {
                        state.DefaultPrevented = true;
                    }
                }
            }

            // 2. HTML inline attribute handler: e.g. <button onclick="...">
            if (node is DomElement el)
            {
                InvokeInlineAttributeHandler(el, wrapper, state, evtVal);
            }
        }

        if (state.ImmediatePropagationStopped)
        {
            return;
        }

        if (_listeners.TryGetValue(key, out var byType) &&
            byType.TryGetValue(state.Type, out var list))
        {
            var snapshot = list.ToArray();
            foreach (var entry in snapshot)
            {
                if (state.ImmediatePropagationStopped)
                {
                    break;
                }

                if (captureOnly.HasValue && entry.Capture != captureOnly.Value)
                {
                    continue;
                }

                if (entry.Once)
                {
                    list.Remove(entry);
                }

                Runtime.Call(entry.Callback, wrapper, evtVal);
            }
        }
    }

    private void InvokeInlineAttributeHandler(DomElement el, JsValue wrapper, JsEventState state, JsValue evtVal)
    {
        var attrName = "on" + state.Type.ToLowerInvariant();
        var code = el.GetAttribute(attrName);
        if (string.IsNullOrWhiteSpace(code))
        {
            return;
        }

        // Compile inline handler as function(event) { ... } bound to element as `this`
        var fn = Runtime.Evaluate($"(function(event) {{ {code} }})");
        var res = Runtime.Call(fn, wrapper, evtVal);
        if (res.IsBoolean && !res.BooleanValue && state.Cancelable)
        {
            state.DefaultPrevented = true;
        }
    }

    private void ConfigureEventPrototype()
    {
        EventPrototype.DefineAccessor("type", (_, self, _) => self.AsObject?.NativeHost is JsEventState s ? JsValue.FromString(s.Type) : JsValue.EmptyString);
        EventPrototype.DefineAccessor("bubbles", (_, self, _) => self.AsObject?.NativeHost is JsEventState s ? JsValue.FromBoolean(s.Bubbles) : JsValue.False);
        EventPrototype.DefineAccessor("cancelable", (_, self, _) => self.AsObject?.NativeHost is JsEventState s ? JsValue.FromBoolean(s.Cancelable) : JsValue.False);
        EventPrototype.DefineAccessor("defaultPrevented", (_, self, _) => self.AsObject?.NativeHost is JsEventState s ? JsValue.FromBoolean(s.DefaultPrevented) : JsValue.False);
        EventPrototype.DefineAccessor("target", (_, self, _) => self.AsObject?.NativeHost is JsEventState s ? s.Target : JsValue.Null);
        EventPrototype.DefineAccessor("currentTarget", (_, self, _) => self.AsObject?.NativeHost is JsEventState s ? s.CurrentTarget : JsValue.Null);
        EventPrototype.DefineAccessor("detail", (_, self, _) => self.AsObject?.NativeHost is JsEventState s ? s.Detail : JsValue.Null);

        EventPrototype.DefineMethod("preventDefault", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsEventState s && s.Cancelable)
            {
                s.DefaultPrevented = true;
            }

            return JsValue.Undefined;
        });

        EventPrototype.DefineMethod("stopPropagation", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsEventState s)
            {
                s.PropagationStopped = true;
            }

            return JsValue.Undefined;
        });

        EventPrototype.DefineMethod("stopImmediatePropagation", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsEventState s)
            {
                s.PropagationStopped = true;
                s.ImmediatePropagationStopped = true;
            }

            return JsValue.Undefined;
        });
    }

    private void ConfigureNodePrototype()
    {
        NodePrototype.DefineAccessor("nodeType", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? JsValue.FromNumber((int)n.NodeType) : JsValue.Zero);

        NodePrototype.DefineAccessor("nodeName", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? JsValue.FromString(n.NodeName) : JsValue.EmptyString);

        NodePrototype.DefineAccessor("nodeValue",
            (_, self, _) => self.AsObject?.NativeHost switch
            {
                DomText t => JsValue.FromString(t.Data),
                DomComment c => JsValue.FromString(c.Data),
                _ => JsValue.Null,
            },
            (rt, self, args) =>
            {
                var val = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
                if (self.AsObject?.NativeHost is DomText t) { var old = t.Data; t.Data = val; NotifyCharacterDataMutation(t, old); }
                else if (self.AsObject?.NativeHost is DomComment c) { var old = c.Data; c.Data = val; NotifyCharacterDataMutation(c, old); }
                return JsValue.Undefined;
            });

        NodePrototype.DefineAccessor("textContent",
            (_, self, _) => self.AsObject?.NativeHost is DomNode n ? JsValue.FromString(n.TextContent) : JsValue.Null,
            (rt, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomNode n)
                {
                    var removed = n.ChildNodes.ToArray();
                    n.TextContent = args.Length > 0 && !args[0].IsNullOrUndefined ? rt.ToJsString(args[0]) : string.Empty;
                    if (n is DomText or DomComment) NotifyCharacterDataMutation(n, null);
                    else NotifyChildListMutation(n, n.ChildNodes.ToArray(), removed);
                }

                return JsValue.Undefined;
            });

        NodePrototype.DefineAccessor("ownerDocument", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? (n is DomDocument ? JsValue.Null : WrapNodeOrNull(n.OwnerDocument ?? Document)) : JsValue.Null);

        NodePrototype.DefineAccessor("parentNode", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? WrapNodeOrNull(n.ParentNode) : JsValue.Null);

        NodePrototype.DefineAccessor("parentElement", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? WrapNodeOrNull(n.ParentElement) : JsValue.Null);

        NodePrototype.DefineAccessor("childNodes", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? WrapNodeList(n.ChildNodes) : WrapNodeList([]));

        NodePrototype.DefineAccessor("children", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is DomElement el) return WrapNodeList(el.ElementChildren);
            if (self.AsObject?.NativeHost is DomNode n) return WrapNodeList(n.ChildNodes.OfType<DomElement>());
            return WrapNodeList([]);
        });

        NodePrototype.DefineAccessor("childElementCount", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is DomElement el) return JsValue.FromNumber(el.ElementChildren.Count);
            if (self.AsObject?.NativeHost is DomNode n) return JsValue.FromNumber(n.ChildNodes.Count(c => c is DomElement));
            return JsValue.Zero;
        });

        NodePrototype.DefineAccessor("firstChild", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? WrapNodeOrNull(n.FirstChild) : JsValue.Null);
        NodePrototype.DefineAccessor("lastChild", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? WrapNodeOrNull(n.LastChild) : JsValue.Null);
        NodePrototype.DefineAccessor("nextSibling", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? WrapNodeOrNull(n.NextSibling) : JsValue.Null);
        NodePrototype.DefineAccessor("previousSibling", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? WrapNodeOrNull(n.PreviousSibling) : JsValue.Null);

        NodePrototype.DefineAccessor("firstElementChild", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? WrapNodeOrNull(n.ChildNodes.OfType<DomElement>().FirstOrDefault()) : JsValue.Null);
        NodePrototype.DefineAccessor("lastElementChild", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? WrapNodeOrNull(n.ChildNodes.OfType<DomElement>().LastOrDefault()) : JsValue.Null);

        NodePrototype.DefineMethod("hasChildNodes", (_, self, _) =>
            JsValue.FromBoolean(self.AsObject?.NativeHost is DomNode n && n.HasChildNodes));

        NodePrototype.DefineAccessor("isConnected", (_, self, _) =>
            JsValue.FromBoolean(self.AsObject?.NativeHost is DomNode n && Document.Contains(n)));

        NodePrototype.DefineAccessor("ownerDocument", (_, self, _) =>
            self.AsObject?.NativeHost is DomNode n ? WrapNodeOrNull(n.OwnerDocument ?? Document) : JsValue.Null);

        NodePrototype.DefineAccessor("baseURI", (_, self, _) =>
            JsValue.FromString(Callbacks.GetUrl?.Invoke() ?? Document.Url));

        NodePrototype.DefineMethod("contains", (_, self, args) =>
            JsValue.FromBoolean(self.AsObject?.NativeHost is DomNode n && args.Length > 0 && args[0].AsObject?.NativeHost is DomNode other && n.Contains(other)));

        NodePrototype.DefineMethod("isSameNode", (_, self, args) =>
            JsValue.FromBoolean(self.AsObject?.NativeHost is DomNode n && args.Length > 0 && args[0].AsObject?.NativeHost is DomNode other && ReferenceEquals(n, other)));

        NodePrototype.DefineMethod("isEqualNode", (_, self, args) =>
            JsValue.FromBoolean(self.AsObject?.NativeHost is DomNode n && args.Length > 0 && args[0].AsObject?.NativeHost is DomNode other && NodesAreEqual(n, other)));

        NodePrototype.DefineMethod("appendChild", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomNode parent && args.Length > 0 && args[0].AsObject?.NativeHost is DomNode child)
            {
                var added = child is DomDocumentFragment frag ? frag.ChildNodes.ToArray() : [child];
                parent.AppendChild(child);
                NotifyChildListMutation(parent, added: added);
                return args[0];
            }

            return JsValue.Null;
        });

        NodePrototype.DefineMethod("removeChild", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomNode parent && args.Length > 0 && args[0].AsObject?.NativeHost is DomNode child)
            {
                parent.RemoveChild(child);
                NotifyChildListMutation(parent, removed: [child]);
                return args[0];
            }

            return JsValue.Null;
        });

        NodePrototype.DefineMethod("insertBefore", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomNode parent && args.Length > 0 && args[0].AsObject?.NativeHost is DomNode newChild)
            {
                var refNode = args.Length > 1 ? args[1].AsObject?.NativeHost as DomNode : null;
                var added = newChild is DomDocumentFragment frag ? frag.ChildNodes.ToArray() : [newChild];
                parent.InsertBefore(newChild, refNode);
                NotifyChildListMutation(parent, added: added);
                return args[0];
            }

            return JsValue.Null;
        });

        NodePrototype.DefineMethod("replaceChild", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomNode parent && args.Length >= 2 &&
                args[0].AsObject?.NativeHost is DomNode newChild && args[1].AsObject?.NativeHost is DomNode oldChild)
            {
                var added = newChild is DomDocumentFragment frag ? frag.ChildNodes.ToArray() : [newChild];
                parent.ReplaceChild(newChild, oldChild);
                NotifyChildListMutation(parent, added: added, removed: [oldChild]);
                return args[1];
            }

            return JsValue.Null;
        });

        NodePrototype.DefineMethod("remove", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is DomNode n)
            {
                var parent = n.ParentNode;
                n.Remove();
                if (parent is not null) NotifyChildListMutation(parent, removed: [n]);
                else Callbacks.OnDomMutated?.Invoke();
            }

            return JsValue.Undefined;
        });

        NodePrototype.DefineMethod("append", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomNode parent)
            {
                var added = new List<DomNode>();
                foreach (var arg in args)
                {
                    if (arg.AsObject?.NativeHost is DomNode child)
                    {
                        if (child is DomDocumentFragment frag) added.AddRange(frag.ChildNodes);
                        else added.Add(child);
                        parent.AppendChild(child);
                    }
                    else
                    {
                        var tn = Document.CreateTextNode(rt.ToJsString(arg));
                        added.Add(tn);
                        parent.AppendChild(tn);
                    }
                }

                NotifyChildListMutation(parent, added: added);
            }

            return JsValue.Undefined;
        });

        NodePrototype.DefineMethod("prepend", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomNode parent)
            {
                var first = parent.FirstChild;
                var added = new List<DomNode>();
                foreach (var arg in args)
                {
                    DomNode child = arg.AsObject?.NativeHost is DomNode node
                        ? node
                        : Document.CreateTextNode(rt.ToJsString(arg));
                    if (child is DomDocumentFragment frag) added.AddRange(frag.ChildNodes);
                    else added.Add(child);
                    parent.InsertBefore(child, first);
                }

                NotifyChildListMutation(parent, added: added);
            }

            return JsValue.Undefined;
        });

        NodePrototype.DefineMethod("cloneNode", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomNode n)
            {
                var deep = args.Length > 0 && args[0].ToBoolean();
                return JsValue.FromObject(WrapNode(n.CloneNode(deep)));
            }

            return JsValue.Null;
        });

        NodePrototype.DefineMethod("addEventListener", (rt, self, args) =>
        {
            if (args.Length < 2) return JsValue.Undefined;
            var key = self.AsObject?.NativeHost ?? (object?)self.AsObject;
            if (key is null) return JsValue.Undefined;
            var type = rt.ToJsString(args[0]);
            var (capture, once) = ParseListenerOptions(rt, args.Length > 2 ? args[2] : JsValue.Undefined);
            AddEventListener(key, type, args[1], capture, once);
            return JsValue.Undefined;
        });

        NodePrototype.DefineMethod("removeEventListener", (rt, self, args) =>
        {
            if (args.Length < 2) return JsValue.Undefined;
            var key = self.AsObject?.NativeHost ?? (object?)self.AsObject;
            if (key is null) return JsValue.Undefined;
            var type = rt.ToJsString(args[0]);
            var (capture, _) = ParseListenerOptions(rt, args.Length > 2 ? args[2] : JsValue.Undefined);
            RemoveEventListener(key, type, args[1], capture);
            return JsValue.Undefined;
        });

        NodePrototype.DefineMethod("dispatchEvent", (_, self, args) =>
        {
            if (args.Length == 0 || args[0].AsObject is not { } evtObj) return JsValue.True;
            var key = self.AsObject?.NativeHost ?? (object?)self.AsObject;
            if (key is null) return JsValue.True;
            var prevented = DispatchEvent(key, self, evtObj);
            return JsValue.FromBoolean(!prevented);
        });
    }

    private void ConfigureElementPrototype()
    {
        ElementPrototype.DefineAccessor("tagName", (_, self, _) =>
            self.AsObject?.NativeHost is DomElement el ? JsValue.FromString(el.UpperTagName) : JsValue.EmptyString);

        ElementPrototype.DefineAccessor("id",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromString(el.Id) : JsValue.EmptyString,
            (rt, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el)
                {
                    var old = el.GetAttribute("id");
                    el.Id = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
                    NotifyAttributeMutation(el, "id", old);
                }

                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("className",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromString(el.ClassName) : JsValue.EmptyString,
            (rt, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el)
                {
                    var old = el.GetAttribute("class");
                    el.ClassName = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
                    NotifyAttributeMutation(el, "class", old);
                }

                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("innerText",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromString(HtmlSerializer.GetVisibleText(el)) : JsValue.EmptyString,
            (rt, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el)
                {
                    var removed = el.ChildNodes.ToArray();
                    el.TextContent = args.Length > 0 && !args[0].IsNullOrUndefined ? rt.ToJsString(args[0]) : string.Empty;
                    NotifyChildListMutation(el, el.ChildNodes.ToArray(), removed);
                }

                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("innerHTML",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromString(el.InnerHtml) : JsValue.EmptyString,
            (rt, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el)
                {
                    var removed = el.ChildNodes.ToArray();
                    el.InnerHtml = args.Length > 0 && !args[0].IsNullOrUndefined ? rt.ToJsString(args[0]) : string.Empty;
                    NotifyChildListMutation(el, el.ChildNodes.ToArray(), removed);
                }

                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("outerHTML",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromString(el.OuterHtml) : JsValue.EmptyString,
            (rt, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el && el.ParentNode is { } parent)
                {
                    var html = args.Length > 0 && !args[0].IsNullOrUndefined ? rt.ToJsString(args[0]) : string.Empty;
                    var frag = HtmlParser.ParseFragment(html, el.OwnerDocument ?? Document);
                    var added = frag.ChildNodes.ToArray();
                    parent.InsertBefore(frag, el);
                    parent.RemoveChild(el);
                    NotifyChildListMutation(parent, added, [el]);
                }

                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("contentDocument", (_, self, _) =>
            self.AsObject?.NativeHost is DomElement el && el.ContentDocument is { } subDoc
                ? JsValue.FromObject(WrapNode(subDoc))
                : JsValue.Null);

        ElementPrototype.DefineAccessor("contentWindow", (_, self, _) =>
            self.AsObject?.NativeHost is DomElement el && el.ContentDocument is { } subDoc
                ? JsValue.FromObject(GetOrCreateIframeWindow(subDoc))
                : JsValue.Null);

        ElementPrototype.DefineAccessor("value",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromString(el.Value) : JsValue.EmptyString,
            (rt, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el)
                {
                    el.Value = args.Length > 0 && !args[0].IsNullOrUndefined ? rt.ToJsString(args[0]) : string.Empty;
                    Callbacks.OnDomMutated?.Invoke();
                }

                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("checked",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromBoolean(el.Checked) : JsValue.False,
            (_, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el)
                {
                    el.Checked = args.Length > 0 && args[0].ToBoolean();
                    Callbacks.OnDomMutated?.Invoke();
                }

                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("disabled",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromBoolean(el.Disabled) : JsValue.False,
            (_, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el)
                {
                    el.Disabled = args.Length > 0 && args[0].ToBoolean();
                    Callbacks.OnDomMutated?.Invoke();
                }

                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("selected",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromBoolean(el.Selected) : JsValue.False,
            (_, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el)
                {
                    el.Selected = args.Length > 0 && args[0].ToBoolean();
                    Callbacks.OnDomMutated?.Invoke();
                }

                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("hidden",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromBoolean(el.HasAttribute("hidden")) : JsValue.False,
            (_, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el)
                {
                    if (args.Length > 0 && args[0].ToBoolean()) el.SetAttribute("hidden", string.Empty);
                    else el.RemoveAttribute("hidden");
                    Callbacks.OnDomMutated?.Invoke();
                }

                return JsValue.Undefined;
            });

        DefineAttrAccessor("href");
        DefineAttrAccessor("src");
        DefineAttrAccessor("name");
        DefineAttrAccessor("type");
        DefineAttrAccessor("title");
        DefineAttrAccessor("placeholder");
        DefineAttrAccessor("alt");
        DefineAttrAccessor("action");
        DefineAttrAccessor("method");
        DefineAttrAccessor("role");
        DefineAttrAccessor("rel");
        DefineAttrAccessor("as");
        DefineAttrAccessor("media");

        ElementPrototype.DefineAccessor("nextElementSibling", (_, self, _) =>
            self.AsObject?.NativeHost is DomElement el ? WrapNodeOrNull(el.NextElementSibling) : JsValue.Null);
        ElementPrototype.DefineAccessor("previousElementSibling", (_, self, _) =>
            self.AsObject?.NativeHost is DomElement el ? WrapNodeOrNull(el.PreviousElementSibling) : JsValue.Null);
        ElementPrototype.DefineAccessor("sheet", (_, self, _) =>
            self.AsObject?.NativeHost is DomElement el && IsStyleSheetElement(el)
                ? JsValue.FromObject(GetOrCreateStyleSheet(el))
                : JsValue.Null);

        ElementPrototype.DefineAccessor("style",
            (_, self, _) =>
            {
                if (self.AsObject?.NativeHost is not DomElement el) return JsValue.Undefined;
                if (!_styleWrappers.TryGetValue(el, out var styleObj))
                {
                    styleObj = new JsStyleObject(el, Runtime.ObjectPrototype, () => NotifyAttributeMutation(el, "style", null));
                    _styleWrappers[el] = styleObj;
                }
                return JsValue.FromObject(styleObj);
            },
            (rt, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el && args.Length > 0)
                {
                    el.SetAttribute("style", rt.ToJsString(args[0]));
                    NotifyAttributeMutation(el, "style", null);
                }
                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("dataset", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el) return JsValue.Undefined;
            if (!_datasetWrappers.TryGetValue(el, out var dsObj))
            {
                dsObj = new JsDatasetObject(el, Runtime.ObjectPrototype, () => NotifyAttributeMutation(el, "data-*", null));
                _datasetWrappers[el] = dsObj;
            }
            return JsValue.FromObject(dsObj);
        });

        ElementPrototype.DefineAccessor("classList", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el) return JsValue.Undefined;
            if (!_classListWrappers.TryGetValue(el, out var clObj))
            {
                clObj = CreateClassListObject(el);
                _classListWrappers[el] = clObj;
            }
            return JsValue.FromObject(clObj);
        });

        ElementPrototype.DefineMethod("getAttribute", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomElement el && args.Length > 0)
            {
                var v = el.GetAttribute(rt.ToJsString(args[0]));
                return v is null ? JsValue.Null : JsValue.FromString(v);
            }

            return JsValue.Null;
        });

        ElementPrototype.DefineMethod("setAttribute", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomElement el && args.Length >= 2)
            {
                var name = rt.ToJsString(args[0]);
                var old = el.GetAttribute(name);
                el.SetAttribute(name, rt.ToJsString(args[1]));
                NotifyAttributeMutation(el, name, old);
            }

            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("removeAttribute", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomElement el && args.Length > 0)
            {
                var name = rt.ToJsString(args[0]);
                var old = el.GetAttribute(name);
                el.RemoveAttribute(name);
                NotifyAttributeMutation(el, name, old);
            }

            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("hasAttribute", (rt, self, args) =>
            JsValue.FromBoolean(self.AsObject?.NativeHost is DomElement el && args.Length > 0 && el.HasAttribute(rt.ToJsString(args[0]))));

        ElementPrototype.DefineMethod("getAttributeNames", (_, self, _) =>
        {
            var arr = new JsArray(Runtime.ArrayPrototype);
            if (self.AsObject?.NativeHost is DomElement el)
            {
                foreach (var k in el.Attributes.Keys) arr.Items.Add(JsValue.FromString(k));
            }

            return JsValue.FromArray(arr);
        });

        ElementPrototype.DefineMethod("matches", (rt, self, args) =>
            JsValue.FromBoolean(self.AsObject?.NativeHost is DomElement el && args.Length > 0 && el.Matches(rt.ToJsString(args[0]))));

        ElementPrototype.DefineMethod("closest", (rt, self, args) =>
            self.AsObject?.NativeHost is DomElement el && args.Length > 0 ? WrapNodeOrNull(el.Closest(rt.ToJsString(args[0]))) : JsValue.Null);

        ElementPrototype.DefineMethod("querySelector", (rt, self, args) =>
            self.AsObject?.NativeHost is DomElement el && args.Length > 0 ? WrapNodeOrNull(el.QuerySelector(rt.ToJsString(args[0]))) : JsValue.Null);

        ElementPrototype.DefineMethod("querySelectorAll", (rt, self, args) =>
            self.AsObject?.NativeHost is DomElement el && args.Length > 0 ? WrapNodeList(el.QuerySelectorAll(rt.ToJsString(args[0]))) : WrapNodeList([]));

        ElementPrototype.DefineMethod("click", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is DomElement el)
            {
                var evt = CreateEventObject("click", bubbles: true, cancelable: true, JsValue.Null);
                var prevented = DispatchEvent(el, self, evt);
                if (!prevented && el.TagName == "input")
                {
                    var type = (el.GetAttribute("type") ?? "text").ToLowerInvariant();
                    if (type == "checkbox")
                    {
                        el.Checked = !el.Checked;
                        Callbacks.OnDomMutated?.Invoke();
                    }
                }
            }

            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("focus", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is DomElement el)
            {
                ActiveElement = el;
                var evt = CreateEventObject("focus", bubbles: false, cancelable: false, JsValue.Null);
                DispatchEvent(el, self, evt);
            }

            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("blur", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is DomElement el)
            {
                if (ReferenceEquals(ActiveElement, el)) ActiveElement = null;
                var evt = CreateEventObject("blur", bubbles: false, cancelable: false, JsValue.Null);
                DispatchEvent(el, self, evt);
            }

            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("getBoundingClientRect", (_, self, _) =>
            JsValue.FromObject(BuildDomRect(self.AsObject?.NativeHost as DomElement)));

        ElementPrototype.DefineMethod("getClientRects", (_, self, _) =>
        {
            var rect = BuildDomRect(self.AsObject?.NativeHost as DomElement);
            return JsValue.FromArray(new JsArray([JsValue.FromObject(rect)], Runtime.ArrayPrototype));
        });

        ElementPrototype.DefineAccessor("shadowRoot", (_, self, _) =>
            self.AsObject?.NativeHost is DomElement el && el.ShadowRoot is { } sr ? JsValue.FromObject(WrapNode(sr)) : JsValue.Null);

        ElementPrototype.DefineMethod("attachShadow", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is DomElement el)
            {
                el.ShadowRoot ??= (el.OwnerDocument ?? Document).CreateDocumentFragment();
                return JsValue.FromObject(WrapNode(el.ShadowRoot));
            }
            return JsValue.Null;
        });

        ElementPrototype.DefineMethod("scrollIntoView", (_, _, _) => JsValue.Undefined);

        void ApplyElementScroll(JsRuntime rt, JsValue self, JsValue[] args, bool relative)
        {
            if (self.AsObject?.NativeHost is not DomElement el)
            {
                return;
            }
            var (curLeft, curTop) = _elementScroll.TryGetValue(el, out var pos) ? pos : (0.0, 0.0);
            double nextLeft = curLeft;
            double nextTop = curTop;

            if (args.Length >= 1 && args[0].AsObject is { } opts)
            {
                if (opts.HasProperty("left"))
                {
                    var lv = opts.GetProperty("left", rt).ToNumber();
                    if (!double.IsNaN(lv) && !double.IsInfinity(lv))
                        nextLeft = relative ? curLeft + lv : lv;
                }
                if (opts.HasProperty("top"))
                {
                    var tv = opts.GetProperty("top", rt).ToNumber();
                    if (!double.IsNaN(tv) && !double.IsInfinity(tv))
                        nextTop = relative ? curTop + tv : tv;
                }
            }
            else
            {
                if (args.Length >= 1 && !args[0].IsUndefined)
                {
                    var xv = args[0].ToNumber();
                    if (!double.IsNaN(xv) && !double.IsInfinity(xv))
                        nextLeft = relative ? curLeft + xv : xv;
                }
                if (args.Length >= 2 && !args[1].IsUndefined)
                {
                    var yv = args[1].ToNumber();
                    if (!double.IsNaN(yv) && !double.IsInfinity(yv))
                        nextTop = relative ? curTop + yv : yv;
                }
            }

            _elementScroll[el] = (Math.Max(0.0, nextLeft), Math.Max(0.0, nextTop));
        }

        ElementPrototype.DefineMethod("scrollTo", (rt, self, args) =>
        {
            ApplyElementScroll(rt, self, args, relative: false);
            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("scroll", (rt, self, args) =>
        {
            ApplyElementScroll(rt, self, args, relative: false);
            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("scrollBy", (rt, self, args) =>
        {
            ApplyElementScroll(rt, self, args, relative: true);
            return JsValue.Undefined;
        });

        ElementPrototype.DefineAccessor("scrollTop",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el && _elementScroll.TryGetValue(el, out var p)
                ? JsValue.FromNumber(p.Top)
                : JsValue.Zero,
            (_, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el && args.Length > 0)
                {
                    var cur = _elementScroll.TryGetValue(el, out var p) ? p : (Left: 0.0, Top: 0.0);
                    var v = args[0].ToNumber();
                    if (!double.IsNaN(v) && !double.IsInfinity(v))
                        _elementScroll[el] = (cur.Left, Math.Max(0.0, v));
                }
                return JsValue.Undefined;
            });

        ElementPrototype.DefineAccessor("scrollLeft",
            (_, self, _) => self.AsObject?.NativeHost is DomElement el && _elementScroll.TryGetValue(el, out var p)
                ? JsValue.FromNumber(p.Left)
                : JsValue.Zero,
            (_, self, args) =>
            {
                if (self.AsObject?.NativeHost is DomElement el && args.Length > 0)
                {
                    var cur = _elementScroll.TryGetValue(el, out var p) ? p : (Left: 0.0, Top: 0.0);
                    var v = args[0].ToNumber();
                    if (!double.IsNaN(v) && !double.IsInfinity(v))
                        _elementScroll[el] = (Math.Max(0.0, v), cur.Top);
                }
                return JsValue.Undefined;
            });

        double GetRectDim(JsValue self, bool width)
        {
            if (self.AsObject?.NativeHost is DomElement el && Callbacks.GetBoundingClientRect is not null)
            {
                var (_, _, w, h) = Callbacks.GetBoundingClientRect(el);
                return width ? w : h;
            }
            return 0.0;
        }

        ElementPrototype.DefineAccessor("scrollWidth", (_, self, _) => JsValue.FromNumber(GetRectDim(self, width: true)), (_, _, _) => JsValue.Undefined);
        ElementPrototype.DefineAccessor("scrollHeight", (_, self, _) => JsValue.FromNumber(GetRectDim(self, width: false)), (_, _, _) => JsValue.Undefined);
        ElementPrototype.DefineAccessor("clientWidth", (_, self, _) => JsValue.FromNumber(GetRectDim(self, width: true)), (_, _, _) => JsValue.Undefined);
        ElementPrototype.DefineAccessor("clientHeight", (_, self, _) => JsValue.FromNumber(GetRectDim(self, width: false)), (_, _, _) => JsValue.Undefined);
        ElementPrototype.DefineAccessor("offsetWidth", (_, self, _) => JsValue.FromNumber(GetRectDim(self, width: true)), (_, _, _) => JsValue.Undefined);
        ElementPrototype.DefineAccessor("offsetHeight", (_, self, _) => JsValue.FromNumber(GetRectDim(self, width: false)), (_, _, _) => JsValue.Undefined);

        ElementPrototype.DefineMethod("setPointerCapture", (_, _, _) => JsValue.Undefined);
        ElementPrototype.DefineMethod("releasePointerCapture", (_, _, _) => JsValue.Undefined);
        ElementPrototype.DefineMethod("hasPointerCapture", (_, _, _) => JsValue.False);

        ElementPrototype.DefineMethod("animate", (rt, _, _) =>
        {
            var anim = new JsObject(rt.ObjectPrototype) { ClassName = "Animation" };
            anim.DefineValue("finished", rt.CreateResolvedPromise(JsValue.FromObject(anim)), writable: false);
            anim.DefineValue("playState", JsValue.FromString("finished"));
            anim.DefineMethod("cancel", (_, _, _) => JsValue.Undefined);
            anim.DefineMethod("play", (_, _, _) => JsValue.Undefined);
            anim.DefineMethod("pause", (_, _, _) => JsValue.Undefined);
            anim.DefineMethod("reverse", (_, _, _) => JsValue.Undefined);
            anim.DefineMethod("finish", (_, _, _) => JsValue.Undefined);
            anim.DefineMethod("addEventListener", (_, _, _) => JsValue.Undefined);
            anim.DefineMethod("removeEventListener", (_, _, _) => JsValue.Undefined);
            return JsValue.FromObject(anim);
        });

        ElementPrototype.DefineMethod("toggleAttribute", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el || args.Length == 0) return JsValue.False;
            var name = rt.ToJsString(args[0]);
            var has = el.HasAttribute(name);
            var force = args.Length > 1 && !args[1].IsUndefined ? (bool?)args[1].ToBoolean() : null;
            var old = el.GetAttribute(name);
            if (force == true || (force is null && !has))
            {
                el.SetAttribute(name, string.Empty);
                NotifyAttributeMutation(el, name, old);
                return JsValue.True;
            }
            el.RemoveAttribute(name);
            NotifyAttributeMutation(el, name, old);
            return JsValue.False;
        });

        ElementPrototype.DefineMethod("getElementsByTagName", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el || args.Length == 0) return WrapNodeList([]);
            var tag = rt.ToJsString(args[0]).ToLowerInvariant();
            return WrapNodeList(el.DescendantElements().Where(e => tag == "*" || e.TagName == tag));
        });

        ElementPrototype.DefineMethod("getElementsByClassName", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el || args.Length == 0) return WrapNodeList([]);
            var classes = rt.ToJsString(args[0]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return WrapNodeList(el.DescendantElements().Where(e => classes.All(c => e.ClassList.Contains(c))));
        });

        ElementPrototype.DefineMethod("getAttributeNS", (rt, self, args) =>
            self.AsObject?.NativeHost is DomElement el && args.Length >= 2 && el.GetAttribute(rt.ToJsString(args[1])) is { } v
                ? JsValue.FromString(v) : JsValue.Null);

        ElementPrototype.DefineMethod("setAttributeNS", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomElement el && args.Length >= 3)
            {
                var name = rt.ToJsString(args[1]);
                var old = el.GetAttribute(name);
                el.SetAttribute(name, rt.ToJsString(args[2]));
                NotifyAttributeMutation(el, name, old);
            }
            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("removeAttributeNS", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is DomElement el && args.Length >= 2)
            {
                var name = rt.ToJsString(args[1]);
                var old = el.GetAttribute(name);
                el.RemoveAttribute(name);
                NotifyAttributeMutation(el, name, old);
            }
            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("insertAdjacentHTML", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el || args.Length < 2) return JsValue.Undefined;
            var pos = rt.ToJsString(args[0]).ToLowerInvariant();
            var html = rt.ToJsString(args[1]);
            var doc = el.OwnerDocument ?? Document;
            var frag = HtmlParser.ParseFragment(html, doc);
            var added = frag.ChildNodes.ToArray();
            switch (pos)
            {
                case "beforebegin":
                    if (el.ParentNode is { } pb) { pb.InsertBefore(frag, el); NotifyChildListMutation(pb, added: added); }
                    break;
                case "afterbegin":
                    el.InsertBefore(frag, el.FirstChild); NotifyChildListMutation(el, added: added);
                    break;
                case "beforeend":
                    el.AppendChild(frag); NotifyChildListMutation(el, added: added);
                    break;
                case "afterend":
                    if (el.ParentNode is { } pa) { pa.InsertBefore(frag, el.NextSibling); NotifyChildListMutation(pa, added: added); }
                    break;
            }
            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("insertAdjacentText", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el || args.Length < 2) return JsValue.Undefined;
            var pos = rt.ToJsString(args[0]).ToLowerInvariant();
            var txt = (el.OwnerDocument ?? Document).CreateTextNode(rt.ToJsString(args[1]));
            switch (pos)
            {
                case "beforebegin": if (el.ParentNode is { } pb) pb.InsertBefore(txt, el); break;
                case "afterbegin": el.InsertBefore(txt, el.FirstChild); break;
                case "beforeend": el.AppendChild(txt); break;
                case "afterend": if (el.ParentNode is { } pa) pa.InsertBefore(txt, el.NextSibling); break;
            }
            Callbacks.OnDomMutated?.Invoke();
            return JsValue.Undefined;
        });

        ElementPrototype.DefineMethod("insertAdjacentElement", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el || args.Length < 2 || args[1].AsObject?.NativeHost is not DomElement target) return JsValue.Null;
            var pos = rt.ToJsString(args[0]).ToLowerInvariant();
            switch (pos)
            {
                case "beforebegin": if (el.ParentNode is { } pb) { pb.InsertBefore(target, el); NotifyChildListMutation(pb, added: [target]); } break;
                case "afterbegin": el.InsertBefore(target, el.FirstChild); NotifyChildListMutation(el, added: [target]); break;
                case "beforeend": el.AppendChild(target); NotifyChildListMutation(el, added: [target]); break;
                case "afterend": if (el.ParentNode is { } pa) { pa.InsertBefore(target, el.NextSibling); NotifyChildListMutation(pa, added: [target]); } break;
            }
            return args[1];
        });

        ElementPrototype.DefineMethod("getContext", (rt, self, args) =>
        {
            var type = args.Length > 0 ? rt.ToJsString(args[0]).ToLowerInvariant() : string.Empty;
            if (type != "2d") return JsValue.Null;
            var proto = rt.GlobalObject.GetProperty("CanvasRenderingContext2D", rt).AsObject?.GetProperty("prototype", rt).AsObject ?? rt.ObjectPrototype;
            var c2d = new JsObject(proto) { ClassName = "CanvasRenderingContext2D" };
            c2d.DefineValue("canvas", self);
            return JsValue.FromObject(c2d);
        });

        ElementPrototype.DefineMethod("toDataURL", (_, _, _) => JsValue.FromString("data:image/png;base64,"));

        void DefineAttrAccessor(string attrName)
        {
            ElementPrototype.DefineAccessor(
                attrName,
                (_, self, _) => self.AsObject?.NativeHost is DomElement el ? JsValue.FromString(el.GetAttribute(attrName) ?? string.Empty) : JsValue.EmptyString,
                (rt, self, args) =>
                {
                    if (self.AsObject?.NativeHost is DomElement el)
                    {
                        var old = el.GetAttribute(attrName);
                        el.SetAttribute(attrName, args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty);
                        NotifyAttributeMutation(el, attrName, old);
                    }

                    return JsValue.Undefined;
                });
        }
    }

    private void ConfigureDocumentPrototype()
    {
        DomDocument TargetDoc(JsValue self) => self.AsObject?.NativeHost as DomDocument ?? Document;

        DocumentPrototype.DefineAccessor("documentElement", (_, self, _) => WrapNodeOrNull(TargetDoc(self).DocumentElement));
        DocumentPrototype.DefineAccessor("head", (_, self, _) => WrapNodeOrNull(TargetDoc(self).Head));
        DocumentPrototype.DefineAccessor("body", (_, self, _) => WrapNodeOrNull(TargetDoc(self).Body));
        DocumentPrototype.DefineAccessor("activeElement", (_, self, _) => WrapNodeOrNull(ActiveElement ?? TargetDoc(self).Body));
        DocumentPrototype.DefineAccessor("readyState", (_, _, _) => JsValue.FromString("complete"));
        DocumentPrototype.DefineAccessor("URL", (_, self, _) =>
        {
            var doc = TargetDoc(self);
            return JsValue.FromString(ReferenceEquals(doc, Document) ? (Callbacks.GetUrl?.Invoke() ?? doc.Url) : doc.Url);
        });
        DocumentPrototype.DefineAccessor("documentURI", (_, self, _) =>
        {
            var doc = TargetDoc(self);
            return JsValue.FromString(ReferenceEquals(doc, Document) ? (Callbacks.GetUrl?.Invoke() ?? doc.Url) : doc.Url);
        });

        DocumentPrototype.DefineAccessor("title",
            (_, self, _) => JsValue.FromString(TargetDoc(self).Title),
            (rt, self, args) =>
            {
                TargetDoc(self).Title = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
                Callbacks.OnDomMutated?.Invoke();
                return JsValue.Undefined;
            });

        DocumentPrototype.DefineAccessor("cookie",
            (_, _, _) => JsValue.FromString(Callbacks.GetCookies?.Invoke() ?? string.Empty),
            (rt, _, args) =>
            {
                if (args.Length > 0)
                {
                    Callbacks.SetCookie?.Invoke(rt.ToJsString(args[0]));
                }

                return JsValue.Undefined;
            });

        DocumentPrototype.DefineMethod("getElementById", (rt, self, args) =>
            args.Length > 0 ? WrapNodeOrNull(TargetDoc(self).GetElementById(rt.ToJsString(args[0]))) : JsValue.Null);

        DocumentPrototype.DefineMethod("getElementsByTagName", (rt, self, args) =>
            args.Length > 0 ? WrapNodeList(TargetDoc(self).GetElementsByTagName(rt.ToJsString(args[0]))) : WrapNodeList([]));

        DocumentPrototype.DefineMethod("getElementsByClassName", (rt, self, args) =>
            args.Length > 0 ? WrapNodeList(TargetDoc(self).GetElementsByClassName(rt.ToJsString(args[0]))) : WrapNodeList([]));

        DocumentPrototype.DefineMethod("getElementsByName", (rt, self, args) =>
        {
            if (args.Length == 0) return WrapNodeList([]);
            var name = rt.ToJsString(args[0]);
            return WrapNodeList(TargetDoc(self).DescendantElements().Where(e => string.Equals(e.GetAttribute("name"), name, StringComparison.Ordinal)));
        });

        DocumentPrototype.DefineMethod("querySelector", (rt, self, args) =>
            args.Length > 0 ? WrapNodeOrNull(TargetDoc(self).QuerySelector(rt.ToJsString(args[0]))) : JsValue.Null);

        DocumentPrototype.DefineMethod("querySelectorAll", (rt, self, args) =>
            args.Length > 0 ? WrapNodeList(TargetDoc(self).QuerySelectorAll(rt.ToJsString(args[0]))) : WrapNodeList([]));

        DocumentPrototype.DefineMethod("createElementNS", (rt, self, args) =>
        {
            if (args.Length < 2) throw rt.CreateJsException("TypeError", "createElementNS requires namespace and tag name");
            return JsValue.FromObject(WrapNode(TargetDoc(self).CreateElement(rt.ToJsString(args[1]))));
        });

        DocumentPrototype.DefineAccessor("currentScript", (_, _, _) =>
            WrapNodeOrNull(Callbacks.GetCurrentScript?.Invoke()));
        DocumentPrototype.DefineAccessor("defaultView", (_, _, _) => JsValue.FromObject(Runtime.GlobalObject));
        DocumentPrototype.DefineAccessor("scrollingElement", (_, self, _) => WrapNodeOrNull(TargetDoc(self).DocumentElement));
        DocumentPrototype.DefineAccessor("referrer", (_, _, _) => JsValue.EmptyString);
        DocumentPrototype.DefineAccessor("domain", (_, self, _) =>
        {
            var url = Callbacks.GetUrl?.Invoke() ?? TargetDoc(self).Url;
            return JsValue.FromString(Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty);
        });
        DocumentPrototype.DefineAccessor("visibilityState", (_, _, _) => JsValue.FromString("visible"));
        DocumentPrototype.DefineAccessor("hidden", (_, _, _) => JsValue.False);
        DocumentPrototype.DefineAccessor("compatMode", (_, _, _) => JsValue.FromString("CSS1Compat"));
        DocumentPrototype.DefineAccessor("characterSet", (_, _, _) => JsValue.FromString("UTF-8"));
        DocumentPrototype.DefineAccessor("dir",
            (_, self, _) => JsValue.FromString(TargetDoc(self).DocumentElement?.GetAttribute("dir") ?? string.Empty),
            (rt, self, args) =>
            {
                if (TargetDoc(self).DocumentElement is { } de)
                    de.SetAttribute("dir", args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty);
                return JsValue.Undefined;
            });
        DocumentPrototype.DefineAccessor("scripts", (_, self, _) => WrapNodeList(TargetDoc(self).GetElementsByTagName("script")));
        DocumentPrototype.DefineAccessor("styleSheets", (_, self, _) =>
        {
            var doc = TargetDoc(self);
            var arr = new JsArray([], Runtime.ArrayPrototype);
            foreach (var el in doc.DescendantElements())
            {
                if (IsStyleSheetElement(el))
                {
                    arr.Items.Add(JsValue.FromObject(GetOrCreateStyleSheet(el)));
                }
            }
            return JsValue.FromArray(arr);
        });
        DocumentPrototype.DefineAccessor("adoptedStyleSheets",
            (_, self, _) =>
            {
                var doc = TargetDoc(self);
                if (!_adoptedStyleSheets.TryGetValue(doc, out var val))
                {
                    val = JsValue.FromArray(new JsArray([], Runtime.ArrayPrototype));
                    _adoptedStyleSheets[doc] = val;
                }
                return val;
            },
            (_, self, args) =>
            {
                var doc = TargetDoc(self);
                var next = args.Length > 0 ? args[0] : JsValue.FromArray(new JsArray([], Runtime.ArrayPrototype));
                _adoptedStyleSheets[doc] = next;
                Callbacks.OnDomMutated?.Invoke();
                return JsValue.Undefined;
            });
        DocumentPrototype.DefineMethod("hasFocus", (_, _, _) => JsValue.True);

        var domImpl = new JsObject(Runtime.ObjectPrototype);
        domImpl.DefineMethod("createHTMLDocument", (rt, _, args) =>
        {
            var title = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var newDoc = HtmlParser.Parse($"<!DOCTYPE html><html><head><title>{System.Net.WebUtility.HtmlEncode(title)}</title></head><body></body></html>", "about:blank");
            return JsValue.FromObject(WrapNode(newDoc));
        });
        DocumentPrototype.DefineValue("implementation", JsValue.FromObject(domImpl), writable: false);

        DocumentPrototype.DefineMethod("createElement", (rt, self, args) =>
        {
            if (args.Length == 0) throw rt.CreateJsException("TypeError", "createElement requires a tag name");
            return JsValue.FromObject(WrapNode(TargetDoc(self).CreateElement(rt.ToJsString(args[0]))));
        });

        DocumentPrototype.DefineMethod("createTextNode", (rt, self, args) =>
            JsValue.FromObject(WrapNode(TargetDoc(self).CreateTextNode(args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty))));

        DocumentPrototype.DefineMethod("createComment", (rt, self, args) =>
            JsValue.FromObject(WrapNode(TargetDoc(self).CreateComment(args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty))));

        DocumentPrototype.DefineMethod("createDocumentFragment", (_, self, _) =>
            JsValue.FromObject(WrapNode(TargetDoc(self).CreateDocumentFragment())));

        void WriteHtml(JsRuntime rt, JsValue self, JsValue[] args, bool appendNewline)
        {
            var doc = TargetDoc(self);
            var sb = new StringBuilder();
            foreach (var a in args) sb.Append(rt.ToJsString(a));
            if (appendNewline) sb.Append('\n');
            var html = sb.ToString();
            if (html.Length == 0) return;

            DomNode target = doc.Body ?? doc.DocumentElement ?? (DomNode)doc;
            if (doc.Body is null && doc.DocumentElement is { } htmlEl)
            {
                var body = doc.CreateElement("body");
                htmlEl.AppendChild(body);
                target = body;
            }

            var frag = HtmlParser.ParseFragment(html, doc);
            var added = frag.ChildNodes.ToArray();
            target.AppendChild(frag);
            NotifyChildListMutation(target, added: added);
        }

        DocumentPrototype.DefineMethod("write", (rt, self, args) => { WriteHtml(rt, self, args, false); return JsValue.Undefined; });
        DocumentPrototype.DefineMethod("writeln", (rt, self, args) => { WriteHtml(rt, self, args, true); return JsValue.Undefined; });
    }

    private JsObject CreateClassListObject(DomElement el)
    {
        var obj = new JsObject(Runtime.ObjectPrototype) { ClassName = "DOMTokenList" };
        obj.DefineAccessor("length", (_, _, _) => JsValue.FromNumber(el.ClassList.Count));
        obj.DefineAccessor("value",
            (_, _, _) => JsValue.FromString(el.ClassName),
            (rt, _, args) =>
            {
                el.ClassName = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
                Callbacks.OnDomMutated?.Invoke();
                return JsValue.Undefined;
            });

        obj.DefineMethod("add", (rt, _, args) =>
        {
            var tokens = args.Select(a => rt.ToJsString(a)).ToArray();
            el.ClassList.Add(tokens);
            Callbacks.OnDomMutated?.Invoke();
            return JsValue.Undefined;
        });

        obj.DefineMethod("remove", (rt, _, args) =>
        {
            var tokens = args.Select(a => rt.ToJsString(a)).ToArray();
            el.ClassList.Remove(tokens);
            Callbacks.OnDomMutated?.Invoke();
            return JsValue.Undefined;
        });

        obj.DefineMethod("contains", (rt, _, args) =>
            JsValue.FromBoolean(args.Length > 0 && el.ClassList.Contains(rt.ToJsString(args[0]))));

        obj.DefineMethod("toggle", (rt, _, args) =>
        {
            if (args.Length == 0) return JsValue.False;
            bool? force = args.Length > 1 && !args[1].IsUndefined ? args[1].ToBoolean() : null;
            var res = el.ClassList.Toggle(rt.ToJsString(args[0]), force);
            Callbacks.OnDomMutated?.Invoke();
            return JsValue.FromBoolean(res);
        });

        obj.DefineMethod("replace", (rt, _, args) =>
        {
            if (args.Length < 2) return JsValue.False;
            var res = el.ClassList.Replace(rt.ToJsString(args[0]), rt.ToJsString(args[1]));
            Callbacks.OnDomMutated?.Invoke();
            return JsValue.FromBoolean(res);
        });

        obj.DefineMethod("item", (_, _, args) =>
        {
            var idx = args.Length > 0 ? args[0].ToInt32() : 0;
            return idx >= 0 && idx < el.ClassList.Count ? JsValue.FromString(el.ClassList[idx]) : JsValue.Null;
        });

        obj.DefineMethod("toString", (_, _, _) => JsValue.FromString(el.ClassName));
        return obj;
    }

    private sealed class CssStyleSheetState
    {
        public DomElement? OwnerNode { get; }
        public List<string>? OwnedRules { get; set; }
        public bool Disabled { get; set; }
        public JsObject Media { get; }

        public CssStyleSheetState(DomElement? ownerNode, JsObject media)
        {
            OwnerNode = ownerNode;
            Media = media;
            if (ownerNode is null)
            {
                OwnedRules = [];
            }
        }
    }

    private static bool IsStyleSheetElement(DomElement el)
    {
        if (el.TagName == "style")
        {
            return true;
        }
        if (el.TagName == "link")
        {
            var rel = el.GetAttribute("rel");
            if (!string.IsNullOrEmpty(rel))
            {
                var tokens = rel.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < tokens.Length; i++)
                {
                    if (string.Equals(tokens[i], "stylesheet", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    public JsObject GetOrCreateStyleSheet(DomElement el)
    {
        if (_styleSheetWrappers.TryGetValue(el, out var existing))
        {
            return existing;
        }
        var media = new JsObject(Runtime.ObjectPrototype);
        media.DefineValue("mediaText", JsValue.FromString(el.GetAttribute("media") ?? string.Empty));
        var sheet = new JsObject(CssStyleSheetPrototype)
        {
            ClassName = "CSSStyleSheet",
            NativeHost = new CssStyleSheetState(el, media)
        };
        _styleSheetWrappers[el] = sheet;
        return sheet;
    }

    public JsObject CreateConstructedStyleSheet()
    {
        var media = new JsObject(Runtime.ObjectPrototype);
        media.DefineValue("mediaText", JsValue.EmptyString);
        return new JsObject(CssStyleSheetPrototype)
        {
            ClassName = "CSSStyleSheet",
            NativeHost = new CssStyleSheetState(null, media)
        };
    }

    private List<string> GetOrSeedStyleRules(CssStyleSheetState state, bool ensureWritable)
    {
        if (state.OwnerNode is { } el)
        {
            if (el.DynamicStyleRules is null)
            {
                if (el.TagName == "style" && !string.IsNullOrWhiteSpace(el.TextContent))
                {
                    el.DynamicStyleRules = SplitCssRules(el.TextContent);
                }
                else if (ensureWritable)
                {
                    el.DynamicStyleRules = [];
                }
                else
                {
                    return [];
                }
            }
            return el.DynamicStyleRules;
        }
        return state.OwnedRules ??= [];
    }

    private void ConfigureCssStyleSheetPrototype()
    {
        CssStyleSheetPrototype.DefineAccessor("ownerNode", (_, self, _) =>
            self.AsObject?.NativeHost is CssStyleSheetState { OwnerNode: { } el }
                ? JsValue.FromObject(WrapNode(el))
                : JsValue.Null);

        CssStyleSheetPrototype.DefineAccessor("href", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is not CssStyleSheetState { OwnerNode: { } el } || el.TagName != "link")
            {
                return JsValue.Null;
            }
            var rawHref = el.GetAttribute("href");
            if (string.IsNullOrEmpty(rawHref))
            {
                return JsValue.Null;
            }
            var baseUrl = Callbacks.GetUrl?.Invoke() ?? el.OwnerDocument?.Url ?? Document.Url;
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) &&
                Uri.TryCreate(baseUri, rawHref, out var resolved))
            {
                return JsValue.FromString(resolved.ToString());
            }
            return JsValue.FromString(rawHref);
        });

        CssStyleSheetPrototype.DefineAccessor("type", (_, _, _) => JsValue.FromString("text/css"));

        CssStyleSheetPrototype.DefineAccessor("disabled",
            (_, self, _) => self.AsObject?.NativeHost is CssStyleSheetState s ? JsValue.FromBoolean(s.Disabled) : JsValue.False,
            (_, self, args) =>
            {
                if (self.AsObject?.NativeHost is CssStyleSheetState s)
                {
                    var next = args.Length > 0 && args[0].ToBoolean();
                    if (s.Disabled != next)
                    {
                        s.Disabled = next;
                        Callbacks.OnDomMutated?.Invoke();
                    }
                }
                return JsValue.Undefined;
            });

        CssStyleSheetPrototype.DefineAccessor("media", (_, self, _) =>
            self.AsObject?.NativeHost is CssStyleSheetState s
                ? JsValue.FromObject(s.Media)
                : JsValue.Null);

        JsValue BuildCssRulesArray(JsValue self)
        {
            var sheetObj = self.AsObject;
            if (sheetObj?.NativeHost is not CssStyleSheetState state)
            {
                return JsValue.FromArray(new JsArray([], Runtime.ArrayPrototype));
            }
            var rules = GetOrSeedStyleRules(state, ensureWritable: false);
            var items = new List<JsValue>(rules.Count);
            for (var i = 0; i < rules.Count; i++)
            {
                var ruleObj = new JsObject(Runtime.ObjectPrototype) { ClassName = "CSSStyleRule" };
                ruleObj.DefineValue("cssText", JsValue.FromString(rules[i]));
                ruleObj.DefineValue("parentStyleSheet", self);
                ruleObj.DefineValue("type", JsValue.FromNumber(1));
                items.Add(JsValue.FromObject(ruleObj));
            }
            return JsValue.FromArray(new JsArray(items, Runtime.ArrayPrototype));
        }

        CssStyleSheetPrototype.DefineAccessor("cssRules", (_, self, _) => BuildCssRulesArray(self));
        CssStyleSheetPrototype.DefineAccessor("rules", (_, self, _) => BuildCssRulesArray(self));

        CssStyleSheetPrototype.DefineMethod("insertRule", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not CssStyleSheetState state)
            {
                throw rt.CreateJsException("TypeError", "Illegal invocation");
            }
            if (args.Length == 0)
            {
                throw rt.CreateJsException("TypeError", "Failed to execute 'insertRule' on 'CSSStyleSheet': 1 argument required, but only 0 present.");
            }
            var ruleText = rt.ToJsString(args[0]);
            var rules = GetOrSeedStyleRules(state, ensureWritable: true);
            var index = 0;
            if (args.Length > 1 && !args[1].IsUndefined)
            {
                var rawIdx = args[1].ToNumber();
                if (double.IsNaN(rawIdx) || double.IsInfinity(rawIdx))
                {
                    index = 0;
                }
                else
                {
                    index = (int)rawIdx;
                }
            }
            if (index < 0 || index > rules.Count)
            {
                throw rt.CreateJsException("RangeError", $"Failed to execute 'insertRule' on 'CSSStyleSheet': The index provided ({index}) is larger than the maximum index ({rules.Count}).");
            }
            rules.Insert(index, ruleText);
            Callbacks.OnDomMutated?.Invoke();
            return JsValue.FromNumber(index);
        });

        CssStyleSheetPrototype.DefineMethod("deleteRule", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not CssStyleSheetState state)
            {
                throw rt.CreateJsException("TypeError", "Illegal invocation");
            }
            var rules = GetOrSeedStyleRules(state, ensureWritable: true);
            var index = args.Length > 0 && !args[0].IsUndefined ? (int)args[0].ToNumber() : 0;
            if (index < 0 || index >= rules.Count)
            {
                throw rt.CreateJsException("RangeError", $"Failed to execute 'deleteRule' on 'CSSStyleSheet': The index provided ({index}) is out of range.");
            }
            rules.RemoveAt(index);
            Callbacks.OnDomMutated?.Invoke();
            return JsValue.Undefined;
        });

        void ReplaceRulesInternal(CssStyleSheetState state, string cssText)
        {
            var next = string.IsNullOrWhiteSpace(cssText) ? new List<string>() : new List<string> { cssText };
            if (state.OwnerNode is { } el)
            {
                el.DynamicStyleRules = next;
            }
            else
            {
                state.OwnedRules = next;
            }
            Callbacks.OnDomMutated?.Invoke();
        }

        CssStyleSheetPrototype.DefineMethod("replaceSync", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not CssStyleSheetState state)
            {
                throw rt.CreateJsException("TypeError", "Illegal invocation");
            }
            var cssText = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            ReplaceRulesInternal(state, cssText);
            return JsValue.Undefined;
        });

        CssStyleSheetPrototype.DefineMethod("replace", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not CssStyleSheetState state)
            {
                return rt.CreateRejectedPromise(rt.CreateError("TypeError", "Illegal invocation"));
            }
            var cssText = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            ReplaceRulesInternal(state, cssText);
            return rt.CreateResolvedPromise(self);
        });
    }

    private static List<string> SplitCssRules(string cssText)
    {
        var rules = new List<string>();
        var len = cssText.Length;
        var depth = 0;
        var ruleStart = 0;
        var i = 0;
        while (i < len)
        {
            var ch = cssText[i];
            if (ch is '"' or '\'')
            {
                var quote = ch;
                i++;
                while (i < len && cssText[i] != quote)
                {
                    if (cssText[i] == '\\' && i + 1 < len) i++;
                    i++;
                }
                i++;
                continue;
            }
            if (ch == '/' && i + 1 < len && cssText[i + 1] == '*')
            {
                var end = cssText.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) break;
                i = end + 2;
                continue;
            }
            if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                if (depth > 0)
                {
                    depth--;
                    if (depth == 0)
                    {
                        var slice = cssText[ruleStart..(i + 1)].Trim();
                        if (slice.Length > 0)
                        {
                            rules.Add(slice);
                        }
                        ruleStart = i + 1;
                    }
                }
            }
            else if (ch == ';' && depth == 0)
            {
                var slice = cssText[ruleStart..(i + 1)].Trim();
                if (slice.StartsWith('@') && slice.Length > 1)
                {
                    rules.Add(slice);
                }
                ruleStart = i + 1;
            }
            i++;
        }
        var tail = cssText[ruleStart..].Trim();
        if (tail.Length > 0 && rules.Count == 0)
        {
            rules.Add(tail);
        }
        return rules;
    }

    private static (bool Capture, bool Once) ParseListenerOptions(JsRuntime rt, JsValue opt)
    {
        if (opt.IsBoolean)
        {
            return (opt.BooleanValue, false);
        }

        if (opt.AsObject is { } o)
        {
            var capture = o.GetProperty("capture", rt).ToBoolean();
            var once = o.GetProperty("once", rt).ToBoolean();
            return (capture, once);
        }

        return (false, false);
    }
}

public static class DomBindings
{
    private static readonly ConditionalWeakTable<JsRuntime, DomBindingContext> Contexts = new();

    public static void Detach(JsRuntime? runtime)
    {
        if (runtime is null)
        {
            return;
        }

        if (Contexts.TryGetValue(runtime, out var ctx))
        {
            ctx.Clear();
            Contexts.Remove(runtime);
        }
    }

    public static void Attach(JsRuntime runtime, DomDocument document, JsHostCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(document);
        callbacks ??= new JsHostCallbacks();

        runtime.Host = callbacks;
        var ctx = new DomBindingContext(runtime, document, callbacks);
        Contexts.AddOrUpdate(runtime, ctx);

        var win = runtime.GlobalObject;
        win.DefineValue("window", JsValue.FromObject(win), enumerable: false);
        win.DefineValue("self", JsValue.FromObject(win), enumerable: false);
        win.DefineValue("globalThis", JsValue.FromObject(win), enumerable: false);
        win.DefineValue("document", JsValue.FromObject(ctx.DocumentWrapper), enumerable: false);

        win.DefineAccessor("innerWidth", (_, _, _) => JsValue.FromNumber(callbacks.GetViewportSize?.Invoke().Width ?? 1280));
        win.DefineAccessor("innerHeight", (_, _, _) => JsValue.FromNumber(callbacks.GetViewportSize?.Invoke().Height ?? 720));
        win.DefineAccessor("outerWidth", (_, _, _) => JsValue.FromNumber(callbacks.GetViewportSize?.Invoke().Width ?? 1280));
        win.DefineAccessor("outerHeight", (_, _, _) => JsValue.FromNumber(callbacks.GetViewportSize?.Invoke().Height ?? 720));
        win.DefineValue("devicePixelRatio", JsValue.FromNumber(1), writable: false, enumerable: false);
        win.DefineValue("scrollX", JsValue.FromNumber(0), enumerable: false);
        win.DefineValue("scrollY", JsValue.FromNumber(0), enumerable: false);
        win.DefineValue("pageXOffset", JsValue.FromNumber(0), enumerable: false);
        win.DefineValue("pageYOffset", JsValue.FromNumber(0), enumerable: false);
        win.DefineMethod("scrollTo", (_, _, _) => JsValue.Undefined);
        win.DefineMethod("scrollBy", (_, _, _) => JsValue.Undefined);

        var screenObj = new JsObject(runtime.ObjectPrototype) { ClassName = "Screen" };
        screenObj.DefineAccessor("width", (_, _, _) => JsValue.FromNumber(callbacks.GetViewportSize?.Invoke().Width ?? 1280));
        screenObj.DefineAccessor("height", (_, _, _) => JsValue.FromNumber(callbacks.GetViewportSize?.Invoke().Height ?? 720));
        screenObj.DefineAccessor("availWidth", (_, _, _) => JsValue.FromNumber(callbacks.GetViewportSize?.Invoke().Width ?? 1280));
        screenObj.DefineAccessor("availHeight", (_, _, _) => JsValue.FromNumber(callbacks.GetViewportSize?.Invoke().Height ?? 720));
        screenObj.DefineValue("colorDepth", JsValue.FromNumber(24));
        screenObj.DefineValue("pixelDepth", JsValue.FromNumber(24));
        win.DefineValue("screen", JsValue.FromObject(screenObj), enumerable: false);

        var cssObj = new JsObject(runtime.ObjectPrototype) { ClassName = "CSS" };
        cssObj.DefineMethod("supports", (_, _, args) => JsValue.FromBoolean(args.Length > 0));
        cssObj.DefineMethod("escape", (rt, _, args) => args.Length > 0 ? JsValue.FromString(rt.ToJsString(args[0])) : JsValue.EmptyString);
        win.DefineValue("CSS", JsValue.FromObject(cssObj), enumerable: false);

        win.DefineMethod("matchMedia", (rt, _, args) =>
        {
            var query = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var (vw, _) = callbacks.GetViewportSize?.Invoke() ?? (1280, 720);
            var matches = false;
            var lower = query.ToLowerInvariant();
            if (lower.Contains("prefers-color-scheme: light")) matches = true;
            else if (lower.Contains("min-width"))
            {
                var m = System.Text.RegularExpressions.Regex.Match(lower, @"min-width\s*:\s*(\d+)px");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var px)) matches = vw >= px;
            }
            else if (lower.Contains("max-width"))
            {
                var m = System.Text.RegularExpressions.Regex.Match(lower, @"max-width\s*:\s*(\d+)px");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var px)) matches = vw <= px;
            }
            var mql = new JsObject(rt.ObjectPrototype) { ClassName = "MediaQueryList" };
            mql.DefineValue("matches", JsValue.FromBoolean(matches));
            mql.DefineValue("media", JsValue.FromString(query));
            mql.DefineValue("onchange", JsValue.Null);
            mql.DefineMethod("addListener", (_, _, _) => JsValue.Undefined);
            mql.DefineMethod("removeListener", (_, _, _) => JsValue.Undefined);
            mql.DefineMethod("addEventListener", (_, _, _) => JsValue.Undefined);
            mql.DefineMethod("removeEventListener", (_, _, _) => JsValue.Undefined);
            return JsValue.FromObject(mql);
        });

        win.DefineMethod("postMessage", (rt, _, args) =>
        {
            var data = args.Length > 0 ? args[0] : JsValue.Undefined;
            var evt = ctx.CreateEventObject("message", bubbles: false, cancelable: false, data);
            evt.DefineValue("data", data);
            rt.EnqueueMicrotask(() => ctx.DispatchEvent(win, JsValue.FromObject(win), evt));
            return JsValue.Undefined;
        });

        var domParserCtor = new JsNativeFunction("DOMParser", (rt, _, _) =>
        {
            var dp = new JsObject(rt.ObjectPrototype) { ClassName = "DOMParser" };
            dp.DefineMethod("parseFromString", (r, _, args) =>
            {
                var html = args.Length > 0 ? r.ToJsString(args[0]) : string.Empty;
                var parsed = HtmlParser.Parse(html, callbacks.GetUrl?.Invoke() ?? document.Url);
                return JsValue.FromObject(ctx.WrapNode(parsed));
            });
            return JsValue.FromObject(dp);
        }, runtime.FunctionPrototype);
        win.DefineValue("DOMParser", JsValue.FromNativeFunction(domParserCtor), enumerable: false);

        // Window event listener methods
        win.DefineMethod("addEventListener", (rt, _, args) =>
        {
            if (args.Length < 2) return JsValue.Undefined;
            var type = rt.ToJsString(args[0]);
            var capture = args.Length > 2 && (args[2].IsBoolean ? args[2].BooleanValue : args[2].AsObject?.GetProperty("capture", rt).ToBoolean() ?? false);
            var once = args.Length > 2 && (args[2].AsObject?.GetProperty("once", rt).ToBoolean() ?? false);
            ctx.AddEventListener(win, type, args[1], capture, once);
            return JsValue.Undefined;
        });

        win.DefineMethod("removeEventListener", (rt, _, args) =>
        {
            if (args.Length < 2) return JsValue.Undefined;
            var type = rt.ToJsString(args[0]);
            var capture = args.Length > 2 && (args[2].IsBoolean ? args[2].BooleanValue : args[2].AsObject?.GetProperty("capture", rt).ToBoolean() ?? false);
            ctx.RemoveEventListener(win, type, args[1], capture);
            return JsValue.Undefined;
        });

        win.DefineMethod("dispatchEvent", (_, _, args) =>
        {
            if (args.Length == 0 || args[0].AsObject is not { } evtObj) return JsValue.True;
            var prevented = ctx.DispatchEvent(win, JsValue.FromObject(win), evtObj);
            return JsValue.FromBoolean(!prevented);
        });

        win.DefineMethod("alert", (rt, _, args) =>
        {
            var msg = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            callbacks.OnAlert?.Invoke(msg);
            return JsValue.Undefined;
        });
        win.DefineMethod("confirm", (_, _, _) => JsValue.True);
        win.DefineMethod("prompt", (_, _, args) => args.Length > 1 ? args[1] : JsValue.EmptyString);

        win.DefineMethod("getComputedStyle", (_, _, args) =>
        {
            if (args.Length > 0 && args[0].AsObject?.NativeHost is DomElement el)
            {
                return JsValue.FromObject(new JsComputedStyleObject(el, callbacks, runtime.ObjectPrototype));
            }

            return JsValue.FromObject(new JsObject(runtime.ObjectPrototype));
        });

        // location
        var locationObj = CreateLocationObject(runtime, document, callbacks);
        win.DefineValue("location", JsValue.FromObject(locationObj), enumerable: false);
        ctx.DocumentWrapper.DefineValue("location", JsValue.FromObject(locationObj), enumerable: false);

        // navigator
        var navigatorObj = CreateNavigatorObject(runtime, callbacks);
        win.DefineValue("navigator", JsValue.FromObject(navigatorObj), enumerable: false);

        // history
        var historyObj = CreateHistoryObject(runtime, document, callbacks);
        win.DefineValue("history", JsValue.FromObject(historyObj), enumerable: false);

        // localStorage & sessionStorage (per-origin persistent via GetStorageBucket when provided)
        var origin = ExtractOrigin(callbacks.GetUrl?.Invoke() ?? document.Url);
        ctx.DocumentWrapper.DefineValue("defaultView", JsValue.FromObject(win), enumerable: false);
        win.DefineValue("top", JsValue.FromObject(win), enumerable: false);
        win.DefineValue("parent", JsValue.FromObject(win), enumerable: false);
        win.DefineValue("frames", JsValue.FromObject(win), enumerable: false);
        win.DefineValue("opener", JsValue.Null, enumerable: false);
        win.DefineValue("name", JsValue.EmptyString, writable: true, enumerable: false, configurable: true);
        win.DefineValue("origin", JsValue.FromString(origin), enumerable: false);
        win.DefineValue("isSecureContext", JsValue.FromBoolean(
            origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            origin.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase) ||
            origin.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)), enumerable: false);
        var localBucket = callbacks.GetStorageBucket?.Invoke(origin, false) ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var sessionBucket = callbacks.GetStorageBucket?.Invoke(origin, true) ?? new Dictionary<string, string>(StringComparer.Ordinal);
        win.DefineValue("localStorage", JsValue.FromObject(CreateStorageObject(runtime, localBucket)), enumerable: false);
        win.DefineValue("sessionStorage", JsValue.FromObject(CreateStorageObject(runtime, sessionBucket)), enumerable: false);

        // Observers: MutationObserver, ResizeObserver, IntersectionObserver
        RegisterObservers(runtime, ctx, callbacks, win);

        // Event & CustomEvent constructors
        var eventCtor = new JsNativeFunction("Event", (rt, _, args) =>
        {
            var type = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var bubbles = false;
            var cancelable = false;
            if (args.Length > 1 && args[1].AsObject is { } init)
            {
                bubbles = init.GetProperty("bubbles", rt).ToBoolean();
                cancelable = init.GetProperty("cancelable", rt).ToBoolean();
            }

            return JsValue.FromObject(ctx.CreateEventObject(type, bubbles, cancelable, JsValue.Null));
        }, runtime.FunctionPrototype);
        eventCtor.DefineValue("prototype", JsValue.FromObject(ctx.EventPrototype), writable: false, enumerable: false, configurable: false);
        win.DefineValue("Event", JsValue.FromNativeFunction(eventCtor), enumerable: false);

        var customEventCtor = new JsNativeFunction("CustomEvent", (rt, _, args) =>
        {
            var type = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var bubbles = false;
            var cancelable = false;
            var detail = JsValue.Null;
            if (args.Length > 1 && args[1].AsObject is { } init)
            {
                bubbles = init.GetProperty("bubbles", rt).ToBoolean();
                cancelable = init.GetProperty("cancelable", rt).ToBoolean();
                if (init.HasProperty("detail")) detail = init.GetProperty("detail", rt);
            }

            return JsValue.FromObject(ctx.CreateEventObject(type, bubbles, cancelable, detail));
        }, runtime.FunctionPrototype);
        customEventCtor.DefineValue("prototype", JsValue.FromObject(ctx.EventPrototype), writable: false, enumerable: false, configurable: false);
        win.DefineValue("CustomEvent", JsValue.FromNativeFunction(customEventCtor), enumerable: false);

        // Node/Element/Document/Window interface constructors
        JsNativeFunction MakeDomInterface(string name, JsObject proto)
        {
            var ctor = new JsNativeFunction(name, (_, self, _) => self, runtime.FunctionPrototype);
            ctor.DefineValue("prototype", JsValue.FromObject(proto), writable: false, enumerable: false, configurable: false);
            return ctor;
        }

        var nodeCtor = MakeDomInterface("Node", ctx.NodePrototype);
        nodeCtor.DefineValue("ELEMENT_NODE", JsValue.FromNumber(1), writable: false);
        nodeCtor.DefineValue("TEXT_NODE", JsValue.FromNumber(3), writable: false);
        nodeCtor.DefineValue("COMMENT_NODE", JsValue.FromNumber(8), writable: false);
        nodeCtor.DefineValue("DOCUMENT_NODE", JsValue.FromNumber(9), writable: false);
        nodeCtor.DefineValue("DOCUMENT_TYPE_NODE", JsValue.FromNumber(10), writable: false);
        nodeCtor.DefineValue("DOCUMENT_FRAGMENT_NODE", JsValue.FromNumber(11), writable: false);
        win.DefineValue("Node", JsValue.FromNativeFunction(nodeCtor), enumerable: false);

        var elementCtor = MakeDomInterface("HTMLElement", ctx.ElementPrototype);
        win.DefineValue("Element", JsValue.FromNativeFunction(elementCtor), enumerable: false);
        win.DefineValue("HTMLElement", JsValue.FromNativeFunction(elementCtor), enumerable: false);
        foreach (var iface in new[]
        {
            "HTMLScriptElement", "HTMLLinkElement", "HTMLStyleElement", "HTMLDivElement",
            "HTMLSpanElement", "HTMLAnchorElement", "HTMLButtonElement", "HTMLInputElement",
            "HTMLTextAreaElement", "HTMLSelectElement", "HTMLOptionElement", "HTMLFormElement",
            "HTMLImageElement", "HTMLIFrameElement", "HTMLCanvasElement", "HTMLVideoElement",
            "HTMLAudioElement", "HTMLMediaElement", "HTMLTableElement", "HTMLTableRowElement",
            "HTMLTableCellElement", "HTMLHeadElement", "HTMLBodyElement", "HTMLHtmlElement",
            "HTMLTemplateElement", "SVGElement",
        })
        {
            win.DefineValue(iface, JsValue.FromNativeFunction(MakeDomInterface(iface, ctx.ElementPrototype)), enumerable: false);
        }
        win.DefineValue("ShadowRoot", JsValue.FromNativeFunction(MakeDomInterface("ShadowRoot", ctx.NodePrototype)), enumerable: false);
        win.DefineValue("SVGElement", JsValue.FromNativeFunction(elementCtor), enumerable: false);

        var docCtor = MakeDomInterface("Document", ctx.DocumentPrototype);
        win.DefineValue("Document", JsValue.FromNativeFunction(docCtor), enumerable: false);
        var winCtor = MakeDomInterface("Window", runtime.ObjectPrototype);
        win.DefineValue("Window", JsValue.FromNativeFunction(winCtor), enumerable: false);
        var eventTargetCtor = MakeDomInterface("EventTarget", runtime.ObjectPrototype);
        win.DefineValue("EventTarget", JsValue.FromNativeFunction(eventTargetCtor), enumerable: false);
        win.DefineValue("DocumentFragment", JsValue.FromNativeFunction(MakeDomInterface("DocumentFragment", ctx.NodePrototype)), enumerable: false);
        win.DefineValue("Text", JsValue.FromNativeFunction(MakeDomInterface("Text", ctx.NodePrototype)), enumerable: false);
        win.DefineValue("Comment", JsValue.FromNativeFunction(MakeDomInterface("Comment", ctx.NodePrototype)), enumerable: false);

        var imageCtor = new JsNativeFunction("Image", (rt, _, args) =>
        {
            var img = document.CreateElement("img");
            if (args.Length > 0 && !args[0].IsUndefined) img.SetAttribute("width", args[0].ToInt32().ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (args.Length > 1 && !args[1].IsUndefined) img.SetAttribute("height", args[1].ToInt32().ToString(System.Globalization.CultureInfo.InvariantCulture));
            return JsValue.FromObject(ctx.WrapNode(img));
        }, runtime.FunctionPrototype);
        imageCtor.DefineValue("prototype", JsValue.FromObject(ctx.ElementPrototype), writable: false, enumerable: false, configurable: false);
        win.DefineValue("Image", JsValue.FromNativeFunction(imageCtor), enumerable: false);

        var audioCtor = new JsNativeFunction("Audio", (rt, _, args) =>
        {
            var audio = document.CreateElement("audio");
            if (args.Length > 0 && !args[0].IsUndefined) audio.SetAttribute("src", rt.ToJsString(args[0]));
            return JsValue.FromObject(ctx.WrapNode(audio));
        }, runtime.FunctionPrototype);
        audioCtor.DefineValue("prototype", JsValue.FromObject(ctx.ElementPrototype), writable: false, enumerable: false, configurable: false);
        win.DefineValue("Audio", JsValue.FromNativeFunction(audioCtor), enumerable: false);
        win.DefineValue("MouseEvent", JsValue.FromNativeFunction(eventCtor), enumerable: false);
        win.DefineValue("KeyboardEvent", JsValue.FromNativeFunction(eventCtor), enumerable: false);
        win.DefineValue("FocusEvent", JsValue.FromNativeFunction(eventCtor), enumerable: false);
        win.DefineValue("InputEvent", JsValue.FromNativeFunction(eventCtor), enumerable: false);
        win.DefineValue("UIEvent", JsValue.FromNativeFunction(eventCtor), enumerable: false);
        win.DefineValue("MessageEvent", JsValue.FromNativeFunction(eventCtor), enumerable: false);

        var cssStyleSheetCtor = new JsNativeFunction("CSSStyleSheet", (_, _, _) =>
            JsValue.FromObject(ctx.CreateConstructedStyleSheet()), runtime.FunctionPrototype);
        cssStyleSheetCtor.DefineValue("prototype", JsValue.FromObject(ctx.CssStyleSheetPrototype), writable: false, enumerable: false, configurable: false);
        ctx.CssStyleSheetPrototype.DefineValue("constructor", JsValue.FromNativeFunction(cssStyleSheetCtor), writable: true, enumerable: false, configurable: true);
        win.DefineValue("CSSStyleSheet", JsValue.FromNativeFunction(cssStyleSheetCtor), enumerable: false);

        var cssRuleObj = new JsObject(runtime.ObjectPrototype) { ClassName = "CSSRule" };
        cssRuleObj.DefineValue("STYLE_RULE", JsValue.FromNumber(1), writable: false);
        cssRuleObj.DefineValue("MEDIA_RULE", JsValue.FromNumber(4), writable: false);
        cssRuleObj.DefineValue("KEYFRAMES_RULE", JsValue.FromNumber(7), writable: false);
        cssRuleObj.DefineValue("KEYFRAME_RULE", JsValue.FromNumber(8), writable: false);
        win.DefineValue("CSSRule", JsValue.FromObject(cssRuleObj), enumerable: false);

        // Path2D & Canvas 2D Contexts
        var path2dProto = new JsObject(runtime.ObjectPrototype) { ClassName = "Path2D" };
        foreach (var m in new[] { "addPath", "closePath", "moveTo", "lineTo", "bezierCurveTo", "quadraticCurveTo", "arc", "arcTo", "ellipse", "rect", "roundRect" })
        {
            path2dProto.DefineMethod(m, (_, _, _) => JsValue.Undefined);
        }
        var path2dCtor = new JsNativeFunction("Path2D", (rt, _, _) => JsValue.FromObject(new JsObject(path2dProto) { ClassName = "Path2D" }), runtime.FunctionPrototype);
        path2dCtor.DefineValue("prototype", JsValue.FromObject(path2dProto), writable: false, enumerable: false, configurable: false);
        path2dProto.DefineValue("constructor", JsValue.FromNativeFunction(path2dCtor), writable: true, enumerable: false, configurable: true);
        win.DefineValue("Path2D", JsValue.FromNativeFunction(path2dCtor), enumerable: false);

        JsObject BuildCanvas2dProto(string className)
        {
            var proto = new JsObject(runtime.ObjectPrototype) { ClassName = className };
            foreach (var m in new[]
            {
                "beginPath", "closePath", "moveTo", "lineTo", "bezierCurveTo", "quadraticCurveTo",
                "arc", "arcTo", "ellipse", "rect", "roundRect", "fillRect", "strokeRect", "clearRect",
                "fill", "stroke", "clip", "save", "restore", "scale", "rotate", "translate",
                "transform", "setTransform", "resetTransform", "fillText", "strokeText", "drawImage",
                "putImageData", "setLineDash",
            })
            {
                proto.DefineMethod(m, (_, _, _) => JsValue.Undefined);
            }
            proto.DefineMethod("getLineDash", (rt, _, _) => JsValue.FromArray(new JsArray(rt.ArrayPrototype)));
            proto.DefineMethod("measureText", (rt, _, args) =>
            {
                var txt = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
                var res = new JsObject(rt.ObjectPrototype);
                res.DefineValue("width", JsValue.FromNumber(txt.Length * 8));
                return JsValue.FromObject(res);
            });
            JsValue MakeImageData(JsRuntime rt, JsValue[] args)
            {
                var w = args.Length > 0 ? Math.Max(0, args[0].ToInt32()) : 0;
                var h = args.Length > 1 ? Math.Max(0, args[1].ToInt32()) : 0;
                var img = new JsObject(rt.ObjectPrototype);
                img.DefineValue("width", JsValue.FromNumber(w));
                img.DefineValue("height", JsValue.FromNumber(h));
                var buf = new JsArrayBuffer(w * h * 4, rt.ObjectPrototype);
                var data = new JsTypedArray(JsTypedArrayKind.Uint8Clamped, buf, 0, w * h * 4, rt.ObjectPrototype);
                img.DefineValue("data", JsValue.FromObject(data));
                return JsValue.FromObject(img);
            }
            proto.DefineMethod("getImageData", (rt, _, args) => MakeImageData(rt, args.Length >= 4 ? [args[2], args[3]] : args));
            proto.DefineMethod("createImageData", (rt, _, args) => MakeImageData(rt, args));
            JsValue MakeGrad(JsRuntime rt)
            {
                var g = new JsObject(rt.ObjectPrototype);
                g.DefineMethod("addColorStop", (_, _, _) => JsValue.Undefined);
                return JsValue.FromObject(g);
            }
            proto.DefineMethod("createLinearGradient", (rt, _, _) => MakeGrad(rt));
            proto.DefineMethod("createRadialGradient", (rt, _, _) => MakeGrad(rt));
            return proto;
        }

        var c2dProto = BuildCanvas2dProto("CanvasRenderingContext2D");
        var c2dCtor = new JsNativeFunction("CanvasRenderingContext2D", (_, _, _) => JsValue.FromObject(new JsObject(c2dProto) { ClassName = "CanvasRenderingContext2D" }), runtime.FunctionPrototype);
        c2dCtor.DefineValue("prototype", JsValue.FromObject(c2dProto), writable: false, enumerable: false, configurable: false);
        c2dProto.DefineValue("constructor", JsValue.FromNativeFunction(c2dCtor), writable: true, enumerable: false, configurable: true);
        win.DefineValue("CanvasRenderingContext2D", JsValue.FromNativeFunction(c2dCtor), enumerable: false);

        var oc2dProto = BuildCanvas2dProto("OffscreenCanvasRenderingContext2D");
        var oc2dCtor = new JsNativeFunction("OffscreenCanvasRenderingContext2D", (_, _, _) => JsValue.FromObject(new JsObject(oc2dProto) { ClassName = "OffscreenCanvasRenderingContext2D" }), runtime.FunctionPrototype);
        oc2dCtor.DefineValue("prototype", JsValue.FromObject(oc2dProto), writable: false, enumerable: false, configurable: false);
        oc2dProto.DefineValue("constructor", JsValue.FromNativeFunction(oc2dCtor), writable: true, enumerable: false, configurable: true);
        win.DefineValue("OffscreenCanvasRenderingContext2D", JsValue.FromNativeFunction(oc2dCtor), enumerable: false);

        // fetch()
        win.DefineMethod("fetch", (rt, _, args) => ExecuteFetch(rt, callbacks, args));
    }

    public static bool DispatchDomEvent(
        JsRuntime runtime,
        DomNode target,
        string eventType,
        bool bubbles = true,
        bool cancelable = true)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(target);

        if (!Contexts.TryGetValue(runtime, out var ctx))
        {
            return false;
        }

        var targetWrapper = JsValue.FromObject(ctx.WrapNode(target));
        var evt = ctx.CreateEventObject(eventType, bubbles, cancelable, JsValue.Null);
        return ctx.DispatchEvent(target, targetWrapper, evt);
    }

    private static JsObject CreateLocationObject(JsRuntime rt, DomDocument document, JsHostCallbacks callbacks)
    {
        var loc = new JsObject(rt.ObjectPrototype) { ClassName = "Location" };

        Uri? CurrentUri()
        {
            var raw = callbacks.GetUrl?.Invoke() ?? document.Url;
            return Uri.TryCreate(raw, UriKind.Absolute, out var u) ? u : null;
        }

        loc.DefineAccessor("href",
            (_, _, _) => JsValue.FromString(callbacks.GetUrl?.Invoke() ?? document.Url),
            (r, _, args) =>
            {
                if (args.Length > 0) callbacks.OnNavigate?.Invoke(r.ToJsString(args[0]));
                return JsValue.Undefined;
            });

        loc.DefineAccessor("protocol", (_, _, _) => JsValue.FromString(CurrentUri() is { } u ? u.Scheme + ":" : "about:"));
        loc.DefineAccessor("hostname", (_, _, _) => JsValue.FromString(CurrentUri()?.Host ?? string.Empty));
        loc.DefineAccessor("port", (_, _, _) => JsValue.FromString(CurrentUri() is { } u && !u.IsDefaultPort ? u.Port.ToString(CultureInfo.InvariantCulture) : string.Empty));
        loc.DefineAccessor("host", (_, _, _) => JsValue.FromString(CurrentUri() is { } u ? (u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}") : string.Empty));
        loc.DefineAccessor("pathname", (_, _, _) => JsValue.FromString(CurrentUri()?.AbsolutePath ?? string.Empty));
        loc.DefineAccessor("search", (_, _, _) => JsValue.FromString(CurrentUri()?.Query ?? string.Empty));
        loc.DefineAccessor("hash", (_, _, _) => JsValue.FromString(CurrentUri()?.Fragment ?? string.Empty));
        loc.DefineAccessor("origin", (_, _, _) => JsValue.FromString(CurrentUri() is { } u ? $"{u.Scheme}://{(u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}")}" : "null"));

        loc.DefineMethod("assign", (r, _, args) => { if (args.Length > 0) callbacks.OnNavigate?.Invoke(r.ToJsString(args[0])); return JsValue.Undefined; });
        loc.DefineMethod("replace", (r, _, args) => { if (args.Length > 0) callbacks.OnNavigate?.Invoke(r.ToJsString(args[0])); return JsValue.Undefined; });
        loc.DefineMethod("reload", (_, _, _) => { callbacks.OnReload?.Invoke(); return JsValue.Undefined; });
        loc.DefineMethod("toString", (_, _, _) => JsValue.FromString(callbacks.GetUrl?.Invoke() ?? document.Url));
        return loc;
    }

    private static JsObject CreateNavigatorObject(JsRuntime rt, JsHostCallbacks callbacks)
    {
        var nav = new JsObject(rt.ObjectPrototype) { ClassName = "Navigator" };
        nav.DefineAccessor("userAgent", (_, _, _) => JsValue.FromString(callbacks.GetUserAgent?.Invoke() ?? "DotBrowser/1.0"));
        nav.DefineValue("language", JsValue.FromString("en-US"));
        nav.DefineValue("languages", JsValue.FromArray(new JsArray([JsValue.FromString("en-US"), JsValue.FromString("en")], rt.ArrayPrototype)));
        nav.DefineValue("platform", JsValue.FromString(OperatingSystem.IsMacOS() ? "MacIntel" : OperatingSystem.IsWindows() ? "Win32" : "Linux x86_64"));
        nav.DefineValue("cookieEnabled", JsValue.True);
        nav.DefineValue("onLine", JsValue.True);
        nav.DefineValue("hardwareConcurrency", JsValue.FromNumber(4));
        nav.DefineValue("vendor", JsValue.FromString("DotBrowser"));
        nav.DefineMethod("sendBeacon", (rt, _, args) =>
        {
            if (args.Length == 0 || callbacks.FetchSync is null) return JsValue.False;
            try
            {
                var url = rt.ToJsString(args[0]);
                var body = args.Length > 1 && !args[1].IsNullOrUndefined ? rt.ToJsString(args[1]) : null;
                callbacks.FetchSync(url, "POST", null, body);
            }
            catch
            {
                // best-effort beacon
            }
            return JsValue.True;
        });
        var clipboard = new JsObject(rt.ObjectPrototype);
        clipboard.DefineMethod("writeText", (r, _, _) => { var p = r.CreatePromise(out var res, out _); res(JsValue.Undefined); return p; });
        clipboard.DefineMethod("readText", (r, _, _) => { var p = r.CreatePromise(out var res, out _); res(JsValue.EmptyString); return p; });
        nav.DefineValue("clipboard", JsValue.FromObject(clipboard));
        return nav;
    }

    private static JsObject CreateHistoryObject(JsRuntime rt, DomDocument document, JsHostCallbacks callbacks)
    {
        var hist = new JsObject(rt.ObjectPrototype) { ClassName = "History" };
        var state = JsValue.Null;
        var length = 1;

        hist.DefineAccessor("length", (_, _, _) => JsValue.FromNumber(length));
        hist.DefineAccessor("state", (_, _, _) => state);
        hist.DefineMethod("back", (_, _, _) => { callbacks.OnHistoryGo?.Invoke(-1); return JsValue.Undefined; });
        hist.DefineMethod("forward", (_, _, _) => { callbacks.OnHistoryGo?.Invoke(1); return JsValue.Undefined; });
        hist.DefineMethod("go", (_, _, args) =>
        {
            var delta = args.Length > 0 ? args[0].ToInt32() : 0;
            if (delta == 0) callbacks.OnReload?.Invoke();
            else callbacks.OnHistoryGo?.Invoke(delta);
            return JsValue.Undefined;
        });

        hist.DefineMethod("pushState", (r, _, args) =>
        {
            state = args.Length > 0 ? args[0] : JsValue.Null;
            length++;
            if (args.Length > 2 && !args[2].IsNullOrUndefined)
            {
                document.Url = r.ToJsString(args[2]);
            }

            return JsValue.Undefined;
        });

        hist.DefineMethod("replaceState", (r, _, args) =>
        {
            state = args.Length > 0 ? args[0] : JsValue.Null;
            if (args.Length > 2 && !args[2].IsNullOrUndefined)
            {
                document.Url = r.ToJsString(args[2]);
            }

            return JsValue.Undefined;
        });

        return hist;
    }

    private static string ExtractOrigin(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            return uri.IsDefaultPort ? $"{uri.Scheme}://{uri.Host}" : $"{uri.Scheme}://{uri.Host}:{uri.Port}";
        }

        return "null";
    }

    private static void RegisterObservers(JsRuntime runtime, DomBindingContext ctx, JsHostCallbacks callbacks, JsObject win)
    {
        // MutationObserver
        var moProto = new JsObject(runtime.ObjectPrototype) { ClassName = "MutationObserver" };
        moProto.DefineMethod("observe", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsMutationObserverHost host ||
                args.Length == 0 || args[0].AsObject?.NativeHost is not DomNode target)
            {
                return JsValue.Undefined;
            }

            var childList = false;
            var attributes = false;
            var characterData = false;
            var subtree = false;
            var attrOld = false;
            var charOld = false;

            if (args.Length > 1 && args[1].AsObject is { } opts)
            {
                childList = opts.GetProperty("childList", rt).ToBoolean();
                attributes = opts.GetProperty("attributes", rt).ToBoolean();
                characterData = opts.GetProperty("characterData", rt).ToBoolean();
                subtree = opts.GetProperty("subtree", rt).ToBoolean();
                attrOld = opts.GetProperty("attributeOldValue", rt).ToBoolean();
                charOld = opts.GetProperty("characterDataOldValue", rt).ToBoolean();
                if (attrOld) attributes = true;
                if (charOld) characterData = true;
            }

            host.Registrations.RemoveAll(r => ReferenceEquals(r.Target, target));
            host.Registrations.Add(new JsMutationRegistration
            {
                Target = target,
                ChildList = childList,
                Attributes = attributes,
                CharacterData = characterData,
                Subtree = subtree,
                AttributeOldValue = attrOld,
                CharacterDataOldValue = charOld,
            });
            ctx.RegisterMutationObserver(host);
            return JsValue.Undefined;
        });
        moProto.DefineMethod("disconnect", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsMutationObserverHost host)
            {
                ctx.UnregisterMutationObserver(host);
            }

            return JsValue.Undefined;
        });
        moProto.DefineMethod("takeRecords", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsMutationObserverHost host)
            {
                var batch = host.Queue.ToArray();
                host.Queue.Clear();
                return ctx.BuildMutationRecordsArray(batch);
            }

            return JsValue.FromArray(new JsArray(runtime.ArrayPrototype));
        });

        var moCtor = new JsNativeFunction("MutationObserver", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable)
                throw rt.CreateJsException("TypeError", "MutationObserver callback must be a function");
            var obj = self.AsObject ?? new JsObject(moProto);
            obj.Prototype = moProto;
            obj.ClassName = "MutationObserver";
            var host = new JsMutationObserverHost(args[0]) { ObserverObject = obj };
            obj.NativeHost = host;
            return JsValue.FromObject(obj);
        }, runtime.FunctionPrototype);
        moCtor.DefineValue("prototype", JsValue.FromObject(moProto), writable: false, enumerable: false, configurable: false);
        win.DefineValue("MutationObserver", JsValue.FromNativeFunction(moCtor), enumerable: false);

        // ResizeObserver
        var roProto = new JsObject(runtime.ObjectPrototype) { ClassName = "ResizeObserver" };
        roProto.DefineMethod("observe", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not ValueTuple<JsValue, HashSet<DomElement>> state ||
                args.Length == 0 || args[0].AsObject?.NativeHost is not DomElement el)
            {
                return JsValue.Undefined;
            }

            state.Item2.Add(el);
            var targetWrapper = args[0];
            rt.EnqueueMicrotask(() =>
            {
                if (!state.Item2.Contains(el)) return;
                var entry = new JsObject(rt.ObjectPrototype) { ClassName = "ResizeObserverEntry" };
                entry.DefineValue("target", targetWrapper);
                entry.DefineValue("contentRect", JsValue.FromObject(ctx.BuildDomRect(el)));
                var entries = new JsArray([JsValue.FromObject(entry)], rt.ArrayPrototype);
                rt.Call(state.Item1, self, JsValue.FromArray(entries), self);
            });
            return JsValue.Undefined;
        });
        roProto.DefineMethod("unobserve", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is ValueTuple<JsValue, HashSet<DomElement>> state &&
                args.Length > 0 && args[0].AsObject?.NativeHost is DomElement el)
            {
                state.Item2.Remove(el);
            }

            return JsValue.Undefined;
        });
        roProto.DefineMethod("disconnect", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is ValueTuple<JsValue, HashSet<DomElement>> state)
            {
                state.Item2.Clear();
            }

            return JsValue.Undefined;
        });

        var roCtor = new JsNativeFunction("ResizeObserver", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable)
                throw rt.CreateJsException("TypeError", "ResizeObserver callback must be a function");
            var obj = self.AsObject ?? new JsObject(roProto);
            obj.Prototype = roProto;
            obj.ClassName = "ResizeObserver";
            obj.NativeHost = (args[0], new HashSet<DomElement>(ReferenceEqualityComparer.Instance));
            return JsValue.FromObject(obj);
        }, runtime.FunctionPrototype);
        roCtor.DefineValue("prototype", JsValue.FromObject(roProto), writable: false, enumerable: false, configurable: false);
        win.DefineValue("ResizeObserver", JsValue.FromNativeFunction(roCtor), enumerable: false);

        // IntersectionObserver
        var ioProto = new JsObject(runtime.ObjectPrototype) { ClassName = "IntersectionObserver" };
        ioProto.DefineMethod("observe", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not ValueTuple<JsValue, HashSet<DomElement>> state ||
                args.Length == 0 || args[0].AsObject?.NativeHost is not DomElement el)
            {
                return JsValue.Undefined;
            }

            state.Item2.Add(el);
            var targetWrapper = args[0];
            rt.EnqueueMicrotask(() =>
            {
                if (!state.Item2.Contains(el)) return;
                double x = 0, y = 0, w = 0, h = 0;
                if (callbacks.GetBoundingClientRect is not null)
                {
                    (x, y, w, h) = callbacks.GetBoundingClientRect(el);
                }

                var (vw, vh) = callbacks.GetViewportSize?.Invoke() ?? (1280, 720);
                var ix0 = Math.Max(0, x);
                var iy0 = Math.Max(0, y);
                var ix1 = Math.Min(vw, x + w);
                var iy1 = Math.Min(vh, y + h);
                var iw = Math.Max(0, ix1 - ix0);
                var ih = Math.Max(0, iy1 - iy0);
                var area = w * h;
                var interArea = iw * ih;
                var isIntersecting = (x < vw && x + w > 0 && y < vh && y + h > 0) || (w == 0 && h == 0 && x >= 0 && x <= vw && y >= 0 && y <= vh);
                var ratio = area > 0 ? Math.Clamp(interArea / area, 0, 1) : (isIntersecting ? 1.0 : 0.0);

                var interRect = new JsObject(rt.ObjectPrototype) { ClassName = "DOMRect" };
                interRect.DefineValue("x", JsValue.FromNumber(ix0));
                interRect.DefineValue("y", JsValue.FromNumber(iy0));
                interRect.DefineValue("width", JsValue.FromNumber(iw));
                interRect.DefineValue("height", JsValue.FromNumber(ih));
                interRect.DefineValue("left", JsValue.FromNumber(ix0));
                interRect.DefineValue("top", JsValue.FromNumber(iy0));
                interRect.DefineValue("right", JsValue.FromNumber(ix0 + iw));
                interRect.DefineValue("bottom", JsValue.FromNumber(iy0 + ih));

                var rootBounds = new JsObject(rt.ObjectPrototype) { ClassName = "DOMRect" };
                rootBounds.DefineValue("x", JsValue.Zero);
                rootBounds.DefineValue("y", JsValue.Zero);
                rootBounds.DefineValue("width", JsValue.FromNumber(vw));
                rootBounds.DefineValue("height", JsValue.FromNumber(vh));
                rootBounds.DefineValue("left", JsValue.Zero);
                rootBounds.DefineValue("top", JsValue.Zero);
                rootBounds.DefineValue("right", JsValue.FromNumber(vw));
                rootBounds.DefineValue("bottom", JsValue.FromNumber(vh));

                var entry = new JsObject(rt.ObjectPrototype) { ClassName = "IntersectionObserverEntry" };
                entry.DefineValue("target", targetWrapper);
                entry.DefineValue("isIntersecting", JsValue.FromBoolean(isIntersecting));
                entry.DefineValue("intersectionRatio", JsValue.FromNumber(ratio));
                entry.DefineValue("boundingClientRect", JsValue.FromObject(ctx.BuildDomRect(el)));
                entry.DefineValue("intersectionRect", JsValue.FromObject(interRect));
                entry.DefineValue("rootBounds", JsValue.FromObject(rootBounds));

                var entries = new JsArray([JsValue.FromObject(entry)], rt.ArrayPrototype);
                rt.Call(state.Item1, self, JsValue.FromArray(entries), self);
            });
            return JsValue.Undefined;
        });
        ioProto.DefineMethod("unobserve", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is ValueTuple<JsValue, HashSet<DomElement>> state &&
                args.Length > 0 && args[0].AsObject?.NativeHost is DomElement el)
            {
                state.Item2.Remove(el);
            }

            return JsValue.Undefined;
        });
        ioProto.DefineMethod("disconnect", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is ValueTuple<JsValue, HashSet<DomElement>> state)
            {
                state.Item2.Clear();
            }

            return JsValue.Undefined;
        });
        ioProto.DefineMethod("takeRecords", (_, _, _) => JsValue.FromArray(new JsArray(runtime.ArrayPrototype)));

        var ioCtor = new JsNativeFunction("IntersectionObserver", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable)
                throw rt.CreateJsException("TypeError", "IntersectionObserver callback must be a function");
            var obj = self.AsObject ?? new JsObject(ioProto);
            obj.Prototype = ioProto;
            obj.ClassName = "IntersectionObserver";
            obj.NativeHost = (args[0], new HashSet<DomElement>(ReferenceEqualityComparer.Instance));
            return JsValue.FromObject(obj);
        }, runtime.FunctionPrototype);
        ioCtor.DefineValue("prototype", JsValue.FromObject(ioProto), writable: false, enumerable: false, configurable: false);
        win.DefineValue("IntersectionObserver", JsValue.FromNativeFunction(ioCtor), enumerable: false);
    }

    private static JsObject CreateStorageObject(JsRuntime rt, Dictionary<string, string> store)
    {
        var storage = new JsObject(rt.ObjectPrototype) { ClassName = "Storage" };

        storage.DefineAccessor("length", (_, _, _) => JsValue.FromNumber(store.Count));

        storage.DefineMethod("getItem", (r, _, args) =>
        {
            if (args.Length == 0) return JsValue.Null;
            return store.TryGetValue(r.ToJsString(args[0]), out var val) ? JsValue.FromString(val) : JsValue.Null;
        });

        storage.DefineMethod("setItem", (r, _, args) =>
        {
            if (args.Length < 2) return JsValue.Undefined;
            store[r.ToJsString(args[0])] = r.ToJsString(args[1]);
            return JsValue.Undefined;
        });

        storage.DefineMethod("removeItem", (r, _, args) =>
        {
            if (args.Length == 0) return JsValue.Undefined;
            store.Remove(r.ToJsString(args[0]));
            return JsValue.Undefined;
        });

        storage.DefineMethod("clear", (_, _, _) =>
        {
            store.Clear();
            return JsValue.Undefined;
        });

        storage.DefineMethod("key", (_, _, args) =>
        {
            var idx = args.Length > 0 ? args[0].ToInt32() : -1;
            if (idx < 0 || idx >= store.Count) return JsValue.Null;
            var i = 0;
            foreach (var k in store.Keys)
            {
                if (i++ == idx) return JsValue.FromString(k);
            }

            return JsValue.Null;
        });

        return storage;
    }

    private static JsValue ExecuteFetch(JsRuntime rt, JsHostCallbacks callbacks, JsValue[] args)
    {
        if (args.Length == 0)
        {
            return rt.CreateRejectedPromise(rt.CreateError("TypeError", "fetch requires a URL"));
        }

        if (callbacks.FetchAsync is null && callbacks.FetchSync is null)
        {
            return rt.CreateRejectedPromise(rt.CreateError("TypeError", "fetch is not configured on this runtime"));
        }

        var url = rt.ToJsString(args[0]);
        var method = "GET";
        Dictionary<string, string>? headers = null;
        string? body = null;
        JsAbortSignalState? signalState = null;

        if (args.Length > 1 && args[1].AsObject is { } init)
        {
            var signalVal = init.GetProperty("signal", rt);
            if (signalVal.AsObject?.NativeHost is JsAbortSignalState sig)
            {
                signalState = sig;
                if (sig.Aborted)
                {
                    return rt.CreateRejectedPromise(sig.Reason.IsUndefined ? rt.CreateError("AbortError", "The operation was aborted.") : sig.Reason);
                }
            }

            var m = init.GetProperty("method", rt);
            if (!m.IsNullOrUndefined) method = rt.ToJsString(m).ToUpperInvariant();

            var h = init.GetProperty("headers", rt);
            if (h.AsObject?.NativeHost is JsHeadersStorage hs)
            {
                headers = new Dictionary<string, string>(hs.Entries, StringComparer.OrdinalIgnoreCase);
            }
            else if (h.AsObject is { } hObj)
            {
                headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var k in hObj.OwnEnumerableKeys())
                {
                    headers[k] = rt.ToJsString(hObj.GetProperty(k, rt));
                }
            }

            var b = init.GetProperty("body", rt);
            if (!b.IsNullOrUndefined)
            {
                if (b.AsObject?.NativeHost is JsFormDataStorage fd)
                {
                    body = string.Join("&", fd.Entries.Select(e => $"{Uri.EscapeDataString(e.Name)}={Uri.EscapeDataString(rt.ToJsString(e.Value))}"));
                    headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (!headers.ContainsKey("Content-Type"))
                    {
                        headers["Content-Type"] = "application/x-www-form-urlencoded";
                    }
                }
                else
                {
                    body = rt.ToJsString(b);
                }
            }
        }

        if (callbacks.FetchAsync is { } fetchAsync)
        {
            var promise = rt.CreatePromise(out var resolve, out var reject);
            Task<JsFetchResponse> task;
            try
            {
                task = fetchAsync(url, method, headers, body);
            }
            catch (Exception ex)
            {
                reject(rt.CreateError("TypeError", ex.Message));
                return promise;
            }
            rt.EnqueueAsyncFetch(
                task,
                resp =>
                {
                    if (signalState is { Aborted: true })
                    {
                        reject(signalState.Reason.IsUndefined ? rt.CreateError("AbortError", "The operation was aborted.") : signalState.Reason);
                        return;
                    }
                    resolve(BuildFetchResponseObject(rt, resp));
                },
                ex => reject(rt.CreateError("TypeError", ex.Message)));
            return promise;
        }

        try
        {
            var resp = callbacks.FetchSync!(url, method, headers, body);
            return rt.CreateResolvedPromise(BuildFetchResponseObject(rt, resp));
        }
        catch (Exception ex)
        {
            return rt.CreateRejectedPromise(rt.CreateError("TypeError", ex.Message));
        }
    }

    private static JsValue BuildFetchResponseObject(JsRuntime rt, JsFetchResponse resp)
    {
        var headersStorage = new JsHeadersStorage();
        foreach (var (k, v) in resp.Headers) headersStorage.Entries[k.ToLowerInvariant()] = v;
        var headersObj = new JsObject(rt.HeadersPrototype)
        {
            ClassName = "Headers",
            NativeHost = headersStorage,
        };

        var respObj = new JsObject(rt.ObjectPrototype) { ClassName = "Response" };
        respObj.DefineValue("ok", JsValue.FromBoolean(resp.Ok));
        respObj.DefineValue("status", JsValue.FromNumber(resp.Status));
        respObj.DefineValue("statusText", JsValue.FromString(resp.StatusText));
        respObj.DefineValue("url", JsValue.FromString(resp.Url));
        respObj.DefineValue("headers", JsValue.FromObject(headersObj));
        respObj.DefineMethod("text", (r, _, _) => r.CreateResolvedPromise(JsValue.FromString(resp.Body)));
        respObj.DefineMethod("json", (r, _, _) =>
        {
            try
            {
                return r.CreateResolvedPromise(r.ParseJson(resp.Body));
            }
            catch (JsException ex)
            {
                return r.CreateRejectedPromise(ex.ThrownValue);
            }
        });

        return JsValue.FromObject(respObj);
    }
}
