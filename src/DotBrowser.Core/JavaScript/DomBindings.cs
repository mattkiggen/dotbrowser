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
            var map = ParseInlineStyles();
            return map.TryGetValue(rt.ToJsString(args[0]).Trim(), out var v) ? JsValue.FromString(v) : JsValue.EmptyString;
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
        var map = ParseInlineStyles();
        return map.TryGetValue(cssName, out var v) ? JsValue.FromString(v) : JsValue.EmptyString;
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

    private Dictionary<string, string> ParseInlineStyles()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = _element.GetAttribute("style");
        if (string.IsNullOrWhiteSpace(raw)) return map;

        foreach (var decl in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = decl.IndexOf(':');
            if (colon <= 0) continue;
            var name = decl[..colon].Trim();
            var val = decl[(colon + 1)..].Trim();
            if (name.Length > 0)
            {
                map[name] = val;
            }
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
    public JsObject DocumentWrapper { get; }
    public DomElement? ActiveElement { get; set; }

    private readonly Dictionary<DomNode, JsObject> _nodeWrappers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DomDocument, JsObject> _iframeWindows = new(ReferenceEqualityComparer.Instance);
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

        ConfigureEventPrototype();
        ConfigureNodePrototype();
        ConfigureElementPrototype();
        ConfigureDocumentPrototype();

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

    public void NotifyChildListMutation(DomNode target, IReadOnlyList<DomNode>? added = null, IReadOnlyList<DomNode>? removed = null)
    {
        Callbacks.OnDomMutated?.Invoke();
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

        if (node is DomElement el)
        {
            wrapper.DefineValue("style", JsValue.FromObject(new JsStyleObject(el, Runtime.ObjectPrototype, () => NotifyAttributeMutation(el, "style", null))));
            wrapper.DefineValue("dataset", JsValue.FromObject(new JsDatasetObject(el, Runtime.ObjectPrototype, () => NotifyAttributeMutation(el, "data-*", null))));
            wrapper.DefineValue("classList", JsValue.FromObject(CreateClassListObject(el)));
        }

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

        NodePrototype.DefineMethod("contains", (_, self, args) =>
            JsValue.FromBoolean(self.AsObject?.NativeHost is DomNode n && args.Length > 0 && args[0].AsObject?.NativeHost is DomNode other && n.Contains(other)));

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

        ElementPrototype.DefineAccessor("nextElementSibling", (_, self, _) =>
            self.AsObject?.NativeHost is DomElement el ? WrapNodeOrNull(el.NextElementSibling) : JsValue.Null);
        ElementPrototype.DefineAccessor("previousElementSibling", (_, self, _) =>
            self.AsObject?.NativeHost is DomElement el ? WrapNodeOrNull(el.PreviousElementSibling) : JsValue.Null);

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

        ElementPrototype.DefineMethod("toggleAttribute", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el || args.Length == 0) return JsValue.False;
            var name = rt.ToJsString(args[0]);
            var old = el.GetAttribute(name);
            var has = el.HasAttribute(name);
            var force = args.Length > 1 && !args[1].IsUndefined ? args[1].ToBoolean() : !has;
            if (force) el.SetAttribute(name, string.Empty);
            else el.RemoveAttribute(name);
            NotifyAttributeMutation(el, name, old);
            return JsValue.FromBoolean(force);
        });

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

        ElementPrototype.DefineMethod("getElementsByTagName", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el || args.Length == 0) return WrapNodeList([]);
            var tag = rt.ToJsString(args[0]).ToLowerInvariant();
            return WrapNodeList(el.DescendantElements().Where(d => tag == "*" || d.TagName == tag));
        });

        ElementPrototype.DefineMethod("getElementsByClassName", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el || args.Length == 0) return WrapNodeList([]);
            var classes = rt.ToJsString(args[0]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return WrapNodeList(el.DescendantElements().Where(d => classes.All(c => d.ClassList.Contains(c))));
        });

        ElementPrototype.DefineMethod("insertAdjacentHTML", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not DomElement el || args.Length < 2) return JsValue.Undefined;
            var pos = rt.ToJsString(args[0]).ToLowerInvariant();
            var html = rt.ToJsString(args[1]);
            var frag = HtmlParser.ParseFragment(html, el.OwnerDocument ?? Document);
            switch (pos)
            {
                case "beforebegin": el.ParentNode?.InsertBefore(frag, el); break;
                case "afterbegin": el.InsertBefore(frag, el.FirstChild); break;
                case "beforeend": el.AppendChild(frag); break;
                case "afterend": el.ParentNode?.InsertBefore(frag, el.NextSibling); break;
            }

            Callbacks.OnDomMutated?.Invoke();
            return JsValue.Undefined;
        });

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

        // Node/Element constants
        var nodeCtor = new JsObject(runtime.ObjectPrototype) { ClassName = "Node" };
        nodeCtor.DefineValue("ELEMENT_NODE", JsValue.FromNumber(1), writable: false);
        nodeCtor.DefineValue("TEXT_NODE", JsValue.FromNumber(3), writable: false);
        nodeCtor.DefineValue("COMMENT_NODE", JsValue.FromNumber(8), writable: false);
        nodeCtor.DefineValue("DOCUMENT_NODE", JsValue.FromNumber(9), writable: false);
        nodeCtor.DefineValue("DOCUMENT_TYPE_NODE", JsValue.FromNumber(10), writable: false);
        nodeCtor.DefineValue("DOCUMENT_FRAGMENT_NODE", JsValue.FromNumber(11), writable: false);
        nodeCtor.DefineValue("prototype", JsValue.FromObject(ctx.NodePrototype), writable: false);
        win.DefineValue("Node", JsValue.FromObject(nodeCtor), enumerable: false);

        var elementCtor = new JsObject(runtime.ObjectPrototype) { ClassName = "HTMLElement" };
        elementCtor.DefineValue("prototype", JsValue.FromObject(ctx.ElementPrototype), writable: false);
        win.DefineValue("Element", JsValue.FromObject(elementCtor), enumerable: false);
        win.DefineValue("HTMLElement", JsValue.FromObject(elementCtor), enumerable: false);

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
        nav.DefineValue("vendor", JsValue.FromString("DotBrowser"));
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

        if (callbacks.FetchSync is null)
        {
            return rt.CreateRejectedPromise(rt.CreateError("TypeError", "fetch is not configured on this runtime"));
        }

        var url = rt.ToJsString(args[0]);
        var method = "GET";
        Dictionary<string, string>? headers = null;
        string? body = null;

        if (args.Length > 1 && args[1].AsObject is { } init)
        {
            var signalVal = init.GetProperty("signal", rt);
            if (signalVal.AsObject?.NativeHost is JsAbortSignalState sig && sig.Aborted)
            {
                return rt.CreateRejectedPromise(sig.Reason.IsUndefined ? rt.CreateError("AbortError", "The operation was aborted.") : sig.Reason);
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

        try
        {
            var resp = callbacks.FetchSync(url, method, headers, body);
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

            return rt.CreateResolvedPromise(JsValue.FromObject(respObj));
        }
        catch (Exception ex)
        {
            return rt.CreateRejectedPromise(rt.CreateError("TypeError", ex.Message));
        }
    }
}
