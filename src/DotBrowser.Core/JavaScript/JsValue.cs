using System.Globalization;
using System.Text;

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
    public Func<object, (double X, double Y, double Width, double Height)>? GetBoundingClientRect { get; set; }
    public Func<(int Width, int Height)>? GetViewportSize { get; set; }
    public Func<string>? GetUrl { get; set; }
    public Func<string>? GetUserAgent { get; set; }
    public Func<string>? GetCookies { get; set; }
    public Action<string>? SetCookie { get; set; }
    public Action<string>? OnAlert { get; set; }
    public Action? OnDomMutated { get; set; }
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

public class JsObject
{
    public Dictionary<string, JsPropertyDescriptor> Properties { get; } = new(StringComparer.Ordinal);
    public JsObject? Prototype { get; set; }
    public object? NativeHost { get; set; }
    public string? ClassName { get; set; }

    public JsObject(JsObject? prototype = null)
    {
        Prototype = prototype;
    }

    public JsValue this[string key]
    {
        get => GetProperty(key);
        set => SetProperty(key, value);
    }

    public virtual JsValue GetProperty(string key, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        var current = this;
        var effectiveReceiver = receiver ?? JsValue.FromObject(this);
        while (current is not null)
        {
            if (current.Properties.TryGetValue(key, out var desc))
            {
                if (desc.IsAccessor)
                {
                    if (desc.Getter is { IsCallable: true } getter && runtime is not null)
                    {
                        return runtime.Call(getter, effectiveReceiver);
                    }

                    return JsValue.Undefined;
                }

                return desc.Value;
            }

            current = current.Prototype;
        }

        return JsValue.Undefined;
    }

    public virtual void SetProperty(string key, JsValue value, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        var effectiveReceiver = receiver ?? JsValue.FromObject(this);

        if (Properties.TryGetValue(key, out var ownDesc))
        {
            if (ownDesc.IsAccessor)
            {
                if (ownDesc.Setter is { IsCallable: true } setter && runtime is not null)
                {
                    runtime.Call(setter, effectiveReceiver, value);
                }

                return;
            }

            if (ownDesc.Writable)
            {
                ownDesc.Value = value;
            }

            return;
        }

        // Check prototype chain for setter accessor
        var proto = Prototype;
        while (proto is not null)
        {
            if (proto.Properties.TryGetValue(key, out var protoDesc))
            {
                if (protoDesc.IsAccessor)
                {
                    if (protoDesc.Setter is { IsCallable: true } setter && runtime is not null)
                    {
                        runtime.Call(setter, effectiveReceiver, value);
                    }

                    return;
                }

                if (!protoDesc.Writable)
                {
                    return;
                }

                break;
            }

            proto = proto.Prototype;
        }

        Properties[key] = new JsPropertyDescriptor
        {
            Value = value,
            Writable = true,
            Enumerable = true,
            Configurable = true,
        };
    }

    public virtual bool HasOwnProperty(string key) => Properties.ContainsKey(key);

    public virtual bool HasProperty(string key)
    {
        var current = this;
        while (current is not null)
        {
            if (current.HasOwnProperty(key))
            {
                return true;
            }

            current = current.Prototype;
        }

        return false;
    }

    public virtual bool DeleteProperty(string key)
    {
        if (Properties.TryGetValue(key, out var desc))
        {
            if (!desc.Configurable)
            {
                return false;
            }

            return Properties.Remove(key);
        }

        return true;
    }

    public void DefineProperty(string key, JsPropertyDescriptor descriptor)
    {
        Properties[key] = descriptor;
    }

    public void DefineValue(
        string key,
        JsValue value,
        bool writable = true,
        bool enumerable = true,
        bool configurable = true)
    {
        Properties[key] = new JsPropertyDescriptor
        {
            Value = value,
            Writable = writable,
            Enumerable = enumerable,
            Configurable = configurable,
        };
    }

    public void DefineMethod(string key, JsNativeCallback callback, bool enumerable = false)
    {
        Properties[key] = new JsPropertyDescriptor
        {
            Value = JsValue.FromNativeFunction(new JsNativeFunction(key, callback) { IsConstructor = false }),
            Writable = true,
            Enumerable = enumerable,
            Configurable = true,
        };
    }

    public void DefineAccessor(
        string key,
        JsNativeCallback? getter,
        JsNativeCallback? setter = null,
        bool enumerable = true,
        bool configurable = true)
    {
        Properties[key] = new JsPropertyDescriptor
        {
            Getter = getter is not null ? JsValue.FromNativeFunction(new JsNativeFunction($"get {key}", getter) { IsConstructor = false }) : null,
            Setter = setter is not null ? JsValue.FromNativeFunction(new JsNativeFunction($"set {key}", setter) { IsConstructor = false }) : null,
            Enumerable = enumerable,
            Configurable = configurable,
        };
    }

    public virtual IEnumerable<string> OwnEnumerableKeys()
    {
        foreach (var kv in Properties)
        {
            if (kv.Value.Enumerable)
            {
                yield return kv.Key;
            }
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

            current = current.Prototype;
        }
    }
}

public sealed class JsArray : JsObject
{
    public List<JsValue> Items { get; }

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

    public static bool TryParseArrayIndex(string key, out int index)
    {
        if (key.Length > 0 && key[0] >= '0' && key[0] <= '9' &&
            int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out index) &&
            index >= 0 &&
            index.ToString(CultureInfo.InvariantCulture) == key)
        {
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
            return idx < Items.Count ? Items[idx] : JsValue.Undefined;
        }

        return base.GetProperty(key, runtime, receiver ?? JsValue.FromArray(this));
    }

    public override void SetProperty(string key, JsValue value, JsRuntime? runtime = null, JsValue? receiver = null)
    {
        if (key == "length")
        {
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
            while (Items.Count <= idx)
            {
                Items.Add(JsValue.Undefined);
            }

            Items[idx] = value;
            return;
        }

        base.SetProperty(key, value, runtime, receiver ?? JsValue.FromArray(this));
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
            yield return i.ToString(CultureInfo.InvariantCulture);
        }

        foreach (var key in base.OwnEnumerableKeys())
        {
            yield return key;
        }
    }
}

public sealed class JsFunction : JsObject
{
    public string Name { get; set; }
    internal IReadOnlyList<JsParam> Parameters { get; }
    internal IReadOnlyList<JsStmt> Body { get; }
    internal JsExpr? ExpressionBody { get; }
    internal JsEnvironment Closure { get; }
    public bool IsArrow { get; }
    public bool IsAsync { get; }
    public bool IsClassConstructor { get; set; }
    public JsValue? SuperClass { get; set; }
    public JsValue? BoundThis { get; set; }
    public JsValue[]? BoundArgs { get; set; }

    internal JsFunction(
        string name,
        IReadOnlyList<JsParam> parameters,
        IReadOnlyList<JsStmt> body,
        JsEnvironment closure,
        JsObject? functionPrototype = null,
        JsObject? objectPrototype = null,
        bool isArrow = false,
        bool isAsync = false,
        JsExpr? expressionBody = null)
        : base(functionPrototype)
    {
        Name = name;
        Parameters = parameters;
        Body = body;
        ExpressionBody = expressionBody;
        Closure = closure;
        IsArrow = isArrow;
        IsAsync = isAsync;
        ClassName = "Function";

        DefineValue("name", JsValue.FromString(name), writable: false, enumerable: false, configurable: true);
        var paramCount = 0;
        foreach (var p in parameters)
        {
            if (p.IsRest || p.DefaultValue is not null)
            {
                break;
            }

            paramCount++;
        }

        DefineValue("length", JsValue.FromNumber(paramCount), writable: false, enumerable: false, configurable: true);

        if (!isArrow)
        {
            var protoObj = new JsObject(objectPrototype);
            protoObj.DefineValue("constructor", JsValue.FromFunction(this), writable: true, enumerable: false, configurable: true);
            DefineValue("prototype", JsValue.FromObject(protoObj), writable: true, enumerable: false, configurable: false);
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

public readonly struct JsValue : IEquatable<JsValue>
{
    public JsValueKind Kind { get; }
    public bool BooleanValue { get; }
    public double NumberValue { get; }
    public string? StringValue { get; }
    public JsObject? ObjectValue { get; }

    public static readonly JsValue Undefined = new(JsValueKind.Undefined, false, double.NaN, null, null);
    public static readonly JsValue Null = new(JsValueKind.Null, false, 0, null, null);
    public static readonly JsValue True = new(JsValueKind.Boolean, true, 1, null, null);
    public static readonly JsValue False = new(JsValueKind.Boolean, false, 0, null, null);
    public static readonly JsValue Zero = new(JsValueKind.Number, false, 0, null, null);
    public static readonly JsValue One = new(JsValueKind.Number, false, 1, null, null);
    public static readonly JsValue NaN = new(JsValueKind.Number, false, double.NaN, null, null);
    public static readonly JsValue EmptyString = new(JsValueKind.String, false, 0, string.Empty, null);

    private JsValue(JsValueKind kind, bool boolVal, double numVal, string? strVal, JsObject? objVal)
    {
        Kind = kind;
        BooleanValue = boolVal;
        NumberValue = numVal;
        StringValue = strVal;
        ObjectValue = objVal;
    }

    public static JsValue FromBoolean(bool value) => value ? True : False;

    public static JsValue FromNumber(double value) => new(JsValueKind.Number, false, value, null, null);

    public static JsValue FromString(string? value) =>
        value is null ? Null : (value.Length == 0 ? EmptyString : new JsValue(JsValueKind.String, false, 0, value, null));

    public static JsValue FromObject(JsObject? obj)
    {
        if (obj is null)
        {
            return Null;
        }

        if (obj is JsArray arr)
        {
            return FromArray(arr);
        }

        if (obj is JsFunction fn)
        {
            return FromFunction(fn);
        }

        if (obj is JsNativeFunction nfn)
        {
            return FromNativeFunction(nfn);
        }

        return new JsValue(JsValueKind.Object, false, 0, null, obj);
    }

    public static JsValue FromArray(JsArray? arr) =>
        arr is null ? Null : new JsValue(JsValueKind.Array, false, 0, null, arr);

    public static JsValue FromFunction(JsFunction fn) =>
        new(JsValueKind.Function, false, 0, null, fn);

    public static JsValue FromNativeFunction(JsNativeFunction fn) =>
        new(JsValueKind.NativeFunction, false, 0, null, fn);

    public static JsValue FromNative(string name, JsNativeCallback cb, JsObject? functionPrototype = null) =>
        FromNativeFunction(new JsNativeFunction(name, cb, functionPrototype));

    public bool IsUndefined => Kind == JsValueKind.Undefined;
    public bool IsNull => Kind == JsValueKind.Null;
    public bool IsNullOrUndefined => Kind is JsValueKind.Undefined or JsValueKind.Null;
    public bool IsBoolean => Kind == JsValueKind.Boolean;
    public bool IsNumber => Kind == JsValueKind.Number;
    public bool IsString => Kind == JsValueKind.String;
    public bool IsObject => Kind == JsValueKind.Object;
    public bool IsArray => Kind == JsValueKind.Array;
    public bool IsFunction => Kind is JsValueKind.Function or JsValueKind.NativeFunction;
    public bool IsCallable => IsFunction;
    public bool IsPrimitive => Kind is JsValueKind.Undefined or JsValueKind.Null or JsValueKind.Boolean or JsValueKind.Number or JsValueKind.String;

    public JsArray? ArrayValue => ObjectValue as JsArray;
    public JsFunction? FunctionValue => ObjectValue as JsFunction;
    public JsNativeFunction? NativeFunctionValue => ObjectValue as JsNativeFunction;
    public JsObject? AsObject => ObjectValue;

    public bool ToBoolean() => Kind switch
    {
        JsValueKind.Undefined or JsValueKind.Null => false,
        JsValueKind.Boolean => BooleanValue,
        JsValueKind.Number => !double.IsNaN(NumberValue) && NumberValue != 0.0,
        JsValueKind.String => !string.IsNullOrEmpty(StringValue),
        _ => true,
    };

    public double ToNumber() => Kind switch
    {
        JsValueKind.Undefined => double.NaN,
        JsValueKind.Null => 0.0,
        JsValueKind.Boolean => BooleanValue ? 1.0 : 0.0,
        JsValueKind.Number => NumberValue,
        JsValueKind.String => ParseJsNumber(StringValue!),
        JsValueKind.Array => ParseJsNumber(ToJsString()),
        _ => double.NaN,
    };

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

        // Exact integer within safe range
        if (Math.Truncate(d) == d && Math.Abs(d) < 1e21)
        {
            return d.ToString("0", CultureInfo.InvariantCulture);
        }

        return d.ToString("G15", CultureInfo.InvariantCulture);
    }

    public string TypeOf() => Kind switch
    {
        JsValueKind.Undefined => "undefined",
        JsValueKind.Null => "object",
        JsValueKind.Boolean => "boolean",
        JsValueKind.Number => "number",
        JsValueKind.String => "string",
        JsValueKind.Function or JsValueKind.NativeFunction => "function",
        _ => "object",
    };

    public static bool StrictEquals(JsValue a, JsValue b)
    {
        if (a.Kind != b.Kind)
        {
            return false;
        }

        return a.Kind switch
        {
            JsValueKind.Undefined or JsValueKind.Null => true,
            JsValueKind.Boolean => a.BooleanValue == b.BooleanValue,
            JsValueKind.Number => !double.IsNaN(a.NumberValue) && !double.IsNaN(b.NumberValue) && a.NumberValue == b.NumberValue,
            JsValueKind.String => string.Equals(a.StringValue, b.StringValue, StringComparison.Ordinal),
            _ => ReferenceEquals(a.ObjectValue, b.ObjectValue),
        };
    }

    public static bool SameValueZero(JsValue a, JsValue b)
    {
        if (a.Kind == JsValueKind.Number && b.Kind == JsValueKind.Number &&
            double.IsNaN(a.NumberValue) && double.IsNaN(b.NumberValue))
        {
            return true;
        }

        return StrictEquals(a, b);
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

    public override int GetHashCode() => Kind switch
    {
        JsValueKind.Undefined => 0,
        JsValueKind.Null => 1,
        JsValueKind.Boolean => HashCode.Combine(Kind, BooleanValue),
        JsValueKind.Number => HashCode.Combine(Kind, double.IsNaN(NumberValue) ? double.NaN : (NumberValue == 0.0 ? 0.0 : NumberValue)),
        JsValueKind.String => HashCode.Combine(Kind, StringValue),
        _ => HashCode.Combine(Kind, ObjectValue),
    };

    public static bool operator ==(JsValue left, JsValue right) => StrictEquals(left, right);
    public static bool operator !=(JsValue left, JsValue right) => !StrictEquals(left, right);

    public override string ToString() => ToJsString();
}
