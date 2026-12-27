using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using DotBrowser.Core.Dom;

namespace DotBrowser.Core.JavaScript;

public enum JsValueKind
{
    Undefined,
    Null,
    Boolean,
    Number,
    String,
    Object,
    Array,
    Function,
    NativeFunction,
    Symbol,
}

public sealed record JsConsoleEntry(string Level, string Text, DateTimeOffset Timestamp);

public sealed record JsFetchResponse(
    int Status,
    string StatusText,
    string Body,
    Dictionary<string, string> Headers,
    string Url)
{
    public bool Ok => Status >= 200 && Status < 300;
}

public sealed class JsHostCallbacks
{
    public Action<JsConsoleEntry>? OnConsole { get; set; }
    public Action<string>? OnNavigate { get; set; }
    public Action? OnReload { get; set; }
    public Action<int>? OnHistoryGo { get; set; }
    public Func<string, string, Dictionary<string, string>?, string?, JsFetchResponse>? FetchSync { get; set; }
    public Func<string, string, IReadOnlyDictionary<string, string>?, string?, Task<JsFetchResponse>>? FetchAsync { get; set; }
    public Func<object, (double X, double Y, double Width, double Height)>? GetBoundingClientRect { get; set; }
    public Func<(int Width, int Height)>? GetViewportSize { get; set; }
    public Func<string>? GetUrl { get; set; }
    public Func<string>? GetUserAgent { get; set; }
    public Func<string>? GetCookies { get; set; }
    public Action<string>? SetCookie { get; set; }
    public Action<string>? OnAlert { get; set; }
    public Action? OnDomMutated { get; set; }
    public Func<DomElement, string, string>? GetComputedStyleProperty { get; set; }
    public Func<string, bool, Dictionary<string, string>>? GetStorageBucket { get; set; }
    public Action<DomElement>? OnElementInserted { get; set; }
    public Func<DomElement?>? GetCurrentScript { get; set; }
}

public delegate JsValue JsNativeCallback(JsRuntime runtime, JsValue thisArg, JsValue[] args);

public sealed class JsException : Exception
{
    public JsValue ThrownValue { get; }

    public JsException(JsValue thrownValue)
        : base(FormatMessage(thrownValue))
    {
        ThrownValue = thrownValue;
    }

    public JsException(string message, JsValue thrownValue)
        : base(message)
    {
        ThrownValue = thrownValue;
    }

    private static string FormatMessage(JsValue value)
    {
        if (value.AsObject is { } obj)
        {
            var name = obj.GetProperty("name");
            var msg = obj.GetProperty("message");
            if (!name.IsUndefined && !msg.IsUndefined)
            {
                return $"{name.ToJsString()}: {msg.ToJsString()}";
            }

            if (!msg.IsUndefined)
            {
                return msg.ToJsString();
            }
        }

        return value.ToJsString();
    }
}

public sealed class JsPropertyDescriptor
{
    public JsValue Value { get; set; } = JsValue.Undefined;
    public JsValue? Getter { get; set; }
    public JsValue? Setter { get; set; }
    public bool Writable { get; set; } = true;
    public bool Enumerable { get; set; } = true;
    public bool Configurable { get; set; } = true;

    public bool IsAccessor => Getter.HasValue || Setter.HasValue;
}

internal sealed class JsVmCell
{
    public JsValue Value;
    public bool IsConst;
    public bool Initialized;

    public JsVmCell(JsValue value, bool isConst = false, bool initialized = true)
    {
        Value = value;
        IsConst = isConst;
        Initialized = initialized;
    }
}

public class JsObject
{
    private JsShape? _shape;
    private JsValue[]? _slots;
    private Dictionary<string, JsPropertyDescriptor>? _dict;
    private JsObject? _prototype;

    internal bool IsPrototypeObject { get; set; }

    public Dictionary<string, JsPropertyDescriptor> Properties => _dict ?? ConvertToDictionaryMode();

    public JsObject? Prototype
    {
        get => _prototype;
        set
        {
            if (!ReferenceEquals(_prototype, value))
            {
                _prototype = value;
                if (value is not null && !value.IsPrototypeObject)
                {
                    value.IsPrototypeObject = true;
                }

                JsShape.BumpProtoVersion();
            }
        }
    }

    public object? NativeHost { get; set; }
    public string? ClassName { get; set; }

    public JsObject(JsObject? prototype = null)
    {
        _prototype = prototype;
        if (prototype is not null && !prototype.IsPrototypeObject)
        {
            prototype.IsPrototypeObject = true;
        }

        if (GetType() == typeof(JsObject))
        {
            _shape = JsShape.Empty;
            _slots = [];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Dictionary<string, JsPropertyDescriptor> EnsureDict() =>
        _dict ??= new Dictionary<string, JsPropertyDescriptor>(StringComparer.Ordinal);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected bool HasOwnDictKey(string key) => _dict is not null && _dict.ContainsKey(key);

    internal int FastShapeId
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _shape is { } s ? s.ShapeId : 0;
    }

    internal JsShape? FastShape
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _shape;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetFastLayout(out string[] keys, out JsValue[] slots)
    {
        var shape = _shape;
        if (shape is not null)
        {
            keys = shape.RawKeys;
            slots = _slots!;
            return true;
        }

        keys = [];
        slots = [];
        return false;
    }

    internal Dictionary<string, JsPropertyDescriptor>? RawDictionary => _dict;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue FastGetSlot(int slot) => _slots![slot];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void FastSetSlot(int slot, JsValue value)
    {
        _slots![slot] = value;
        if (IsPrototypeObject)
        {
            JsShape.BumpProtoVersion();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryFastTransitionSet(JsShape targetShape, int slot, JsValue value)
    {
        var currentShape = _shape;
        if (currentShape is null ||
            slot >= JsShape.MaxFastProperties ||
            !ReferenceEquals(targetShape.Parent, currentShape) ||
            slot != currentShape.SlotCount)
        {
            return false;
        }

        var slots = _slots!;
        if ((uint)slot >= (uint)slots.Length)
        {
            var newCap = slots.Length == 0 ? 4 : Math.Min(JsShape.MaxFastProperties, slots.Length * 2);
            var grown = new JsValue[newCap];
            if (slot > 0)
            {
                Array.Copy(slots, grown, slot);
            }

            slots = grown;
            _slots = slots;
        }

        slots[slot] = value;
        _shape = targetShape;

        if (IsPrototypeObject)
        {
            JsShape.BumpProtoVersion();
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal virtual bool TryGetOwnDescriptor(string key, out JsPropertyDescriptor? desc)
    {
        var shape = _shape;
        if (shape is not null)
        {
            if (shape.TryGetSlot(key, out var slot))
            {
                desc = new JsPropertyDescriptor
                {
                    Value = _slots![slot],
                    Writable = true,
                    Enumerable = true,
                    Configurable = true,
                };
                return true;
            }

            desc = null;
            return false;
        }

        if (_dict is not null)
        {
            return _dict.TryGetValue(key, out desc);
        }

        desc = null;
        return false;
    }

    private Dictionary<string, JsPropertyDescriptor> ConvertToDictionaryMode()
    {
        if (_dict is not null)
        {
            return _dict;
        }

        var shape = _shape;
        var slots = _slots;
        var capacity = shape is not null ? shape.SlotCount : 0;
        var dict = new Dictionary<string, JsPropertyDescriptor>(capacity, StringComparer.Ordinal);
        if (shape is not null && slots is not null)
        {
            var keys = shape.RawKeys;
            for (var i = 0; i < keys.Length; i++)
            {
                dict[keys[i]] = new JsPropertyDescriptor
                {
                    Value = slots[i],
                    Writable = true,
                    Enumerable = true,
                    Configurable = true,
                };
            }
        }

        _dict = dict;
        _shape = null;
        _slots = null;

        if (IsPrototypeObject)
        {
            JsShape.BumpProtoVersion();
        }

        return dict;
    }

    public JsValue this[string key]
    {
        get => GetProperty(key);
        set => SetProperty(key, value);
    }

    public virtual JsValue GetProperty(string key, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        var current = this;
        var effectiveReceiver = receiver;
        while (current is not null)
        {
            var shape = current._shape;
            if (shape is not null)
            {
                if (shape.TryGetSlot(key, out var slot))
                {
                    return current._slots![slot];
                }
            }
            else if (current._dict is not null && current._dict.TryGetValue(key, out var desc))
            {
                if (desc.IsAccessor)
                {
                    if (desc.Getter is { IsCallable: true } getter && runtime is not null)
                    {
                        return runtime.Call(getter, effectiveReceiver ?? JsValue.FromObject(this));
                    }

                    return JsValue.Undefined;
                }

                return desc.Value;
            }
            else if (current is JsFunction jsFn && jsFn.TryGetVirtualOwnValue(key, out var fnVal))
            {
                return fnVal;
            }

            current = current._prototype;
        }

        return JsValue.Undefined;
    }

    public virtual void SetProperty(string key, JsValue value, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        var ownShape = _shape;
        if (ownShape is not null)
        {
            if (ownShape.TryGetSlot(key, out var slot))
            {
                _slots![slot] = value;
                if (IsPrototypeObject)
                {
                    JsShape.BumpProtoVersion();
                }

                return;
            }
        }
        else if (_dict is not null && _dict.TryGetValue(key, out var ownDesc))
        {
            if (ownDesc.IsAccessor)
            {
                if (ownDesc.Setter is { IsCallable: true } setter && runtime is not null)
                {
                    runtime.Call(setter, receiver ?? JsValue.FromObject(this), value);
                }

                return;
            }

            if (ownDesc.Writable)
            {
                ownDesc.Value = value;
                if (IsPrototypeObject)
                {
                    JsShape.BumpProtoVersion();
                }
            }

            return;
        }

        // Check prototype chain for setter accessor or non-writable data property
        var proto = _prototype;
        while (proto is not null)
        {
            var pShape = proto._shape;
            if (pShape is not null)
            {
                if (pShape.TryGetSlot(key, out _))
                {
                    break;
                }
            }
            else if (proto._dict is not null && proto._dict.TryGetValue(key, out var protoDesc))
            {
                if (protoDesc.IsAccessor)
                {
                    if (protoDesc.Setter is { IsCallable: true } setter && runtime is not null)
                    {
                        runtime.Call(setter, receiver ?? JsValue.FromObject(this), value);
                    }

                    return;
                }

                if (!protoDesc.Writable)
                {
                    return;
                }

                break;
            }
            else if (proto is JsFunction protoFn && protoFn.TryGetVirtualOwnWritable(key, out var protoWritable))
            {
                if (!protoWritable)
                {
                    return;
                }

                break;
            }

            proto = proto._prototype;
        }

        if (ownShape is not null)
        {
            if (ownShape.SlotCount >= JsShape.MaxFastProperties)
            {
                var dict = ConvertToDictionaryMode();
                dict[key] = new JsPropertyDescriptor
                {
                    Value = value,
                    Writable = true,
                    Enumerable = true,
                    Configurable = true,
                };
                if (IsPrototypeObject)
                {
                    JsShape.BumpProtoVersion();
                }

                return;
            }

            var nextShape = ownShape.GetOrAddTransition(key, out var newSlot);
            TryFastTransitionSet(nextShape, newSlot, value);
            return;
        }

        EnsureDict()[key] = new JsPropertyDescriptor
        {
            Value = value,
            Writable = true,
            Enumerable = true,
            Configurable = true,
        };

        if (IsPrototypeObject)
        {
            JsShape.BumpProtoVersion();
        }
    }

    public virtual bool HasOwnProperty(string key) =>
        _shape is { } shape ? shape.TryGetSlot(key, out _) : (_dict is not null && _dict.ContainsKey(key));

    public virtual bool HasProperty(string key)
    {
        var current = this;
        while (current is not null)
        {
            if (current.HasOwnProperty(key))
            {
                return true;
            }

            current = current._prototype;
        }

        return false;
    }

    public virtual bool DeleteProperty(string key)
    {
        var shape = _shape;
        if (shape is not null)
        {
            if (!shape.TryGetSlot(key, out _))
            {
                return true;
            }

            var dict = ConvertToDictionaryMode();
            return dict.Remove(key);
        }

        if (_dict is not null && _dict.TryGetValue(key, out var desc))
        {
            if (!desc.Configurable)
            {
                return false;
            }

            var removed = _dict.Remove(key);
            if (removed && IsPrototypeObject)
            {
                JsShape.BumpProtoVersion();
            }

            return removed;
        }

        return true;
    }

    public virtual void DefineProperty(string key, JsPropertyDescriptor descriptor)
    {
        if (!descriptor.IsAccessor && descriptor.Writable && descriptor.Enumerable && descriptor.Configurable)
        {
            var shape = _shape;
            if (shape is not null)
            {
                if (shape.TryGetSlot(key, out var slot))
                {
                    _slots![slot] = descriptor.Value;
                    if (IsPrototypeObject)
                    {
                        JsShape.BumpProtoVersion();
                    }

                    return;
                }

                if (shape.SlotCount < JsShape.MaxFastProperties)
                {
                    var nextShape = shape.GetOrAddTransition(key, out var newSlot);
                    TryFastTransitionSet(nextShape, newSlot, descriptor.Value);
                    return;
                }
            }
        }

        var dict = ConvertToDictionaryMode();
        dict[key] = descriptor;
        if (IsPrototypeObject)
        {
            JsShape.BumpProtoVersion();
        }
    }

    public void DefineValue(
        string key,
        JsValue value,
        bool writable = true,
        bool enumerable = true,
        bool configurable = true)
    {
        if (writable && enumerable && configurable)
        {
            var shape = _shape;
            if (shape is not null)
            {
                if (shape.TryGetSlot(key, out var slot))
                {
                    _slots![slot] = value;
                    if (IsPrototypeObject)
                    {
                        JsShape.BumpProtoVersion();
                    }

                    return;
                }

                if (shape.SlotCount < JsShape.MaxFastProperties)
                {
                    var nextShape = shape.GetOrAddTransition(key, out var newSlot);
                    TryFastTransitionSet(nextShape, newSlot, value);
                    return;
                }
            }
        }

        var dict = ConvertToDictionaryMode();
        dict[key] = new JsPropertyDescriptor
        {
            Value = value,
            Writable = writable,
            Enumerable = enumerable,
            Configurable = configurable,
        };

        if (IsPrototypeObject)
        {
            JsShape.BumpProtoVersion();
        }
    }

    public void DefineMethod(string key, JsNativeCallback callback, bool enumerable = false)
    {
        var fn = JsValue.FromNativeFunction(new JsNativeFunction(key, callback) { IsConstructor = false });
        if (enumerable)
        {
            DefineValue(key, fn, writable: true, enumerable: true, configurable: true);
            return;
        }

        var dict = ConvertToDictionaryMode();
        dict[key] = new JsPropertyDescriptor
        {
            Value = fn,
            Writable = true,
            Enumerable = false,
            Configurable = true,
        };

        if (IsPrototypeObject)
        {
            JsShape.BumpProtoVersion();
        }
    }

    public void DefineAccessor(
        string key,
        JsNativeCallback? getter,
        JsNativeCallback? setter = null,
        bool enumerable = true,
        bool configurable = true)
    {
        var dict = ConvertToDictionaryMode();
        dict[key] = new JsPropertyDescriptor
        {
            Getter = getter is not null ? JsValue.FromNativeFunction(new JsNativeFunction($"get {key}", getter) { IsConstructor = false }) : null,
            Setter = setter is not null ? JsValue.FromNativeFunction(new JsNativeFunction($"set {key}", setter) { IsConstructor = false }) : null,
            Enumerable = enumerable,
            Configurable = configurable,
        };

        if (IsPrototypeObject)
        {
            JsShape.BumpProtoVersion();
        }
    }

    public virtual IEnumerable<string> OwnEnumerableKeys()
    {
        var shape = _shape;
        if (shape is not null)
        {
            var keys = shape.RawKeys;
            for (var i = 0; i < keys.Length; i++)
            {
                var key = keys[i];
                if (!key.StartsWith('\0'))
                {
                    yield return key;
                }
            }

            yield break;
        }

        if (_dict is null)
        {
            yield break;
        }

        foreach (var kv in _dict)
        {
            if (kv.Value.Enumerable && !kv.Key.StartsWith('\0'))
            {
                yield return kv.Key;
            }
        }
    }

    public virtual IEnumerable<string> OwnAllKeys()
    {
        var shape = _shape;
        if (shape is not null)
        {
            var keys = shape.RawKeys;
            for (var i = 0; i < keys.Length; i++)
            {
                yield return keys[i];
            }

            yield break;
        }

        if (_dict is null)
        {
            yield break;
        }

        foreach (var key in _dict.Keys)
        {
            yield return key;
        }
    }

    public virtual IEnumerable<string> AllEnumerableKeys()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = this;
        while (current is not null)
        {
            foreach (var key in current.OwnEnumerableKeys())
            {
                if (seen.Add(key))
                {
                    yield return key;
                }
            }

            current = current._prototype;
        }
    }
}

public sealed class JsArray : JsObject
{
    public List<JsValue> Items { get; }
    private bool _lengthWritable = true;

    public int Length => Items.Count;

    public JsArray(JsObject? prototype = null)
        : base(prototype)
    {
        Items = [];
        ClassName = "Array";
    }

    public JsArray(IEnumerable<JsValue> items, JsObject? prototype = null)
        : base(prototype)
    {
        Items = new List<JsValue>(items);
        ClassName = "Array";
    }

    public JsArray(int capacity, JsObject? prototype = null)
        : base(prototype)
    {
        Items = new List<JsValue>(capacity);
        ClassName = "Array";
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParseArrayIndex(string key, out int index)
    {
        var len = key.Length;
        if (len == 0 || len > 10)
        {
            index = -1;
            return false;
        }

        var c0 = key[0];
        if (c0 == '0')
        {
            index = len == 1 ? 0 : -1;
            return len == 1;
        }

        if ((uint)(c0 - '1') > 8)
        {
            index = -1;
            return false;
        }

        long acc = c0 - '0';
        for (var i = 1; i < len; i++)
        {
            var c = key[i];
            if ((uint)(c - '0') > 9)
            {
                index = -1;
                return false;
            }

            acc = acc * 10 + (c - '0');
        }

        if (acc <= int.MaxValue)
        {
            index = (int)acc;
            return true;
        }

        index = -1;
        return false;
    }

    public override JsValue GetProperty(string key, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        if (key == "length")
        {
            return JsValue.FromNumber(Items.Count);
        }

        if (TryParseArrayIndex(key, out var idx))
        {
            if (base.TryGetOwnDescriptor(key, out var ownDesc) && ownDesc is { IsAccessor: true })
            {
                return base.GetProperty(key, runtime, receiver ?? JsValue.FromArray(this));
            }

            return idx < Items.Count ? Items[idx] : JsValue.Undefined;
        }

        return base.GetProperty(key, runtime, receiver ?? JsValue.FromArray(this));
    }

    public override void SetProperty(string key, JsValue value, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        if (key == "length")
        {
            if (!_lengthWritable)
            {
                if (runtime is not null)
                {
                    throw runtime.CreateJsException("TypeError", "Cannot assign to read only property 'length' of object '[object Array]'");
                }

                return;
            }

            var newLen = (int)Math.Max(0, Math.Truncate(value.ToNumber()));
            if (newLen < Items.Count)
            {
                Items.RemoveRange(newLen, Items.Count - newLen);
            }
            else
            {
                while (Items.Count < newLen)
                {
                    Items.Add(JsValue.Undefined);
                }
            }

            return;
        }

        if (TryParseArrayIndex(key, out var idx))
        {
            if (base.TryGetOwnDescriptor(key, out var ownDesc) && ownDesc is { IsAccessor: true })
            {
                base.SetProperty(key, value, runtime, receiver ?? JsValue.FromArray(this));
                return;
            }

            if (idx >= Items.Count && !_lengthWritable)
            {
                if (runtime is not null)
                {
                    throw runtime.CreateJsException("TypeError", "Cannot assign to read only property 'length' of object '[object Array]'");
                }

                return;
            }

            while (Items.Count <= idx)
            {
                Items.Add(JsValue.Undefined);
            }

            Items[idx] = value;
            return;
        }

        base.SetProperty(key, value, runtime, receiver ?? JsValue.FromArray(this));
    }

    public override void DefineProperty(string key, JsPropertyDescriptor descriptor)
    {
        if (key == "length")
        {
            if (!descriptor.IsAccessor)
            {
                var num = descriptor.Value.ToNumber();
                if (!double.IsNaN(num))
                {
                    var newLen = (int)Math.Max(0, Math.Truncate(num));
                    if (newLen < Items.Count)
                    {
                        Items.RemoveRange(newLen, Items.Count - newLen);
                    }
                    else
                    {
                        while (Items.Count < newLen)
                        {
                            Items.Add(JsValue.Undefined);
                        }
                    }
                }

                _lengthWritable = descriptor.Writable;
            }

            return;
        }

        if (TryParseArrayIndex(key, out var idx))
        {
            while (Items.Count <= idx)
            {
                Items.Add(JsValue.Undefined);
            }

            if (descriptor.IsAccessor)
            {
                base.DefineProperty(key, descriptor);
            }
            else
            {
                Items[idx] = descriptor.Value;
                if (base.TryGetOwnDescriptor(key, out _))
                {
                    base.DeleteProperty(key);
                }
            }

            return;
        }

        base.DefineProperty(key, descriptor);
    }

    internal override bool TryGetOwnDescriptor(string key, out JsPropertyDescriptor? desc)
    {
        if (key == "length")
        {
            desc = new JsPropertyDescriptor
            {
                Value = JsValue.FromNumber(Items.Count),
                Writable = _lengthWritable,
                Enumerable = false,
                Configurable = false,
            };
            return true;
        }

        if (TryParseArrayIndex(key, out var idx))
        {
            if (base.TryGetOwnDescriptor(key, out desc))
            {
                return true;
            }

            if (idx < Items.Count)
            {
                desc = new JsPropertyDescriptor
                {
                    Value = Items[idx],
                    Writable = true,
                    Enumerable = true,
                    Configurable = true,
                };
                return true;
            }

            desc = null;
            return false;
        }

        return base.TryGetOwnDescriptor(key, out desc);
    }

    public override IEnumerable<string> OwnAllKeys()
    {
        for (var i = 0; i < Items.Count; i++)
        {
            yield return JsValue.FormatInt(i);
        }

        yield return "length";

        foreach (var key in base.OwnAllKeys())
        {
            if (key == "length")
            {
                continue;
            }

            if (TryParseArrayIndex(key, out var idx) && idx < Items.Count)
            {
                continue;
            }

            yield return key;
        }
    }

    public override bool HasOwnProperty(string key)
    {
        if (key == "length")
        {
            return true;
        }

        if (TryParseArrayIndex(key, out var idx))
        {
            return idx < Items.Count;
        }

        return base.HasOwnProperty(key);
    }

    public override bool DeleteProperty(string key)
    {
        if (key == "length")
        {
            return false;
        }

        if (TryParseArrayIndex(key, out var idx))
        {
            if (idx < Items.Count)
            {
                Items[idx] = JsValue.Undefined;
            }

            return true;
        }

        return base.DeleteProperty(key);
    }

    public override IEnumerable<string> OwnEnumerableKeys()
    {
        for (var i = 0; i < Items.Count; i++)
        {
            yield return JsValue.FormatInt(i);
        }

        foreach (var key in base.OwnEnumerableKeys())
        {
            yield return key;
        }
    }
}

public sealed class JsFunction : JsObject
{
    private const byte MaskName = 1 << 0;
    private const byte MaskLength = 1 << 1;
    private const byte MaskPrototype = 1 << 2;
    private const byte AllMaterializedMask = MaskName | MaskLength | MaskPrototype;

    private readonly JsObject? _objectPrototype;
    private int _paramCount;
    private JsObject? _lazyPrototype;
    private byte _materializedMask;

    public string Name { get; set; }
    internal IReadOnlyList<JsParam> Parameters { get; }
    internal IReadOnlyList<JsStmt> Body { get; }
    internal JsExpr? ExpressionBody { get; }
    internal JsEnvironment Closure { get; }
    public bool IsArrow { get; }
    public bool IsAsync { get; }
    public bool IsGenerator { get; set; }
    public bool IsClassConstructor { get; set; }
    public JsValue? SuperClass { get; set; }
    public JsValue? BoundThis { get; set; }
    public JsValue[]? BoundArgs { get; set; }
    internal object? CompiledChunk { get; set; }
    internal JsVmCell[]? Upvalues { get; set; }

    internal int RawLength
    {
        get => _paramCount;
        set => _paramCount = value;
    }

    internal JsFunction(
        string name,
        IReadOnlyList<JsParam> parameters,
        IReadOnlyList<JsStmt> body,
        JsEnvironment closure,
        JsObject? functionPrototype = null,
        JsObject? objectPrototype = null,
        bool isArrow = false,
        bool isAsync = false,
        JsExpr? expressionBody = null,
        int? declaredLength = null)
        : base(functionPrototype)
    {
        Name = name;
        Parameters = parameters;
        Body = body;
        ExpressionBody = expressionBody;
        Closure = closure;
        IsArrow = isArrow;
        IsAsync = isAsync;
        _objectPrototype = objectPrototype;
        ClassName = "Function";

        if (declaredLength.HasValue)
        {
            _paramCount = declaredLength.Value;
        }
        else
        {
            var paramCount = 0;
            for (var i = 0; i < parameters.Count; i++)
            {
                var p = parameters[i];
                if (p.IsRest || p.DefaultValue is not null)
                {
                    break;
                }

                paramCount++;
            }

            _paramCount = paramCount;
        }

        if (isArrow)
        {
            _materializedMask = MaskPrototype;
        }
    }

    private JsObject EnsureLazyPrototype()
    {
        var proto = _lazyPrototype;
        if (proto is null)
        {
            proto = new JsObject(_objectPrototype);
            proto.DefineValue("constructor", JsValue.FromFunction(this), writable: true, enumerable: false, configurable: true);
            proto.IsPrototypeObject = true;
            _lazyPrototype = proto;
        }

        return proto;
    }

    internal bool TryGetVirtualOwnValue(string key, out JsValue value)
    {
        if (_materializedMask != AllMaterializedMask && key.Length >= 4)
        {
            switch (key)
            {
                case "name" when (_materializedMask & MaskName) == 0 && !HasOwnDictKey("name"):
                    value = JsValue.FromString(Name);
                    return true;
                case "length" when (_materializedMask & MaskLength) == 0 && !HasOwnDictKey("length"):
                    value = JsValue.FromNumber(_paramCount);
                    return true;
                case "prototype" when !IsArrow && (_materializedMask & MaskPrototype) == 0 && !HasOwnDictKey("prototype"):
                    value = JsValue.FromObject(EnsureLazyPrototype());
                    return true;
            }
        }

        value = JsValue.Undefined;
        return false;
    }

    internal bool TryGetVirtualOwnWritable(string key, out bool writable)
    {
        if (_materializedMask != AllMaterializedMask && key.Length >= 4)
        {
            switch (key)
            {
                case "name" when (_materializedMask & MaskName) == 0 && !HasOwnDictKey("name"):
                case "length" when (_materializedMask & MaskLength) == 0 && !HasOwnDictKey("length"):
                    writable = false;
                    return true;
                case "prototype" when !IsArrow && (_materializedMask & MaskPrototype) == 0 && !HasOwnDictKey("prototype"):
                    writable = true;
                    return true;
            }
        }

        writable = true;
        return false;
    }

    public override JsValue GetProperty(string key, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        if (TryGetVirtualOwnValue(key, out var value))
        {
            return value;
        }

        return base.GetProperty(key, runtime, receiver);
    }

    public override void SetProperty(string key, JsValue value, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        if (_materializedMask != AllMaterializedMask && key.Length >= 4)
        {
            switch (key)
            {
                case "name" when (_materializedMask & MaskName) == 0 && !HasOwnDictKey("name"):
                case "length" when (_materializedMask & MaskLength) == 0 && !HasOwnDictKey("length"):
                    return;
                case "prototype" when !IsArrow && (_materializedMask & MaskPrototype) == 0 && !HasOwnDictKey("prototype"):
                    _materializedMask |= MaskPrototype;
                    _lazyPrototype = null;
                    base.DefineProperty("prototype", new JsPropertyDescriptor
                    {
                        Value = value,
                        Writable = true,
                        Enumerable = false,
                        Configurable = false,
                    });
                    return;
            }
        }

        base.SetProperty(key, value, runtime, receiver);
    }

    public override bool HasOwnProperty(string key)
    {
        if (_materializedMask != AllMaterializedMask && key.Length >= 4)
        {
            switch (key)
            {
                case "name" when (_materializedMask & MaskName) == 0:
                case "length" when (_materializedMask & MaskLength) == 0:
                case "prototype" when !IsArrow && (_materializedMask & MaskPrototype) == 0:
                    return true;
            }
        }

        return base.HasOwnProperty(key);
    }

    public override bool DeleteProperty(string key)
    {
        if (_materializedMask != AllMaterializedMask && key.Length >= 4)
        {
            switch (key)
            {
                case "name" when (_materializedMask & MaskName) == 0:
                    _materializedMask |= MaskName;
                    return !HasOwnDictKey("name") || base.DeleteProperty("name");
                case "length" when (_materializedMask & MaskLength) == 0:
                    _materializedMask |= MaskLength;
                    return !HasOwnDictKey("length") || base.DeleteProperty("length");
                case "prototype" when !IsArrow && (_materializedMask & MaskPrototype) == 0 && !HasOwnDictKey("prototype"):
                    return false;
            }
        }

        return base.DeleteProperty(key);
    }

    public override void DefineProperty(string key, JsPropertyDescriptor descriptor)
    {
        if (_materializedMask != AllMaterializedMask && key.Length >= 4)
        {
            switch (key)
            {
                case "name":
                    _materializedMask |= MaskName;
                    break;
                case "length":
                    _materializedMask |= MaskLength;
                    break;
                case "prototype" when !IsArrow:
                    _materializedMask |= MaskPrototype;
                    _lazyPrototype = null;
                    break;
            }
        }

        base.DefineProperty(key, descriptor);
    }

    internal override bool TryGetOwnDescriptor(string key, out JsPropertyDescriptor? desc)
    {
        if (_materializedMask != AllMaterializedMask && key.Length >= 4)
        {
            switch (key)
            {
                case "name" when (_materializedMask & MaskName) == 0 && !HasOwnDictKey("name"):
                    desc = new JsPropertyDescriptor
                    {
                        Value = JsValue.FromString(Name),
                        Writable = false,
                        Enumerable = false,
                        Configurable = true,
                    };
                    return true;
                case "length" when (_materializedMask & MaskLength) == 0 && !HasOwnDictKey("length"):
                    desc = new JsPropertyDescriptor
                    {
                        Value = JsValue.FromNumber(_paramCount),
                        Writable = false,
                        Enumerable = false,
                        Configurable = true,
                    };
                    return true;
                case "prototype" when !IsArrow && (_materializedMask & MaskPrototype) == 0 && !HasOwnDictKey("prototype"):
                    desc = new JsPropertyDescriptor
                    {
                        Value = JsValue.FromObject(EnsureLazyPrototype()),
                        Writable = true,
                        Enumerable = false,
                        Configurable = false,
                    };
                    return true;
            }
        }

        return base.TryGetOwnDescriptor(key, out desc);
    }

    public override IEnumerable<string> OwnAllKeys()
    {
        if ((_materializedMask & MaskName) == 0 && !HasOwnDictKey("name"))
        {
            yield return "name";
        }

        if ((_materializedMask & MaskLength) == 0 && !HasOwnDictKey("length"))
        {
            yield return "length";
        }

        if (!IsArrow && (_materializedMask & MaskPrototype) == 0 && !HasOwnDictKey("prototype"))
        {
            yield return "prototype";
        }

        foreach (var key in base.OwnAllKeys())
        {
            yield return key;
        }
    }
}

public sealed class JsNativeFunction : JsObject
{
    public string Name { get; }
    public JsNativeCallback Callback { get; }
    public bool IsConstructor { get; set; } = true;
    public JsValue? BoundThis { get; set; }
    public JsValue[]? BoundArgs { get; set; }

    public JsNativeFunction(string name, JsNativeCallback callback, JsObject? functionPrototype = null)
        : base(functionPrototype)
    {
        Name = name;
        Callback = callback;
        ClassName = "Function";
        DefineValue("name", JsValue.FromString(name), writable: false, enumerable: false, configurable: true);
    }
}

public sealed class JsSymbol : JsObject
{
    private static long _nextId;

    public long Id { get; }
    public string? Description { get; }
    public string PropertyKey { get; }

    public JsSymbol(string? description, JsObject? prototype = null)
        : base(prototype)
    {
        Id = Interlocked.Increment(ref _nextId);
        Description = description;
        PropertyKey = $"\0sym:{Id}";
        ClassName = "Symbol";
        DefineValue("description", description is null ? JsValue.Undefined : JsValue.FromString(description), writable: false, enumerable: false, configurable: true);
    }

    public override string ToString() => Description is null ? "Symbol()" : $"Symbol({Description})";
}

public sealed class JsProxy : JsObject
{
    public JsObject Target { get; }
    public JsObject Handler { get; }

    public JsProxy(JsObject target, JsObject handler)
        : base(target.Prototype)
    {
        Target = target;
        Handler = handler;
        ClassName = target.ClassName ?? "Proxy";
    }

    public override JsValue GetProperty(string key, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        var effReceiver = receiver ?? JsValue.FromObject(this);
        if (runtime is not null)
        {
            var trap = Handler.GetProperty("get", runtime);
            if (trap.IsCallable)
            {
                return runtime.Call(trap, JsValue.FromObject(Handler), JsValue.FromObject(Target), runtime.PropertyKeyToJsValue(key), effReceiver);
            }
        }

        return Target.GetProperty(key, runtime, effReceiver);
    }

    public override void SetProperty(string key, JsValue value, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        var effReceiver = receiver ?? JsValue.FromObject(this);
        if (runtime is not null)
        {
            var trap = Handler.GetProperty("set", runtime);
            if (trap.IsCallable)
            {
                runtime.Call(trap, JsValue.FromObject(Handler), JsValue.FromObject(Target), runtime.PropertyKeyToJsValue(key), value, effReceiver);
                return;
            }
        }

        Target.SetProperty(key, value, runtime, effReceiver);
    }

    public override bool HasProperty(string key) => Target.HasProperty(key);

    public bool HasPropertyWithRuntime(string key, JsRuntime runtime)
    {
        var trap = Handler.GetProperty("has", runtime);
        if (trap.IsCallable)
        {
            return runtime.Call(trap, JsValue.FromObject(Handler), JsValue.FromObject(Target), runtime.PropertyKeyToJsValue(key)).ToBoolean();
        }

        return Target.HasProperty(key);
    }

    public override bool HasOwnProperty(string key) => Target.HasOwnProperty(key);

    public override bool DeleteProperty(string key) => Target.DeleteProperty(key);

    public bool DeletePropertyWithRuntime(string key, JsRuntime runtime)
    {
        var trap = Handler.GetProperty("deleteProperty", runtime);
        if (trap.IsCallable)
        {
            return runtime.Call(trap, JsValue.FromObject(Handler), JsValue.FromObject(Target), runtime.PropertyKeyToJsValue(key)).ToBoolean();
        }

        return Target.DeleteProperty(key);
    }

    public override IEnumerable<string> OwnEnumerableKeys() => Target.OwnEnumerableKeys();
    public override IEnumerable<string> OwnAllKeys() => Target.OwnAllKeys();
}

public sealed class JsArrayBuffer : JsObject
{
    public byte[] Data { get; }
    public int ByteLength => Data.Length;

    public JsArrayBuffer(int byteLength, JsObject? prototype = null)
        : base(prototype)
    {
        Data = new byte[Math.Max(0, byteLength)];
        ClassName = "ArrayBuffer";
    }

    public JsArrayBuffer(byte[] data, JsObject? prototype = null)
        : base(prototype)
    {
        Data = data;
        ClassName = "ArrayBuffer";
    }

    public override JsValue GetProperty(string key, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        if (key == "byteLength") return JsValue.FromNumber(Data.Length);
        return base.GetProperty(key, runtime, receiver);
    }
}

public enum JsTypedArrayKind
{
    Int8,
    Uint8,
    Uint8Clamped,
    Int16,
    Uint16,
    Int32,
    Uint32,
    Float32,
    Float64,
}

public sealed class JsTypedArray : JsObject
{
    public JsTypedArrayKind ElementKind { get; }
    public JsArrayBuffer Buffer { get; }
    public int ByteOffset { get; }
    public int Length { get; }
    public int BytesPerElement { get; }
    public int ByteLength => Length * BytesPerElement;

    public JsTypedArray(JsTypedArrayKind kind, JsArrayBuffer buffer, int byteOffset, int length, JsObject? prototype = null)
        : base(prototype)
    {
        ElementKind = kind;
        Buffer = buffer;
        BytesPerElement = GetBytesPerElement(kind);
        ByteOffset = Math.Clamp(byteOffset, 0, buffer.ByteLength);
        Length = Math.Clamp(length, 0, Math.Max(0, (buffer.ByteLength - ByteOffset) / BytesPerElement));
        ClassName = kind switch
        {
            JsTypedArrayKind.Int8 => "Int8Array",
            JsTypedArrayKind.Uint8 => "Uint8Array",
            JsTypedArrayKind.Uint8Clamped => "Uint8ClampedArray",
            JsTypedArrayKind.Int16 => "Int16Array",
            JsTypedArrayKind.Uint16 => "Uint16Array",
            JsTypedArrayKind.Int32 => "Int32Array",
            JsTypedArrayKind.Uint32 => "Uint32Array",
            JsTypedArrayKind.Float32 => "Float32Array",
            JsTypedArrayKind.Float64 => "Float64Array",
            _ => "TypedArray",
        };
    }

    public static int GetBytesPerElement(JsTypedArrayKind kind) => kind switch
    {
        JsTypedArrayKind.Int8 or JsTypedArrayKind.Uint8 or JsTypedArrayKind.Uint8Clamped => 1,
        JsTypedArrayKind.Int16 or JsTypedArrayKind.Uint16 => 2,
        JsTypedArrayKind.Int32 or JsTypedArrayKind.Uint32 or JsTypedArrayKind.Float32 => 4,
        JsTypedArrayKind.Float64 => 8,
        _ => 1,
    };

    public double GetElement(int index)
    {
        if (index < 0 || index >= Length) return double.NaN;
        var span = Buffer.Data.AsSpan(ByteOffset + index * BytesPerElement, BytesPerElement);
        return ElementKind switch
        {
            JsTypedArrayKind.Int8 => unchecked((sbyte)span[0]),
            JsTypedArrayKind.Uint8 or JsTypedArrayKind.Uint8Clamped => span[0],
            JsTypedArrayKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(span),
            JsTypedArrayKind.Uint16 => BinaryPrimitives.ReadUInt16LittleEndian(span),
            JsTypedArrayKind.Int32 => BinaryPrimitives.ReadInt32LittleEndian(span),
            JsTypedArrayKind.Uint32 => BinaryPrimitives.ReadUInt32LittleEndian(span),
            JsTypedArrayKind.Float32 => BinaryPrimitives.ReadSingleLittleEndian(span),
            JsTypedArrayKind.Float64 => BinaryPrimitives.ReadDoubleLittleEndian(span),
            _ => 0,
        };
    }

    public void SetElement(int index, double value)
    {
        if (index < 0 || index >= Length) return;
        var span = Buffer.Data.AsSpan(ByteOffset + index * BytesPerElement, BytesPerElement);
        switch (ElementKind)
        {
            case JsTypedArrayKind.Int8:
                span[0] = unchecked((byte)(sbyte)(double.IsFinite(value) ? (long)Math.Truncate(value) : 0));
                break;
            case JsTypedArrayKind.Uint8:
                span[0] = unchecked((byte)(double.IsFinite(value) ? (long)Math.Truncate(value) : 0));
                break;
            case JsTypedArrayKind.Uint8Clamped:
                span[0] = double.IsNaN(value) ? (byte)0 : (byte)Math.Clamp(Math.Round(value), 0, 255);
                break;
            case JsTypedArrayKind.Int16:
                BinaryPrimitives.WriteInt16LittleEndian(span, unchecked((short)(double.IsFinite(value) ? (long)Math.Truncate(value) : 0)));
                break;
            case JsTypedArrayKind.Uint16:
                BinaryPrimitives.WriteUInt16LittleEndian(span, unchecked((ushort)(double.IsFinite(value) ? (long)Math.Truncate(value) : 0)));
                break;
            case JsTypedArrayKind.Int32:
                BinaryPrimitives.WriteInt32LittleEndian(span, unchecked((int)(double.IsFinite(value) ? (long)Math.Truncate(value) : 0)));
                break;
            case JsTypedArrayKind.Uint32:
                BinaryPrimitives.WriteUInt32LittleEndian(span, unchecked((uint)(double.IsFinite(value) ? (long)Math.Truncate(value) : 0)));
                break;
            case JsTypedArrayKind.Float32:
                BinaryPrimitives.WriteSingleLittleEndian(span, (float)value);
                break;
            case JsTypedArrayKind.Float64:
                BinaryPrimitives.WriteDoubleLittleEndian(span, value);
                break;
        }
    }

    public byte[] ToByteArrayCopy()
    {
        var copy = new byte[ByteLength];
        System.Buffer.BlockCopy(Buffer.Data, ByteOffset, copy, 0, ByteLength);
        return copy;
    }

    public override JsValue GetProperty(string key, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        switch (key)
        {
            case "length": return JsValue.FromNumber(Length);
            case "byteLength": return JsValue.FromNumber(ByteLength);
            case "byteOffset": return JsValue.FromNumber(ByteOffset);
            case "BYTES_PER_ELEMENT": return JsValue.FromNumber(BytesPerElement);
            case "buffer": return JsValue.FromObject(Buffer);
        }

        if (JsArray.TryParseArrayIndex(key, out var idx))
        {
            return idx < Length ? JsValue.FromNumber(GetElement(idx)) : JsValue.Undefined;
        }

        return base.GetProperty(key, runtime, receiver);
    }

    public override void SetProperty(string key, JsValue value, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        if (JsArray.TryParseArrayIndex(key, out var idx))
        {
            if (idx < Length) SetElement(idx, value.ToNumber());
            return;
        }

        base.SetProperty(key, value, runtime, receiver);
    }

    public override bool HasOwnProperty(string key)
    {
        if (JsArray.TryParseArrayIndex(key, out var idx)) return idx < Length;
        return base.HasOwnProperty(key);
    }

    public override IEnumerable<string> OwnEnumerableKeys()
    {
        for (var i = 0; i < Length; i++)
        {
            yield return JsValue.FormatInt(i);
        }

        foreach (var k in base.OwnEnumerableKeys())
        {
            yield return k;
        }
    }
}

public readonly struct JsValue : IEquatable<JsValue>
{
    private const int SmallIntCacheSize = 1024;
    private static readonly string[] SmallIntStrings = CreateSmallIntStrings();

    private static readonly object NullSentinel = new();
    private static readonly object TrueSentinel = new();
    private static readonly object FalseSentinel = new();
    private static readonly object NumberSentinel = new();

    // Exact 16-byte layout on 64-bit: 8-byte managed ref + 8-byte IEEE 754 double.
    // _ref == null encodes Undefined (so default(JsValue) == JsValue.Undefined!).
    // Sentinels encode Null, True, False, and Number; strings and JsObject subclasses
    // store their instance directly with zero extra tag byte or padding.
    private readonly object? _ref;
    private readonly double _number;

    public static readonly JsValue Undefined = default;
    public static readonly JsValue Null = new(NullSentinel, 0);
    public static readonly JsValue True = new(TrueSentinel, 1);
    public static readonly JsValue False = new(FalseSentinel, 0);
    public static readonly JsValue Zero = new(NumberSentinel, 0);
    public static readonly JsValue One = new(NumberSentinel, 1);
    public static readonly JsValue NaN = new(NumberSentinel, double.NaN);
    public static readonly JsValue EmptyString = new(string.Empty, 0);

    private static string[] CreateSmallIntStrings()
    {
        var arr = new string[SmallIntCacheSize];
        for (var i = 0; i < arr.Length; i++)
        {
            arr[i] = i.ToString(CultureInfo.InvariantCulture);
        }

        return arr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string FormatInt(int value) =>
        (uint)value < SmallIntCacheSize ? SmallIntStrings[value] : value.ToString(CultureInfo.InvariantCulture);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private JsValue(object? refVal, double numVal)
    {
        _ref = refVal;
        _number = numVal;
    }

    public JsValueKind Kind
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var r = _ref;
            if (r is null) return JsValueKind.Undefined;
            if (ReferenceEquals(r, NumberSentinel)) return JsValueKind.Number;
            if (r is string) return JsValueKind.String;
            if (ReferenceEquals(r, NullSentinel)) return JsValueKind.Null;
            if (ReferenceEquals(r, TrueSentinel) || ReferenceEquals(r, FalseSentinel)) return JsValueKind.Boolean;
            if (r is JsArray) return JsValueKind.Array;
            if (r is JsFunction) return JsValueKind.Function;
            if (r is JsNativeFunction) return JsValueKind.NativeFunction;
            if (r is JsSymbol) return JsValueKind.Symbol;
            return JsValueKind.Object;
        }
    }

    public bool BooleanValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ReferenceEquals(_ref, TrueSentinel);
    }

    public double NumberValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ReferenceEquals(_ref, NumberSentinel)
            ? _number
            : (_ref is null ? double.NaN : (ReferenceEquals(_ref, TrueSentinel) ? 1.0 : 0.0));
    }

    public string? StringValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref as string;
    }

    public JsObject? ObjectValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref as JsObject;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue FromBoolean(bool value) => value ? True : False;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue FromNumber(double value) => new(NumberSentinel, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue FromString(string? value) =>
        value is null ? Null : (value.Length == 0 ? EmptyString : new JsValue(value, 0));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue FromObject(JsObject? obj) =>
        obj is null ? Null : new JsValue(obj, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue FromSymbol(JsSymbol sym) => new(sym, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue FromArray(JsArray? arr) =>
        arr is null ? Null : new JsValue(arr, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue FromFunction(JsFunction fn) => new(fn, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue FromNativeFunction(JsNativeFunction fn) => new(fn, 0);

    public static JsValue FromNative(string name, JsNativeCallback cb, JsObject? functionPrototype = null) =>
        FromNativeFunction(new JsNativeFunction(name, cb, functionPrototype));

    public bool IsUndefined
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref is null;
    }

    public bool IsNull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ReferenceEquals(_ref, NullSentinel);
    }

    public bool IsNullOrUndefined
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref is null || ReferenceEquals(_ref, NullSentinel);
    }

    public bool IsBoolean
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ReferenceEquals(_ref, TrueSentinel) || ReferenceEquals(_ref, FalseSentinel);
    }

    public bool IsNumber
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ReferenceEquals(_ref, NumberSentinel);
    }

    public bool IsString
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref is string;
    }

    public bool IsObject
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref is JsObject and not (JsArray or JsFunction or JsNativeFunction or JsSymbol);
    }

    public bool IsArray
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref is JsArray;
    }

    public bool IsSymbol
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref is JsSymbol;
    }

    public bool IsFunction
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref is JsFunction or JsNativeFunction;
    }

    public bool IsCallable
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => IsFunction || (_ref is JsProxy p && FromObject(p.Target).IsCallable);
    }

    public bool IsPrimitive
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref is not JsObject || _ref is JsSymbol;
    }

    public JsArray? ArrayValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref as JsArray;
    }

    public JsFunction? FunctionValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref as JsFunction;
    }

    public JsNativeFunction? NativeFunctionValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref as JsNativeFunction;
    }

    public JsSymbol? SymbolValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref as JsSymbol;
    }

    public JsObject? AsObject
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _ref is JsObject obj && obj is not JsSymbol ? obj : null;
    }

    public string ToPropertyKey() =>
        _ref is JsSymbol sym ? sym.PropertyKey : ToJsString();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ToBoolean()
    {
        var r = _ref;
        if (r is null || ReferenceEquals(r, NullSentinel) || ReferenceEquals(r, FalseSentinel))
        {
            return false;
        }

        if (ReferenceEquals(r, TrueSentinel))
        {
            return true;
        }

        if (ReferenceEquals(r, NumberSentinel))
        {
            return !double.IsNaN(_number) && _number != 0.0;
        }

        if (r is string s)
        {
            return s.Length != 0;
        }

        return true;
    }

    public double ToNumber()
    {
        var r = _ref;
        if (ReferenceEquals(r, NumberSentinel)) return _number;
        if (r is null) return double.NaN;
        if (ReferenceEquals(r, NullSentinel) || ReferenceEquals(r, FalseSentinel)) return 0.0;
        if (ReferenceEquals(r, TrueSentinel)) return 1.0;
        if (r is string s) return ParseJsNumber(s);
        if (r is JsArray) return ParseJsNumber(ToJsString());
        return double.NaN;
    }

    public int ToInt32()
    {
        var d = ToNumber();
        if (double.IsNaN(d) || double.IsInfinity(d) || d == 0.0)
        {
            return 0;
        }

        var intVal = Math.Truncate(d);
        var modulo = intVal % 4294967296.0;
        if (modulo < 0)
        {
            modulo += 4294967296.0;
        }

        var uintVal = (uint)modulo;
        return unchecked((int)uintVal);
    }

    public uint ToUInt32() => unchecked((uint)ToInt32());

    public static double ParseJsNumber(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0)
        {
            return 0.0;
        }

        if (s == "Infinity" || s == "+Infinity")
        {
            return double.PositiveInfinity;
        }

        if (s == "-Infinity")
        {
            return double.NegativeInfinity;
        }

        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex))
            {
                return hex;
            }

            return double.NaN;
        }

        if (s.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseRadix(s.AsSpan(2), 2);
        }

        if (s.StartsWith("0o", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseRadix(s.AsSpan(2), 8);
        }

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
        {
            return result;
        }

        return double.NaN;
    }

    private static double TryParseRadix(ReadOnlySpan<char> digits, int radix)
    {
        if (digits.IsEmpty)
        {
            return double.NaN;
        }

        double acc = 0;
        foreach (var ch in digits)
        {
            var d = ch - '0';
            if (d < 0 || d >= radix)
            {
                return double.NaN;
            }

            acc = acc * radix + d;
        }

        return acc;
    }

    public string ToJsString() => Kind switch
    {
        JsValueKind.Undefined => "undefined",
        JsValueKind.Null => "null",
        JsValueKind.Boolean => BooleanValue ? "true" : "false",
        JsValueKind.Number => FormatNumber(NumberValue),
        JsValueKind.String => StringValue ?? string.Empty,
        JsValueKind.Array => FormatArray((JsArray)ObjectValue!),
        JsValueKind.Function => $"function {((JsFunction)ObjectValue!).Name}() {{ [code] }}",
        JsValueKind.NativeFunction => $"function {((JsNativeFunction)ObjectValue!).Name}() {{ [native code] }}",
        JsValueKind.Symbol => ((JsSymbol)ObjectValue!).ToString(),
        JsValueKind.Object => FormatObject(ObjectValue!),
        _ => string.Empty,
    };

    private static string FormatObject(JsObject obj)
    {
        if (obj.NativeHost is DateTimeOffset dto)
        {
            return dto.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);
        }

        if (obj.ClassName == "Error" || obj.HasOwnProperty("message"))
        {
            var name = obj.GetProperty("name");
            var msg = obj.GetProperty("message");
            if (name.IsString && msg.IsString)
            {
                var ns = name.StringValue!;
                var ms = msg.StringValue!;
                return ms.Length == 0 ? ns : $"{ns}: {ms}";
            }
        }

        if (obj.ClassName == "RegExp")
        {
            var src = obj.GetProperty("source").ToJsString();
            var flags = obj.GetProperty("flags").ToJsString();
            return $"/{src}/{flags}";
        }

        return $"[object {obj.ClassName ?? "Object"}]";
    }

    private static string FormatArray(JsArray arr)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < arr.Items.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            var item = arr.Items[i];
            if (!item.IsNullOrUndefined)
            {
                sb.Append(item.ToJsString());
            }
        }

        return sb.ToString();
    }

    public static string FormatNumber(double d)
    {
        if (double.IsNaN(d))
        {
            return "NaN";
        }

        if (double.IsPositiveInfinity(d))
        {
            return "Infinity";
        }

        if (double.IsNegativeInfinity(d))
        {
            return "-Infinity";
        }

        if (d == 0.0)
        {
            return "0";
        }

        if (d >= 0.0 && d < SmallIntCacheSize)
        {
            var i = (int)d;
            if (i == d)
            {
                return SmallIntStrings[i];
            }
        }

        // Exact integer within safe range
        if (Math.Truncate(d) == d && Math.Abs(d) < 1e21)
        {
            return d.ToString("0", CultureInfo.InvariantCulture);
        }

        return d.ToString("G15", CultureInfo.InvariantCulture);
    }

    public string TypeOf()
    {
        var r = _ref;
        if (r is null) return "undefined";
        if (ReferenceEquals(r, NumberSentinel)) return "number";
        if (r is string) return "string";
        if (ReferenceEquals(r, NullSentinel)) return "object";
        if (ReferenceEquals(r, TrueSentinel) || ReferenceEquals(r, FalseSentinel)) return "boolean";
        if (r is JsSymbol) return "symbol";
        if (r is JsFunction or JsNativeFunction) return "function";
        return IsCallable ? "function" : "object";
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool StrictEquals(JsValue a, JsValue b)
    {
        var ar = a._ref;
        var br = b._ref;
        if (ReferenceEquals(ar, br))
        {
            return !ReferenceEquals(ar, NumberSentinel) || a._number == b._number;
        }

        if (ar is string sa && br is string sb)
        {
            return string.Equals(sa, sb, StringComparison.Ordinal);
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool SameValueZero(JsValue a, JsValue b)
    {
        var ar = a._ref;
        var br = b._ref;
        if (ReferenceEquals(ar, br))
        {
            if (ReferenceEquals(ar, NumberSentinel))
            {
                return a._number == b._number || (double.IsNaN(a._number) && double.IsNaN(b._number));
            }

            return true;
        }

        if (ar is string sa && br is string sb)
        {
            return string.Equals(sa, sb, StringComparison.Ordinal);
        }

        return false;
    }

    public static bool AbstractEquals(JsValue a, JsValue b)
    {
        if (a.Kind == b.Kind)
        {
            return StrictEquals(a, b);
        }

        if ((a.IsNull && b.IsUndefined) || (a.IsUndefined && b.IsNull))
        {
            return true;
        }

        if (a.IsNumber && b.IsString)
        {
            return a.NumberValue == b.ToNumber();
        }

        if (a.IsString && b.IsNumber)
        {
            return a.ToNumber() == b.NumberValue;
        }

        if (a.IsBoolean)
        {
            return AbstractEquals(FromNumber(a.ToNumber()), b);
        }

        if (b.IsBoolean)
        {
            return AbstractEquals(a, FromNumber(b.ToNumber()));
        }

        if ((a.IsString || a.IsNumber) && !b.IsPrimitive)
        {
            return AbstractEquals(a, FromString(b.ToJsString()));
        }

        if (!a.IsPrimitive && (b.IsString || b.IsNumber))
        {
            return AbstractEquals(FromString(a.ToJsString()), b);
        }

        return false;
    }

    public bool Equals(JsValue other) => StrictEquals(this, other);

    public override bool Equals(object? obj) => obj is JsValue other && Equals(other);

    public override int GetHashCode()
    {
        var r = _ref;
        if (r is null) return 0;
        if (ReferenceEquals(r, NullSentinel)) return 1;
        if (ReferenceEquals(r, TrueSentinel)) return 2;
        if (ReferenceEquals(r, FalseSentinel)) return 3;
        if (ReferenceEquals(r, NumberSentinel))
        {
            var d = _number;
            return d == 0.0 ? 0.0.GetHashCode() : (double.IsNaN(d) ? double.NaN.GetHashCode() : d.GetHashCode());
        }

        if (r is string s) return HashCode.Combine(JsValueKind.String, s);
        return RuntimeHelpers.GetHashCode(r);
    }

    public static bool operator ==(JsValue left, JsValue right) => StrictEquals(left, right);
    public static bool operator !=(JsValue left, JsValue right) => !StrictEquals(left, right);

    public override string ToString() => ToJsString();
}
