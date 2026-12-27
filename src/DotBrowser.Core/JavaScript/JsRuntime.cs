using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.JavaScript.Vm;

namespace DotBrowser.Core.JavaScript;

internal sealed class JsBinding
{
    public JsValue Value;
    public bool IsConst;

    public JsBinding(JsValue value, bool isConst)
    {
        Value = value;
        IsConst = isConst;
    }
}

public sealed class JsEnvironment
{
    private readonly Dictionary<string, JsBinding> _bindings = new(StringComparer.Ordinal);
    private int _globalEnvVersion;
    public JsEnvironment? Parent { get; }
    public bool IsFunctionScope { get; }
    public JsObject? GlobalObject { get; }
    public JsValue? ThisBinding { get; set; }
    public JsValue? SuperClass { get; set; }

    internal int GlobalEnvVersion => _globalEnvVersion;

    public JsEnvironment(JsEnvironment? parent = null, bool isFunctionScope = false, JsObject? globalObject = null)
    {
        Parent = parent;
        IsFunctionScope = isFunctionScope;
        GlobalObject = globalObject;
    }

    internal JsEnvironment CloneShallow()
    {
        var copy = new JsEnvironment(Parent, IsFunctionScope, GlobalObject)
        {
            ThisBinding = ThisBinding,
            SuperClass = SuperClass,
        };
        foreach (var kv in _bindings)
        {
            copy._bindings[kv.Key] = new JsBinding(kv.Value.Value, kv.Value.IsConst);
        }

        return copy;
    }

    public void DefineVar(string name, JsValue value)
    {
        var target = this;
        while (target.Parent is not null && !target.IsFunctionScope)
        {
            target = target.Parent;
        }

        if (target.GlobalObject is not null)
        {
            if (!target.GlobalObject.HasOwnProperty(name) || !value.IsUndefined)
            {
                target.GlobalObject.SetProperty(name, value);
            }

            return;
        }

        if (target._bindings.TryGetValue(name, out var existing))
        {
            if (!value.IsUndefined)
            {
                existing.Value = value;
            }
        }
        else
        {
            target._bindings[name] = new JsBinding(value, isConst: false);
            target._globalEnvVersion++;
        }
    }

    public void DefineLet(string name, JsValue value, bool isConst = false)
    {
        if (!_bindings.TryGetValue(name, out var existing))
        {
            _bindings[name] = new JsBinding(value, isConst);
            _globalEnvVersion++;
        }
        else
        {
            existing.Value = value;
            existing.IsConst = isConst;
        }
    }

    internal int OwnBindingCount => _bindings.Count;

    internal bool TryGetOwnBinding(string name, out JsValue value)
    {
        if (_bindings.TryGetValue(name, out var binding))
        {
            value = binding.Value;
            return true;
        }

        value = JsValue.Undefined;
        return false;
    }

    internal bool TrySetOwnBinding(string name, JsValue value, JsRuntime runtime)
    {
        if (_bindings.TryGetValue(name, out var binding))
        {
            if (binding.IsConst)
            {
                throw runtime.CreateJsException("TypeError", $"Assignment to constant variable '{name}'.");
            }

            binding.Value = value;
            return true;
        }

        return false;
    }

    public bool TryGet(string name, JsRuntime runtime, out JsValue value)
    {
        var current = this;
        while (current is not null)
        {
            if (current._bindings.TryGetValue(name, out var binding))
            {
                value = binding.Value;
                return true;
            }

            if (current.GlobalObject is not null && current.GlobalObject.HasProperty(name))
            {
                value = current.GlobalObject.GetProperty(name, runtime);
                return true;
            }

            current = current.Parent;
        }

        value = JsValue.Undefined;
        return false;
    }

    public void Set(string name, JsValue value, JsRuntime runtime)
    {
        var current = this;
        JsObject? rootGlobal = null;
        while (current is not null)
        {
            if (current._bindings.TryGetValue(name, out var binding))
            {
                if (binding.IsConst)
                {
                    throw runtime.CreateJsException("TypeError", $"Assignment to constant variable '{name}'.");
                }

                binding.Value = value;
                return;
            }

            if (current.GlobalObject is not null)
            {
                rootGlobal = current.GlobalObject;
                if (current.GlobalObject.HasProperty(name))
                {
                    current.GlobalObject.SetProperty(name, value, runtime);
                    return;
                }
            }

            current = current.Parent;
        }

        // Sloppy mode: assign to global object
        if (rootGlobal is not null)
        {
            rootGlobal.SetProperty(name, value, runtime);
        }
        else
        {
            _bindings[name] = new JsBinding(value, isConst: false);
        }
    }

    public JsValue ResolveThis()
    {
        var current = this;
        while (current is not null)
        {
            if (current.ThisBinding.HasValue)
            {
                return current.ThisBinding.Value;
            }

            if (current.GlobalObject is not null)
            {
                return JsValue.FromObject(current.GlobalObject);
            }

            current = current.Parent;
        }

        return JsValue.Undefined;
    }

    public JsValue? ResolveSuperClass()
    {
        var current = this;
        while (current is not null)
        {
            if (current.SuperClass.HasValue)
            {
                return current.SuperClass.Value;
            }

            current = current.Parent;
        }

        return null;
    }
}

internal enum JsSignalKind
{
    None,
    Return,
    Break,
    Continue,
}

internal readonly record struct JsExecResult(JsValue Value, JsSignalKind Signal = JsSignalKind.None, string? Label = null);

internal sealed class JsPromiseState
{
    public enum StatusKind { Pending, Fulfilled, Rejected }
    public StatusKind Status { get; set; } = StatusKind.Pending;
    public JsValue Value { get; set; } = JsValue.Undefined;
    public List<(JsValue? OnFulfilled, JsValue? OnRejected, Action<JsValue> Resolve, Action<JsValue> Reject)> Reactions { get; } = [];
}

internal sealed class JsTimerEntry
{
    public int Id { get; init; }
    public JsValue Callback { get; init; }
    public JsValue[] Args { get; init; } = [];
    public Action? NativeAction { get; init; }
    public int DelayMs { get; init; }
    public double DueTimeMs { get; set; }
    public long Sequence { get; set; }
    public bool IsInterval { get; init; }
    public bool Cancelled { get; set; }
    public int FireCount { get; set; }
    public bool IsAnimationFrame { get; init; }
}

internal sealed class JsValueBox
{
    public JsValue Value;
    public JsValueBox(JsValue value) => Value = value;
}

internal sealed class JsHeadersStorage
{
    public Dictionary<string, string> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class JsFormDataStorage
{
    public List<(string Name, JsValue Value)> Entries { get; } = [];
}

internal sealed class JsAbortSignalState
{
    public bool Aborted { get; set; }
    public JsValue Reason { get; set; } = JsValue.Undefined;
    public JsValue OnAbort { get; set; } = JsValue.Null;
    public List<JsValue> Listeners { get; } = [];
}

internal sealed class JsXhrState
{
    public int ReadyState { get; set; }
    public string Method { get; set; } = "GET";
    public string Url { get; set; } = string.Empty;
    public bool Async { get; set; } = true;
    public Dictionary<string, string> RequestHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ResponseHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Status { get; set; }
    public string StatusText { get; set; } = string.Empty;
    public string ResponseText { get; set; } = string.Empty;
    public string ResponseType { get; set; } = string.Empty;
    public string ResponseUrl { get; set; } = string.Empty;
    public bool Aborted { get; set; }
    public Dictionary<string, List<JsValue>> Listeners { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class JsSameValueZeroComparer : IEqualityComparer<JsValue>
{
    public static readonly JsSameValueZeroComparer Instance = new();
    public bool Equals(JsValue x, JsValue y) => JsValue.SameValueZero(x, y);
    public int GetHashCode(JsValue obj) => obj.GetHashCode();
}

internal sealed class JsMapStorage
{
    private readonly Dictionary<JsValue, int> _index = new(JsSameValueZeroComparer.Instance);
    private readonly List<(JsValue Key, JsValue Value, bool Alive)> _slots = [];

    public int Count => _index.Count;

    public bool Has(JsValue key) => _index.ContainsKey(key);

    public bool TryGet(JsValue key, out JsValue value)
    {
        if (_index.TryGetValue(key, out var idx))
        {
            value = _slots[idx].Value;
            return true;
        }

        value = JsValue.Undefined;
        return false;
    }

    public void Set(JsValue key, JsValue value)
    {
        if (_index.TryGetValue(key, out var idx))
        {
            _slots[idx] = (_slots[idx].Key, value, true);
            return;
        }

        _index[key] = _slots.Count;
        _slots.Add((key, value, true));
    }

    public bool Delete(JsValue key)
    {
        if (!_index.Remove(key, out var idx))
        {
            return false;
        }

        _slots[idx] = (JsValue.Undefined, JsValue.Undefined, false);
        if (_slots.Count > 64 && _slots.Count > _index.Count * 2)
        {
            Compact();
        }

        return true;
    }

    public void Clear()
    {
        _index.Clear();
        _slots.Clear();
    }

    public List<(JsValue Key, JsValue Value)> SnapshotEntries()
    {
        var result = new List<(JsValue Key, JsValue Value)>(_index.Count);
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (slot.Alive)
            {
                result.Add((slot.Key, slot.Value));
            }
        }

        return result;
    }

    public void CopyKeysTo(List<JsValue> dest)
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (slot.Alive)
            {
                dest.Add(slot.Key);
            }
        }
    }

    public void CopyValuesTo(List<JsValue> dest)
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (slot.Alive)
            {
                dest.Add(slot.Value);
            }
        }
    }

    public void CopyEntryArraysTo(List<JsValue> dest, JsObject arrayPrototype)
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (slot.Alive)
            {
                dest.Add(JsValue.FromArray(new JsArray([slot.Key, slot.Value], arrayPrototype)));
            }
        }
    }

    private void Compact()
    {
        var write = 0;
        for (var read = 0; read < _slots.Count; read++)
        {
            var slot = _slots[read];
            if (slot.Alive)
            {
                if (write != read)
                {
                    _slots[write] = slot;
                    _index[slot.Key] = write;
                }

                write++;
            }
        }

        if (write < _slots.Count)
        {
            _slots.RemoveRange(write, _slots.Count - write);
        }
    }
}

internal sealed class JsSetStorage
{
    private readonly Dictionary<JsValue, int> _index = new(JsSameValueZeroComparer.Instance);
    private readonly List<(JsValue Item, bool Alive)> _slots = [];

    public int Count => _index.Count;

    public bool Has(JsValue item) => _index.ContainsKey(item);

    public void Add(JsValue item)
    {
        if (_index.ContainsKey(item))
        {
            return;
        }

        _index[item] = _slots.Count;
        _slots.Add((item, true));
    }

    public bool Delete(JsValue item)
    {
        if (!_index.Remove(item, out var idx))
        {
            return false;
        }

        _slots[idx] = (JsValue.Undefined, false);
        if (_slots.Count > 64 && _slots.Count > _index.Count * 2)
        {
            Compact();
        }

        return true;
    }

    public void Clear()
    {
        _index.Clear();
        _slots.Clear();
    }

    public List<JsValue> SnapshotItems()
    {
        var result = new List<JsValue>(_index.Count);
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (slot.Alive)
            {
                result.Add(slot.Item);
            }
        }

        return result;
    }

    public void CopyItemsTo(List<JsValue> dest)
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (slot.Alive)
            {
                dest.Add(slot.Item);
            }
        }
    }

    public void CopyEntryArraysTo(List<JsValue> dest, JsObject arrayPrototype)
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (slot.Alive)
            {
                dest.Add(JsValue.FromArray(new JsArray([slot.Item, slot.Item], arrayPrototype)));
            }
        }
    }

    private void Compact()
    {
        var write = 0;
        for (var read = 0; read < _slots.Count; read++)
        {
            var slot = _slots[read];
            if (slot.Alive)
            {
                if (write != read)
                {
                    _slots[write] = slot;
                    _index[slot.Item] = write;
                }

                write++;
            }
        }

        if (write < _slots.Count)
        {
            _slots.RemoveRange(write, _slots.Count - write);
        }
    }
}

public sealed class JsCompiledScriptCache
{
    public const int DefaultMaxEntries = 128;

    private readonly int _maxEntries;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, JsBytecodeChunk Chunk)>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, JsBytecodeChunk Chunk)> _lru = new();

    public JsCompiledScriptCache(int maxEntries = DefaultMaxEntries)
    {
        _maxEntries = Math.Max(1, maxEntries);
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _lru.Clear();
        }
    }

    internal bool TryGet(string code, out JsBytecodeChunk chunk)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(code, out var node))
            {
                if (!ReferenceEquals(_lru.First, node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                }

                chunk = node.Value.Chunk.CloneForRuntime();
                return true;
            }
        }

        chunk = null!;
        return false;
    }

    internal void Set(string code, JsBytecodeChunk chunk)
    {
        var stored = chunk.CloneForRuntime();
        lock (_lock)
        {
            if (_entries.TryGetValue(code, out var existing))
            {
                _lru.Remove(existing);
                existing.Value = (code, stored);
                _lru.AddFirst(existing);
                return;
            }

            if (_entries.Count >= _maxEntries && _lru.Last is { } oldest)
            {
                _entries.Remove(oldest.Value.Key);
                _lru.RemoveLast();
            }

            var node = _lru.AddFirst((code, stored));
            _entries[code] = node;
        }
    }
}

internal sealed class JsRegExpHost
{
    private const int MaxRegexCacheEntries = 512;
    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex> RegexCache = new();
    private static string? _lastPattern;
    private static RegexOptions _lastOptions;
    private static Regex? _lastRegex;

    public string Pattern { get; }
    public string Flags { get; }
    public Regex Regex { get; }
    public bool Global { get; }
    public bool IgnoreCase { get; }
    public bool Multiline { get; }
    public bool DotAll { get; }
    public bool Sticky { get; }
    public int LastIndex { get; set; }

    public JsRegExpHost(string pattern, string flags)
    {
        Pattern = pattern;
        Flags = flags;

        var options = RegexOptions.ECMAScript;
        if (flags.Length > 0)
        {
            Global = flags.Contains('g');
            IgnoreCase = flags.Contains('i');
            Multiline = flags.Contains('m');
            DotAll = flags.Contains('s');
            Sticky = flags.Contains('y');

            if (IgnoreCase)
            {
                options |= RegexOptions.IgnoreCase;
            }

            if (Multiline)
            {
                options |= RegexOptions.Multiline;
            }

            if (DotAll)
            {
                // ECMAScript + Singleline can conflict in .NET RegexOptions; clear ECMAScript when Singleline is used
                options = (options & ~RegexOptions.ECMAScript) | RegexOptions.Singleline;
            }
        }

        if (ReferenceEquals(pattern, Volatile.Read(ref _lastPattern)) && options == _lastOptions && Volatile.Read(ref _lastRegex) is { } fastRegex)
        {
            Regex = fastRegex;
            return;
        }

        var key = (pattern, options);
        if (!RegexCache.TryGetValue(key, out var cached))
        {
            cached = new Regex(pattern, options, TimeSpan.FromMilliseconds(250));
            if (RegexCache.Count >= MaxRegexCacheEntries)
            {
                RegexCache.Clear();
            }

            RegexCache[key] = cached;
        }

        Volatile.Write(ref _lastRegex, cached);
        _lastOptions = options;
        Volatile.Write(ref _lastPattern, pattern);
        Regex = cached;
    }
}

public sealed class JsRuntime
{
    private const int MaxCallDepth = 2048;
    private const int MaxTimers = 1024;
    private const int MaxMacrotasks = 4096;
    private const int MaxScriptCacheEntries = 256;
    public const double DefaultMaxTimerAdvanceMs = 250.0;

    public bool UseBytecodeVm { get; set; } = true;

    public JsObject GlobalObject { get; }
    public JsEnvironment GlobalEnvironment { get; }
    public JsHostCallbacks Host { get; set; }
    public List<JsConsoleEntry> ConsoleLogs { get; } = [];
    public int MaxSteps { get; set; }
    public int StepCount { get; private set; }

    public JsObject ObjectPrototype { get; }
    public JsObject FunctionPrototype { get; }
    public JsObject ArrayPrototype { get; }
    public JsObject StringPrototype { get; }
    public JsObject NumberPrototype { get; }
    public JsObject BooleanPrototype { get; }
    public JsObject RegExpPrototype { get; }
    public JsObject DatePrototype { get; }
    public JsObject ErrorPrototype { get; }
    public JsObject PromisePrototype { get; }
    public JsObject MapPrototype { get; }
    public JsObject SetPrototype { get; }
    public JsObject SymbolPrototype { get; }
    public JsObject ArrayBufferPrototype { get; }
    public JsObject TypedArrayPrototype { get; }
    public JsObject HeadersPrototype { get; }
    public JsObject FormDataPrototype { get; }
    public JsObject AbortSignalPrototype { get; }

    internal JsSymbol SymbolIterator { get; private set; } = null!;
    internal JsSymbol? SymbolMatch { get; private set; }
    private readonly Dictionary<string, JsObject> _blobObjectUrls = new(StringComparer.Ordinal);
    private readonly List<JsObject> _performanceEntries = [];

    private int _callDepth;
    private bool _inDrain;
    private long _drainTotalSteps;
    private readonly Queue<Action> _microtasks = new();
    private readonly List<JsTimerEntry> _timers = [];
    private int _nextTimerId = 1;
    private long _nextTimerSeq;
    private double _virtualTimeMs;
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();
    private readonly double _timeOriginMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly Random _random = new();

    private readonly Dictionary<string, JsSymbol> _globalSymbolsByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<JsSymbol, string> _globalSymbolKeys = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, JsSymbol> _symbolsByPropKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsObject> _errorPrototypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsBytecodeChunk> _scriptCache = new(StringComparer.Ordinal);
    private readonly JsCompiledScriptCache? _sharedScriptCache;
    private readonly List<PendingAsyncFetch> _pendingAsyncFetches = [];
    private readonly BytecodeVm _vm;

    private sealed record PendingAsyncFetch(
        Task<JsFetchResponse> Task,
        Action<JsFetchResponse> OnSuccess,
        Action<Exception> OnError);

    public JsRuntime(
        JsHostCallbacks? host = null,
        int maxSteps = 500_000,
        JsCompiledScriptCache? sharedScriptCache = null)
    {
        Host = host ?? new JsHostCallbacks();
        MaxSteps = maxSteps;
        _sharedScriptCache = sharedScriptCache;

        ObjectPrototype = new JsObject(null) { ClassName = "Object", IsPrototypeObject = true };
        FunctionPrototype = new JsObject(ObjectPrototype) { ClassName = "Function", IsPrototypeObject = true };
        ArrayPrototype = new JsObject(ObjectPrototype) { ClassName = "Array", IsPrototypeObject = true };
        StringPrototype = new JsObject(ObjectPrototype) { ClassName = "String", IsPrototypeObject = true };
        NumberPrototype = new JsObject(ObjectPrototype) { ClassName = "Number", IsPrototypeObject = true };
        BooleanPrototype = new JsObject(ObjectPrototype) { ClassName = "Boolean", IsPrototypeObject = true };
        RegExpPrototype = new JsObject(ObjectPrototype) { ClassName = "RegExp", IsPrototypeObject = true };
        DatePrototype = new JsObject(ObjectPrototype) { ClassName = "Date", IsPrototypeObject = true };
        ErrorPrototype = new JsObject(ObjectPrototype) { ClassName = "Error", IsPrototypeObject = true };
        PromisePrototype = new JsObject(ObjectPrototype) { ClassName = "Promise", IsPrototypeObject = true };
        MapPrototype = new JsObject(ObjectPrototype) { ClassName = "Map", IsPrototypeObject = true };
        SetPrototype = new JsObject(ObjectPrototype) { ClassName = "Set", IsPrototypeObject = true };
        SymbolPrototype = new JsObject(ObjectPrototype) { ClassName = "Symbol", IsPrototypeObject = true };
        ArrayBufferPrototype = new JsObject(ObjectPrototype) { ClassName = "ArrayBuffer", IsPrototypeObject = true };
        TypedArrayPrototype = new JsObject(ObjectPrototype) { ClassName = "TypedArray", IsPrototypeObject = true };
        HeadersPrototype = new JsObject(ObjectPrototype) { ClassName = "Headers", IsPrototypeObject = true };
        FormDataPrototype = new JsObject(ObjectPrototype) { ClassName = "FormData", IsPrototypeObject = true };
        AbortSignalPrototype = new JsObject(ObjectPrototype) { ClassName = "AbortSignal", IsPrototypeObject = true };

        GlobalObject = new JsObject(ObjectPrototype) { ClassName = "Window" };
        GlobalEnvironment = new JsEnvironment(parent: null, isFunctionScope: true, globalObject: GlobalObject);
        _vm = new BytecodeVm(this);

        RegisterBuiltins();
    }

    public void ResetSteps() => StepCount = 0;

    internal void TickStep()
    {
        if (++StepCount > MaxSteps)
        {
            throw CreateJsException("RangeError", $"Maximum execution steps ({MaxSteps}) exceeded.");
        }
    }

    public JsValue Evaluate(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return JsValue.Undefined;
        }

        if (_callDepth == 0)
        {
            StepCount = 0;
        }
        if (UseBytecodeVm)
        {
            if (!_scriptCache.TryGetValue(code, out var chunk))
            {
                if (_sharedScriptCache is not null && _sharedScriptCache.TryGet(code, out var shared))
                {
                    chunk = shared;
                }
                else
                {
                    var vmParser = new JsParser(code);
                    var vmProgram = vmParser.ParseProgram();
                    chunk = BytecodeCompiler.CompileScript(vmProgram);
                    _sharedScriptCache?.Set(code, chunk);
                }

                if (_scriptCache.Count >= MaxScriptCacheEntries)
                {
                    _scriptCache.Clear();
                }

                _scriptCache[code] = chunk;
            }

            return _vm.ExecuteScript(chunk);
        }

        var parser = new JsParser(code);
        var program = parser.ParseProgram();
        HoistDeclarations(program, GlobalEnvironment);

        var lastValue = JsValue.Undefined;
        foreach (var stmt in program)
        {
            var res = ExecStmt(stmt, GlobalEnvironment);
            if (!res.Value.IsUndefined)
            {
                lastValue = res.Value;
            }
            else if (stmt is JsExprStmt)
            {
                lastValue = res.Value;
            }

            if (res.Signal == JsSignalKind.Return)
            {
                lastValue = res.Value;
                break;
            }
        }

        return lastValue;
    }

    internal JsExecResult ExecStmtFallback(JsStmt stmt, JsEnvironment env) => ExecStmt(stmt, env);

    internal JsValue EvalExprFallback(JsExpr expr, JsEnvironment env) => EvalExpr(expr, env);

    internal void DefineAccessorOnObject(JsObject target, string key, JsValue fnVal, bool isGetter, bool enumerable)
    {
        if (!target.TryGetOwnDescriptor(key, out var existing) || existing is null || !existing.IsAccessor)
        {
            var desc = new JsPropertyDescriptor
            {
                Getter = isGetter ? fnVal : null,
                Setter = isGetter ? null : fnVal,
                Enumerable = enumerable,
                Configurable = true,
            };
            target.DefineProperty(key, desc);
        }
        else
        {
            var desc = new JsPropertyDescriptor
            {
                Getter = isGetter ? fnVal : existing.Getter,
                Setter = isGetter ? existing.Setter : fnVal,
                Enumerable = existing.Enumerable,
                Configurable = existing.Configurable,
            };
            target.DefineProperty(key, desc);
        }
    }

    public void EnqueueMicrotask(Action action) => _microtasks.Enqueue(action);

    public void EnqueueMacrotask(Action action)
    {
        if (_timers.Count >= MaxMacrotasks)
        {
            return;
        }

        _timers.Add(new JsTimerEntry
        {
            Id = 0,
            NativeAction = action,
            DelayMs = 0,
            DueTimeMs = _virtualTimeMs,
            Sequence = ++_nextTimerSeq,
            IsInterval = false,
        });
    }

    private void BeginDrainTurn()
    {
        _drainTotalSteps += StepCount;
        StepCount = 0;
        var drainLimit = Math.Max((long)MaxSteps * 10L, (long)MaxSteps);
        if (_drainTotalSteps > drainLimit)
        {
            throw CreateJsException("RangeError", $"Maximum execution steps ({drainLimit}) exceeded.");
        }
    }

    internal bool HasPendingAsyncFetches => _pendingAsyncFetches.Count > 0;

    internal void EnqueueAsyncFetch(
        Task<JsFetchResponse> task,
        Action<JsFetchResponse> onSuccess,
        Action<Exception> onError)
    {
        _pendingAsyncFetches.Add(new PendingAsyncFetch(task, onSuccess, onError));
    }

    internal int DrainCompletedAsyncFetches()
    {
        if (_pendingAsyncFetches.Count == 0)
        {
            return 0;
        }

        List<PendingAsyncFetch>? completed = null;
        for (var i = _pendingAsyncFetches.Count - 1; i >= 0; i--)
        {
            var entry = _pendingAsyncFetches[i];
            if (entry.Task.IsCompleted)
            {
                completed ??= [];
                completed.Add(entry);
                _pendingAsyncFetches.RemoveAt(i);
            }
        }

        if (completed is null)
        {
            return 0;
        }

        completed.Reverse();
        var ownsDrain = !_inDrain;
        if (ownsDrain)
        {
            _inDrain = true;
            StepCount = 0;
            _drainTotalSteps = 0;
        }

        try
        {
            for (var i = 0; i < completed.Count; i++)
            {
                var entry = completed[i];
                BeginDrainTurn();
                try
                {
                    if (entry.Task.IsCompletedSuccessfully)
                    {
                        entry.OnSuccess(entry.Task.Result);
                    }
                    else if (entry.Task.IsFaulted)
                    {
                        entry.OnError(entry.Task.Exception?.InnerException ?? entry.Task.Exception ?? new Exception("Fetch failed"));
                    }
                    else
                    {
                        entry.OnError(new TaskCanceledException(entry.Task));
                    }
                }
                catch (Exception ex)
                {
                    var consoleEntry = new JsConsoleEntry("error", $"Async fetch callback error: {ex.Message}", DateTimeOffset.UtcNow);
                    ConsoleLogs.Add(consoleEntry);
                    Host.OnConsole?.Invoke(consoleEntry);
                }
            }
        }
        finally
        {
            if (ownsDrain)
            {
                _drainTotalSteps += StepCount;
                _inDrain = false;
            }
        }

        return completed.Count;
    }

    internal async Task WaitForAnyPendingAsyncFetchAsync(CancellationToken ct = default)
    {
        var count = _pendingAsyncFetches.Count;
        if (count == 0)
        {
            return;
        }

        var tasks = new Task[count];
        for (var i = 0; i < count; i++)
        {
            var t = _pendingAsyncFetches[i].Task;
            if (t.IsCompleted)
            {
                return;
            }

            tasks[i] = t;
        }

        await Task.WhenAny(tasks).WaitAsync(ct).ConfigureAwait(false);
    }

    public void DrainMicrotasks()
    {
        var ownsDrain = !_inDrain;
        if (ownsDrain)
        {
            _inDrain = true;
            StepCount = 0;
            _drainTotalSteps = 0;
        }

        try
        {
            DrainCompletedAsyncFetches();

            var guard = 0;
            while (_microtasks.Count > 0 && guard < 10_000)
            {
                guard++;
                BeginDrainTurn();
                var task = _microtasks.Dequeue();
                task();
            }
        }
        finally
        {
            if (ownsDrain)
            {
                _drainTotalSteps += StepCount;
                _inDrain = false;
            }
        }
    }

    public void DrainMicrotasksAndTimers() => DrainMicrotasksAndTimers(256, DefaultMaxTimerAdvanceMs);

    public void DrainMicrotasksAndTimers(int maxTurns) => DrainMicrotasksAndTimers(maxTurns, DefaultMaxTimerAdvanceMs);

    public void DrainMicrotasksAndTimers(int maxTurns, double maxAdvanceMs)
    {
        var ownsDrain = !_inDrain;
        if (ownsDrain)
        {
            _inDrain = true;
            StepCount = 0;
            _drainTotalSteps = 0;
        }

        try
        {
            var deadlineMs = double.IsPositiveInfinity(maxAdvanceMs)
                ? double.PositiveInfinity
                : _virtualTimeMs + Math.Max(0.0, maxAdvanceMs);

            DrainMicrotasks();

            var ticks = 0;
            while (ticks < maxTurns)
            {
                if (!StepNextTimer(allowIntervals: true, maxDueTimeMs: deadlineMs))
                {
                    break;
                }

                ticks++;
            }

            _timers.RemoveAll(t => t.Cancelled);
        }
        finally
        {
            if (ownsDrain)
            {
                _drainTotalSteps += StepCount;
                _inDrain = false;
            }
        }
    }

    public bool HasPendingDueTasks(double maxAdvanceMs = DefaultMaxTimerAdvanceMs)
    {
        if (_microtasks.Count > 0)
        {
            return true;
        }

        var deadlineMs = double.IsPositiveInfinity(maxAdvanceMs)
            ? double.PositiveInfinity
            : _virtualTimeMs + Math.Max(0.0, maxAdvanceMs);

        for (var i = 0; i < _timers.Count; i++)
        {
            var entry = _timers[i];
            if (entry.Cancelled)
            {
                continue;
            }

            if (entry.IsInterval && entry.FireCount >= 1)
            {
                continue;
            }

            if (entry.DueTimeMs <= deadlineMs)
            {
                return true;
            }
        }

        return false;
    }

    private bool StepNextTimer(bool allowIntervals, double maxDueTimeMs)
    {
        JsTimerEntry? next = null;
        for (var i = 0; i < _timers.Count; i++)
        {
            var entry = _timers[i];
            if (entry.Cancelled)
            {
                continue;
            }

            if (entry.IsInterval && (!allowIntervals || entry.FireCount >= 1))
            {
                continue;
            }

            if (entry.DueTimeMs > maxDueTimeMs)
            {
                continue;
            }

            if (next is null ||
                entry.DueTimeMs < next.DueTimeMs ||
                (entry.DueTimeMs == next.DueTimeMs && entry.Sequence < next.Sequence))
            {
                next = entry;
            }
        }

        if (next is null)
        {
            return false;
        }

        _virtualTimeMs = Math.Max(_virtualTimeMs, next.DueTimeMs);
        next.FireCount++;
        if (next.IsInterval)
        {
            next.DueTimeMs = _virtualTimeMs + Math.Max(1, next.DelayMs);
            next.Sequence = ++_nextTimerSeq;
        }
        else
        {
            next.Cancelled = true;
            _timers.Remove(next);
        }

        BeginDrainTurn();

        if (next.NativeAction is not null)
        {
            next.NativeAction();
        }
        else
        {
            var args = next.IsAnimationFrame
                ? [JsValue.FromNumber(GetPerformanceNow())]
                : next.Args;

            if (next.Callback.IsCallable)
            {
                Call(next.Callback, JsValue.FromObject(GlobalObject), args);
            }
            else if (next.Callback.IsString)
            {
                Evaluate(next.Callback.StringValue!);
            }
        }

        DrainMicrotasks();
        return true;
    }

    private double GetPerformanceNow() =>
        Stopwatch.GetElapsedTime(_startTimestamp).TotalMilliseconds;

    public string ToPropertyKey(JsValue value)
    {
        if (value.Kind == JsValueKind.Symbol && value.SymbolValue is { } sym)
        {
            _symbolsByPropKey[sym.PropertyKey] = sym;
            return sym.PropertyKey;
        }

        return ToJsString(value);
    }

    public JsValue PropertyKeyToJsValue(string key)
    {
        if (key.StartsWith('\0') && _symbolsByPropKey.TryGetValue(key, out var sym))
        {
            return JsValue.FromSymbol(sym);
        }

        return JsValue.FromString(key);
    }

    // ---------- Statement Execution ----------

    private void HoistDeclarations(IReadOnlyList<JsStmt> statements, JsEnvironment env)
    {
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case JsFunctionDeclStmt fn:
                {
                    var func = new JsFunction(fn.Name, fn.Params, fn.Body, env, FunctionPrototype, ObjectPrototype, isArrow: false, isAsync: fn.IsAsync);
                    env.DefineVar(fn.Name, JsValue.FromFunction(func));
                    break;
                }
                case JsVarDeclStmt { Kind: JsVarKind.Var } vd:
                {
                    foreach (var d in vd.Declarators)
                    {
                        HoistPatternVar(d.Pattern, env);
                    }

                    break;
                }
                case JsBlockStmt blk:
                    HoistVarOnly(blk.Statements, env);
                    break;
                case JsIfStmt ifs:
                    HoistVarOnly([ifs.Consequent], env);
                    if (ifs.Alternate is not null)
                    {
                        HoistVarOnly([ifs.Alternate], env);
                    }

                    break;
                case JsForStmt fors:
                    if (fors.Init is JsVarDeclStmt { Kind: JsVarKind.Var } fvd)
                    {
                        foreach (var d in fvd.Declarators)
                        {
                            HoistPatternVar(d.Pattern, env);
                        }
                    }

                    HoistVarOnly([fors.Body], env);
                    break;
                case JsForInStmt { VarKind: JsVarKind.Var } fin:
                    HoistPatternVar(fin.Left, env);
                    HoistVarOnly([fin.Body], env);
                    break;
                case JsForOfStmt { VarKind: JsVarKind.Var } fof:
                    HoistPatternVar(fof.Left, env);
                    HoistVarOnly([fof.Body], env);
                    break;
                case JsWhileStmt wh:
                    HoistVarOnly([wh.Body], env);
                    break;
                case JsDoWhileStmt dw:
                    HoistVarOnly([dw.Body], env);
                    break;
                case JsTryStmt tr:
                    HoistVarOnly(tr.Block, env);
                    if (tr.CatchBlock is not null)
                    {
                        HoistVarOnly(tr.CatchBlock, env);
                    }

                    if (tr.FinallyBlock is not null)
                    {
                        HoistVarOnly(tr.FinallyBlock, env);
                    }

                    break;
            }
        }
    }

    private void HoistVarOnly(IReadOnlyList<JsStmt> statements, JsEnvironment env)
    {
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case JsVarDeclStmt { Kind: JsVarKind.Var } vd:
                    foreach (var d in vd.Declarators)
                    {
                        HoistPatternVar(d.Pattern, env);
                    }

                    break;
                case JsBlockStmt blk:
                    HoistVarOnly(blk.Statements, env);
                    break;
                case JsIfStmt ifs:
                    HoistVarOnly([ifs.Consequent], env);
                    if (ifs.Alternate is not null)
                    {
                        HoistVarOnly([ifs.Alternate], env);
                    }

                    break;
                case JsWhileStmt wh:
                    HoistVarOnly([wh.Body], env);
                    break;
                case JsDoWhileStmt dw:
                    HoistVarOnly([dw.Body], env);
                    break;
                case JsForStmt fs:
                    if (fs.Init is JsVarDeclStmt { Kind: JsVarKind.Var } fvd)
                    {
                        foreach (var d in fvd.Declarators)
                        {
                            HoistPatternVar(d.Pattern, env);
                        }
                    }

                    HoistVarOnly([fs.Body], env);
                    break;
                case JsTryStmt tr:
                    HoistVarOnly(tr.Block, env);
                    if (tr.CatchBlock is not null)
                    {
                        HoistVarOnly(tr.CatchBlock, env);
                    }

                    if (tr.FinallyBlock is not null)
                    {
                        HoistVarOnly(tr.FinallyBlock, env);
                    }

                    break;
            }
        }
    }

    private static void HoistPatternVar(JsPattern pattern, JsEnvironment env)
    {
        switch (pattern)
        {
            case JsIdentPattern id:
                env.DefineVar(id.Name, JsValue.Undefined);
                break;
            case JsDefaultPattern dp:
                HoistPatternVar(dp.Pattern, env);
                break;
            case JsArrayPattern ap:
                foreach (var el in ap.Elements)
                {
                    if (el is not null)
                    {
                        HoistPatternVar(el, env);
                    }
                }

                if (ap.Rest is not null)
                {
                    HoistPatternVar(ap.Rest, env);
                }

                break;
            case JsObjectPattern op:
                foreach (var prop in op.Properties)
                {
                    HoistPatternVar(prop.Target, env);
                }

                if (op.RestName is not null)
                {
                    env.DefineVar(op.RestName, JsValue.Undefined);
                }

                break;
        }
    }

    private JsExecResult ExecBlock(IReadOnlyList<JsStmt> statements, JsEnvironment env, bool createBlockScope = true)
    {
        var scope = createBlockScope ? new JsEnvironment(env) : env;
        var last = JsValue.Undefined;
        foreach (var stmt in statements)
        {
            var res = ExecStmt(stmt, scope);
            if (res.Signal != JsSignalKind.None)
            {
                return res;
            }

            last = res.Value;
        }

        return new JsExecResult(last);
    }

    private JsExecResult ExecStmt(JsStmt stmt, JsEnvironment env, string? activeLabel = null)
    {
        TickStep();
        switch (stmt)
        {
            case JsEmptyStmt:
                return new JsExecResult(JsValue.Undefined);

            case JsExprStmt es:
                return new JsExecResult(EvalExpr(es.Expression, env));

            case JsBlockStmt blk:
                return ExecBlock(blk.Statements, env, createBlockScope: true);

            case JsLabeledStmt lbl:
            {
                var res = ExecStmt(lbl.Body, env, lbl.Label);
                if (res.Signal == JsSignalKind.Break && res.Label == lbl.Label)
                {
                    return new JsExecResult(res.Value);
                }

                return res;
            }

            case JsVarDeclStmt vd:
            {
                foreach (var decl in vd.Declarators)
                {
                    var val = decl.Init is not null ? EvalExpr(decl.Init, env) : JsValue.Undefined;
                    BindPattern(decl.Pattern, val, vd.Kind, env);
                }

                return new JsExecResult(JsValue.Undefined);
            }

            case JsFunctionDeclStmt fn:
            {
                // Already hoisted in function/global scope; ensure block-scoped functions work too
                var func = new JsFunction(fn.Name, fn.Params, fn.Body, env, FunctionPrototype, ObjectPrototype, isArrow: false, isAsync: fn.IsAsync);
                env.DefineVar(fn.Name, JsValue.FromFunction(func));
                return new JsExecResult(JsValue.Undefined);
            }

            case JsClassDeclStmt cls:
            {
                var clsVal = EvalClass(cls.Name, cls.SuperClass, cls.Members, env);
                env.DefineLet(cls.Name, clsVal);
                return new JsExecResult(JsValue.Undefined);
            }

            case JsIfStmt ifs:
            {
                if (EvalExpr(ifs.Test, env).ToBoolean())
                {
                    return ExecStmt(ifs.Consequent, env);
                }

                if (ifs.Alternate is not null)
                {
                    return ExecStmt(ifs.Alternate, env);
                }

                return new JsExecResult(JsValue.Undefined);
            }

            case JsWhileStmt wh:
            {
                var last = JsValue.Undefined;
                while (EvalExpr(wh.Test, env).ToBoolean())
                {
                    TickStep();
                    var res = ExecStmt(wh.Body, env);
                    last = res.Value;
                    if (res.Signal == JsSignalKind.Break)
                    {
                        if (res.Label is null || res.Label == activeLabel)
                        {
                            break;
                        }

                        return res;
                    }

                    if (res.Signal == JsSignalKind.Continue)
                    {
                        if (res.Label is null || res.Label == activeLabel)
                        {
                            continue;
                        }

                        return res;
                    }

                    if (res.Signal == JsSignalKind.Return)
                    {
                        return res;
                    }
                }

                return new JsExecResult(last);
            }

            case JsDoWhileStmt dw:
            {
                var last = JsValue.Undefined;
                do
                {
                    TickStep();
                    var res = ExecStmt(dw.Body, env);
                    last = res.Value;
                    if (res.Signal == JsSignalKind.Break)
                    {
                        if (res.Label is null || res.Label == activeLabel)
                        {
                            break;
                        }

                        return res;
                    }

                    if (res.Signal == JsSignalKind.Continue)
                    {
                        if (res.Label is not null && res.Label != activeLabel)
                        {
                            return res;
                        }
                    }

                    if (res.Signal == JsSignalKind.Return)
                    {
                        return res;
                    }
                }
                while (EvalExpr(dw.Test, env).ToBoolean());

                return new JsExecResult(last);
            }

            case JsForStmt fs:
            {
                var loopEnv = new JsEnvironment(env);
                if (fs.Init is not null)
                {
                    ExecStmt(fs.Init, loopEnv);
                }

                var perIterLet = fs.Init is JsVarDeclStmt { Kind: JsVarKind.Let };
                var last = JsValue.Undefined;
                while (fs.Test is null || EvalExpr(fs.Test, loopEnv).ToBoolean())
                {
                    TickStep();
                    var iterEnv = perIterLet ? loopEnv.CloneShallow() : loopEnv;
                    var res = ExecStmt(fs.Body, iterEnv);
                    last = res.Value;
                    if (res.Signal == JsSignalKind.Break)
                    {
                        if (res.Label is null || res.Label == activeLabel)
                        {
                            break;
                        }

                        return res;
                    }

                    if (res.Signal == JsSignalKind.Continue)
                    {
                        if (res.Label is not null && res.Label != activeLabel)
                        {
                            return res;
                        }
                    }

                    if (res.Signal == JsSignalKind.Return)
                    {
                        return res;
                    }

                    if (perIterLet)
                    {
                        loopEnv = iterEnv.CloneShallow();
                    }

                    if (fs.Update is not null)
                    {
                        EvalExpr(fs.Update, loopEnv);
                    }
                }

                return new JsExecResult(last);
            }

            case JsForInStmt fin:
            {
                var right = EvalExpr(fin.Right, env);
                if (right.IsNullOrUndefined)
                {
                    return new JsExecResult(JsValue.Undefined);
                }

                var keys = new List<string>();
                if (right.IsString)
                {
                    for (var i = 0; i < right.StringValue!.Length; i++)
                    {
                        keys.Add(i.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else if (right.AsObject is { } obj)
                {
                    keys.AddRange(obj.AllEnumerableKeys());
                }

                var last = JsValue.Undefined;
                foreach (var key in keys)
                {
                    TickStep();
                    var iterEnv = new JsEnvironment(env);
                    var jsKey = JsValue.FromString(key);
                    if (fin.VarKind.HasValue)
                    {
                        BindPattern(fin.Left, jsKey, fin.VarKind.Value, iterEnv);
                    }
                    else if (fin.LeftExpr is not null)
                    {
                        AssignTarget(fin.LeftExpr, jsKey, env);
                    }

                    var res = ExecStmt(fin.Body, iterEnv);
                    last = res.Value;
                    if (res.Signal == JsSignalKind.Break)
                    {
                        if (res.Label is null || res.Label == activeLabel)
                        {
                            break;
                        }

                        return res;
                    }

                    if (res.Signal == JsSignalKind.Continue)
                    {
                        if (res.Label is null || res.Label == activeLabel)
                        {
                            continue;
                        }

                        return res;
                    }

                    if (res.Signal == JsSignalKind.Return)
                    {
                        return res;
                    }
                }

                return new JsExecResult(last);
            }

            case JsForOfStmt fof:
            {
                var right = EvalExpr(fof.Right, env);
                var items = GetIterableValues(right);
                var last = JsValue.Undefined;
                foreach (var item in items)
                {
                    TickStep();
                    var iterEnv = new JsEnvironment(env);
                    if (fof.VarKind.HasValue)
                    {
                        BindPattern(fof.Left, item, fof.VarKind.Value, iterEnv);
                    }
                    else if (fof.LeftExpr is not null)
                    {
                        AssignTarget(fof.LeftExpr, item, env);
                    }

                    var res = ExecStmt(fof.Body, iterEnv);
                    last = res.Value;
                    if (res.Signal == JsSignalKind.Break)
                    {
                        if (res.Label is null || res.Label == activeLabel)
                        {
                            break;
                        }

                        return res;
                    }

                    if (res.Signal == JsSignalKind.Continue)
                    {
                        if (res.Label is null || res.Label == activeLabel)
                        {
                            continue;
                        }

                        return res;
                    }

                    if (res.Signal == JsSignalKind.Return)
                    {
                        return res;
                    }
                }

                return new JsExecResult(last);
            }

            case JsSwitchStmt sw:
            {
                var disc = EvalExpr(sw.Discriminant, env);
                var switchEnv = new JsEnvironment(env);
                var matchedIndex = -1;
                var defaultIndex = -1;

                for (var i = 0; i < sw.Cases.Count; i++)
                {
                    var c = sw.Cases[i];
                    if (c.Test is null)
                    {
                        defaultIndex = i;
                    }
                    else if (matchedIndex < 0 && JsValue.StrictEquals(disc, EvalExpr(c.Test, switchEnv)))
                    {
                        matchedIndex = i;
                        break;
                    }
                }

                var startIdx = matchedIndex >= 0 ? matchedIndex : defaultIndex;
                var last = JsValue.Undefined;
                if (startIdx >= 0)
                {
                    for (var i = startIdx; i < sw.Cases.Count; i++)
                    {
                        foreach (var s in sw.Cases[i].Consequent)
                        {
                            var res = ExecStmt(s, switchEnv);
                            last = res.Value;
                            if (res.Signal == JsSignalKind.Break)
                            {
                                if (res.Label is null || res.Label == activeLabel)
                                {
                                    return new JsExecResult(last);
                                }

                                return res;
                            }

                            if (res.Signal != JsSignalKind.None)
                            {
                                return res;
                            }
                        }
                    }
                }

                return new JsExecResult(last);
            }

            case JsBreakStmt brk:
                return new JsExecResult(JsValue.Undefined, JsSignalKind.Break, brk.Label);

            case JsContinueStmt cont:
                return new JsExecResult(JsValue.Undefined, JsSignalKind.Continue, cont.Label);

            case JsReturnStmt ret:
                return new JsExecResult(ret.Argument is not null ? EvalExpr(ret.Argument, env) : JsValue.Undefined, JsSignalKind.Return);

            case JsThrowStmt thr:
                throw new JsException(EvalExpr(thr.Argument, env));

            case JsTryStmt tr:
            {
                JsExecResult result = new(JsValue.Undefined);
                JsException? pendingException = null;
                try
                {
                    result = ExecBlock(tr.Block, env, createBlockScope: true);
                }
                catch (JsException ex)
                {
                    if (tr.CatchBlock is not null)
                    {
                        var catchEnv = new JsEnvironment(env);
                        if (tr.CatchParam is not null)
                        {
                            BindPattern(tr.CatchParam, ex.ThrownValue, JsVarKind.Let, catchEnv);
                        }

                        try
                        {
                            result = ExecBlock(tr.CatchBlock, catchEnv, createBlockScope: false);
                        }
                        catch (JsException catchEx)
                        {
                            pendingException = catchEx;
                        }
                    }
                    else
                    {
                        pendingException = ex;
                    }
                }

                if (tr.FinallyBlock is not null)
                {
                    var finRes = ExecBlock(tr.FinallyBlock, env, createBlockScope: true);
                    if (finRes.Signal != JsSignalKind.None)
                    {
                        return finRes;
                    }
                }

                if (pendingException is not null)
                {
                    throw pendingException;
                }

                return result;
            }

            default:
                return new JsExecResult(JsValue.Undefined);
        }
    }

    private void BindPattern(JsPattern pattern, JsValue value, JsVarKind kind, JsEnvironment env)
    {
        switch (pattern)
        {
            case JsIdentPattern id:
                if (kind == JsVarKind.Var)
                {
                    env.DefineVar(id.Name, value);
                }
                else
                {
                    env.DefineLet(id.Name, value, isConst: kind == JsVarKind.Const);
                }

                break;

            case JsDefaultPattern dp:
                var effective = value.IsUndefined ? EvalExpr(dp.DefaultValue, env) : value;
                BindPattern(dp.Pattern, effective, kind, env);
                break;

            case JsArrayPattern ap:
            {
                var items = GetIterableValues(value);
                for (var i = 0; i < ap.Elements.Count; i++)
                {
                    var elPat = ap.Elements[i];
                    if (elPat is null)
                    {
                        continue;
                    }

                    var itemVal = i < items.Count ? items[i] : JsValue.Undefined;
                    BindPattern(elPat, itemVal, kind, env);
                }

                if (ap.Rest is not null)
                {
                    var restArr = new JsArray(ArrayPrototype);
                    for (var i = ap.Elements.Count; i < items.Count; i++)
                    {
                        restArr.Items.Add(items[i]);
                    }

                    BindPattern(ap.Rest, JsValue.FromArray(restArr), kind, env);
                }

                break;
            }

            case JsObjectPattern op:
            {
                if (value.IsNullOrUndefined)
                {
                    throw CreateJsException("TypeError", "Cannot destructure null or undefined.");
                }

                var usedKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in op.Properties)
                {
                    var key = prop.ComputedKey is not null ? ToPropertyKey(EvalExpr(prop.ComputedKey, env)) : prop.Key;
                    usedKeys.Add(key);
                    var propVal = GetMemberValue(value, key);
                    BindPattern(prop.Target, propVal, kind, env);
                }

                if (op.RestName is not null)
                {
                    var restObj = new JsObject(ObjectPrototype);
                    if (value.AsObject is { } srcObj)
                    {
                        foreach (var k in srcObj.OwnEnumerableKeys())
                        {
                            if (!usedKeys.Contains(k))
                            {
                                restObj.SetProperty(k, srcObj.GetProperty(k, this), this);
                            }
                        }
                    }

                    BindPattern(new JsIdentPattern(op.RestName), JsValue.FromObject(restObj), kind, env);
                }

                break;
            }
        }
    }

    private void AssignPattern(JsPattern pattern, JsValue value, JsEnvironment env)
    {
        switch (pattern)
        {
            case JsIdentPattern id:
                env.Set(id.Name, value, this);
                break;
            case JsDefaultPattern dp:
                AssignPattern(dp.Pattern, value.IsUndefined ? EvalExpr(dp.DefaultValue, env) : value, env);
                break;
            case JsArrayPattern ap:
            {
                var items = GetIterableValues(value);
                for (var i = 0; i < ap.Elements.Count; i++)
                {
                    var el = ap.Elements[i];
                    if (el is not null)
                    {
                        AssignPattern(el, i < items.Count ? items[i] : JsValue.Undefined, env);
                    }
                }

                if (ap.Rest is not null)
                {
                    var restArr = new JsArray(ArrayPrototype);
                    for (var i = ap.Elements.Count; i < items.Count; i++)
                    {
                        restArr.Items.Add(items[i]);
                    }

                    AssignPattern(ap.Rest, JsValue.FromArray(restArr), env);
                }

                break;
            }
            case JsObjectPattern op:
            {
                var used = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in op.Properties)
                {
                    var key = prop.ComputedKey is not null ? ToPropertyKey(EvalExpr(prop.ComputedKey, env)) : prop.Key;
                    used.Add(key);
                    AssignPattern(prop.Target, GetMemberValue(value, key), env);
                }

                if (op.RestName is not null)
                {
                    var restObj = new JsObject(ObjectPrototype);
                    if (value.AsObject is { } srcObj)
                    {
                        foreach (var k in srcObj.OwnEnumerableKeys())
                        {
                            if (!used.Contains(k))
                            {
                                restObj.SetProperty(k, srcObj.GetProperty(k, this), this);
                            }
                        }
                    }

                    env.Set(op.RestName, JsValue.FromObject(restObj), this);
                }

                break;
            }
        }
    }

    // ---------- Expression Evaluation ----------

    private JsValue EvalExpr(JsExpr expr, JsEnvironment env)
    {
        TickStep();
        switch (expr)
        {
            case JsLiteralExpr lit:
                return lit.Value;

            case JsRegexExpr re:
                return CreateRegExp(re.Pattern, re.Flags);

            case JsIdentExpr id:
            {
                if (id.Name == "undefined")
                {
                    return JsValue.Undefined;
                }

                if (env.TryGet(id.Name, this, out var val))
                {
                    return val;
                }

                throw CreateJsException("ReferenceError", $"{id.Name} is not defined");
            }

            case JsThisExpr:
                return env.ResolveThis();

            case JsSuperExpr:
                return env.ResolveSuperClass() ?? JsValue.Undefined;

            case JsTemplateExpr tmpl:
            {
                var sb = new StringBuilder();
                for (var i = 0; i < tmpl.Quasis.Count; i++)
                {
                    sb.Append(tmpl.Quasis[i]);
                    if (i < tmpl.Expressions.Count)
                    {
                        sb.Append(ToJsString(EvalExpr(tmpl.Expressions[i], env)));
                    }
                }

                return JsValue.FromString(sb.ToString());
            }

            case JsArrayExpr arr:
            {
                var jsArr = new JsArray(ArrayPrototype);
                foreach (var el in arr.Elements)
                {
                    if (el is null)
                    {
                        jsArr.Items.Add(JsValue.Undefined);
                    }
                    else if (el is JsSpreadExpr sp)
                    {
                        var spreadVal = EvalExpr(sp.Argument, env);
                        foreach (var item in GetIterableValues(spreadVal))
                        {
                            jsArr.Items.Add(item);
                        }
                    }
                    else
                    {
                        jsArr.Items.Add(EvalExpr(el, env));
                    }
                }

                return JsValue.FromArray(jsArr);
            }

            case JsJsonLiteralExpr jl:
                return ParseJson(jl.RawJson);

            case JsObjectExpr objExpr:
            {
                var obj = new JsObject(ObjectPrototype);
                foreach (var prop in objExpr.Properties)
                {
                    if (prop.IsSpread)
                    {
                        var src = EvalExpr(prop.Value, env);
                        if (src.AsObject is { } srcObj)
                        {
                            foreach (var k in srcObj.OwnEnumerableKeys())
                            {
                                obj.SetProperty(k, srcObj.GetProperty(k, this), this);
                            }
                        }

                        continue;
                    }

                    var key = prop.ComputedKey is not null
                        ? ToPropertyKey(EvalExpr(prop.ComputedKey, env))
                        : (prop.Key ?? string.Empty);

                    var val = EvalExpr(prop.Value, env);
                    if (prop.Kind == JsPropKind.Get)
                    {
                        DefineAccessorOnObject(obj, key, val, isGetter: true, enumerable: true);
                    }
                    else if (prop.Kind == JsPropKind.Set)
                    {
                        DefineAccessorOnObject(obj, key, val, isGetter: false, enumerable: true);
                    }
                    else
                    {
                        obj.DefineValue(key, val);
                    }
                }

                return JsValue.FromObject(obj);
            }

            case JsFunctionExpr fn:
            {
                var funcEnv = env;
                if (fn.Name is not null && !fn.IsArrow)
                {
                    funcEnv = new JsEnvironment(env);
                }

                var jsFn = new JsFunction(
                    fn.Name ?? string.Empty,
                    fn.Params,
                    fn.Body,
                    funcEnv,
                    FunctionPrototype,
                    ObjectPrototype,
                    isArrow: fn.IsArrow,
                    isAsync: fn.IsAsync,
                    expressionBody: fn.ExpressionBody);

                if (fn.Name is not null && !fn.IsArrow)
                {
                    funcEnv.DefineLet(fn.Name, JsValue.FromFunction(jsFn), isConst: true);
                }

                return JsValue.FromFunction(jsFn);
            }

            case JsClassExpr cls:
                return EvalClass(cls.Name ?? string.Empty, cls.SuperClass, cls.Members, env);

            case JsSequenceExpr seq:
            {
                var last = JsValue.Undefined;
                foreach (var e in seq.Expressions)
                {
                    last = EvalExpr(e, env);
                }

                return last;
            }

            case JsConditionalExpr cond:
                return EvalExpr(cond.Test, env).ToBoolean()
                    ? EvalExpr(cond.Consequent, env)
                    : EvalExpr(cond.Alternate, env);

            case JsLogicalExpr log:
            {
                var left = EvalExpr(log.Left, env);
                return log.Op switch
                {
                    "&&" => left.ToBoolean() ? EvalExpr(log.Right, env) : left,
                    "||" => left.ToBoolean() ? left : EvalExpr(log.Right, env),
                    "??" => left.IsNullOrUndefined ? EvalExpr(log.Right, env) : left,
                    _ => JsValue.Undefined,
                };
            }

            case JsUnaryExpr un:
                return EvalUnary(un, env);

            case JsBinaryExpr bin:
                return EvalBinary(bin, env);

            case JsAssignExpr assign:
                return EvalAssign(assign, env);

            case JsMemberExpr mem:
            {
                if (mem.Object is JsSuperExpr)
                {
                    var superCls = env.ResolveSuperClass();
                    var superProto = superCls?.AsObject?.GetProperty("prototype", this);
                    var key = mem.Computed ? ToJsString(EvalExpr(mem.Property, env)) : ((JsLiteralExpr)mem.Property).Value.ToJsString();
                    return superProto is { AsObject: { } sp } ? sp.GetProperty(key, this, env.ResolveThis()) : JsValue.Undefined;
                }

                var target = EvalExpr(mem.Object, env);
                if (target.IsNullOrUndefined)
                {
                    if (mem.Optional)
                    {
                        return JsValue.Undefined;
                    }

                    var keyHint = !mem.Computed && mem.Property is JsLiteralExpr lit
                        ? $" (reading '{lit.Value.ToJsString()}')"
                        : string.Empty;
                    throw CreateJsException("TypeError", $"Cannot read properties of {(target.IsNull ? "null" : "undefined")}{keyHint}");
                }

                var propKey = mem.Computed
                    ? ToPropertyKey(EvalExpr(mem.Property, env))
                    : ((JsLiteralExpr)mem.Property).Value.ToJsString();
                return GetMemberValue(target, propKey);
            }

            case JsCallExpr call:
                return EvalCall(call, env);

            case JsNewExpr newExpr:
            {
                var callee = EvalExpr(newExpr.Callee, env);
                var args = EvalArguments(newExpr.Arguments, env);
                return Construct(callee, args);
            }

            case JsAwaitExpr awaitExpr:
                return UnwrapPromise(EvalExpr(awaitExpr.Argument, env));

            default:
                return JsValue.Undefined;
        }
    }

    public JsValue UnwrapPromise(JsValue value, int maxDepth = 16)
    {
        var current = value;
        for (var depth = 0; depth < maxDepth; depth++)
        {
            if (current.AsObject?.NativeHost is not JsPromiseState ps)
            {
                return current;
            }

            var deadlineMs = _virtualTimeMs + DefaultMaxTimerAdvanceMs;
            var guard = 0;
            while (ps.Status == JsPromiseState.StatusKind.Pending && guard < 256)
            {
                TickStep();
                DrainMicrotasks();
                if (ps.Status != JsPromiseState.StatusKind.Pending)
                {
                    break;
                }

                if (!StepNextTimer(allowIntervals: true, maxDueTimeMs: deadlineMs))
                {
                    break;
                }

                guard++;
            }

            if (ps.Status == JsPromiseState.StatusKind.Fulfilled)
            {
                current = ps.Value;
                continue;
            }

            if (ps.Status == JsPromiseState.StatusKind.Rejected)
            {
                throw new JsException(ps.Value);
            }

            return current;
        }

        return current;
    }

    private JsValue EvalUnary(JsUnaryExpr un, JsEnvironment env)
    {
        if (un.Op == "typeof")
        {
            if (un.Argument is JsIdentExpr id)
            {
                if (!env.TryGet(id.Name, this, out var found))
                {
                    return JsValue.FromString("undefined");
                }

                return JsValue.FromString(found.TypeOf());
            }

            return JsValue.FromString(EvalExpr(un.Argument, env).TypeOf());
        }

        if (un.Op == "void")
        {
            EvalExpr(un.Argument, env);
            return JsValue.Undefined;
        }

        if (un.Op == "delete")
        {
            if (un.Argument is JsMemberExpr mem)
            {
                var target = EvalExpr(mem.Object, env);
                var key = mem.Computed ? ToPropertyKey(EvalExpr(mem.Property, env)) : ((JsLiteralExpr)mem.Property).Value.ToJsString();
                if (target.AsObject is JsProxy proxy)
                {
                    return JsValue.FromBoolean(proxy.DeletePropertyWithRuntime(key, this));
                }

                if (target.AsObject is { } obj)
                {
                    return JsValue.FromBoolean(obj.DeleteProperty(key));
                }

                return JsValue.True;
            }

            return JsValue.True;
        }

        if (un.Op is "++" or "--")
        {
            var delta = un.Op == "++" ? 1.0 : -1.0;
            var oldNum = EvalExpr(un.Argument, env).ToNumber();
            var newVal = JsValue.FromNumber(oldNum + delta);
            AssignTarget(un.Argument, newVal, env);
            return un.Prefix ? newVal : JsValue.FromNumber(oldNum);
        }

        var val = EvalExpr(un.Argument, env);
        return un.Op switch
        {
            "+" => JsValue.FromNumber(val.ToNumber()),
            "-" => JsValue.FromNumber(-val.ToNumber()),
            "!" => JsValue.FromBoolean(!val.ToBoolean()),
            "~" => JsValue.FromNumber(~val.ToInt32()),
            _ => JsValue.Undefined,
        };
    }

    private JsValue EvalBinary(JsBinaryExpr bin, JsEnvironment env)
    {
        var left = EvalExpr(bin.Left, env);
        var right = EvalExpr(bin.Right, env);

        switch (bin.Op)
        {
            case "+":
            {
                var lp = ToPrimitive(left);
                var rp = ToPrimitive(right);
                if (lp.IsString || rp.IsString)
                {
                    return JsValue.FromString(ToJsString(lp) + ToJsString(rp));
                }

                return JsValue.FromNumber(lp.ToNumber() + rp.ToNumber());
            }
            case "-": return JsValue.FromNumber(left.ToNumber() - right.ToNumber());
            case "*": return JsValue.FromNumber(left.ToNumber() * right.ToNumber());
            case "/": return JsValue.FromNumber(left.ToNumber() / right.ToNumber());
            case "%": return JsValue.FromNumber(left.ToNumber() % right.ToNumber());
            case "**": return JsValue.FromNumber(Math.Pow(left.ToNumber(), right.ToNumber()));

            case "<<": return JsValue.FromNumber(left.ToInt32() << (right.ToInt32() & 0x1F));
            case ">>": return JsValue.FromNumber(left.ToInt32() >> (right.ToInt32() & 0x1F));
            case ">>>": return JsValue.FromNumber(left.ToUInt32() >> (right.ToInt32() & 0x1F));
            case "&": return JsValue.FromNumber(left.ToInt32() & right.ToInt32());
            case "|": return JsValue.FromNumber(left.ToInt32() | right.ToInt32());
            case "^": return JsValue.FromNumber(left.ToInt32() ^ right.ToInt32());

            case "===": return JsValue.FromBoolean(JsValue.StrictEquals(left, right));
            case "!==": return JsValue.FromBoolean(!JsValue.StrictEquals(left, right));
            case "==": return JsValue.FromBoolean(JsValue.AbstractEquals(left, right));
            case "!=": return JsValue.FromBoolean(!JsValue.AbstractEquals(left, right));

            case "<": return JsValue.FromBoolean(CompareRelational(left, right, (a, b) => a < b, (a, b) => string.CompareOrdinal(a, b) < 0));
            case "<=": return JsValue.FromBoolean(CompareRelational(left, right, (a, b) => a <= b, (a, b) => string.CompareOrdinal(a, b) <= 0));
            case ">": return JsValue.FromBoolean(CompareRelational(left, right, (a, b) => a > b, (a, b) => string.CompareOrdinal(a, b) > 0));
            case ">=": return JsValue.FromBoolean(CompareRelational(left, right, (a, b) => a >= b, (a, b) => string.CompareOrdinal(a, b) >= 0));

            case "in":
            {
                if (right.AsObject is null)
                {
                    throw CreateJsException("TypeError", "Cannot use 'in' operator to search in a non-object.");
                }

                var propKey = ToPropertyKey(left);
                if (right.AsObject is JsProxy proxy)
                {
                    return JsValue.FromBoolean(proxy.HasPropertyWithRuntime(propKey, this));
                }

                var has = right.AsObject.HasProperty(propKey);
                if (!has && right.AsObject.Prototype is null && right.Kind is JsValueKind.NativeFunction or JsValueKind.Function)
                {
                    has = FunctionPrototype.HasProperty(propKey);
                }

                return JsValue.FromBoolean(has);
            }

            case "instanceof":
                return JsValue.FromBoolean(IsInstanceOf(left, right));

            default:
                return JsValue.Undefined;
        }
    }

    internal bool CompareRelational(JsValue left, JsValue right, Func<double, double, bool> numCmp, Func<string, string, bool> strCmp)
    {
        var lp = ToPrimitive(left);
        var rp = ToPrimitive(right);
        if (lp.IsString && rp.IsString)
        {
            return strCmp(lp.StringValue!, rp.StringValue!);
        }

        var ln = lp.ToNumber();
        var rn = rp.ToNumber();
        if (double.IsNaN(ln) || double.IsNaN(rn))
        {
            return false;
        }

        return numCmp(ln, rn);
    }

    internal bool IsInstanceOf(JsValue instance, JsValue ctor)
    {
        if (instance.AsObject is null || ctor.AsObject is null)
        {
            return false;
        }

        var targetProto = ctor.AsObject.GetProperty("prototype", this).AsObject;
        if (targetProto is null)
        {
            return false;
        }

        var proto = instance.AsObject.Prototype;
        if (proto is null && instance.AsObject is JsNativeFunction or JsFunction)
        {
            proto = FunctionPrototype;
        }

        while (proto is not null)
        {
            if (ReferenceEquals(proto, targetProto))
            {
                return true;
            }

            var next = proto.Prototype;
            if (next is null && proto is JsNativeFunction or JsFunction)
            {
                next = FunctionPrototype;
            }

            proto = next;
        }

        return false;
    }

    private JsValue EvalAssign(JsAssignExpr assign, JsEnvironment env)
    {
        if (assign.Op == "=")
        {
            var val = EvalExpr(assign.Right, env);
            AssignTarget(assign.Left, val, env);
            return val;
        }

        // Logical compound assignments short-circuit
        if (assign.Op is "??=" or "||=" or "&&=")
        {
            var cur = EvalExpr(assign.Left, env);
            var shouldAssign = assign.Op switch
            {
                "??=" => cur.IsNullOrUndefined,
                "||=" => !cur.ToBoolean(),
                "&&=" => cur.ToBoolean(),
                _ => false,
            };

            if (!shouldAssign)
            {
                return cur;
            }

            var rhs = EvalExpr(assign.Right, env);
            AssignTarget(assign.Left, rhs, env);
            return rhs;
        }

        // Evaluate target reference once for member expressions
        if (assign.Left is JsMemberExpr mem)
        {
            var targetObj = EvalExpr(mem.Object, env);
            var key = mem.Computed ? ToPropertyKey(EvalExpr(mem.Property, env)) : ((JsLiteralExpr)mem.Property).Value.ToJsString();
            var cur = GetMemberValue(targetObj, key);
            var rhs = EvalExpr(assign.Right, env);
            var computed = ApplyCompoundOp(assign.Op, cur, rhs);
            targetObj.AsObject?.SetProperty(key, computed, this);
            return computed;
        }

        var currentVal = EvalExpr(assign.Left, env);
        var rightVal = EvalExpr(assign.Right, env);
        var result = ApplyCompoundOp(assign.Op, currentVal, rightVal);
        AssignTarget(assign.Left, result, env);
        return result;
    }

    private JsValue ApplyCompoundOp(string op, JsValue left, JsValue right) => op switch
    {
        "+=" => (ToPrimitive(left).IsString || ToPrimitive(right).IsString)
            ? JsValue.FromString(ToJsString(ToPrimitive(left)) + ToJsString(ToPrimitive(right)))
            : JsValue.FromNumber(left.ToNumber() + right.ToNumber()),
        "-=" => JsValue.FromNumber(left.ToNumber() - right.ToNumber()),
        "*=" => JsValue.FromNumber(left.ToNumber() * right.ToNumber()),
        "/=" => JsValue.FromNumber(left.ToNumber() / right.ToNumber()),
        "%=" => JsValue.FromNumber(left.ToNumber() % right.ToNumber()),
        "**=" => JsValue.FromNumber(Math.Pow(left.ToNumber(), right.ToNumber())),
        "&=" => JsValue.FromNumber(left.ToInt32() & right.ToInt32()),
        "|=" => JsValue.FromNumber(left.ToInt32() | right.ToInt32()),
        "^=" => JsValue.FromNumber(left.ToInt32() ^ right.ToInt32()),
        "<<=" => JsValue.FromNumber(left.ToInt32() << (right.ToInt32() & 0x1F)),
        ">>=" => JsValue.FromNumber(left.ToInt32() >> (right.ToInt32() & 0x1F)),
        ">>>=" => JsValue.FromNumber(left.ToUInt32() >> (right.ToInt32() & 0x1F)),
        _ => right,
    };

    private void AssignTarget(JsExpr target, JsValue value, JsEnvironment env)
    {
        switch (target)
        {
            case JsIdentExpr id:
                env.Set(id.Name, value, this);
                break;
            case JsMemberExpr mem:
            {
                var objVal = EvalExpr(mem.Object, env);
                if (objVal.AsObject is null)
                {
                    throw CreateJsException("TypeError", "Cannot set property of null or undefined.");
                }

                var key = mem.Computed ? ToPropertyKey(EvalExpr(mem.Property, env)) : ((JsLiteralExpr)mem.Property).Value.ToJsString();
                objVal.AsObject.SetProperty(key, value, this);
                break;
            }
            case JsArrayExpr arrExpr:
                AssignPattern(ExprToPatternForAssign(arrExpr), value, env);
                break;
            case JsObjectExpr objExpr:
                AssignPattern(ExprToPatternForAssign(objExpr), value, env);
                break;
        }
    }

    private static JsPattern ExprToPatternForAssign(JsExpr expr) => expr switch
    {
        JsIdentExpr id => new JsIdentPattern(id.Name),
        JsAssignExpr { Op: "=", Left: var l, Right: var r } => new JsDefaultPattern(ExprToPatternForAssign(l), r),
        JsArrayExpr arr => new JsArrayPattern(
            arr.Elements.TakeWhile(e => e is not JsSpreadExpr).Select(e => e is null ? null : ExprToPatternForAssign(e)).ToList(),
            arr.Elements.OfType<JsSpreadExpr>().FirstOrDefault() is { } sp ? ExprToPatternForAssign(sp.Argument) : null),
        JsObjectExpr obj => new JsObjectPattern(
            obj.Properties.Where(p => !p.IsSpread).Select(p => new JsObjectPatternProp(p.Key ?? string.Empty, p.ComputedKey, ExprToPatternForAssign(p.Value))).ToList(),
            obj.Properties.FirstOrDefault(p => p.IsSpread)?.Value is JsIdentExpr rid ? rid.Name : null),
        _ => new JsIdentPattern("_"),
    };

    private JsValue EvalCall(JsCallExpr call, JsEnvironment env)
    {
        // super(...) call inside derived constructor
        if (call.Callee is JsSuperExpr)
        {
            var superCls = env.ResolveSuperClass();
            var args = EvalArguments(call.Arguments, env);
            if (superCls is { IsCallable: true })
            {
                var thisVal = env.ResolveThis();
                Call(superCls.Value, thisVal, args);
                return thisVal;
            }

            return env.ResolveThis();
        }

        if (call.Callee is JsMemberExpr mem)
        {
            if (mem.Object is JsSuperExpr)
            {
                var superCls = env.ResolveSuperClass();
                var superProto = superCls?.AsObject?.GetProperty("prototype", this);
                var key = mem.Computed ? ToJsString(EvalExpr(mem.Property, env)) : ((JsLiteralExpr)mem.Property).Value.ToJsString();
                var method = superProto is { AsObject: { } sp } ? sp.GetProperty(key, this) : JsValue.Undefined;
                var args = EvalArguments(call.Arguments, env);
                return Call(method, env.ResolveThis(), args);
            }

            var receiver = EvalExpr(mem.Object, env);
            if (receiver.IsNullOrUndefined)
            {
                if (mem.Optional || call.Optional)
                {
                    return JsValue.Undefined;
                }

                var keyHint = !mem.Computed && mem.Property is JsLiteralExpr lit
                    ? $" (reading '{lit.Value.ToJsString()}')"
                    : string.Empty;
                throw CreateJsException("TypeError", $"Cannot read properties of {(receiver.IsNull ? "null" : "undefined")}{keyHint}");
            }

            var propKey = mem.Computed
                ? ToPropertyKey(EvalExpr(mem.Property, env))
                : ((JsLiteralExpr)mem.Property).Value.ToJsString();
            var callee = GetMemberValue(receiver, propKey);
            if (callee.IsNullOrUndefined)
            {
                if (call.Optional)
                {
                    return JsValue.Undefined;
                }

                throw CreateJsException("TypeError", $"{propKey} is not a function");
            }

            var callArgs = EvalArguments(call.Arguments, env);
            return Call(callee, receiver, callArgs);
        }

        var fnVal = EvalExpr(call.Callee, env);
        if (fnVal.IsNullOrUndefined && call.Optional)
        {
            return JsValue.Undefined;
        }

        var fnArgs = EvalArguments(call.Arguments, env);
        return Call(fnVal, JsValue.Undefined, fnArgs);
    }

    private JsValue[] EvalArguments(IReadOnlyList<JsExpr> argExprs, JsEnvironment env)
    {
        if (argExprs.Count == 0)
        {
            return [];
        }

        var list = new List<JsValue>(argExprs.Count);
        foreach (var expr in argExprs)
        {
            if (expr is JsSpreadExpr sp)
            {
                var spread = EvalExpr(sp.Argument, env);
                list.AddRange(GetIterableValues(spread));
            }
            else
            {
                list.Add(EvalExpr(expr, env));
            }
        }

        return [.. list];
    }

    private JsValue EvalClass(string name, JsExpr? superExpr, IReadOnlyList<JsClassMember> members, JsEnvironment env)
    {
        JsValue? superVal = null;
        JsObject? superProto = ObjectPrototype;
        if (superExpr is not null)
        {
            superVal = EvalExpr(superExpr, env);
            if (superVal.Value.AsObject is { } supObj)
            {
                superProto = supObj.GetProperty("prototype", this).AsObject ?? ObjectPrototype;
            }
        }

        JsFunctionExpr? ctorExpr = null;
        var instanceFields = new List<JsClassMember>();
        foreach (var m in members)
        {
            if (!m.IsStatic && m.Key == "constructor" && m.Method is not null)
            {
                ctorExpr = m.Method;
            }
            else if (!m.IsStatic && m.Kind == JsPropKind.Init)
            {
                instanceFields.Add(m);
            }
        }

        JsFunction ctorFn;
        if (ctorExpr is not null)
        {
            ctorFn = new JsFunction(name, ctorExpr.Params, ctorExpr.Body, env, FunctionPrototype, superProto, isArrow: false, isAsync: false)
            {
                IsClassConstructor = true,
                SuperClass = superVal,
            };
        }
        else
        {
            // Default constructor calls super(...args) if extending
            List<JsStmt> defaultBody = superVal.HasValue
                ? [new JsExprStmt(new JsCallExpr(new JsSuperExpr(), [new JsSpreadExpr(new JsIdentExpr("arguments"))], Optional: false))]
                : [];
            ctorFn = new JsFunction(name, [], defaultBody, env, FunctionPrototype, superProto, isArrow: false, isAsync: false)
            {
                IsClassConstructor = true,
                SuperClass = superVal,
            };
        }

        if (superVal?.AsObject is { } superCtorObj)
        {
            ctorFn.Prototype = superCtorObj;
        }

        var proto = ctorFn.GetProperty("prototype", this).AsObject!;
        proto.Prototype = superProto;
        proto.IsPrototypeObject = true;
        if (instanceFields.Count > 0)
        {
            ctorFn.NativeHost = instanceFields;
        }

        foreach (var m in members)
        {
            if (!m.IsStatic && m.Key == "constructor")
            {
                continue;
            }

            var target = m.IsStatic ? (JsObject)ctorFn : proto;
            var key = m.ComputedKey is not null ? ToPropertyKey(EvalExpr(m.ComputedKey, env)) : m.Key;

            if (m.Method is not null)
            {
                var methodFn = new JsFunction(key, m.Method.Params, m.Method.Body, env, FunctionPrototype, ObjectPrototype, isArrow: false, isAsync: m.Method.IsAsync)
                {
                    SuperClass = superVal,
                };
                var fnVal = JsValue.FromFunction(methodFn);
                if (m.Kind == JsPropKind.Get)
                {
                    DefineAccessorOnObject(target, key, fnVal, isGetter: true, enumerable: false);
                }
                else if (m.Kind == JsPropKind.Set)
                {
                    DefineAccessorOnObject(target, key, fnVal, isGetter: false, enumerable: false);
                }
                else
                {
                    target.DefineValue(key, fnVal, writable: true, enumerable: false, configurable: true);
                }
            }
            else if (m.IsStatic)
            {
                var fieldVal = m.FieldInit is not null ? EvalExpr(m.FieldInit, env) : JsValue.Undefined;
                target.DefineValue(key, fieldVal);
            }
        }

        return JsValue.FromFunction(ctorFn);
    }

    // ---------- Function Invocation & Construction ----------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue CallCompiledFast(JsFunction fn, JsBytecodeChunk compiled, JsValue thisArg, JsValue[] args)
    {
        TickStep();
        if (_callDepth >= MaxCallDepth)
        {
            throw CreateJsException("RangeError", "Maximum call stack size exceeded.");
        }

        _callDepth++;
        try
        {
            return _vm.InvokeFunction(fn, compiled, thisArg, args, isConstruct: false);
        }
        finally
        {
            _callDepth--;
        }
    }

    public JsValue Call(JsValue callee, JsValue thisArg, params JsValue[] args)
    {
        TickStep();
        if (_callDepth >= MaxCallDepth)
        {
            throw CreateJsException("RangeError", "Maximum call stack size exceeded.");
        }

        _callDepth++;
        try
        {
            if (callee.ObjectValue is JsProxy proxy)
            {
                var applyTrap = proxy.Handler.GetProperty("apply", this);
                if (applyTrap.IsCallable)
                {
                    return Call(applyTrap, JsValue.FromObject(proxy.Handler), JsValue.FromObject(proxy.Target), thisArg, JsValue.FromArray(new JsArray(args, ArrayPrototype)));
                }

                return Call(JsValue.FromObject(proxy.Target), thisArg, args);
            }

            if (callee.Kind == JsValueKind.NativeFunction && callee.NativeFunctionValue is { } nativeFn)
            {
                var effectiveThis = nativeFn.BoundThis ?? thisArg;
                var effectiveArgs = CombineBoundArgs(nativeFn.BoundArgs, args);
                return nativeFn.Callback(this, effectiveThis, effectiveArgs);
            }

            if (callee.Kind == JsValueKind.Function && callee.FunctionValue is { } fn)
            {
                if (fn.CompiledChunk is JsBytecodeChunk compiled)
                {
                    return _vm.InvokeFunction(fn, compiled, thisArg, args, isConstruct: false);
                }

                return InvokeUserFunction(fn, thisArg, args);
            }

            throw CreateJsException("TypeError", $"{ToJsString(callee)} is not a function");
        }
        finally
        {
            _callDepth--;
        }
    }

    private JsValue InvokeUserFunction(JsFunction fn, JsValue thisArg, JsValue[] args)
    {
        var effectiveArgs = CombineBoundArgs(fn.BoundArgs, args);
        var callEnv = new JsEnvironment(fn.Closure, isFunctionScope: true);
        if (fn.SuperClass.HasValue)
        {
            callEnv.SuperClass = fn.SuperClass;
        }

        if (!fn.IsArrow)
        {
            var effectiveThis = fn.BoundThis ?? (thisArg.IsNullOrUndefined ? JsValue.FromObject(GlobalObject) : thisArg);
            callEnv.ThisBinding = effectiveThis;
            var argumentsArr = new JsArray(effectiveArgs, ArrayPrototype);
            callEnv.DefineLet("arguments", JsValue.FromArray(argumentsArr));
        }

        for (var i = 0; i < fn.Parameters.Count; i++)
        {
            var param = fn.Parameters[i];
            if (param.IsRest)
            {
                var rest = new JsArray(ArrayPrototype);
                for (var j = i; j < effectiveArgs.Length; j++)
                {
                    rest.Items.Add(effectiveArgs[j]);
                }

                BindPattern(param.Pattern, JsValue.FromArray(rest), JsVarKind.Let, callEnv);
                break;
            }

            var argVal = i < effectiveArgs.Length ? effectiveArgs[i] : JsValue.Undefined;
            if (argVal.IsUndefined && param.DefaultValue is not null)
            {
                argVal = EvalExpr(param.DefaultValue, callEnv);
            }

            BindPattern(param.Pattern, argVal, JsVarKind.Let, callEnv);
        }

        if (fn.IsAsync)
        {
            var promise = CreatePromise(out var resolve, out var reject);
            try
            {
                var resultVal = ExecuteFunctionBody(fn, callEnv);
                resolve(resultVal);
            }
            catch (JsException ex)
            {
                reject(ex.ThrownValue);
            }

            return promise;
        }

        return ExecuteFunctionBody(fn, callEnv);
    }

    private JsValue ExecuteFunctionBody(JsFunction fn, JsEnvironment callEnv)
    {
        if (fn.ExpressionBody is not null)
        {
            return EvalExpr(fn.ExpressionBody, callEnv);
        }

        HoistDeclarations(fn.Body, callEnv);
        foreach (var stmt in fn.Body)
        {
            var res = ExecStmt(stmt, callEnv);
            if (res.Signal == JsSignalKind.Return)
            {
                return res.Value;
            }
        }

        return JsValue.Undefined;
    }

    public JsValue Construct(JsValue callee, params JsValue[] args)
    {
        if (callee.ObjectValue is JsProxy proxy)
        {
            var ctorTrap = proxy.Handler.GetProperty("construct", this);
            if (ctorTrap.IsCallable)
            {
                return Call(ctorTrap, JsValue.FromObject(proxy.Handler), JsValue.FromObject(proxy.Target), JsValue.FromArray(new JsArray(args, ArrayPrototype)), callee);
            }

            return Construct(JsValue.FromObject(proxy.Target), args);
        }

        if (callee.Kind == JsValueKind.NativeFunction && callee.NativeFunctionValue is { } nativeFn)
        {
            if (!nativeFn.IsConstructor)
            {
                throw CreateJsException("TypeError", $"{nativeFn.Name} is not a constructor");
            }

            var proto = nativeFn.GetProperty("prototype", this).AsObject ?? ObjectPrototype;
            var instance = new JsObject(proto);
            var ret = Call(callee, JsValue.FromObject(instance), args);
            return ret.AsObject is not null ? ret : JsValue.FromObject(instance);
        }

        if (callee.Kind == JsValueKind.Function && callee.FunctionValue is { } fn)
        {
            if (fn.IsArrow)
            {
                throw CreateJsException("TypeError", "Arrow function is not a constructor");
            }

            var proto = fn.GetProperty("prototype", this).AsObject ?? ObjectPrototype;
            var instance = new JsObject(proto) { ClassName = string.IsNullOrEmpty(fn.Name) ? "Object" : fn.Name };
            var instVal = JsValue.FromObject(instance);

            if (fn.NativeHost is List<JsClassMember> fields)
            {
                foreach (var f in fields)
                {
                    var key = f.ComputedKey is not null ? ToPropertyKey(EvalExpr(f.ComputedKey, fn.Closure)) : f.Key;
                    var fVal = f.FieldInit is not null ? EvalExpr(f.FieldInit, fn.Closure) : JsValue.Undefined;
                    instance.DefineValue(key, fVal);
                }
            }

            if (fn.CompiledChunk is JsBytecodeChunk compiled)
            {
                var vmRet = _vm.InvokeFunction(fn, compiled, instVal, args, isConstruct: true);
                return vmRet.AsObject is not null ? vmRet : instVal;
            }

            var ret = InvokeUserFunction(fn, instVal, args);
            return ret.AsObject is not null ? ret : instVal;
        }

        if (callee.AsObject is { } nonCtorObj)
        {
            var keys = string.Join(",", nonCtorObj.OwnAllKeys().Take(6));
            throw CreateJsException("TypeError", $"{ToJsString(callee)} (class={nonCtorObj.ClassName}, keys=[{keys}]) is not a constructor");
        }

        throw CreateJsException("TypeError", $"{ToJsString(callee)} is not a constructor");
    }

    private static JsValue[] CombineBoundArgs(JsValue[]? bound, JsValue[] args)
    {
        if (bound is null || bound.Length == 0)
        {
            return args;
        }

        var combined = new JsValue[bound.Length + args.Length];
        Array.Copy(bound, 0, combined, 0, bound.Length);
        Array.Copy(args, 0, combined, bound.Length, args.Length);
        return combined;
    }

    // ---------- Member Access & Coercion Helpers ----------

    public JsValue GetMemberValue(JsValue target, string key)
    {
        if (target.IsString)
        {
            var s = target.StringValue!;
            if (key == "length")
            {
                return JsValue.FromNumber(s.Length);
            }

            if (JsArray.TryParseArrayIndex(key, out var idx))
            {
                return idx < s.Length ? JsValue.FromString(s[idx].ToString()) : JsValue.Undefined;
            }

            return StringPrototype.GetProperty(key, this, target);
        }

        if (target.IsNumber)
        {
            return NumberPrototype.GetProperty(key, this, target);
        }

        if (target.IsBoolean)
        {
            return BooleanPrototype.GetProperty(key, this, target);
        }

        if (target.IsSymbol && target.SymbolValue is { } sym)
        {
            return sym.GetProperty(key, this, target);
        }

        if (target.AsObject is { } obj)
        {
            var val = obj.GetProperty(key, this, target);
            if (val.IsUndefined && obj.Prototype is null &&
                target.Kind is JsValueKind.NativeFunction or JsValueKind.Function &&
                !obj.HasOwnProperty(key))
            {
                return FunctionPrototype.GetProperty(key, this, target);
            }

            return val;
        }

        return JsValue.Undefined;
    }

    public JsValue ToPrimitive(JsValue value)
    {
        if (value.IsPrimitive)
        {
            return value;
        }

        if (value.AsObject is { } obj)
        {
            var valueOf = obj.GetProperty("valueOf", this);
            if (valueOf.IsCallable)
            {
                var prim = Call(valueOf, value);
                if (prim.IsPrimitive)
                {
                    return prim;
                }
            }

            var toString = obj.GetProperty("toString", this);
            if (toString.IsCallable)
            {
                var str = Call(toString, value);
                if (str.IsPrimitive)
                {
                    return str;
                }
            }
        }

        return JsValue.FromString(value.ToJsString());
    }

    public string ToJsString(JsValue value)
    {
        if (value.IsPrimitive)
        {
            return value.ToJsString();
        }

        if (value.AsObject is { } obj)
        {
            if (obj.HasOwnProperty("toString") || obj.Prototype != ObjectPrototype)
            {
                var toStr = obj.GetProperty("toString", this);
                if (toStr.IsCallable)
                {
                    var res = Call(toStr, value);
                    if (res.IsPrimitive)
                    {
                        return res.ToJsString();
                    }
                }
            }
        }

        return value.ToJsString();
    }

    public List<JsValue> GetIterableValues(JsValue value)
    {
        if (value.IsArray && value.ArrayValue is { } arr)
        {
            return [.. arr.Items];
        }

        if (value.IsString && value.StringValue is { } s)
        {
            var chars = new List<JsValue>(s.Length);
            for (var i = 0; i < s.Length; i++)
            {
                if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    chars.Add(JsValue.FromString(s.Substring(i, 2)));
                    i++;
                }
                else
                {
                    chars.Add(JsValue.FromString(s[i].ToString()));
                }
            }

            return chars;
        }

        if (value.AsObject is JsTypedArray ta)
        {
            var list = new List<JsValue>(ta.Length);
            for (var i = 0; i < ta.Length; i++)
            {
                list.Add(JsValue.FromNumber(ta.GetElement(i)));
            }

            return list;
        }

        if (value.AsObject?.NativeHost is JsHeadersStorage hdrs)
        {
            var list = new List<JsValue>(hdrs.Entries.Count);
            foreach (var (k, v) in hdrs.Entries)
            {
                list.Add(JsValue.FromArray(new JsArray([JsValue.FromString(k.ToLowerInvariant()), JsValue.FromString(v)], ArrayPrototype)));
            }

            return list;
        }

        if (value.AsObject?.NativeHost is JsFormDataStorage fd)
        {
            var list = new List<JsValue>(fd.Entries.Count);
            foreach (var (k, v) in fd.Entries)
            {
                list.Add(JsValue.FromArray(new JsArray([JsValue.FromString(k), v], ArrayPrototype)));
            }

            return list;
        }

        if (value.AsObject?.NativeHost is JsSetStorage set)
        {
            return set.SnapshotItems();
        }

        if (value.AsObject?.NativeHost is JsMapStorage map)
        {
            var list = new List<JsValue>(map.Count);
            map.CopyEntryArraysTo(list, ArrayPrototype);
            return list;
        }

        if (value.AsObject is { } iterObj &&
            iterObj.GetProperty(SymbolIterator.PropertyKey, this) is { IsCallable: true } symIterFn)
        {
            var iterator = Call(symIterFn, value);
            if (iterator.AsObject is { } itObj)
            {
                var nextFn = itObj.GetProperty("next", this);
                if (nextFn.IsCallable)
                {
                    var items = new List<JsValue>();
                    for (var i = 0; i < 100_000; i++)
                    {
                        var step = Call(nextFn, iterator);
                        if (step.AsObject is not { } stepObj) break;
                        if (stepObj.GetProperty("done", this).ToBoolean()) break;
                        items.Add(stepObj.GetProperty("value", this));
                    }
                    return items;
                }
            }
        }

        if (value.AsObject is { } obj && obj.HasProperty("length"))
        {
            var len = (int)Math.Max(0, Math.Min(100_000, obj.GetProperty("length", this).ToNumber()));
            var list = new List<JsValue>(len);
            for (var i = 0; i < len; i++)
            {
                list.Add(obj.GetProperty(i.ToString(CultureInfo.InvariantCulture), this));
            }

            return list;
        }

        return [];
    }

    // ---------- Errors & Promises ----------

    internal string BuildErrorStack(string name, string message, int skipFrames = 0) =>
        _vm.FormatStackTrace(name, message, skipFrames);

    private bool InheritsFromErrorPrototype(JsObject obj)
    {
        var cur = obj.Prototype;
        var guard = 0;
        while (cur is not null && guard++ < 64)
        {
            if (ReferenceEquals(cur, ErrorPrototype))
            {
                return true;
            }

            cur = cur.Prototype;
        }

        return false;
    }

    public JsValue CreateError(string name, string message)
    {
        var proto = _errorPrototypes.TryGetValue(name, out var specificProto) ? specificProto : ErrorPrototype;
        var err = new JsObject(proto) { ClassName = name };
        err.DefineValue("name", JsValue.FromString(name), writable: true, enumerable: false, configurable: true);
        err.DefineValue("message", JsValue.FromString(message), writable: true, enumerable: false, configurable: true);
        err.DefineValue("stack", JsValue.FromString(BuildErrorStack(name, message)), writable: true, enumerable: false, configurable: true);
        return JsValue.FromObject(err);
    }

    public JsException CreateJsException(string name, string message) =>
        new(message, CreateError(name, message));

    public JsValue CreatePromise(out Action<JsValue> resolve, out Action<JsValue> reject)
    {
        var state = new JsPromiseState();
        var obj = new JsObject(PromisePrototype)
        {
            ClassName = "Promise",
            NativeHost = state,
        };

        void Settle(JsPromiseState.StatusKind status, JsValue val)
        {
            if (state.Status != JsPromiseState.StatusKind.Pending)
            {
                return;
            }

            if (status == JsPromiseState.StatusKind.Fulfilled && val.AsObject?.NativeHost is JsPromiseState innerPromise)
            {
                if (ReferenceEquals(innerPromise, state))
                {
                    Settle(JsPromiseState.StatusKind.Rejected, CreateError("TypeError", "Chaining cycle detected for promise"));
                    return;
                }

                AttachPromiseReaction(innerPromise, null, null, v => Settle(JsPromiseState.StatusKind.Fulfilled, v), e => Settle(JsPromiseState.StatusKind.Rejected, e));
                return;
            }

            state.Status = status;
            state.Value = val;

            var reactions = state.Reactions.ToArray();
            state.Reactions.Clear();
            foreach (var r in reactions)
            {
                SchedulePromiseReaction(state, r.OnFulfilled, r.OnRejected, r.Resolve, r.Reject);
            }
        }

        resolve = v => Settle(JsPromiseState.StatusKind.Fulfilled, v);
        reject = e => Settle(JsPromiseState.StatusKind.Rejected, e);
        return JsValue.FromObject(obj);
    }

    public JsValue CreateResolvedPromise(JsValue value)
    {
        if (value.AsObject?.NativeHost is JsPromiseState)
        {
            return value;
        }

        var p = CreatePromise(out var resolve, out _);
        resolve(value);
        return p;
    }

    public JsValue CreateRejectedPromise(JsValue reason)
    {
        var p = CreatePromise(out _, out var reject);
        reject(reason);
        return p;
    }

    private void AttachPromiseReaction(
        JsPromiseState state,
        JsValue? onFulfilled,
        JsValue? onRejected,
        Action<JsValue> resolve,
        Action<JsValue> reject)
    {
        if (state.Status == JsPromiseState.StatusKind.Pending)
        {
            state.Reactions.Add((onFulfilled, onRejected, resolve, reject));
        }
        else
        {
            SchedulePromiseReaction(state, onFulfilled, onRejected, resolve, reject);
        }
    }

    private void SchedulePromiseReaction(
        JsPromiseState state,
        JsValue? onFulfilled,
        JsValue? onRejected,
        Action<JsValue> resolve,
        Action<JsValue> reject)
    {
        EnqueueMicrotask(() =>
        {
            if (state.Status == JsPromiseState.StatusKind.Fulfilled)
            {
                if (onFulfilled is { IsCallable: true } handler)
                {
                    try
                    {
                        var next = Call(handler, JsValue.Undefined, state.Value);
                        resolve(next);
                    }
                    catch (JsException ex)
                    {
                        reject(ex.ThrownValue);
                    }
                }
                else
                {
                    resolve(state.Value);
                }
            }
            else if (state.Status == JsPromiseState.StatusKind.Rejected)
            {
                if (onRejected is { IsCallable: true } handler)
                {
                    try
                    {
                        var next = Call(handler, JsValue.Undefined, state.Value);
                        resolve(next);
                    }
                    catch (JsException ex)
                    {
                        reject(ex.ThrownValue);
                    }
                }
                else
                {
                    reject(state.Value);
                }
            }
        });
    }

    // ---------- JSON (100% AOT-safe via JsonDocument & Utf8JsonWriter) ----------

    public string ToJsonString(JsValue value) => StringifyJson(value, null, null) ?? "undefined";

    public JsValue ParseJson(string json)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
        byte[]? rented = null;
        try
        {
            Span<byte> utf8Buf = maxBytes <= 512
                ? stackalloc byte[512]
                : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
            var byteCount = Encoding.UTF8.GetBytes(json, utf8Buf);
            var reader = new Utf8JsonReader(utf8Buf[..byteCount]);
            if (!reader.Read())
            {
                throw CreateJsException("SyntaxError", "JSON.parse: Unexpected end of JSON input");
            }

            var useCaches = json.Length >= 256;
            Dictionary<string, string>? keyIntern = useCaches ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
            JsonShapeEdge[]? shapeCache = useCaches ? new JsonShapeEdge[JsonShapeCacheSize] : null;
            var result = ReadJsonValue(ref reader, keyIntern, shapeCache);
            if (reader.Read())
            {
                throw CreateJsException("SyntaxError", "JSON.parse: Unexpected token after JSON value");
            }

            return result;
        }
        catch (JsonException ex)
        {
            throw CreateJsException("SyntaxError", $"JSON.parse: {ex.Message}");
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private const int JsonShapeCacheSize = 1024;

    private struct JsonShapeEdge
    {
        public int FromShapeId;
        public string? Key;
        public JsShape? ToShape;
        public int Slot;
    }

    private static string InternJsonKey(
        ref Utf8JsonReader reader,
        Dictionary<string, string>? keyIntern)
    {
        if (keyIntern is null)
        {
            return reader.GetString()!;
        }

        if (!reader.ValueIsEscaped && reader.ValueSpan.Length <= 64)
        {
            Span<char> chars = stackalloc char[64];
            if (Encoding.UTF8.TryGetChars(reader.ValueSpan, chars, out var charCount))
            {
                var span = chars[..charCount];
                var keyLookup = keyIntern.GetAlternateLookup<ReadOnlySpan<char>>();
                if (keyLookup.TryGetValue(span, out var existing))
                {
                    return existing;
                }

                var created = new string(span);
                keyIntern[created] = created;
                return created;
            }
        }

        var raw = reader.GetString()!;
        if (keyIntern.TryGetValue(raw, out var interned))
        {
            return interned;
        }

        keyIntern[raw] = raw;
        return raw;
    }

    private JsValue ReadJsonValue(
        ref Utf8JsonReader reader,
        Dictionary<string, string>? keyIntern,
        JsonShapeEdge[]? shapeCache)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return reader.ValueSpan.IsEmpty ? JsValue.EmptyString : JsValue.FromString(reader.GetString());
            case JsonTokenType.Number:
                return JsValue.FromNumber(reader.GetDouble());
            case JsonTokenType.True:
                return JsValue.True;
            case JsonTokenType.False:
                return JsValue.False;
            case JsonTokenType.Null:
                return JsValue.Null;
            case JsonTokenType.StartArray:
            {
                var arr = new JsArray(ArrayPrototype);
                var items = arr.Items;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    items.Add(ReadJsonValue(ref reader, keyIntern, shapeCache));
                }

                return JsValue.FromArray(arr);
            }
            case JsonTokenType.StartObject:
            {
                var obj = new JsObject(ObjectPrototype);
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var key = InternJsonKey(ref reader, keyIntern);
                    reader.Read();
                    var val = ReadJsonValue(ref reader, keyIntern, shapeCache);

                    var shape = obj.FastShape;
                    if (shapeCache is not null && shape is not null && shape.SlotCount < JsShape.MaxFastProperties)
                    {
                        var fromId = shape.ShapeId;
                        var edgeIdx = ((fromId * 31) ^ RuntimeHelpers.GetHashCode(key)) & (JsonShapeCacheSize - 1);
                        ref var edge = ref shapeCache[edgeIdx];
                        if (edge.FromShapeId == fromId && ReferenceEquals(edge.Key, key))
                        {
                            obj.TryFastTransitionSet(edge.ToShape!, edge.Slot, val);
                            continue;
                        }

                        var next = shape.GetOrAddTransition(key, out var slot);
                        if (ReferenceEquals(next, shape))
                        {
                            obj.FastSetSlot(slot, val);
                        }
                        else
                        {
                            edge.FromShapeId = fromId;
                            edge.Key = key;
                            edge.ToShape = next;
                            edge.Slot = slot;
                            obj.TryFastTransitionSet(next, slot, val);
                        }

                        continue;
                    }

                    obj.DefineValue(key, val);
                }

                return JsValue.FromObject(obj);
            }
            default:
                throw new JsonException($"Unexpected token {reader.TokenType}");
        }
    }

    private string? StringifyJson(JsValue value, JsValue? replacer, string? indent)
    {
        if (value.IsUndefined || value.IsFunction)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>();
        var options = new JsonWriterOptions
        {
            Indented = !string.IsNullOrEmpty(indent),
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        using var writer = new Utf8JsonWriter(buffer, options);
        var visited = new HashSet<JsObject>(ReferenceEqualityComparer.Instance);
        var checkProtoToJson = ObjectPrototype.HasProperty("toJSON") || ArrayPrototype.HasProperty("toJSON");
        WriteJsonValue(writer, string.Empty, value, replacer, visited, checkProtoToJson);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private void WriteJsonValue(Utf8JsonWriter writer, string key, JsValue value, JsValue? replacer, HashSet<JsObject> visited, bool checkProtoToJson)
    {
        if (value.AsObject is { } toJsonTarget)
        {
            if (checkProtoToJson ||
                (!ReferenceEquals(toJsonTarget.Prototype, ObjectPrototype) && !ReferenceEquals(toJsonTarget.Prototype, ArrayPrototype)))
            {
                var toJson = toJsonTarget.GetProperty("toJSON", this);
                if (toJson.IsCallable)
                {
                    value = Call(toJson, value, JsValue.FromString(key));
                }
            }
            else if (toJsonTarget.FastShape is { } fastShape)
            {
                if (fastShape.TryGetSlot("toJSON", out var toJsonSlot))
                {
                    var toJson = toJsonTarget.FastGetSlot(toJsonSlot);
                    if (toJson.IsCallable)
                    {
                        value = Call(toJson, value, JsValue.FromString(key));
                    }
                }
            }
            else if (toJsonTarget.RawDictionary is { } dict && dict.TryGetValue("toJSON", out var toJsonDesc))
            {
                var toJson = toJsonDesc.IsAccessor
                    ? toJsonTarget.GetProperty("toJSON", this)
                    : toJsonDesc.Value;
                if (toJson.IsCallable)
                {
                    value = Call(toJson, value, JsValue.FromString(key));
                }
            }
        }

        if (replacer is { IsCallable: true } replacerFn)
        {
            value = Call(replacerFn, JsValue.Undefined, JsValue.FromString(key), value);
        }

        switch (value.Kind)
        {
            case JsValueKind.Undefined:
            case JsValueKind.Null:
            case JsValueKind.Function:
            case JsValueKind.NativeFunction:
                writer.WriteNullValue();
                break;

            case JsValueKind.Boolean:
                writer.WriteBooleanValue(value.BooleanValue);
                break;

            case JsValueKind.Number:
                if (double.IsNaN(value.NumberValue) || double.IsInfinity(value.NumberValue))
                {
                    writer.WriteNullValue();
                }
                else if (Math.Truncate(value.NumberValue) == value.NumberValue &&
                         Math.Abs(value.NumberValue) <= 9007199254740991.0)
                {
                    writer.WriteNumberValue((long)value.NumberValue);
                }
                else
                {
                    writer.WriteNumberValue(value.NumberValue);
                }

                break;

            case JsValueKind.String:
                writer.WriteStringValue(value.StringValue);
                break;

            case JsValueKind.Array:
            {
                var arr = value.ArrayValue!;
                if (!visited.Add(arr))
                {
                    throw CreateJsException("TypeError", "Converting circular structure to JSON");
                }

                var hasReplacer = replacer is { IsCallable: true };
                writer.WriteStartArray();
                for (var i = 0; i < arr.Items.Count; i++)
                {
                    WriteJsonValue(writer, hasReplacer || checkProtoToJson ? JsValue.FormatInt(i) : string.Empty, arr.Items[i], replacer, visited, checkProtoToJson);
                }

                writer.WriteEndArray();
                visited.Remove(arr);
                break;
            }

            case JsValueKind.Object:
            {
                var obj = value.ObjectValue!;
                if (!visited.Add(obj))
                {
                    throw CreateJsException("TypeError", "Converting circular structure to JSON");
                }

                HashSet<string>? allowedKeys = null;
                if (replacer is { IsArray: true, ArrayValue: { } repArr })
                {
                    allowedKeys = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var k in repArr.Items)
                    {
                        allowedKeys.Add(k.ToJsString());
                    }
                }

                writer.WriteStartObject();
                if (obj.TryGetFastLayout(out var fastKeys, out var fastSlots))
                {
                    for (var i = 0; i < fastKeys.Length; i++)
                    {
                        var propKey = fastKeys[i];
                        if (propKey.StartsWith('\0') || (allowedKeys is not null && !allowedKeys.Contains(propKey)))
                        {
                            continue;
                        }

                        var propVal = fastSlots[i];
                        if (propVal.IsUndefined || propVal.IsFunction)
                        {
                            continue;
                        }

                        writer.WritePropertyName(propKey);
                        WriteJsonValue(writer, propKey, propVal, replacer, visited, checkProtoToJson);
                    }
                }
                else
                {
                    foreach (var propKey in obj.OwnEnumerableKeys())
                    {
                        if (allowedKeys is not null && !allowedKeys.Contains(propKey))
                        {
                            continue;
                        }

                        var propVal = obj.GetProperty(propKey, this);
                        if (propVal.IsUndefined || propVal.IsFunction)
                        {
                            continue;
                        }

                        writer.WritePropertyName(propKey);
                        WriteJsonValue(writer, propKey, propVal, replacer, visited, checkProtoToJson);
                    }
                }

                writer.WriteEndObject();
                visited.Remove(obj);
                break;
            }
        }
    }

    // ---------- RegExp Helper ----------

    public JsValue CreateRegExp(string pattern, string flags)
    {
        JsRegExpHost host;
        try
        {
            host = new JsRegExpHost(pattern, flags);
        }
        catch (ArgumentException ex)
        {
            throw CreateJsException("SyntaxError", $"Invalid regular expression: {ex.Message}");
        }

        return JsValue.FromObject(new JsObject(RegExpPrototype)
        {
            ClassName = "RegExp",
            NativeHost = host,
        });
    }

    // ---------- Built-in Registration ----------

    private void RegisterBuiltins()
    {
        RegisterObjectBuiltins();
        RegisterFunctionBuiltins();
        RegisterArrayBuiltins();
        RegisterStringBuiltins();
        RegisterNumberBuiltins();
        RegisterBooleanBuiltins();
        RegisterMathBuiltin();
        RegisterJsonBuiltin();
        RegisterDateBuiltin();
        RegisterRegExpBuiltin();
        RegisterMapAndSetBuiltins();
        RegisterSymbolProxyReflectBuiltins();
        RegisterWeakCollectionsBuiltins();
        RegisterBinaryAndTextBuiltins();
        RegisterWebApiBuiltins();
        RegisterIntlBuiltins();
        RegisterErrorBuiltins();
        RegisterPromiseBuiltin();
        RegisterConsoleAndTimers();
        RegisterUrlBuiltins();
        RegisterGlobalFunctions();
    }

    private void RegisterObjectBuiltins()
    {
        ObjectPrototype.DefineMethod("hasOwnProperty", (rt, self, args) =>
        {
            if (self.AsObject is null || args.Length == 0)
            {
                return JsValue.False;
            }

            return JsValue.FromBoolean(self.AsObject.HasOwnProperty(rt.ToPropertyKey(args[0])));
        });

        ObjectPrototype.DefineMethod("propertyIsEnumerable", (rt, self, args) =>
        {
            if (self.AsObject is { } o && args.Length > 0 && o.TryGetOwnDescriptor(rt.ToPropertyKey(args[0]), out var d) && d is not null)
            {
                return JsValue.FromBoolean(d.Enumerable);
            }

            return JsValue.False;
        });

        ObjectPrototype.DefineMethod("isPrototypeOf", (rt, self, args) =>
        {
            if (self.AsObject is not { } target || args.Length == 0 || args[0].AsObject is not { } o)
            {
                return JsValue.False;
            }

            var proto = o.Prototype ?? (o is JsNativeFunction or JsFunction ? rt.FunctionPrototype : null);
            while (proto is not null)
            {
                if (ReferenceEquals(proto, target))
                {
                    return JsValue.True;
                }

                proto = proto.Prototype ?? (proto is JsNativeFunction or JsFunction ? rt.FunctionPrototype : null);
            }

            return JsValue.False;
        });

        ObjectPrototype.DefineMethod("toLocaleString", (rt, self, _) =>
        {
            var toStr = rt.GetMemberValue(self, "toString");
            return toStr.IsCallable ? rt.Call(toStr, self) : JsValue.FromString(self.ToJsString());
        });

        ObjectPrototype.DefineMethod("toString", (_, self, _) =>
        {
            var tag = self.Kind switch
            {
                JsValueKind.Undefined => "Undefined",
                JsValueKind.Null => "Null",
                JsValueKind.Boolean => "Boolean",
                JsValueKind.Number => "Number",
                JsValueKind.String => "String",
                JsValueKind.Array => "Array",
                JsValueKind.Function or JsValueKind.NativeFunction => "Function",
                _ => self.AsObject?.ClassName ?? "Object",
            };
            return JsValue.FromString($"[object {tag}]");
        });

        ObjectPrototype.DefineMethod("valueOf", (_, self, _) => self);

        var objCtor = new JsNativeFunction("Object", (rt, _, args) =>
        {
            if (args.Length > 0)
            {
                var arg = args[0];
                if (arg.AsObject is not null)
                {
                    return arg;
                }
                if (arg.IsString)
                {
                    return JsValue.FromObject(rt.CreateBoxedString(arg.StringValue!));
                }
                if (arg.IsNumber)
                {
                    return JsValue.FromObject(new JsObject(rt.NumberPrototype) { ClassName = "Number", NativeHost = arg.NumberValue });
                }
                if (arg.IsBoolean)
                {
                    return JsValue.FromObject(new JsObject(rt.BooleanPrototype) { ClassName = "Boolean", NativeHost = arg.BooleanValue });
                }
                if (arg.IsSymbol && arg.SymbolValue is { } sym)
                {
                    return JsValue.FromObject(new JsObject(rt.SymbolPrototype) { ClassName = "Symbol", NativeHost = sym });
                }
            }

            return JsValue.FromObject(new JsObject(ObjectPrototype));
        }, FunctionPrototype);

        objCtor.DefineValue("prototype", JsValue.FromObject(ObjectPrototype), writable: false, enumerable: false, configurable: false);
        ObjectPrototype.DefineValue("constructor", JsValue.FromNativeFunction(objCtor), writable: true, enumerable: false, configurable: true);

        objCtor.DefineMethod("keys", (_, _, args) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (args.Length > 0)
            {
                if (args[0].AsObject is { } o)
                {
                    if (o.TryGetFastLayout(out var fastKeys, out _))
                    {
                        for (var i = 0; i < fastKeys.Length; i++)
                        {
                            var k = fastKeys[i];
                            if (!k.StartsWith('\0'))
                            {
                                arr.Items.Add(JsValue.FromString(k));
                            }
                        }
                    }
                    else if (o.GetType() == typeof(JsObject) && o.RawDictionary is { } dict)
                    {
                        foreach (var kv in dict)
                        {
                            if (kv.Value.Enumerable && !kv.Key.StartsWith('\0'))
                            {
                                arr.Items.Add(JsValue.FromString(kv.Key));
                            }
                        }
                    }
                    else
                    {
                        foreach (var k in o.OwnEnumerableKeys())
                        {
                            arr.Items.Add(JsValue.FromString(k));
                        }
                    }
                }
                else if (args[0].IsString && args[0].StringValue is { } strKeyVal)
                {
                    for (var i = 0; i < strKeyVal.Length; i++)
                    {
                        arr.Items.Add(JsValue.FromString(JsValue.FormatInt(i)));
                    }
                }
            }

            return JsValue.FromArray(arr);
        });

        objCtor.DefineMethod("values", (rt, _, args) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (args.Length > 0 && args[0].AsObject is { } o)
            {
                if (o.TryGetFastLayout(out var fastKeys, out var fastSlots))
                {
                    for (var i = 0; i < fastKeys.Length; i++)
                    {
                        if (!fastKeys[i].StartsWith('\0'))
                        {
                            arr.Items.Add(fastSlots[i]);
                        }
                    }
                }
                else
                {
                    foreach (var k in o.OwnEnumerableKeys())
                    {
                        arr.Items.Add(o.GetProperty(k, rt));
                    }
                }
            }

            return JsValue.FromArray(arr);
        });

        objCtor.DefineMethod("entries", (rt, _, args) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (args.Length > 0 && args[0].AsObject is { } o)
            {
                if (o.TryGetFastLayout(out var fastKeys, out var fastSlots))
                {
                    for (var i = 0; i < fastKeys.Length; i++)
                    {
                        var k = fastKeys[i];
                        if (!k.StartsWith('\0'))
                        {
                            arr.Items.Add(JsValue.FromArray(new JsArray([JsValue.FromString(k), fastSlots[i]], ArrayPrototype)));
                        }
                    }
                }
                else
                {
                    foreach (var k in o.OwnEnumerableKeys())
                    {
                        arr.Items.Add(JsValue.FromArray(new JsArray([JsValue.FromString(k), o.GetProperty(k, rt)], ArrayPrototype)));
                    }
                }
            }

            return JsValue.FromArray(arr);
        });

        objCtor.DefineMethod("fromEntries", (rt, _, args) =>
        {
            var result = new JsObject(ObjectPrototype);
            if (args.Length > 0)
            {
                foreach (var entry in rt.GetIterableValues(args[0]))
                {
                    var pair = rt.GetIterableValues(entry);
                    if (pair.Count >= 2)
                    {
                        result.SetProperty(rt.ToJsString(pair[0]), pair[1], rt);
                    }
                }
            }

            return JsValue.FromObject(result);
        });

        objCtor.DefineMethod("assign", (rt, _, args) =>
        {
            if (args.Length == 0 || args[0].AsObject is not { } target)
            {
                throw rt.CreateJsException("TypeError", "Cannot convert undefined or null to object");
            }

            for (var i = 1; i < args.Length; i++)
            {
                if (args[i].AsObject is { } src)
                {
                    if (src.TryGetFastLayout(out var fastKeys, out var fastSlots))
                    {
                        for (var j = 0; j < fastKeys.Length; j++)
                        {
                            var k = fastKeys[j];
                            if (!k.StartsWith('\0'))
                            {
                                target.SetProperty(k, fastSlots[j], rt);
                            }
                        }
                    }
                    else
                    {
                        foreach (var k in src.OwnEnumerableKeys())
                        {
                            target.SetProperty(k, src.GetProperty(k, rt), rt);
                        }
                    }
                }
            }

            return args[0];
        });

        objCtor.DefineMethod("create", (rt, _, args) =>
        {
            var proto = args.Length > 0 ? args[0].AsObject : null;
            var obj = new JsObject(proto);
            if (args.Length > 1 && args[1].AsObject is { } props)
            {
                foreach (var k in props.OwnAllKeys())
                {
                    if (props.TryGetOwnDescriptor(k, out var ownDesc) && ownDesc is { Enumerable: true } &&
                        props.GetProperty(k, rt).AsObject is { } descObj)
                    {
                        ApplyPropertyDescriptor(obj, k, descObj, rt);
                    }
                }
            }

            return JsValue.FromObject(obj);
        });

        objCtor.DefineMethod("defineProperty", (rt, _, args) =>
        {
            if (args.Length >= 3 && args[0].AsObject is { } target && args[2].AsObject is { } descObj)
            {
                ApplyPropertyDescriptor(target, rt.ToPropertyKey(args[1]), descObj, rt);
                return args[0];
            }

            throw rt.CreateJsException("TypeError", "Object.defineProperty called on non-object");
        });

        objCtor.DefineMethod("defineProperties", (rt, _, args) =>
        {
            if (args.Length >= 2 && args[0].AsObject is { } target && args[1].AsObject is { } props)
            {
                foreach (var k in props.OwnAllKeys())
                {
                    if (props.TryGetOwnDescriptor(k, out var ownDesc) && ownDesc is { Enumerable: true } &&
                        props.GetProperty(k, rt).AsObject is { } descObj)
                    {
                        ApplyPropertyDescriptor(target, k, descObj, rt);
                    }
                }

                return args[0];
            }

            throw rt.CreateJsException("TypeError", "Object.defineProperties called on non-object");
        });

        JsObject BuildDescriptorObject(JsPropertyDescriptor desc)
        {
            var res = new JsObject(ObjectPrototype);
            if (desc.IsAccessor)
            {
                res.DefineValue("get", desc.Getter ?? JsValue.Undefined);
                res.DefineValue("set", desc.Setter ?? JsValue.Undefined);
            }
            else
            {
                res.DefineValue("value", desc.Value);
                res.DefineValue("writable", JsValue.FromBoolean(desc.Writable));
            }

            res.DefineValue("enumerable", JsValue.FromBoolean(desc.Enumerable));
            res.DefineValue("configurable", JsValue.FromBoolean(desc.Configurable));
            return res;
        }

        objCtor.DefineMethod("getOwnPropertyDescriptor", (rt, _, args) =>
        {
            if (args.Length >= 2 && args[0].AsObject is { } target && target.TryGetOwnDescriptor(rt.ToPropertyKey(args[1]), out var desc) && desc is not null)
            {
                return JsValue.FromObject(BuildDescriptorObject(desc));
            }

            return JsValue.Undefined;
        });

        objCtor.DefineMethod("getOwnPropertyDescriptors", (rt, _, args) =>
        {
            var res = new JsObject(ObjectPrototype);
            if (args.Length > 0 && args[0].AsObject is { } target)
            {
                foreach (var k in target.OwnAllKeys())
                {
                    if (target.TryGetOwnDescriptor(k, out var desc) && desc is not null)
                    {
                        res.DefineValue(k, JsValue.FromObject(BuildDescriptorObject(desc)));
                    }
                }
            }

            return JsValue.FromObject(res);
        });

        objCtor.DefineMethod("getOwnPropertyNames", (rt, _, args) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (args.Length > 0)
            {
                if (args[0].IsString)
                {
                    var s = args[0].StringValue!;
                    for (var i = 0; i < s.Length; i++) arr.Items.Add(JsValue.FromString(i.ToString(CultureInfo.InvariantCulture)));
                    arr.Items.Add(JsValue.FromString("length"));
                }
                else if (args[0].AsObject is { } target)
                {
                    foreach (var k in target.OwnAllKeys())
                    {
                        if (!rt.PropertyKeyToJsValue(k).IsSymbol)
                        {
                            arr.Items.Add(JsValue.FromString(k));
                        }
                    }
                }
            }

            return JsValue.FromArray(arr);
        });

        objCtor.DefineMethod("getOwnPropertySymbols", (rt, _, args) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (args.Length > 0 && args[0].AsObject is { } target)
            {
                foreach (var k in target.OwnAllKeys())
                {
                    var kv = rt.PropertyKeyToJsValue(k);
                    if (kv.IsSymbol)
                    {
                        arr.Items.Add(kv);
                    }
                }
            }

            return JsValue.FromArray(arr);
        });

        objCtor.DefineMethod("getPrototypeOf", (rt, _, args) =>
            args.Length > 0 && args[0].AsObject is { } o
                ? JsValue.FromObject(o.Prototype ?? (o is JsNativeFunction or JsFunction ? rt.FunctionPrototype : null))
                : JsValue.Null);

        objCtor.DefineMethod("setPrototypeOf", (_, _, args) =>
        {
            if (args.Length >= 2 && args[0].AsObject is { } o)
            {
                o.Prototype = args[1].AsObject;
                return args[0];
            }

            return JsValue.Undefined;
        });

        objCtor.DefineMethod("hasOwn", (rt, _, args) =>
            args.Length >= 2 && args[0].AsObject is { } o ? JsValue.FromBoolean(o.HasOwnProperty(rt.ToPropertyKey(args[1]))) : JsValue.False);

        objCtor.DefineMethod("freeze", (_, _, args) => args.Length > 0 ? args[0] : JsValue.Undefined);
        objCtor.DefineMethod("seal", (_, _, args) => args.Length > 0 ? args[0] : JsValue.Undefined);
        objCtor.DefineMethod("preventExtensions", (_, _, args) => args.Length > 0 ? args[0] : JsValue.Undefined);
        objCtor.DefineMethod("isExtensible", (_, _, args) => JsValue.FromBoolean(args.Length > 0 && args[0].AsObject is not null));
        objCtor.DefineMethod("isFrozen", (_, _, args) => JsValue.FromBoolean(args.Length == 0 || args[0].AsObject is null));
        objCtor.DefineMethod("isSealed", (_, _, args) => JsValue.FromBoolean(args.Length == 0 || args[0].AsObject is null));
        objCtor.DefineMethod("is", (_, _, args) =>
        {
            var a = args.Length > 0 ? args[0] : JsValue.Undefined;
            var b = args.Length > 1 ? args[1] : JsValue.Undefined;
            if (a.IsNumber && b.IsNumber && double.IsNaN(a.NumberValue) && double.IsNaN(b.NumberValue))
            {
                return JsValue.True;
            }

            return JsValue.FromBoolean(JsValue.StrictEquals(a, b));
        });

        GlobalObject.DefineValue("Object", JsValue.FromNativeFunction(objCtor), enumerable: false);
    }

    private static void ApplyPropertyDescriptor(JsObject target, string key, JsObject descObj, JsRuntime rt)
    {
        var hasExisting = target.TryGetOwnDescriptor(key, out var existing) && existing is not null;

        var hasEnum = descObj.HasProperty("enumerable");
        var hasConfig = descObj.HasProperty("configurable");
        var hasGet = descObj.HasProperty("get");
        var hasSet = descObj.HasProperty("set");
        var hasValue = descObj.HasProperty("value");
        var hasWritable = descObj.HasProperty("writable");

        var desc = new JsPropertyDescriptor
        {
            Enumerable = hasEnum ? descObj.GetProperty("enumerable", rt).ToBoolean() : (hasExisting && existing!.Enumerable),
            Configurable = hasConfig ? descObj.GetProperty("configurable", rt).ToBoolean() : (hasExisting && existing!.Configurable),
        };

        if (hasGet || hasSet)
        {
            desc.Getter = hasGet
                ? descObj.GetProperty("get", rt)
                : (hasExisting && existing!.IsAccessor ? existing.Getter : null);
            desc.Setter = hasSet
                ? descObj.GetProperty("set", rt)
                : (hasExisting && existing!.IsAccessor ? existing.Setter : null);
        }
        else if (hasValue || hasWritable)
        {
            desc.Value = hasValue
                ? descObj.GetProperty("value", rt)
                : (hasExisting && !existing!.IsAccessor ? existing.Value : JsValue.Undefined);
            desc.Writable = hasWritable
                ? descObj.GetProperty("writable", rt).ToBoolean()
                : (hasExisting && !existing!.IsAccessor && existing.Writable);
        }
        else if (hasExisting)
        {
            // Generic descriptor (only enumerable/configurable specified): preserve existing data or accessor fields
            desc.Value = existing!.Value;
            desc.Writable = existing.Writable;
            desc.Getter = existing.Getter;
            desc.Setter = existing.Setter;
        }
        else
        {
            desc.Value = JsValue.Undefined;
            desc.Writable = false;
        }

        target.DefineProperty(key, desc);
    }

    private void RegisterFunctionBuiltins()
    {
        FunctionPrototype.DefineMethod("call", (rt, self, args) =>
        {
            var thisArg = args.Length > 0 ? args[0] : JsValue.Undefined;
            var callArgs = args.Length > 1 ? args[1..] : [];
            return rt.Call(self, thisArg, callArgs);
        });

        FunctionPrototype.DefineMethod("apply", (rt, self, args) =>
        {
            var thisArg = args.Length > 0 ? args[0] : JsValue.Undefined;
            JsValue[] callArgs = args.Length > 1 && !args[1].IsNullOrUndefined
                ? [.. rt.GetIterableValues(args[1])]
                : [];
            return rt.Call(self, thisArg, callArgs);
        });

        FunctionPrototype.DefineMethod("bind", (rt, self, args) =>
        {
            var boundThis = args.Length > 0 ? args[0] : JsValue.Undefined;
            var boundArgs = args.Length > 1 ? args[1..] : [];
            var bound = new JsNativeFunction("bound", (r, _, callArgs) =>
            {
                var combined = CombineBoundArgs(boundArgs, callArgs);
                return r.Call(self, boundThis, combined);
            }, FunctionPrototype);
            return JsValue.FromNativeFunction(bound);
        });

        FunctionPrototype.DefineMethod("toString", (_, self, _) => JsValue.FromString(self.ToJsString()));

        var fnCtor = new JsNativeFunction("Function", (rt, _, args) =>
        {
            if (args.Length == 0)
            {
                return rt.Evaluate("(function() {})");
            }

            var body = rt.ToJsString(args[^1]);
            var paramNames = args.Length > 1 ? string.Join(", ", args[..^1].Select(a => rt.ToJsString(a))) : string.Empty;
            return rt.Evaluate($"(function({paramNames}) {{ {body} }})");
        }, FunctionPrototype);
        fnCtor.DefineValue("prototype", JsValue.FromObject(FunctionPrototype), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("Function", JsValue.FromNativeFunction(fnCtor), enumerable: false);
    }

    private void RegisterArrayBuiltins()
    {
        var arrCtor = new JsNativeFunction("Array", (_, _, args) =>
        {
            if (args.Length == 1 && args[0].IsNumber)
            {
                var len = (int)Math.Max(0, args[0].NumberValue);
                var arr = new JsArray(len, ArrayPrototype);
                for (var i = 0; i < len; i++)
                {
                    arr.Items.Add(JsValue.Undefined);
                }

                return JsValue.FromArray(arr);
            }

            return JsValue.FromArray(new JsArray(args, ArrayPrototype));
        }, FunctionPrototype);

        arrCtor.DefineValue("prototype", JsValue.FromObject(ArrayPrototype), writable: false, enumerable: false, configurable: false);
        ArrayPrototype.DefineValue("constructor", JsValue.FromNativeFunction(arrCtor), writable: true, enumerable: false, configurable: true);

        arrCtor.DefineMethod("isArray", (_, _, args) =>
            JsValue.FromBoolean(args.Length > 0 && args[0].IsArray));

        arrCtor.DefineMethod("from", (rt, _, args) =>
        {
            if (args.Length == 0)
            {
                return JsValue.FromArray(new JsArray(ArrayPrototype));
            }

            var items = rt.GetIterableValues(args[0]);
            var mapFn = args.Length > 1 && args[1].IsCallable ? args[1] : (JsValue?)null;
            var thisArg = args.Length > 2 ? args[2] : JsValue.Undefined;
            var result = new JsArray(items.Count, ArrayPrototype);
            for (var i = 0; i < items.Count; i++)
            {
                result.Items.Add(mapFn.HasValue ? rt.Call(mapFn.Value, thisArg, items[i], JsValue.FromNumber(i)) : items[i]);
            }

            return JsValue.FromArray(result);
        });

        arrCtor.DefineMethod("of", (_, _, args) => JsValue.FromArray(new JsArray(args, ArrayPrototype)));

        // Prototype methods
        ArrayPrototype.DefineMethod("push", (_, self, args) =>
        {
            if (self.ArrayValue is { } a)
            {
                a.Items.AddRange(args);
                return JsValue.FromNumber(a.Items.Count);
            }

            return JsValue.Zero;
        });

        ArrayPrototype.DefineMethod("pop", (_, self, _) =>
        {
            if (self.ArrayValue is { } a && a.Items.Count > 0)
            {
                var val = a.Items[^1];
                a.Items.RemoveAt(a.Items.Count - 1);
                return val;
            }

            return JsValue.Undefined;
        });

        ArrayPrototype.DefineMethod("shift", (_, self, _) =>
        {
            if (self.ArrayValue is { } a && a.Items.Count > 0)
            {
                var val = a.Items[0];
                a.Items.RemoveAt(0);
                return val;
            }

            return JsValue.Undefined;
        });

        ArrayPrototype.DefineMethod("unshift", (_, self, args) =>
        {
            if (self.ArrayValue is { } a)
            {
                a.Items.InsertRange(0, args);
                return JsValue.FromNumber(a.Items.Count);
            }

            return JsValue.Zero;
        });

        ArrayPrototype.DefineMethod("slice", (rt, self, args) =>
        {
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var len = items.Count;
            var start = args.Length > 0 && !args[0].IsUndefined ? ClampIndex(args[0].ToInt32(), len) : 0;
            var end = args.Length > 1 && !args[1].IsUndefined ? ClampIndex(args[1].ToInt32(), len) : len;
            var count = Math.Max(0, end - start);
            var res = new JsArray(count, ArrayPrototype);
            for (var i = start; i < end; i++)
            {
                res.Items.Add(items[i]);
            }

            return JsValue.FromArray(res);
        });

        ArrayPrototype.DefineMethod("splice", (_, self, args) =>
        {
            if (self.ArrayValue is not { } a)
            {
                return JsValue.FromArray(new JsArray(ArrayPrototype));
            }

            var len = a.Items.Count;
            var start = args.Length > 0 ? ClampIndex(args[0].ToInt32(), len) : 0;
            var deleteCount = args.Length > 1
                ? Math.Clamp(args[1].ToInt32(), 0, len - start)
                : len - start;

            var removed = new JsArray(ArrayPrototype);
            for (var i = 0; i < deleteCount; i++)
            {
                removed.Items.Add(a.Items[start]);
                a.Items.RemoveAt(start);
            }

            if (args.Length > 2)
            {
                a.Items.InsertRange(start, args[2..]);
            }

            return JsValue.FromArray(removed);
        });

        ArrayPrototype.DefineMethod("concat", (rt, self, args) =>
        {
            var res = new JsArray(rt.GetIterableValues(self), ArrayPrototype);
            foreach (var arg in args)
            {
                if (arg.IsArray && arg.ArrayValue is { } other)
                {
                    res.Items.AddRange(other.Items);
                }
                else
                {
                    res.Items.Add(arg);
                }
            }

            return JsValue.FromArray(res);
        });

        ArrayPrototype.DefineMethod("join", (rt, self, args) =>
        {
            var sep = args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : ",";
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var sb = new StringBuilder();
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(sep);
                }

                if (!items[i].IsNullOrUndefined)
                {
                    sb.Append(rt.ToJsString(items[i]));
                }
            }

            return JsValue.FromString(sb.ToString());
        });

        ArrayPrototype.DefineMethod("toString", (rt, self, _) =>
        {
            var joinFn = ArrayPrototype.GetProperty("join", rt);
            return rt.Call(joinFn, self);
        });

        ArrayPrototype.DefineMethod("reverse", (_, self, _) =>
        {
            self.ArrayValue?.Items.Reverse();
            return self;
        });

        ArrayPrototype.DefineMethod("sort", (rt, self, args) =>
        {
            if (self.ArrayValue is not { } a)
            {
                return self;
            }

            var cmp = args.Length > 0 && args[0].IsCallable ? args[0] : (JsValue?)null;
            a.Items.Sort((x, y) =>
            {
                if (x.IsUndefined && y.IsUndefined) return 0;
                if (x.IsUndefined) return 1;
                if (y.IsUndefined) return -1;
                if (cmp.HasValue)
                {
                    var d = rt.Call(cmp.Value, JsValue.Undefined, x, y).ToNumber();
                    return d < 0 ? -1 : d > 0 ? 1 : 0;
                }

                return string.CompareOrdinal(rt.ToJsString(x), rt.ToJsString(y));
            });
            return self;
        });

        ArrayPrototype.DefineMethod("indexOf", (rt, self, args) =>
        {
            var target = args.Length > 0 ? args[0] : JsValue.Undefined;
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var from = args.Length > 1 ? ClampIndex(args[1].ToInt32(), items.Count) : 0;
            for (var i = from; i < items.Count; i++)
            {
                if (JsValue.StrictEquals(items[i], target))
                {
                    return JsValue.FromNumber(i);
                }
            }

            return JsValue.FromNumber(-1);
        });

        ArrayPrototype.DefineMethod("lastIndexOf", (rt, self, args) =>
        {
            var target = args.Length > 0 ? args[0] : JsValue.Undefined;
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var from = args.Length > 1 ? Math.Min(items.Count - 1, args[1].ToInt32() < 0 ? items.Count + args[1].ToInt32() : args[1].ToInt32()) : items.Count - 1;
            for (var i = from; i >= 0; i--)
            {
                if (JsValue.StrictEquals(items[i], target))
                {
                    return JsValue.FromNumber(i);
                }
            }

            return JsValue.FromNumber(-1);
        });

        ArrayPrototype.DefineMethod("includes", (rt, self, args) =>
        {
            var target = args.Length > 0 ? args[0] : JsValue.Undefined;
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var from = args.Length > 1 ? ClampIndex(args[1].ToInt32(), items.Count) : 0;
            for (var i = from; i < items.Count; i++)
            {
                if (JsValue.SameValueZero(items[i], target))
                {
                    return JsValue.True;
                }
            }

            return JsValue.False;
        });

        ArrayPrototype.DefineMethod("at", (rt, self, args) =>
        {
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var idx = args.Length > 0 ? args[0].ToInt32() : 0;
            if (idx < 0) idx += items.Count;
            return idx >= 0 && idx < items.Count ? items[idx] : JsValue.Undefined;
        });

        ArrayPrototype.DefineMethod("forEach", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.Undefined;
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var count = items.Count;
            var cbArgs = new JsValue[3];
            cbArgs[2] = self;
            if (fn.FunctionValue is { CompiledChunk: JsBytecodeChunk compiled } jsFn)
            {
                for (var i = 0; i < count && i < items.Count; i++)
                {
                    cbArgs[0] = items[i];
                    cbArgs[1] = JsValue.FromNumber(i);
                    rt.CallCompiledFast(jsFn, compiled, thisArg, cbArgs);
                }
            }
            else
            {
                for (var i = 0; i < count && i < items.Count; i++)
                {
                    cbArgs[0] = items[i];
                    cbArgs[1] = JsValue.FromNumber(i);
                    rt.Call(fn, thisArg, cbArgs);
                }
            }

            return JsValue.Undefined;
        });

        ArrayPrototype.DefineMethod("map", (rt, self, args) =>
        {
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var count = items.Count;
            var res = new JsArray(count, ArrayPrototype);
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.FromArray(res);
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var cbArgs = new JsValue[3];
            cbArgs[2] = self;
            if (fn.FunctionValue is { CompiledChunk: JsBytecodeChunk compiled } jsFn)
            {
                for (var i = 0; i < count && i < items.Count; i++)
                {
                    cbArgs[0] = items[i];
                    cbArgs[1] = JsValue.FromNumber(i);
                    res.Items.Add(rt.CallCompiledFast(jsFn, compiled, thisArg, cbArgs));
                }
            }
            else
            {
                for (var i = 0; i < count && i < items.Count; i++)
                {
                    cbArgs[0] = items[i];
                    cbArgs[1] = JsValue.FromNumber(i);
                    res.Items.Add(rt.Call(fn, thisArg, cbArgs));
                }
            }

            return JsValue.FromArray(res);
        });

        ArrayPrototype.DefineMethod("filter", (rt, self, args) =>
        {
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var count = items.Count;
            var res = new JsArray(ArrayPrototype);
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.FromArray(res);
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var cbArgs = new JsValue[3];
            cbArgs[2] = self;
            if (fn.FunctionValue is { CompiledChunk: JsBytecodeChunk compiled } jsFn)
            {
                for (var i = 0; i < count && i < items.Count; i++)
                {
                    var item = items[i];
                    cbArgs[0] = item;
                    cbArgs[1] = JsValue.FromNumber(i);
                    if (rt.CallCompiledFast(jsFn, compiled, thisArg, cbArgs).ToBoolean())
                    {
                        res.Items.Add(item);
                    }
                }
            }
            else
            {
                for (var i = 0; i < count && i < items.Count; i++)
                {
                    var item = items[i];
                    cbArgs[0] = item;
                    cbArgs[1] = JsValue.FromNumber(i);
                    if (rt.Call(fn, thisArg, cbArgs).ToBoolean())
                    {
                        res.Items.Add(item);
                    }
                }
            }

            return JsValue.FromArray(res);
        });

        ArrayPrototype.DefineMethod("find", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.Undefined;
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var count = items.Count;
            var cbArgs = new JsValue[3];
            cbArgs[2] = self;
            for (var i = 0; i < count && i < items.Count; i++)
            {
                var item = items[i];
                cbArgs[0] = item;
                cbArgs[1] = JsValue.FromNumber(i);
                if (rt.Call(fn, thisArg, cbArgs).ToBoolean())
                {
                    return item;
                }
            }

            return JsValue.Undefined;
        });

        ArrayPrototype.DefineMethod("findIndex", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.FromNumber(-1);
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var count = items.Count;
            var cbArgs = new JsValue[3];
            cbArgs[2] = self;
            for (var i = 0; i < count && i < items.Count; i++)
            {
                cbArgs[0] = items[i];
                cbArgs[1] = JsValue.FromNumber(i);
                if (rt.Call(fn, thisArg, cbArgs).ToBoolean())
                {
                    return JsValue.FromNumber(i);
                }
            }

            return JsValue.FromNumber(-1);
        });

        ArrayPrototype.DefineMethod("some", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.False;
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var count = items.Count;
            var cbArgs = new JsValue[3];
            cbArgs[2] = self;
            for (var i = 0; i < count && i < items.Count; i++)
            {
                cbArgs[0] = items[i];
                cbArgs[1] = JsValue.FromNumber(i);
                if (rt.Call(fn, thisArg, cbArgs).ToBoolean())
                {
                    return JsValue.True;
                }
            }

            return JsValue.False;
        });

        ArrayPrototype.DefineMethod("every", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.True;
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var count = items.Count;
            var cbArgs = new JsValue[3];
            cbArgs[2] = self;
            for (var i = 0; i < count && i < items.Count; i++)
            {
                cbArgs[0] = items[i];
                cbArgs[1] = JsValue.FromNumber(i);
                if (!rt.Call(fn, thisArg, cbArgs).ToBoolean())
                {
                    return JsValue.False;
                }
            }

            return JsValue.True;
        });

        ArrayPrototype.DefineMethod("reduce", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) throw rt.CreateJsException("TypeError", "reduce callback is not a function");
            var items = self.ArrayValue is { } selfArr ? selfArr.Items : rt.GetIterableValues(self);
            var count = items.Count;
            var fn = args[0];
            var start = 0;
            JsValue acc;
            if (args.Length > 1)
            {
                acc = args[1];
            }
            else if (count > 0)
            {
                acc = items[0];
                start = 1;
            }
            else
            {
                throw rt.CreateJsException("TypeError", "Reduce of empty array with no initial value");
            }

            var cbArgs = new JsValue[4];
            cbArgs[3] = self;
            if (fn.FunctionValue is { CompiledChunk: JsBytecodeChunk compiled } jsFn)
            {
                for (var i = start; i < count && i < items.Count; i++)
                {
                    cbArgs[0] = acc;
                    cbArgs[1] = items[i];
                    cbArgs[2] = JsValue.FromNumber(i);
                    acc = rt.CallCompiledFast(jsFn, compiled, JsValue.Undefined, cbArgs);
                }
            }
            else
            {
                for (var i = start; i < count && i < items.Count; i++)
                {
                    cbArgs[0] = acc;
                    cbArgs[1] = items[i];
                    cbArgs[2] = JsValue.FromNumber(i);
                    acc = rt.Call(fn, JsValue.Undefined, cbArgs);
                }
            }

            return acc;
        });

        ArrayPrototype.DefineMethod("reduceRight", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) throw rt.CreateJsException("TypeError", "reduceRight callback is not a function");
            var items = rt.GetIterableValues(self);
            var fn = args[0];
            var start = items.Count - 1;
            JsValue acc;
            if (args.Length > 1)
            {
                acc = args[1];
            }
            else if (items.Count > 0)
            {
                acc = items[^1];
                start = items.Count - 2;
            }
            else
            {
                throw rt.CreateJsException("TypeError", "Reduce of empty array with no initial value");
            }

            for (var i = start; i >= 0; i--)
            {
                acc = rt.Call(fn, JsValue.Undefined, acc, items[i], JsValue.FromNumber(i), self);
            }

            return acc;
        });

        ArrayPrototype.DefineMethod("flat", (rt, self, args) =>
        {
            var depth = args.Length > 0 && !args[0].IsUndefined ? (double.IsPositiveInfinity(args[0].ToNumber()) ? int.MaxValue : args[0].ToInt32()) : 1;
            var res = new JsArray(ArrayPrototype);
            void Flatten(List<JsValue> list, int d)
            {
                foreach (var item in list)
                {
                    if (d > 0 && item.IsArray && item.ArrayValue is { } sub)
                    {
                        Flatten(sub.Items, d - 1);
                    }
                    else
                    {
                        res.Items.Add(item);
                    }
                }
            }

            Flatten(rt.GetIterableValues(self), depth);
            return JsValue.FromArray(res);
        });

        ArrayPrototype.DefineMethod("flatMap", (rt, self, args) =>
        {
            var res = new JsArray(ArrayPrototype);
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.FromArray(res);
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var items = rt.GetIterableValues(self);
            for (var i = 0; i < items.Count; i++)
            {
                var mapped = rt.Call(fn, thisArg, items[i], JsValue.FromNumber(i), self);
                if (mapped.IsArray && mapped.ArrayValue is { } sub)
                {
                    res.Items.AddRange(sub.Items);
                }
                else
                {
                    res.Items.Add(mapped);
                }
            }

            return JsValue.FromArray(res);
        });

        ArrayPrototype.DefineMethod("fill", (_, self, args) =>
        {
            if (self.ArrayValue is not { } a) return self;
            var fillVal = args.Length > 0 ? args[0] : JsValue.Undefined;
            var start = args.Length > 1 && !args[1].IsUndefined ? ClampIndex(args[1].ToInt32(), a.Items.Count) : 0;
            var end = args.Length > 2 && !args[2].IsUndefined ? ClampIndex(args[2].ToInt32(), a.Items.Count) : a.Items.Count;
            for (var i = start; i < end; i++)
            {
                a.Items[i] = fillVal;
            }

            return self;
        });

        ArrayPrototype.DefineMethod("keys", (rt, self, _) =>
        {
            var items = rt.GetIterableValues(self);
            var res = new JsArray(items.Count, ArrayPrototype);
            for (var i = 0; i < items.Count; i++) res.Items.Add(JsValue.FromNumber(i));
            return JsValue.FromArray(res);
        });

        ArrayPrototype.DefineMethod("values", (rt, self, _) => JsValue.FromArray(new JsArray(rt.GetIterableValues(self), ArrayPrototype)));

        ArrayPrototype.DefineMethod("entries", (rt, self, _) =>
        {
            var items = rt.GetIterableValues(self);
            var res = new JsArray(items.Count, ArrayPrototype);
            for (var i = 0; i < items.Count; i++)
            {
                res.Items.Add(JsValue.FromArray(new JsArray([JsValue.FromNumber(i), items[i]], ArrayPrototype)));
            }

            return JsValue.FromArray(res);
        });

        GlobalObject.DefineValue("Array", JsValue.FromNativeFunction(arrCtor), enumerable: false);
    }

    private string ThisStringValue(JsValue self, string methodName)
    {
        if (self.IsString) return self.StringValue!;
        if (self.AsObject is { } obj)
        {
            if (obj.NativeHost is string boxed) return boxed;
            if (ReferenceEquals(obj, StringPrototype)) return string.Empty;
        }
        throw CreateJsException("TypeError", $"String.prototype.{methodName} requires that 'this' be a String");
    }

    private double ThisNumberValue(JsValue self, string methodName)
    {
        if (self.IsNumber) return self.NumberValue;
        if (self.AsObject is { } obj)
        {
            if (obj.NativeHost is double boxed) return boxed;
            if (ReferenceEquals(obj, NumberPrototype)) return 0.0;
        }
        throw CreateJsException("TypeError", $"Number.prototype.{methodName} requires that 'this' be a Number");
    }

    private bool ThisBooleanValue(JsValue self, string methodName)
    {
        if (self.IsBoolean) return self.BooleanValue;
        if (self.AsObject is { } obj)
        {
            if (obj.NativeHost is bool boxed) return boxed;
            if (ReferenceEquals(obj, BooleanPrototype)) return false;
        }
        throw CreateJsException("TypeError", $"Boolean.prototype.{methodName} requires that 'this' be a Boolean");
    }

    private bool IsRegExp(JsValue value)
    {
        if (value.AsObject is not { } obj) return false;
        if (SymbolMatch is not null)
        {
            var matcher = obj.GetProperty(SymbolMatch.PropertyKey, this);
            if (!matcher.IsUndefined) return matcher.ToBoolean();
        }
        return obj.NativeHost is JsRegExpHost;
    }

    private JsObject CreateBoxedString(string s, JsObject? target = null)
    {
        var inst = target ?? new JsObject(StringPrototype);
        inst.ClassName = "String";
        inst.NativeHost = s;
        inst.DefineValue("length", JsValue.FromNumber(s.Length), writable: false, enumerable: false, configurable: false);
        for (var i = 0; i < s.Length; i++)
        {
            inst.DefineValue(i.ToString(CultureInfo.InvariantCulture), JsValue.FromString(s[i].ToString()), writable: false, enumerable: true, configurable: false);
        }
        return inst;
    }

    private void RegisterStringBuiltins()
    {
        var strCtor = new JsNativeFunction("String", (rt, self, args) =>
        {
            var s = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            if (self.AsObject is { } inst && ReferenceEquals(inst.Prototype, StringPrototype) && !ReferenceEquals(inst, StringPrototype) && inst.NativeHost is null)
            {
                return JsValue.FromObject(rt.CreateBoxedString(s, inst));
            }
            return JsValue.FromString(s);
        }, FunctionPrototype);
        strCtor.DefineValue("prototype", JsValue.FromObject(StringPrototype), writable: false, enumerable: false, configurable: false);
        StringPrototype.DefineValue("constructor", JsValue.FromNativeFunction(strCtor), writable: true, enumerable: false, configurable: true);

        strCtor.DefineMethod("fromCharCode", (_, _, args) =>
        {
            var chars = new char[args.Length];
            for (var i = 0; i < args.Length; i++) chars[i] = (char)(args[i].ToInt32() & 0xFFFF);
            return JsValue.FromString(new string(chars));
        });

        strCtor.DefineMethod("fromCodePoint", (rt, _, args) =>
        {
            var sb = new StringBuilder();
            foreach (var a in args)
            {
                var n = a.ToNumber();
                if (!double.IsFinite(n) || Math.Truncate(n) != n || n < 0 || n > 0x10FFFF)
                {
                    throw rt.CreateJsException("RangeError", $"Invalid code point {n}");
                }

                var cp = (int)n;
                sb.Append(cp <= 0xFFFF ? ((char)cp).ToString() : char.ConvertFromUtf32(cp));
            }
            return JsValue.FromString(sb.ToString());
        });

        strCtor.DefineMethod("raw", (rt, _, args) =>
        {
            if (args.Length == 0 || args[0].IsNullOrUndefined)
            {
                throw rt.CreateJsException("TypeError", "Cannot convert undefined or null to object");
            }

            var cookedObj = args[0].AsObject;
            var rawVal = cookedObj is not null ? cookedObj.GetProperty("raw", rt) : JsValue.Undefined;
            if (rawVal.IsNullOrUndefined)
            {
                throw rt.CreateJsException("TypeError", "Cannot convert undefined or null to object");
            }

            var rawItems = rt.GetIterableValues(rawVal);
            if (rawItems.Count == 0) return JsValue.EmptyString;
            var sb = new StringBuilder();
            for (var i = 0; i < rawItems.Count; i++)
            {
                sb.Append(rt.ToJsString(rawItems[i]));
                if (i + 1 < rawItems.Count && i + 1 < args.Length)
                {
                    sb.Append(rt.ToJsString(args[i + 1]));
                }
            }

            return JsValue.FromString(sb.ToString());
        });

        StringPrototype.DefineMethod("charAt", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var idx = args.Length > 0 ? args[0].ToInt32() : 0;
            return JsValue.FromString(idx >= 0 && idx < s.Length ? s[idx].ToString() : string.Empty);
        });

        StringPrototype.DefineMethod("charCodeAt", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var idx = args.Length > 0 ? args[0].ToInt32() : 0;
            return idx >= 0 && idx < s.Length ? JsValue.FromNumber(s[idx]) : JsValue.NaN;
        });

        StringPrototype.DefineMethod("codePointAt", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var idx = args.Length > 0 ? args[0].ToInt32() : 0;
            if (idx < 0 || idx >= s.Length) return JsValue.Undefined;
            var cp = char.IsHighSurrogate(s[idx]) && idx + 1 < s.Length && char.IsLowSurrogate(s[idx + 1])
                ? char.ConvertToUtf32(s[idx], s[idx + 1])
                : s[idx];
            return JsValue.FromNumber(cp);
        });

        StringPrototype.DefineMethod("at", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var idx = args.Length > 0 ? args[0].ToInt32() : 0;
            if (idx < 0) idx += s.Length;
            return idx >= 0 && idx < s.Length ? JsValue.FromString(s[idx].ToString()) : JsValue.Undefined;
        });

        StringPrototype.DefineMethod("indexOf", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var search = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            var pos = args.Length > 1 ? Math.Clamp(args[1].ToInt32(), 0, s.Length) : 0;
            return JsValue.FromNumber(s.IndexOf(search, pos, StringComparison.Ordinal));
        });

        StringPrototype.DefineMethod("lastIndexOf", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var search = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            if (search.Length == 0)
            {
                return JsValue.FromNumber(args.Length > 1 ? Math.Clamp(args[1].ToInt32(), 0, s.Length) : s.Length);
            }

            var pos = args.Length > 1 ? Math.Clamp(args[1].ToInt32(), 0, Math.Max(0, s.Length - 1)) : s.Length - 1;
            return JsValue.FromNumber(s.Length == 0 ? -1 : s.LastIndexOf(search, pos, StringComparison.Ordinal));
        });

        StringPrototype.DefineMethod("includes", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            if (args.Length > 0 && rt.IsRegExp(args[0]))
            {
                throw rt.CreateJsException("TypeError", "First argument to String.prototype.includes must not be a regular expression");
            }
            var search = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            var pos = args.Length > 1 ? Math.Clamp(args[1].ToInt32(), 0, s.Length) : 0;
            return JsValue.FromBoolean(s.IndexOf(search, pos, StringComparison.Ordinal) >= 0);
        });

        StringPrototype.DefineMethod("startsWith", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            if (args.Length > 0 && rt.IsRegExp(args[0]))
            {
                throw rt.CreateJsException("TypeError", "First argument to String.prototype.startsWith must not be a regular expression");
            }
            var search = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            var pos = args.Length > 1 ? Math.Clamp(args[1].ToInt32(), 0, s.Length) : 0;
            return JsValue.FromBoolean(s.AsSpan(pos).StartsWith(search, StringComparison.Ordinal));
        });

        StringPrototype.DefineMethod("endsWith", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            if (args.Length > 0 && rt.IsRegExp(args[0]))
            {
                throw rt.CreateJsException("TypeError", "First argument to String.prototype.endsWith must not be a regular expression");
            }
            var search = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            var end = args.Length > 1 && !args[1].IsUndefined ? Math.Clamp(args[1].ToInt32(), 0, s.Length) : s.Length;
            return JsValue.FromBoolean(s.AsSpan(0, end).EndsWith(search, StringComparison.Ordinal));
        });

        StringPrototype.DefineMethod("slice", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var start = args.Length > 0 && !args[0].IsUndefined ? ClampIndex(args[0].ToInt32(), s.Length) : 0;
            var end = args.Length > 1 && !args[1].IsUndefined ? ClampIndex(args[1].ToInt32(), s.Length) : s.Length;
            return JsValue.FromString(end > start ? s[start..end] : string.Empty);
        });

        StringPrototype.DefineMethod("substring", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var start = args.Length > 0 && !args[0].IsUndefined ? Math.Clamp(args[0].ToInt32(), 0, s.Length) : 0;
            var end = args.Length > 1 && !args[1].IsUndefined ? Math.Clamp(args[1].ToInt32(), 0, s.Length) : s.Length;
            if (start > end) (start, end) = (end, start);
            return JsValue.FromString(s[start..end]);
        });

        StringPrototype.DefineMethod("substr", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var start = args.Length > 0 ? ClampIndex(args[0].ToInt32(), s.Length) : 0;
            var len = args.Length > 1 && !args[1].IsUndefined ? Math.Clamp(args[1].ToInt32(), 0, s.Length - start) : s.Length - start;
            return JsValue.FromString(s.Substring(start, len));
        });

        StringPrototype.DefineMethod("split", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var res = new JsArray(ArrayPrototype);
            if (args.Length == 0 || args[0].IsUndefined)
            {
                res.Items.Add(JsValue.FromString(s));
                return JsValue.FromArray(res);
            }

            var limit = args.Length > 1 && !args[1].IsUndefined ? Math.Max(0, args[1].ToInt32()) : int.MaxValue;
            if (args[0].AsObject?.NativeHost is JsRegExpHost re)
            {
                var parts = re.Regex.Split(s);
                for (var i = 0; i < parts.Length && res.Items.Count < limit; i++)
                {
                    res.Items.Add(JsValue.FromString(parts[i]));
                }
            }
            else
            {
                var sep = rt.ToJsString(args[0]);
                if (sep.Length == 0)
                {
                    for (var i = 0; i < s.Length && res.Items.Count < limit; i++)
                    {
                        res.Items.Add(JsValue.FromString(s[i].ToString()));
                    }
                }
                else
                {
                    var parts = s.Split(sep);
                    for (var i = 0; i < parts.Length && res.Items.Count < limit; i++)
                    {
                        res.Items.Add(JsValue.FromString(parts[i]));
                    }
                }
            }

            return JsValue.FromArray(res);
        });

        StringPrototype.DefineMethod("replace", (rt, self, args) => StringReplace(rt, self, args, replaceAll: false));
        StringPrototype.DefineMethod("replaceAll", (rt, self, args) => StringReplace(rt, self, args, replaceAll: true));

        StringPrototype.DefineMethod("match", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var re = args.Length > 0 && args[0].AsObject?.NativeHost is JsRegExpHost existing
                ? existing
                : new JsRegExpHost(args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : string.Empty, string.Empty);

            if (re.Global)
            {
                var matches = re.Regex.Matches(s);
                if (matches.Count == 0) return JsValue.Null;
                var arr = new JsArray(matches.Count, ArrayPrototype);
                foreach (Match m in matches) arr.Items.Add(JsValue.FromString(m.Value));
                return JsValue.FromArray(arr);
            }

            var match = re.Regex.Match(s);
            return match.Success ? BuildMatchArray(match, s) : JsValue.Null;
        });

        StringPrototype.DefineMethod("search", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var re = args.Length > 0 && args[0].AsObject?.NativeHost is JsRegExpHost existing
                ? existing
                : new JsRegExpHost(args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : string.Empty, string.Empty);
            var m = re.Regex.Match(s);
            return JsValue.FromNumber(m.Success ? m.Index : -1);
        });

        StringPrototype.DefineMethod("toLowerCase", (rt, self, _) => JsValue.FromString(rt.ToJsString(self).ToLowerInvariant()));
        StringPrototype.DefineMethod("toUpperCase", (rt, self, _) => JsValue.FromString(rt.ToJsString(self).ToUpperInvariant()));
        StringPrototype.DefineMethod("trim", (rt, self, _) => JsValue.FromString(rt.ToJsString(self).Trim()));
        StringPrototype.DefineMethod("trimStart", (rt, self, _) => JsValue.FromString(rt.ToJsString(self).TrimStart()));
        StringPrototype.DefineMethod("trimLeft", (rt, self, _) => JsValue.FromString(rt.ToJsString(self).TrimStart()));
        StringPrototype.DefineMethod("trimEnd", (rt, self, _) => JsValue.FromString(rt.ToJsString(self).TrimEnd()));
        StringPrototype.DefineMethod("trimRight", (rt, self, _) => JsValue.FromString(rt.ToJsString(self).TrimEnd()));

        StringPrototype.DefineMethod("padStart", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var targetLen = args.Length > 0 ? args[0].ToInt32() : 0;
            if (targetLen <= s.Length) return JsValue.FromString(s);
            var pad = args.Length > 1 && !args[1].IsUndefined ? rt.ToJsString(args[1]) : " ";
            if (pad.Length == 0) return JsValue.FromString(s);
            var needed = targetLen - s.Length;
            var sb = new StringBuilder(targetLen);
            while (sb.Length < needed) sb.Append(pad);
            return JsValue.FromString(sb.ToString(0, needed) + s);
        });

        StringPrototype.DefineMethod("padEnd", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var targetLen = args.Length > 0 ? args[0].ToInt32() : 0;
            if (targetLen <= s.Length) return JsValue.FromString(s);
            var pad = args.Length > 1 && !args[1].IsUndefined ? rt.ToJsString(args[1]) : " ";
            if (pad.Length == 0) return JsValue.FromString(s);
            var sb = new StringBuilder(s, targetLen);
            while (sb.Length < targetLen) sb.Append(pad);
            return JsValue.FromString(sb.ToString(0, targetLen));
        });

        StringPrototype.DefineMethod("repeat", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var count = args.Length > 0 ? Math.Max(0, args[0].ToInt32()) : 0;
            if (count == 0 || s.Length == 0) return JsValue.EmptyString;
            var sb = new StringBuilder(s.Length * Math.Min(count, 10000));
            for (var i = 0; i < count; i++) sb.Append(s);
            return JsValue.FromString(sb.ToString());
        });

        StringPrototype.DefineMethod("concat", (rt, self, args) =>
        {
            var sb = new StringBuilder(rt.ToJsString(self));
            foreach (var a in args) sb.Append(rt.ToJsString(a));
            return JsValue.FromString(sb.ToString());
        });

        StringPrototype.DefineMethod("toString", (rt, self, _) => JsValue.FromString(rt.ThisStringValue(self, "toString")));
        StringPrototype.DefineMethod("valueOf", (rt, self, _) => JsValue.FromString(rt.ThisStringValue(self, "valueOf")));

        GlobalObject.DefineValue("String", JsValue.FromNativeFunction(strCtor), enumerable: false);
    }

    private JsValue StringReplace(JsRuntime rt, JsValue self, JsValue[] args, bool replaceAll)
    {
        var s = rt.ToJsString(self);
        if (args.Length < 2)
        {
            return JsValue.FromString(s);
        }

        var replacement = args[1];
        if (args[0].AsObject?.NativeHost is JsRegExpHost re)
        {
            var count = (re.Global || replaceAll) ? int.MaxValue : 1;
            var result = re.Regex.Replace(s, m =>
            {
                if (replacement.IsCallable)
                {
                    var groupCount = m.Groups.Count;
                    var cbArgs = new JsValue[groupCount + 2];
                    for (var g = 0; g < groupCount; g++)
                    {
                        cbArgs[g] = m.Groups[g].Success ? JsValue.FromString(m.Groups[g].Value) : JsValue.Undefined;
                    }

                    cbArgs[groupCount] = JsValue.FromNumber(m.Index);
                    cbArgs[groupCount + 1] = JsValue.FromString(s);
                    return rt.ToJsString(rt.Call(replacement, JsValue.Undefined, cbArgs));
                }

                return ExpandReplacementPattern(rt.ToJsString(replacement), m, s);
            }, count);
            return JsValue.FromString(result);
        }

        var search = rt.ToJsString(args[0]);
        if (search.Length == 0)
        {
            var repStr = replacement.IsCallable
                ? rt.ToJsString(rt.Call(replacement, JsValue.Undefined, JsValue.EmptyString, JsValue.Zero, JsValue.FromString(s)))
                : rt.ToJsString(replacement);
            return JsValue.FromString(repStr + s);
        }

        if (replaceAll)
        {
            if (replacement.IsCallable)
            {
                var sb = new StringBuilder();
                var idx = 0;
                while (idx <= s.Length)
                {
                    var found = s.IndexOf(search, idx, StringComparison.Ordinal);
                    if (found < 0)
                    {
                        sb.Append(s.AsSpan(idx));
                        break;
                    }

                    sb.Append(s.AsSpan(idx, found - idx));
                    sb.Append(rt.ToJsString(rt.Call(replacement, JsValue.Undefined, JsValue.FromString(search), JsValue.FromNumber(found), JsValue.FromString(s))));
                    idx = found + search.Length;
                }

                return JsValue.FromString(sb.ToString());
            }

            return JsValue.FromString(s.Replace(search, rt.ToJsString(replacement), StringComparison.Ordinal));
        }

        var pos = s.IndexOf(search, StringComparison.Ordinal);
        if (pos < 0)
        {
            return JsValue.FromString(s);
        }

        var rep = replacement.IsCallable
            ? rt.ToJsString(rt.Call(replacement, JsValue.Undefined, JsValue.FromString(search), JsValue.FromNumber(pos), JsValue.FromString(s)))
            : rt.ToJsString(replacement);
        return JsValue.FromString(string.Concat(s.AsSpan(0, pos), rep, s.AsSpan(pos + search.Length)));
    }

    private static string ExpandReplacementPattern(string pattern, Match m, string input)
    {
        if (!pattern.Contains('$'))
        {
            return pattern;
        }

        var sb = new StringBuilder(pattern.Length);
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '$' && i + 1 < pattern.Length)
            {
                var next = pattern[i + 1];
                if (next == '$') { sb.Append('$'); i++; continue; }
                if (next == '&') { sb.Append(m.Value); i++; continue; }
                if (next == '`') { sb.Append(input.AsSpan(0, m.Index)); i++; continue; }
                if (next == '\'') { sb.Append(input.AsSpan(m.Index + m.Length)); i++; continue; }
                if (char.IsAsciiDigit(next))
                {
                    var gIdx = next - '0';
                    if (gIdx > 0 && gIdx < m.Groups.Count)
                    {
                        sb.Append(m.Groups[gIdx].Value);
                        i++;
                        continue;
                    }
                }
            }

            sb.Append(pattern[i]);
        }

        return sb.ToString();
    }

    private JsValue BuildMatchArray(Match match, string input)
    {
        var arr = new JsArray(match.Groups.Count, ArrayPrototype);
        for (var i = 0; i < match.Groups.Count; i++)
        {
            arr.Items.Add(match.Groups[i].Success ? JsValue.FromString(match.Groups[i].Value) : JsValue.Undefined);
        }

        arr.DefineValue("index", JsValue.FromNumber(match.Index));
        arr.DefineValue("input", JsValue.FromString(input));
        return JsValue.FromArray(arr);
    }

    private void RegisterNumberBuiltins()
    {
        var numCtor = new JsNativeFunction("Number", (_, self, args) =>
        {
            var n = args.Length > 0 ? args[0].ToNumber() : 0.0;
            if (self.AsObject is { } inst && ReferenceEquals(inst.Prototype, NumberPrototype) && !ReferenceEquals(inst, NumberPrototype) && inst.NativeHost is null)
            {
                inst.ClassName = "Number";
                inst.NativeHost = n;
                return JsValue.FromObject(inst);
            }
            return JsValue.FromNumber(n);
        }, FunctionPrototype);
        numCtor.DefineValue("prototype", JsValue.FromObject(NumberPrototype), writable: false, enumerable: false, configurable: false);
        NumberPrototype.DefineValue("constructor", JsValue.FromNativeFunction(numCtor), writable: true, enumerable: false, configurable: true);

        numCtor.DefineValue("NaN", JsValue.NaN, writable: false);
        numCtor.DefineValue("POSITIVE_INFINITY", JsValue.FromNumber(double.PositiveInfinity), writable: false);
        numCtor.DefineValue("NEGATIVE_INFINITY", JsValue.FromNumber(double.NegativeInfinity), writable: false);
        numCtor.DefineValue("MAX_SAFE_INTEGER", JsValue.FromNumber(9007199254740991.0), writable: false);
        numCtor.DefineValue("MIN_SAFE_INTEGER", JsValue.FromNumber(-9007199254740991.0), writable: false);
        numCtor.DefineValue("MAX_VALUE", JsValue.FromNumber(double.MaxValue), writable: false);
        numCtor.DefineValue("MIN_VALUE", JsValue.FromNumber(double.Epsilon), writable: false);
        numCtor.DefineValue("EPSILON", JsValue.FromNumber(2.220446049250313e-16), writable: false);

        numCtor.DefineMethod("isNaN", (_, _, args) => JsValue.FromBoolean(args.Length > 0 && args[0].IsNumber && double.IsNaN(args[0].NumberValue)));
        numCtor.DefineMethod("isFinite", (_, _, args) => JsValue.FromBoolean(args.Length > 0 && args[0].IsNumber && double.IsFinite(args[0].NumberValue)));
        numCtor.DefineMethod("isInteger", (_, _, args) => JsValue.FromBoolean(args.Length > 0 && args[0].IsNumber && double.IsFinite(args[0].NumberValue) && Math.Truncate(args[0].NumberValue) == args[0].NumberValue));
        numCtor.DefineMethod("isSafeInteger", (_, _, args) => JsValue.FromBoolean(args.Length > 0 && args[0].IsNumber && double.IsFinite(args[0].NumberValue) && Math.Truncate(args[0].NumberValue) == args[0].NumberValue && Math.Abs(args[0].NumberValue) <= 9007199254740991.0));
        numCtor.DefineMethod("parseInt", ParseIntBuiltin);
        numCtor.DefineMethod("parseFloat", ParseFloatBuiltin);

        NumberPrototype.DefineMethod("toFixed", (rt, self, args) =>
        {
            var d = rt.ThisNumberValue(self, "toFixed");
            var digits = args.Length > 0 ? Math.Clamp(args[0].ToInt32(), 0, 20) : 0;
            if (double.IsNaN(d) || double.IsInfinity(d)) return JsValue.FromString(JsValue.FormatNumber(d));
            return JsValue.FromString(d.ToString($"F{digits}", CultureInfo.InvariantCulture));
        });

        NumberPrototype.DefineMethod("toPrecision", (rt, self, args) =>
        {
            var d = rt.ThisNumberValue(self, "toPrecision");
            if (args.Length == 0 || args[0].IsUndefined) return JsValue.FromString(JsValue.FormatNumber(d));
            var p = Math.Clamp(args[0].ToInt32(), 1, 21);
            return JsValue.FromString(d.ToString($"G{p}", CultureInfo.InvariantCulture));
        });

        NumberPrototype.DefineMethod("toExponential", (rt, self, args) =>
        {
            var d = rt.ThisNumberValue(self, "toExponential");
            if (double.IsNaN(d) || double.IsInfinity(d))
            {
                return JsValue.FromString(JsValue.FormatNumber(d));
            }

            if (args.Length == 0 || args[0].IsUndefined)
            {
                var rawAuto = d.ToString("e15", CultureInfo.InvariantCulture);
                var eAuto = rawAuto.IndexOf('e');
                var mAuto = rawAuto[..eAuto];
                var expAuto = int.Parse(rawAuto[(eAuto + 1)..], CultureInfo.InvariantCulture);
                if (mAuto.Contains('.'))
                {
                    mAuto = mAuto.TrimEnd('0').TrimEnd('.');
                }

                return JsValue.FromString($"{mAuto}e{(expAuto >= 0 ? "+" : string.Empty)}{expAuto.ToString(CultureInfo.InvariantCulture)}");
            }

            var raw = args[0].ToNumber();
            if (double.IsInfinity(raw) || raw < 0 || raw > 100)
            {
                throw rt.CreateJsException("RangeError", "toExponential() argument must be between 0 and 100");
            }

            var digits = double.IsNaN(raw) ? 0 : (int)Math.Truncate(raw);
            if (d == 0.0)
            {
                var zeroMantissa = digits > 0 ? "0." + new string('0', digits) : "0";
                return JsValue.FromString($"{zeroMantissa}e+0");
            }

            var sign = d < 0 ? "-" : string.Empty;
            var abs = Math.Abs(d);
            // Parse shortest exact round-trip decimal digits to avoid IEEE-754 division drift
            // (e.g. 12345 / 10000 = 1.23449999999999993) and round-half-away-from-zero per ES spec.
            var g = abs.ToString("G17", CultureInfo.InvariantCulture);
            var ePos = g.IndexOfAny(['e', 'E']);
            var mantPart = ePos >= 0 ? g[..ePos] : g;
            var exp = ePos >= 0 ? int.Parse(g[(ePos + 1)..], CultureInfo.InvariantCulture) : 0;

            var dotPos = mantPart.IndexOf('.');
            int intLen;
            string sig;
            if (dotPos >= 0)
            {
                intLen = dotPos;
                sig = string.Concat(mantPart.AsSpan(0, dotPos), mantPart.AsSpan(dotPos + 1));
            }
            else
            {
                intLen = mantPart.Length;
                sig = mantPart;
            }

            var nz = 0;
            while (nz < sig.Length && sig[nz] == '0')
            {
                nz++;
                intLen--;
            }

            if (nz >= sig.Length)
            {
                sig = "0";
                exp = 0;
            }
            else
            {
                sig = sig[nz..];
                exp += intLen - 1;
            }

            var totalDigits = digits + 1;
            if (sig.Length > totalDigits)
            {
                var buf = sig[..totalDigits].ToCharArray();
                if (sig[totalDigits] >= '5')
                {
                    var carry = true;
                    for (var i = totalDigits - 1; i >= 0 && carry; i--)
                    {
                        if (buf[i] == '9')
                        {
                            buf[i] = '0';
                        }
                        else
                        {
                            buf[i] = (char)(buf[i] + 1);
                            carry = false;
                        }
                    }

                    if (carry)
                    {
                        buf[0] = '1';
                        for (var i = 1; i < buf.Length; i++) buf[i] = '0';
                        exp++;
                    }
                }

                sig = new string(buf);
            }
            else if (sig.Length < totalDigits)
            {
                sig = sig.PadRight(totalDigits, '0');
            }

            var mantissa = digits == 0 ? sig : $"{sig[0]}.{sig[1..]}";
            return JsValue.FromString($"{sign}{mantissa}e{(exp >= 0 ? "+" : string.Empty)}{exp.ToString(CultureInfo.InvariantCulture)}");
        });

        NumberPrototype.DefineMethod("valueOf", (rt, self, _) => JsValue.FromNumber(rt.ThisNumberValue(self, "valueOf")));
        NumberPrototype.DefineMethod("toLocaleString", (rt, self, _) => JsValue.FromString(JsValue.FormatNumber(rt.ThisNumberValue(self, "toLocaleString"))));

        NumberPrototype.DefineMethod("toString", (rt, self, args) =>
        {
            var d = rt.ThisNumberValue(self, "toString");
            var radix = args.Length > 0 && !args[0].IsUndefined ? args[0].ToInt32() : 10;
            if (radix == 10 || double.IsNaN(d) || double.IsInfinity(d))
            {
                return JsValue.FromString(JsValue.FormatNumber(d));
            }

            if (radix < 2 || radix > 36)
            {
                return JsValue.FromString(JsValue.FormatNumber(d));
            }

            return JsValue.FromString(FormatIntRadix((long)Math.Truncate(d), radix));
        });

        GlobalObject.DefineValue("Number", JsValue.FromNativeFunction(numCtor), enumerable: false);
    }

    private static string FormatIntRadix(long value, int radix)
    {
        if (value == 0) return "0";
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        var neg = value < 0;
        var v = neg ? (ulong)(-value) : (ulong)value;
        var sb = new StringBuilder();
        while (v > 0)
        {
            sb.Insert(0, digits[(int)(v % (ulong)radix)]);
            v /= (ulong)radix;
        }

        if (neg) sb.Insert(0, '-');
        return sb.ToString();
    }

    private void RegisterBooleanBuiltins()
    {
        var boolCtor = new JsNativeFunction("Boolean", (_, self, args) =>
        {
            var b = args.Length > 0 && args[0].ToBoolean();
            if (self.AsObject is { } inst && ReferenceEquals(inst.Prototype, BooleanPrototype) && !ReferenceEquals(inst, BooleanPrototype) && inst.NativeHost is null)
            {
                inst.ClassName = "Boolean";
                inst.NativeHost = b;
                return JsValue.FromObject(inst);
            }
            return JsValue.FromBoolean(b);
        }, FunctionPrototype);
        boolCtor.DefineValue("prototype", JsValue.FromObject(BooleanPrototype), writable: false, enumerable: false, configurable: false);
        BooleanPrototype.DefineValue("constructor", JsValue.FromNativeFunction(boolCtor), writable: true, enumerable: false, configurable: true);
        BooleanPrototype.DefineMethod("toString", (rt, self, _) => JsValue.FromString(rt.ThisBooleanValue(self, "toString") ? "true" : "false"));
        BooleanPrototype.DefineMethod("valueOf", (rt, self, _) => JsValue.FromBoolean(rt.ThisBooleanValue(self, "valueOf")));
        GlobalObject.DefineValue("Boolean", JsValue.FromNativeFunction(boolCtor), enumerable: false);
    }

    private void RegisterMathBuiltin()
    {
        var math = new JsObject(ObjectPrototype) { ClassName = "Math" };
        math.DefineValue("PI", JsValue.FromNumber(Math.PI), writable: false);
        math.DefineValue("E", JsValue.FromNumber(Math.E), writable: false);
        math.DefineValue("LN2", JsValue.FromNumber(Math.Log(2)), writable: false);
        math.DefineValue("LN10", JsValue.FromNumber(Math.Log(10)), writable: false);
        math.DefineValue("LOG2E", JsValue.FromNumber(Math.Log2(Math.E)), writable: false);
        math.DefineValue("LOG10E", JsValue.FromNumber(Math.Log10(Math.E)), writable: false);
        math.DefineValue("SQRT1_2", JsValue.FromNumber(Math.Sqrt(0.5)), writable: false);
        math.DefineValue("SQRT2", JsValue.FromNumber(Math.Sqrt(2)), writable: false);

        math.DefineMethod("abs", (_, _, a) => JsValue.FromNumber(Math.Abs(ArgNum(a, 0))));
        math.DefineMethod("ceil", (_, _, a) => JsValue.FromNumber(Math.Ceiling(ArgNum(a, 0))));
        math.DefineMethod("floor", (_, _, a) => JsValue.FromNumber(Math.Floor(ArgNum(a, 0))));
        math.DefineMethod("round", (_, _, a) =>
        {
            var x = ArgNum(a, 0);
            return JsValue.FromNumber(double.IsNaN(x) || double.IsInfinity(x) ? x : Math.Floor(x + 0.5));
        });
        math.DefineMethod("trunc", (_, _, a) => JsValue.FromNumber(Math.Truncate(ArgNum(a, 0))));
        math.DefineMethod("sqrt", (_, _, a) => JsValue.FromNumber(Math.Sqrt(ArgNum(a, 0))));
        math.DefineMethod("cbrt", (_, _, a) => JsValue.FromNumber(Math.Cbrt(ArgNum(a, 0))));
        math.DefineMethod("pow", (_, _, a) => JsValue.FromNumber(Math.Pow(ArgNum(a, 0), ArgNum(a, 1))));
        math.DefineMethod("log", (_, _, a) => JsValue.FromNumber(Math.Log(ArgNum(a, 0))));
        math.DefineMethod("log2", (_, _, a) => JsValue.FromNumber(Math.Log2(ArgNum(a, 0))));
        math.DefineMethod("log10", (_, _, a) => JsValue.FromNumber(Math.Log10(ArgNum(a, 0))));
        math.DefineMethod("exp", (_, _, a) => JsValue.FromNumber(Math.Exp(ArgNum(a, 0))));
        math.DefineMethod("sin", (_, _, a) => JsValue.FromNumber(Math.Sin(ArgNum(a, 0))));
        math.DefineMethod("cos", (_, _, a) => JsValue.FromNumber(Math.Cos(ArgNum(a, 0))));
        math.DefineMethod("tan", (_, _, a) => JsValue.FromNumber(Math.Tan(ArgNum(a, 0))));
        math.DefineMethod("asin", (_, _, a) => JsValue.FromNumber(Math.Asin(ArgNum(a, 0))));
        math.DefineMethod("acos", (_, _, a) => JsValue.FromNumber(Math.Acos(ArgNum(a, 0))));
        math.DefineMethod("atan", (_, _, a) => JsValue.FromNumber(Math.Atan(ArgNum(a, 0))));
        math.DefineMethod("atan2", (_, _, a) => JsValue.FromNumber(Math.Atan2(ArgNum(a, 0), ArgNum(a, 1))));
        math.DefineMethod("sign", (_, _, a) =>
        {
            var x = ArgNum(a, 0);
            return double.IsNaN(x) ? JsValue.NaN : JsValue.FromNumber(x > 0 ? 1 : x < 0 ? -1 : 0);
        });
        math.DefineMethod("random", (_, _, _) => JsValue.FromNumber(_random.NextDouble()));
        math.DefineMethod("min", (_, _, a) =>
        {
            if (a.Length == 0) return JsValue.FromNumber(double.PositiveInfinity);
            var min = double.PositiveInfinity;
            foreach (var v in a)
            {
                var n = v.ToNumber();
                if (double.IsNaN(n)) return JsValue.NaN;
                if (n < min) min = n;
            }

            return JsValue.FromNumber(min);
        });
        math.DefineMethod("max", (_, _, a) =>
        {
            if (a.Length == 0) return JsValue.FromNumber(double.NegativeInfinity);
            var max = double.NegativeInfinity;
            foreach (var v in a)
            {
                var n = v.ToNumber();
                if (double.IsNaN(n)) return JsValue.NaN;
                if (n > max) max = n;
            }

            return JsValue.FromNumber(max);
        });
        math.DefineMethod("hypot", (_, _, a) =>
        {
            if (a.Length == 0) return JsValue.FromNumber(0);
            var hasNaN = false;
            double max = 0;
            var nums = new double[a.Length];
            for (var i = 0; i < a.Length; i++)
            {
                var n = a[i].ToNumber();
                if (double.IsInfinity(n)) return JsValue.FromNumber(double.PositiveInfinity);
                if (double.IsNaN(n)) hasNaN = true;
                var abs = Math.Abs(n);
                if (abs > max) max = abs;
                nums[i] = abs;
            }

            if (hasNaN) return JsValue.NaN;
            if (max == 0) return JsValue.FromNumber(0);
            double sum = 0;
            foreach (var abs in nums)
            {
                var r = abs / max;
                sum += r * r;
            }

            return JsValue.FromNumber(max * Math.Sqrt(sum));
        });
        math.DefineMethod("imul", (_, _, a) =>
            JsValue.FromNumber(unchecked((a.Length > 0 ? a[0].ToInt32() : 0) * (a.Length > 1 ? a[1].ToInt32() : 0))));
        math.DefineMethod("clz32", (_, _, a) =>
            JsValue.FromNumber(System.Numerics.BitOperations.LeadingZeroCount((uint)(a.Length > 0 ? a[0].ToInt32() : 0))));
        math.DefineMethod("fround", (_, _, a) => JsValue.FromNumber((double)(float)ArgNum(a, 0)));
        math.DefineMethod("expm1", (_, _, a) =>
        {
            var x = ArgNum(a, 0);
            return JsValue.FromNumber(Math.Abs(x) < 1e-5 ? x + 0.5 * x * x : Math.Exp(x) - 1.0);
        });
        math.DefineMethod("log1p", (_, _, a) => JsValue.FromNumber(Math.Log(1.0 + ArgNum(a, 0))));
        math.DefineMethod("sinh", (_, _, a) => JsValue.FromNumber(Math.Sinh(ArgNum(a, 0))));
        math.DefineMethod("cosh", (_, _, a) => JsValue.FromNumber(Math.Cosh(ArgNum(a, 0))));
        math.DefineMethod("tanh", (_, _, a) => JsValue.FromNumber(Math.Tanh(ArgNum(a, 0))));
        math.DefineMethod("asinh", (_, _, a) => JsValue.FromNumber(Math.Asinh(ArgNum(a, 0))));
        math.DefineMethod("acosh", (_, _, a) => JsValue.FromNumber(Math.Acosh(ArgNum(a, 0))));
        math.DefineMethod("atanh", (_, _, a) => JsValue.FromNumber(Math.Atanh(ArgNum(a, 0))));

        GlobalObject.DefineValue("Math", JsValue.FromObject(math), enumerable: false);
    }

    private void RegisterJsonBuiltin()
    {
        var json = new JsObject(ObjectPrototype) { ClassName = "JSON" };
        json.DefineMethod("parse", (rt, _, args) =>
        {
            if (args.Length == 0) throw rt.CreateJsException("SyntaxError", "Unexpected end of JSON input");
            return rt.ParseJson(rt.ToJsString(args[0]));
        });

        json.DefineMethod("stringify", (rt, _, args) =>
        {
            if (args.Length == 0) return JsValue.Undefined;
            JsValue? replacer = args.Length > 1 && !args[1].IsNullOrUndefined ? args[1] : null;
            string? indent = null;
            if (args.Length > 2 && !args[2].IsNullOrUndefined)
            {
                indent = args[2].IsNumber ? new string(' ', Math.Clamp(args[2].ToInt32(), 0, 10)) : rt.ToJsString(args[2]);
            }

            var str = rt.StringifyJson(args[0], replacer, indent);
            return str is null ? JsValue.Undefined : JsValue.FromString(str);
        });

        GlobalObject.DefineValue("JSON", JsValue.FromObject(json), enumerable: false);
    }

    private void RegisterDateBuiltin()
    {
        static DateTimeOffset? MakeDateUtc(double yD, double m0D, double dD = 1, double hD = 0, double minD = 0, double sD = 0, double msD = 0)
        {
            if (double.IsNaN(yD) || double.IsInfinity(yD) ||
                double.IsNaN(m0D) || double.IsInfinity(m0D) ||
                double.IsNaN(dD) || double.IsInfinity(dD) ||
                double.IsNaN(hD) || double.IsInfinity(hD) ||
                double.IsNaN(minD) || double.IsInfinity(minD) ||
                double.IsNaN(sD) || double.IsInfinity(sD) ||
                double.IsNaN(msD) || double.IsInfinity(msD))
            {
                return null;
            }

            try
            {
                var y = (int)Math.Truncate(yD);
                var m0 = (int)Math.Truncate(m0D);
                var d = (int)Math.Truncate(dD);
                var h = (int)Math.Truncate(hD);
                var min = (int)Math.Truncate(minD);
                var s = (int)Math.Truncate(sD);
                var ms = (int)Math.Truncate(msD);
                // Anchor on year 1-1 then add months/days/time so out-of-range values roll over per ECMAScript MakeDate.
                return new DateTimeOffset(y, 1, 1, 0, 0, 0, TimeSpan.Zero)
                    .AddMonths(m0)
                    .AddDays(d - 1)
                    .AddHours(h)
                    .AddMinutes(min)
                    .AddSeconds(s)
                    .AddMilliseconds(ms);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        static DateTimeOffset? TryFromUnixMs(double ms)
        {
            if (double.IsNaN(ms) || double.IsInfinity(ms)) return null;
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Truncate(ms));
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        static JsValue SetDateAndReturnMs(JsValue self, DateTimeOffset? updated)
        {
            if (self.AsObject is not { } target) return JsValue.NaN;
            target.NativeHost = updated;
            return updated is { } d ? JsValue.FromNumber(d.ToUnixTimeMilliseconds()) : JsValue.NaN;
        }

        DatePrototype.DefineMethod("getTime", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromNumber(dto.ToUnixTimeMilliseconds()) : JsValue.NaN);
        DatePrototype.DefineMethod("valueOf", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromNumber(dto.ToUnixTimeMilliseconds()) : JsValue.NaN);
        DatePrototype.DefineMethod("getTimezoneOffset", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset ? JsValue.FromNumber(0) : JsValue.NaN);
        DatePrototype.DefineMethod("toISOString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));
        DatePrototype.DefineMethod("toJSON", (rt, self, _) => rt.Call(DatePrototype.GetProperty("toISOString", rt), self));
        DatePrototype.DefineMethod("toUTCString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));
        DatePrototype.DefineMethod("toDateString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToUniversalTime().ToString("ddd MMM dd yyyy", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));
        DatePrototype.DefineMethod("toTimeString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToUniversalTime().ToString("HH:mm:ss 'GMT+0000 (UTC)'", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));
        DatePrototype.DefineMethod("toString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToUniversalTime().ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (UTC)'", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));
        DatePrototype.DefineMethod("toLocaleString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToUniversalTime().ToString("M/d/yyyy, h:mm:ss tt", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));
        DatePrototype.DefineMethod("toLocaleDateString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToUniversalTime().ToString("M/d/yyyy", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));
        DatePrototype.DefineMethod("toLocaleTimeString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToUniversalTime().ToString("h:mm:ss tt", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));

        DatePrototype.DefineMethod("getFullYear", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Year) : JsValue.NaN);
        DatePrototype.DefineMethod("getMonth", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Month - 1) : JsValue.NaN);
        DatePrototype.DefineMethod("getDate", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Day) : JsValue.NaN);
        DatePrototype.DefineMethod("getDay", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber((int)d.UtcDateTime.DayOfWeek) : JsValue.NaN);
        DatePrototype.DefineMethod("getHours", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Hour) : JsValue.NaN);
        DatePrototype.DefineMethod("getMinutes", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Minute) : JsValue.NaN);
        DatePrototype.DefineMethod("getSeconds", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Second) : JsValue.NaN);
        DatePrototype.DefineMethod("getMilliseconds", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Millisecond) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCFullYear", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Year) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCMonth", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Month - 1) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCDate", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Day) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCDay", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber((int)d.UtcDateTime.DayOfWeek) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCHours", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Hour) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCMinutes", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Minute) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCSeconds", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Second) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCMilliseconds", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Millisecond) : JsValue.NaN);

        DatePrototype.DefineMethod("setTime", (_, self, args) =>
            SetDateAndReturnMs(self, args.Length > 0 ? TryFromUnixMs(args[0].ToNumber()) : null));

        static JsValue SetFullYearImpl(JsValue self, JsValue[] args)
        {
            if (self.AsObject?.NativeHost is not DateTimeOffset d) return JsValue.NaN;
            if (args.Length == 0) return SetDateAndReturnMs(self, null);
            var u = d.UtcDateTime;
            var y = args[0].ToNumber();
            var m = args.Length > 1 ? args[1].ToNumber() : u.Month - 1;
            var day = args.Length > 2 ? args[2].ToNumber() : u.Day;
            return SetDateAndReturnMs(self, MakeDateUtc(y, m, day, u.Hour, u.Minute, u.Second, u.Millisecond));
        }

        static JsValue SetMonthImpl(JsValue self, JsValue[] args)
        {
            if (self.AsObject?.NativeHost is not DateTimeOffset d) return JsValue.NaN;
            if (args.Length == 0) return SetDateAndReturnMs(self, null);
            var u = d.UtcDateTime;
            var m = args[0].ToNumber();
            var day = args.Length > 1 ? args[1].ToNumber() : u.Day;
            return SetDateAndReturnMs(self, MakeDateUtc(u.Year, m, day, u.Hour, u.Minute, u.Second, u.Millisecond));
        }

        static JsValue SetDateImpl(JsValue self, JsValue[] args)
        {
            if (self.AsObject?.NativeHost is not DateTimeOffset d) return JsValue.NaN;
            if (args.Length == 0) return SetDateAndReturnMs(self, null);
            var u = d.UtcDateTime;
            return SetDateAndReturnMs(self, MakeDateUtc(u.Year, u.Month - 1, args[0].ToNumber(), u.Hour, u.Minute, u.Second, u.Millisecond));
        }

        static JsValue SetHoursImpl(JsValue self, JsValue[] args)
        {
            if (self.AsObject?.NativeHost is not DateTimeOffset d) return JsValue.NaN;
            if (args.Length == 0) return SetDateAndReturnMs(self, null);
            var u = d.UtcDateTime;
            var h = args[0].ToNumber();
            var min = args.Length > 1 ? args[1].ToNumber() : u.Minute;
            var sec = args.Length > 2 ? args[2].ToNumber() : u.Second;
            var ms = args.Length > 3 ? args[3].ToNumber() : u.Millisecond;
            return SetDateAndReturnMs(self, MakeDateUtc(u.Year, u.Month - 1, u.Day, h, min, sec, ms));
        }

        static JsValue SetMinutesImpl(JsValue self, JsValue[] args)
        {
            if (self.AsObject?.NativeHost is not DateTimeOffset d) return JsValue.NaN;
            if (args.Length == 0) return SetDateAndReturnMs(self, null);
            var u = d.UtcDateTime;
            var min = args[0].ToNumber();
            var sec = args.Length > 1 ? args[1].ToNumber() : u.Second;
            var ms = args.Length > 2 ? args[2].ToNumber() : u.Millisecond;
            return SetDateAndReturnMs(self, MakeDateUtc(u.Year, u.Month - 1, u.Day, u.Hour, min, sec, ms));
        }

        static JsValue SetSecondsImpl(JsValue self, JsValue[] args)
        {
            if (self.AsObject?.NativeHost is not DateTimeOffset d) return JsValue.NaN;
            if (args.Length == 0) return SetDateAndReturnMs(self, null);
            var u = d.UtcDateTime;
            var sec = args[0].ToNumber();
            var ms = args.Length > 1 ? args[1].ToNumber() : u.Millisecond;
            return SetDateAndReturnMs(self, MakeDateUtc(u.Year, u.Month - 1, u.Day, u.Hour, u.Minute, sec, ms));
        }

        static JsValue SetMsImpl(JsValue self, JsValue[] args)
        {
            if (self.AsObject?.NativeHost is not DateTimeOffset d) return JsValue.NaN;
            if (args.Length == 0) return SetDateAndReturnMs(self, null);
            var u = d.UtcDateTime;
            return SetDateAndReturnMs(self, MakeDateUtc(u.Year, u.Month - 1, u.Day, u.Hour, u.Minute, u.Second, args[0].ToNumber()));
        }

        DatePrototype.DefineMethod("setFullYear", (_, self, args) => SetFullYearImpl(self, args));
        DatePrototype.DefineMethod("setUTCFullYear", (_, self, args) => SetFullYearImpl(self, args));
        DatePrototype.DefineMethod("setMonth", (_, self, args) => SetMonthImpl(self, args));
        DatePrototype.DefineMethod("setUTCMonth", (_, self, args) => SetMonthImpl(self, args));
        DatePrototype.DefineMethod("setDate", (_, self, args) => SetDateImpl(self, args));
        DatePrototype.DefineMethod("setUTCDate", (_, self, args) => SetDateImpl(self, args));
        DatePrototype.DefineMethod("setHours", (_, self, args) => SetHoursImpl(self, args));
        DatePrototype.DefineMethod("setUTCHours", (_, self, args) => SetHoursImpl(self, args));
        DatePrototype.DefineMethod("setMinutes", (_, self, args) => SetMinutesImpl(self, args));
        DatePrototype.DefineMethod("setUTCMinutes", (_, self, args) => SetMinutesImpl(self, args));
        DatePrototype.DefineMethod("setSeconds", (_, self, args) => SetSecondsImpl(self, args));
        DatePrototype.DefineMethod("setUTCSeconds", (_, self, args) => SetSecondsImpl(self, args));
        DatePrototype.DefineMethod("setMilliseconds", (_, self, args) => SetMsImpl(self, args));
        DatePrototype.DefineMethod("setUTCMilliseconds", (_, self, args) => SetMsImpl(self, args));

        var dateCtor = new JsNativeFunction("Date", (rt, self, args) =>
        {
            if (self.AsObject is not { } target || ReferenceEquals(target, rt.GlobalObject))
            {
                return JsValue.FromString(DateTimeOffset.UtcNow.ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (UTC)'", CultureInfo.InvariantCulture));
            }

            DateTimeOffset? dto;
            if (args.Length == 0)
            {
                dto = DateTimeOffset.UtcNow;
            }
            else if (args.Length == 1)
            {
                if (args[0].AsObject?.NativeHost is DateTimeOffset existingDto)
                {
                    dto = existingDto;
                }
                else
                {
                    var prim = rt.ToPrimitive(args[0]);
                    if (prim.IsString)
                    {
                        dto = DateTimeOffset.TryParse(prim.StringValue, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                            ? parsed.ToUniversalTime()
                            : null;
                    }
                    else
                    {
                        dto = TryFromUnixMs(prim.ToNumber());
                    }
                }
            }
            else
            {
                var y = args[0].ToNumber();
                if (!double.IsNaN(y) && !double.IsInfinity(y))
                {
                    var yi = Math.Truncate(y);
                    if (yi >= 0 && yi < 100) y = yi + 1900;
                }
                var m0 = args[1].ToNumber();
                var d = args.Length > 2 ? args[2].ToNumber() : 1;
                var h = args.Length > 3 ? args[3].ToNumber() : 0;
                var min = args.Length > 4 ? args[4].ToNumber() : 0;
                var sec = args.Length > 5 ? args[5].ToNumber() : 0;
                var ms = args.Length > 6 ? args[6].ToNumber() : 0;
                dto = MakeDateUtc(y, m0, d, h, min, sec, ms);
            }

            target.Prototype = DatePrototype;
            target.ClassName = "Date";
            target.NativeHost = dto;
            return self;
        }, FunctionPrototype);

        dateCtor.DefineValue("prototype", JsValue.FromObject(DatePrototype), writable: false, enumerable: false, configurable: false);
        DatePrototype.DefineValue("constructor", JsValue.FromNativeFunction(dateCtor), writable: true, enumerable: false, configurable: true);
        dateCtor.DefineMethod("now", (_, _, _) => JsValue.FromNumber(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        dateCtor.DefineMethod("UTC", (_, _, args) =>
        {
            if (args.Length == 0) return JsValue.NaN;
            var y = args[0].ToNumber();
            if (!double.IsNaN(y) && !double.IsInfinity(y))
            {
                var yi = Math.Truncate(y);
                if (yi >= 0 && yi < 100) y = yi + 1900;
            }
            var m0 = args.Length > 1 ? args[1].ToNumber() : 0;
            var d = args.Length > 2 ? args[2].ToNumber() : 1;
            var h = args.Length > 3 ? args[3].ToNumber() : 0;
            var min = args.Length > 4 ? args[4].ToNumber() : 0;
            var sec = args.Length > 5 ? args[5].ToNumber() : 0;
            var ms = args.Length > 6 ? args[6].ToNumber() : 0;
            return MakeDateUtc(y, m0, d, h, min, sec, ms) is { } dt ? JsValue.FromNumber(dt.ToUnixTimeMilliseconds()) : JsValue.NaN;
        });
        dateCtor.DefineMethod("parse", (rt, _, args) =>
        {
            if (args.Length > 0 && DateTimeOffset.TryParse(rt.ToJsString(args[0]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return JsValue.FromNumber(parsed.ToUnixTimeMilliseconds());
            }

            return JsValue.NaN;
        });

        GlobalObject.DefineValue("Date", JsValue.FromNativeFunction(dateCtor), enumerable: false);
    }

    private void RegisterRegExpBuiltin()
    {
        RegExpPrototype.DefineAccessor("source", (_, self, _) =>
            self.AsObject?.NativeHost is JsRegExpHost h ? JsValue.FromString(h.Pattern) : JsValue.FromString("(?:)"), enumerable: false);
        RegExpPrototype.DefineAccessor("flags", (_, self, _) =>
            self.AsObject?.NativeHost is JsRegExpHost h ? JsValue.FromString(h.Flags) : JsValue.EmptyString, enumerable: false);
        RegExpPrototype.DefineAccessor("global", (_, self, _) =>
            self.AsObject?.NativeHost is JsRegExpHost h ? JsValue.FromBoolean(h.Global) : JsValue.False, enumerable: false);
        RegExpPrototype.DefineAccessor("ignoreCase", (_, self, _) =>
            self.AsObject?.NativeHost is JsRegExpHost h ? JsValue.FromBoolean(h.IgnoreCase) : JsValue.False, enumerable: false);
        RegExpPrototype.DefineAccessor("multiline", (_, self, _) =>
            self.AsObject?.NativeHost is JsRegExpHost h ? JsValue.FromBoolean(h.Multiline) : JsValue.False, enumerable: false);
        RegExpPrototype.DefineAccessor(
            "lastIndex",
            (_, self, _) => self.AsObject?.NativeHost is JsRegExpHost h ? JsValue.FromNumber(h.LastIndex) : JsValue.Zero,
            (_, self, args) =>
            {
                if (self.AsObject?.NativeHost is JsRegExpHost h)
                {
                    h.LastIndex = args.Length > 0 ? Math.Max(0, args[0].ToInt32()) : 0;
                }

                return JsValue.Undefined;
            },
            enumerable: false);

        RegExpPrototype.DefineMethod("test", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsRegExpHost re) return JsValue.False;
            var input = args.Length > 0
                ? (args[0].StringValue ?? rt.ToJsString(args[0]))
                : string.Empty;
            var start = (re.Global || re.Sticky) ? re.LastIndex : 0;
            if (start > input.Length)
            {
                re.LastIndex = 0;
                return JsValue.False;
            }

            var m = re.Regex.Match(input, start);
            var matched = m.Success && (!re.Sticky || m.Index == start);
            if (re.Global || re.Sticky)
            {
                re.LastIndex = matched ? m.Index + m.Length : 0;
            }

            return JsValue.FromBoolean(matched);
        });

        RegExpPrototype.DefineMethod("exec", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsRegExpHost re) return JsValue.Null;
            var input = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var start = (re.Global || re.Sticky) ? re.LastIndex : 0;
            if (start > input.Length)
            {
                re.LastIndex = 0;
                return JsValue.Null;
            }

            var m = re.Regex.Match(input, start);
            if (!m.Success || (re.Sticky && m.Index != start))
            {
                if (re.Global || re.Sticky) re.LastIndex = 0;
                return JsValue.Null;
            }

            if (re.Global || re.Sticky)
            {
                re.LastIndex = m.Index + m.Length;
            }

            return BuildMatchArray(m, input);
        });

        RegExpPrototype.DefineMethod("toString", (_, self, _) =>
            self.AsObject?.NativeHost is JsRegExpHost re ? JsValue.FromString($"/{re.Pattern}/{re.Flags}") : JsValue.FromString("/(?:)/"));

        var reCtor = new JsNativeFunction("RegExp", (rt, _, args) =>
        {
            var pattern = args.Length > 0 && !args[0].IsUndefined
                ? (args[0].AsObject?.NativeHost is JsRegExpHost existing ? existing.Pattern : rt.ToJsString(args[0]))
                : string.Empty;
            var flags = args.Length > 1 && !args[1].IsUndefined
                ? rt.ToJsString(args[1])
                : (args.Length > 0 && args[0].AsObject?.NativeHost is JsRegExpHost existing2 ? existing2.Flags : string.Empty);
            return rt.CreateRegExp(pattern, flags);
        }, FunctionPrototype);

        reCtor.DefineValue("prototype", JsValue.FromObject(RegExpPrototype), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("RegExp", JsValue.FromNativeFunction(reCtor), enumerable: false);
    }

    private void RegisterMapAndSetBuiltins()
    {
        // Map
        MapPrototype.DefineAccessor("size", (_, self, _) =>
            self.AsObject?.NativeHost is JsMapStorage m ? JsValue.FromNumber(m.Count) : JsValue.Zero);

        MapPrototype.DefineMethod("get", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsMapStorage m) return JsValue.Undefined;
            return m.TryGet(args.Length > 0 ? args[0] : JsValue.Undefined, out var val) ? val : JsValue.Undefined;
        });

        MapPrototype.DefineMethod("set", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsMapStorage m) return self;
            var key = args.Length > 0 ? args[0] : JsValue.Undefined;
            var val = args.Length > 1 ? args[1] : JsValue.Undefined;
            m.Set(key, val);
            return self;
        });

        MapPrototype.DefineMethod("has", (_, self, args) =>
            self.AsObject?.NativeHost is JsMapStorage m && m.Has(args.Length > 0 ? args[0] : JsValue.Undefined) ? JsValue.True : JsValue.False);

        MapPrototype.DefineMethod("delete", (_, self, args) =>
            self.AsObject?.NativeHost is JsMapStorage m && m.Delete(args.Length > 0 ? args[0] : JsValue.Undefined) ? JsValue.True : JsValue.False);

        MapPrototype.DefineMethod("clear", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsMapStorage m) m.Clear();
            return JsValue.Undefined;
        });

        MapPrototype.DefineMethod("forEach", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsMapStorage m && args.Length > 0 && args[0].IsCallable)
            {
                var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
                var snapshot = m.SnapshotEntries();
                var cbArgs = new JsValue[3];
                cbArgs[2] = self;
                for (var i = 0; i < snapshot.Count; i++)
                {
                    var (k, v) = snapshot[i];
                    cbArgs[0] = v;
                    cbArgs[1] = k;
                    rt.Call(args[0], thisArg, cbArgs);
                }
            }

            return JsValue.Undefined;
        });

        MapPrototype.DefineMethod("keys", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is not JsMapStorage m) return JsValue.FromArray(new JsArray(ArrayPrototype));
            var res = new JsArray(m.Count, ArrayPrototype);
            m.CopyKeysTo(res.Items);
            return JsValue.FromArray(res);
        });

        MapPrototype.DefineMethod("values", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is not JsMapStorage m) return JsValue.FromArray(new JsArray(ArrayPrototype));
            var res = new JsArray(m.Count, ArrayPrototype);
            m.CopyValuesTo(res.Items);
            return JsValue.FromArray(res);
        });

        MapPrototype.DefineMethod("entries", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is not JsMapStorage m) return JsValue.FromArray(new JsArray(ArrayPrototype));
            var res = new JsArray(m.Count, ArrayPrototype);
            m.CopyEntryArraysTo(res.Items, ArrayPrototype);
            return JsValue.FromArray(res);
        });

        var mapCtor = new JsNativeFunction("Map", (rt, self, args) =>
        {
            var obj = self.AsObject ?? new JsObject(MapPrototype);
            obj.Prototype = MapPrototype;
            obj.ClassName = "Map";
            var storage = new JsMapStorage();
            obj.NativeHost = storage;
            if (args.Length > 0 && !args[0].IsNullOrUndefined)
            {
                foreach (var entry in rt.GetIterableValues(args[0]))
                {
                    var pair = rt.GetIterableValues(entry);
                    if (pair.Count >= 2)
                    {
                        storage.Set(pair[0], pair[1]);
                    }
                }
            }

            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        mapCtor.DefineValue("prototype", JsValue.FromObject(MapPrototype), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("Map", JsValue.FromNativeFunction(mapCtor), enumerable: false);

        // Set
        SetPrototype.DefineAccessor("size", (_, self, _) =>
            self.AsObject?.NativeHost is JsSetStorage s ? JsValue.FromNumber(s.Count) : JsValue.Zero);

        SetPrototype.DefineMethod("add", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsSetStorage s)
            {
                s.Add(args.Length > 0 ? args[0] : JsValue.Undefined);
            }

            return self;
        });

        SetPrototype.DefineMethod("has", (_, self, args) =>
            self.AsObject?.NativeHost is JsSetStorage s && s.Has(args.Length > 0 ? args[0] : JsValue.Undefined) ? JsValue.True : JsValue.False);

        SetPrototype.DefineMethod("delete", (_, self, args) =>
            self.AsObject?.NativeHost is JsSetStorage s && s.Delete(args.Length > 0 ? args[0] : JsValue.Undefined) ? JsValue.True : JsValue.False);

        SetPrototype.DefineMethod("clear", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsSetStorage s) s.Clear();
            return JsValue.Undefined;
        });

        SetPrototype.DefineMethod("forEach", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsSetStorage s && args.Length > 0 && args[0].IsCallable)
            {
                var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
                var snapshot = s.SnapshotItems();
                var cbArgs = new JsValue[3];
                cbArgs[2] = self;
                for (var i = 0; i < snapshot.Count; i++)
                {
                    var item = snapshot[i];
                    cbArgs[0] = item;
                    cbArgs[1] = item;
                    rt.Call(args[0], thisArg, cbArgs);
                }
            }

            return JsValue.Undefined;
        });

        SetPrototype.DefineMethod("values", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is not JsSetStorage s) return JsValue.FromArray(new JsArray(ArrayPrototype));
            var res = new JsArray(s.Count, ArrayPrototype);
            s.CopyItemsTo(res.Items);
            return JsValue.FromArray(res);
        });
        SetPrototype.DefineMethod("keys", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is not JsSetStorage s) return JsValue.FromArray(new JsArray(ArrayPrototype));
            var res = new JsArray(s.Count, ArrayPrototype);
            s.CopyItemsTo(res.Items);
            return JsValue.FromArray(res);
        });
        SetPrototype.DefineMethod("entries", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is not JsSetStorage s) return JsValue.FromArray(new JsArray(ArrayPrototype));
            var res = new JsArray(s.Count, ArrayPrototype);
            s.CopyEntryArraysTo(res.Items, ArrayPrototype);
            return JsValue.FromArray(res);
        });

        var setCtor = new JsNativeFunction("Set", (rt, self, args) =>
        {
            var obj = self.AsObject ?? new JsObject(SetPrototype);
            obj.Prototype = SetPrototype;
            obj.ClassName = "Set";
            var storage = new JsSetStorage();
            obj.NativeHost = storage;
            if (args.Length > 0 && !args[0].IsNullOrUndefined)
            {
                foreach (var item in rt.GetIterableValues(args[0]))
                {
                    storage.Add(item);
                }
            }

            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        setCtor.DefineValue("prototype", JsValue.FromObject(SetPrototype), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("Set", JsValue.FromNativeFunction(setCtor), enumerable: false);
    }

    private void RegisterErrorBuiltins()
    {
        ErrorPrototype.DefineValue("name", JsValue.FromString("Error"), writable: true, enumerable: false, configurable: true);
        ErrorPrototype.DefineValue("message", JsValue.EmptyString, writable: true, enumerable: false, configurable: true);
        ErrorPrototype.DefineValue("stack", JsValue.EmptyString, writable: true, enumerable: false, configurable: true);
        ErrorPrototype.DefineMethod("toString", (rt, self, _) =>
        {
            if (self.AsObject is not { } obj) return JsValue.FromString("Error");
            var nameVal = obj.GetProperty("name", rt);
            var name = nameVal.IsUndefined ? "Error" : rt.ToJsString(nameVal);
            var msgVal = obj.GetProperty("message", rt);
            var msg = msgVal.IsUndefined ? string.Empty : rt.ToJsString(msgVal);
            if (string.IsNullOrEmpty(name)) return JsValue.FromString(msg);
            if (string.IsNullOrEmpty(msg)) return JsValue.FromString(name);
            return JsValue.FromString($"{name}: {msg}");
        });

        JsObject InitErrorInstance(JsRuntime rt, JsValue self, JsObject proto, string defaultName, string msg, JsValue optionsVal)
        {
            JsObject obj;
            if (self.AsObject is { } selfObj && !ReferenceEquals(selfObj, rt.GlobalObject) && rt.InheritsFromErrorPrototype(selfObj))
            {
                obj = selfObj;
                if (ReferenceEquals(obj.Prototype, proto))
                {
                    obj.ClassName = defaultName;
                    obj.DefineValue("name", JsValue.FromString(defaultName), writable: true, enumerable: false, configurable: true);
                }
            }
            else
            {
                obj = new JsObject(proto) { ClassName = defaultName };
                obj.DefineValue("name", JsValue.FromString(defaultName), writable: true, enumerable: false, configurable: true);
            }

            obj.DefineValue("message", JsValue.FromString(msg), writable: true, enumerable: false, configurable: true);
            var stackNameVal = obj.GetProperty("name", rt);
            var stackName = stackNameVal.IsUndefined ? defaultName : rt.ToJsString(stackNameVal);
            obj.DefineValue("stack", JsValue.FromString(rt.BuildErrorStack(stackName, msg)), writable: true, enumerable: false, configurable: true);

            if (optionsVal.AsObject is { } opts && opts.HasProperty("cause"))
            {
                obj.DefineValue("cause", opts.GetProperty("cause", rt), writable: true, enumerable: false, configurable: true);
            }

            return obj;
        }

        JsNativeFunction? baseErrorCtor = null;
        foreach (var errName in new[] { "Error", "TypeError", "ReferenceError", "SyntaxError", "RangeError", "URIError", "EvalError" })
        {
            var captured = errName;
            var proto = captured == "Error"
                ? ErrorPrototype
                : new JsObject(ErrorPrototype) { ClassName = captured, IsPrototypeObject = true };
            proto.DefineValue("name", JsValue.FromString(captured), writable: true, enumerable: false, configurable: true);
            _errorPrototypes[captured] = proto;

            var ctor = new JsNativeFunction(captured, (rt, self, args) =>
            {
                var msg = args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : string.Empty;
                var opts = args.Length > 1 ? args[1] : JsValue.Undefined;
                return JsValue.FromObject(InitErrorInstance(rt, self, proto, captured, msg, opts));
            }, FunctionPrototype);

            ctor.DefineValue("prototype", JsValue.FromObject(proto), writable: false, enumerable: false, configurable: false);
            proto.DefineValue("constructor", JsValue.FromNativeFunction(ctor), writable: true, enumerable: false, configurable: true);
            GlobalObject.DefineValue(captured, JsValue.FromNativeFunction(ctor), enumerable: false);

            if (captured == "Error")
            {
                baseErrorCtor = ctor;
            }
        }

        if (baseErrorCtor is not null)
        {
            baseErrorCtor.DefineMethod("captureStackTrace", (rt, _, args) =>
            {
                if (args.Length == 0 || args[0].AsObject is not { } target)
                {
                    throw rt.CreateJsException("TypeError", "Error.captureStackTrace requires an object target");
                }

                var nameVal = target.GetProperty("name", rt);
                var name = nameVal.IsUndefined ? "Error" : rt.ToJsString(nameVal);
                var msgVal = target.GetProperty("message", rt);
                var msg = msgVal.IsUndefined ? string.Empty : rt.ToJsString(msgVal);
                var skip = args.Length > 1 && args[1].IsCallable ? 1 : 0;
                target.DefineValue("stack", JsValue.FromString(rt.BuildErrorStack(name, msg, skip)), writable: true, enumerable: false, configurable: true);
                return JsValue.Undefined;
            });

            baseErrorCtor.DefineMethod("isError", (rt, _, args) =>
                JsValue.FromBoolean(args.Length > 0 && args[0].AsObject is { } obj && rt.InheritsFromErrorPrototype(obj)));
        }

        // AggregateError(errors, message, options?)
        var aggProto = new JsObject(ErrorPrototype) { ClassName = "AggregateError", IsPrototypeObject = true };
        aggProto.DefineValue("name", JsValue.FromString("AggregateError"), writable: true, enumerable: false, configurable: true);
        _errorPrototypes["AggregateError"] = aggProto;
        var aggCtor = new JsNativeFunction("AggregateError", (rt, self, args) =>
        {
            var errItems = args.Length > 0 && !args[0].IsNullOrUndefined ? rt.GetIterableValues(args[0]) : [];
            var msg = args.Length > 1 && !args[1].IsUndefined ? rt.ToJsString(args[1]) : string.Empty;
            var opts = args.Length > 2 ? args[2] : JsValue.Undefined;
            var obj = InitErrorInstance(rt, self, aggProto, "AggregateError", msg, opts);
            obj.DefineValue("errors", JsValue.FromArray(new JsArray(errItems, rt.ArrayPrototype)), writable: true, enumerable: false, configurable: true);
            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        aggCtor.DefineValue("prototype", JsValue.FromObject(aggProto), writable: false, enumerable: false, configurable: false);
        aggProto.DefineValue("constructor", JsValue.FromNativeFunction(aggCtor), writable: true, enumerable: false, configurable: true);
        GlobalObject.DefineValue("AggregateError", JsValue.FromNativeFunction(aggCtor), enumerable: false);

        // DOMException(message?, name?)
        var domExProto = new JsObject(ErrorPrototype) { ClassName = "DOMException", IsPrototypeObject = true };
        domExProto.DefineValue("name", JsValue.FromString("Error"), writable: true, enumerable: false, configurable: true);
        _errorPrototypes["DOMException"] = domExProto;
        var domExCtor = new JsNativeFunction("DOMException", (rt, self, args) =>
        {
            var msg = args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : string.Empty;
            var domName = args.Length > 1 && !args[1].IsUndefined ? rt.ToJsString(args[1]) : "Error";
            var obj = InitErrorInstance(rt, self, domExProto, domName, msg, JsValue.Undefined);
            obj.DefineValue("name", JsValue.FromString(domName), writable: true, enumerable: false, configurable: true);
            obj.DefineValue("code", JsValue.FromNumber(domName switch
            {
                "IndexSizeError" => 1,
                "HierarchyRequestError" => 3,
                "WrongDocumentError" => 4,
                "InvalidCharacterError" => 5,
                "NoModificationAllowedError" => 7,
                "NotFoundError" => 8,
                "NotSupportedError" => 9,
                "InvalidStateError" => 11,
                "SyntaxError" => 12,
                "InvalidModificationError" => 13,
                "NamespaceError" => 14,
                "InvalidAccessError" => 15,
                "SecurityError" => 18,
                "NetworkError" => 19,
                "AbortError" => 20,
                "URLMismatchError" => 21,
                "QuotaExceededError" => 22,
                "TimeoutError" => 23,
                "DataCloneError" => 25,
                _ => 0,
            }), writable: false, enumerable: false, configurable: true);
            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        domExCtor.DefineValue("prototype", JsValue.FromObject(domExProto), writable: false, enumerable: false, configurable: false);
        domExProto.DefineValue("constructor", JsValue.FromNativeFunction(domExCtor), writable: true, enumerable: false, configurable: true);
        GlobalObject.DefineValue("DOMException", JsValue.FromNativeFunction(domExCtor), enumerable: false);
    }

    private void RegisterPromiseBuiltin()
    {
        PromisePrototype.DefineMethod("then", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsPromiseState state)
            {
                throw rt.CreateJsException("TypeError", "Promise.prototype.then called on non-Promise");
            }

            var onFulfilled = args.Length > 0 && args[0].IsCallable ? args[0] : (JsValue?)null;
            var onRejected = args.Length > 1 && args[1].IsCallable ? args[1] : (JsValue?)null;
            var next = rt.CreatePromise(out var resolve, out var reject);
            rt.AttachPromiseReaction(state, onFulfilled, onRejected, resolve, reject);
            return next;
        });

        PromisePrototype.DefineMethod("catch", (rt, self, args) =>
        {
            var onRejected = args.Length > 0 ? args[0] : JsValue.Undefined;
            var thenFn = PromisePrototype.GetProperty("then", rt);
            return rt.Call(thenFn, self, JsValue.Undefined, onRejected);
        });

        PromisePrototype.DefineMethod("finally", (rt, self, args) =>
        {
            var cb = args.Length > 0 && args[0].IsCallable ? args[0] : (JsValue?)null;
            var onFulfilled = JsValue.FromNative("finallyFulfilled", (r, _, a) =>
            {
                if (cb.HasValue) r.Call(cb.Value, JsValue.Undefined);
                return a.Length > 0 ? a[0] : JsValue.Undefined;
            }, FunctionPrototype);
            var onRejected = JsValue.FromNative("finallyRejected", (r, _, a) =>
            {
                if (cb.HasValue) r.Call(cb.Value, JsValue.Undefined);
                throw new JsException(a.Length > 0 ? a[0] : JsValue.Undefined);
            }, FunctionPrototype);
            var thenFn = PromisePrototype.GetProperty("then", rt);
            return rt.Call(thenFn, self, onFulfilled, onRejected);
        });

        var promiseCtor = new JsNativeFunction("Promise", (rt, _, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable)
            {
                throw rt.CreateJsException("TypeError", "Promise resolver is not a function");
            }

            var p = rt.CreatePromise(out var resolve, out var reject);
            var resolveFn = JsValue.FromNative("resolve", (_, _, a) =>
            {
                resolve(a.Length > 0 ? a[0] : JsValue.Undefined);
                return JsValue.Undefined;
            }, FunctionPrototype);
            var rejectFn = JsValue.FromNative("reject", (_, _, a) =>
            {
                reject(a.Length > 0 ? a[0] : JsValue.Undefined);
                return JsValue.Undefined;
            }, FunctionPrototype);

            try
            {
                rt.Call(args[0], JsValue.Undefined, resolveFn, rejectFn);
            }
            catch (JsException ex)
            {
                reject(ex.ThrownValue);
            }

            return p;
        }, FunctionPrototype);

        promiseCtor.DefineValue("prototype", JsValue.FromObject(PromisePrototype), writable: false, enumerable: false, configurable: false);
        promiseCtor.DefineMethod("resolve", (rt, _, args) => rt.CreateResolvedPromise(args.Length > 0 ? args[0] : JsValue.Undefined));
        promiseCtor.DefineMethod("reject", (rt, _, args) => rt.CreateRejectedPromise(args.Length > 0 ? args[0] : JsValue.Undefined));

        promiseCtor.DefineMethod("all", (rt, _, args) =>
        {
            var items = args.Length > 0 ? rt.GetIterableValues(args[0]) : [];
            var resultPromise = rt.CreatePromise(out var resolve, out var reject);
            if (items.Count == 0)
            {
                resolve(JsValue.FromArray(new JsArray(ArrayPrototype)));
                return resultPromise;
            }

            var results = new JsValue[items.Count];
            var remaining = items.Count;
            var settled = false;

            for (var i = 0; i < items.Count; i++)
            {
                var idx = i;
                var p = rt.CreateResolvedPromise(items[i]);
                var state = (JsPromiseState)p.AsObject!.NativeHost!;
                rt.AttachPromiseReaction(
                    state,
                    JsValue.FromNative("allFulfilled", (_, _, a) =>
                    {
                        if (!settled)
                        {
                            results[idx] = a.Length > 0 ? a[0] : JsValue.Undefined;
                            if (--remaining == 0)
                            {
                                settled = true;
                                resolve(JsValue.FromArray(new JsArray(results, ArrayPrototype)));
                            }
                        }

                        return JsValue.Undefined;
                    }, FunctionPrototype),
                    JsValue.FromNative("allRejected", (_, _, a) =>
                    {
                        if (!settled)
                        {
                            settled = true;
                            reject(a.Length > 0 ? a[0] : JsValue.Undefined);
                        }

                        return JsValue.Undefined;
                    }, FunctionPrototype),
                    _ => { },
                    _ => { });
            }

            return resultPromise;
        });

        promiseCtor.DefineMethod("race", (rt, _, args) =>
        {
            var items = args.Length > 0 ? rt.GetIterableValues(args[0]) : [];
            var resultPromise = rt.CreatePromise(out var resolve, out var reject);
            foreach (var item in items)
            {
                var p = rt.CreateResolvedPromise(item);
                var state = (JsPromiseState)p.AsObject!.NativeHost!;
                rt.AttachPromiseReaction(state, null, null, resolve, reject);
            }

            return resultPromise;
        });

        GlobalObject.DefineValue("Promise", JsValue.FromNativeFunction(promiseCtor), enumerable: false);
    }

    private void RegisterConsoleAndTimers()
    {
        var consoleObj = new JsObject(ObjectPrototype) { ClassName = "Console" };
        void AddLogLevel(string level)
        {
            consoleObj.DefineMethod(level, (rt, _, args) =>
            {
                var parts = new string[args.Length];
                for (var i = 0; i < args.Length; i++)
                {
                    parts[i] = args[i].IsString ? args[i].StringValue! : rt.FormatConsoleArg(args[i]);
                }

                var entry = new JsConsoleEntry(level, string.Join(" ", parts), DateTimeOffset.UtcNow);
                rt.ConsoleLogs.Add(entry);
                rt.Host.OnConsole?.Invoke(entry);
                return JsValue.Undefined;
            });
        }

        AddLogLevel("log");
        AddLogLevel("info");
        AddLogLevel("warn");
        AddLogLevel("error");
        AddLogLevel("debug");
        GlobalObject.DefineValue("console", JsValue.FromObject(consoleObj), enumerable: false);

        JsValue ScheduleTimer(JsValue[] args, bool isInterval)
        {
            if (args.Length == 0 || _timers.Count >= MaxTimers)
            {
                return JsValue.Zero;
            }

            var delay = args.Length > 1 ? Math.Max(0, args[1].ToInt32()) : 0;
            var cbArgs = args.Length > 2 ? args[2..] : [];
            var id = _nextTimerId++;
            _timers.Add(new JsTimerEntry
            {
                Id = id,
                Callback = args[0],
                Args = cbArgs,
                DelayMs = delay,
                DueTimeMs = _virtualTimeMs + delay,
                Sequence = ++_nextTimerSeq,
                IsInterval = isInterval,
            });
            return JsValue.FromNumber(id);
        }

        JsValue CancelTimer(JsValue[] args)
        {
            if (args.Length == 0) return JsValue.Undefined;
            var id = args[0].ToInt32();
            foreach (var t in _timers)
            {
                if (t.Id == id)
                {
                    t.Cancelled = true;
                }
            }

            return JsValue.Undefined;
        }

        GlobalObject.DefineMethod("setTimeout", (_, _, args) => ScheduleTimer(args, isInterval: false));
        GlobalObject.DefineMethod("clearTimeout", (_, _, args) => CancelTimer(args));
        GlobalObject.DefineMethod("setInterval", (_, _, args) => ScheduleTimer(args, isInterval: true));
        GlobalObject.DefineMethod("clearInterval", (_, _, args) => CancelTimer(args));
        GlobalObject.DefineMethod("requestAnimationFrame", (_, _, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable || _timers.Count >= MaxTimers) return JsValue.Zero;
            var id = _nextTimerId++;
            _timers.Add(new JsTimerEntry
            {
                Id = id,
                Callback = args[0],
                DelayMs = 16,
                DueTimeMs = _virtualTimeMs + 16,
                Sequence = ++_nextTimerSeq,
                IsInterval = false,
                IsAnimationFrame = true,
            });
            return JsValue.FromNumber(id);
        });
        GlobalObject.DefineMethod("cancelAnimationFrame", (_, _, args) => CancelTimer(args));
        GlobalObject.DefineMethod("queueMicrotask", (rt, _, args) =>
        {
            if (args.Length > 0 && args[0].IsCallable)
            {
                var cb = args[0];
                rt.EnqueueMicrotask(() => rt.Call(cb, JsValue.Undefined));
            }

            return JsValue.Undefined;
        });
    }

    private string FormatConsoleArg(JsValue value)
    {
        if (value.IsPrimitive)
        {
            return value.ToJsString();
        }

        if (value.IsArray || (value.IsObject && value.ObjectValue!.ClassName is null or "Object"))
        {
            try
            {
                return StringifyJson(value, null, null) ?? value.ToJsString();
            }
            catch
            {
                return value.ToJsString();
            }
        }

        return ToJsString(value);
    }

    private void RegisterUrlBuiltins()
    {
        var searchParamsProto = new JsObject(ObjectPrototype) { ClassName = "URLSearchParams" };

        static List<(string Key, string Value)> ParseQueryString(string raw)
        {
            var list = new List<(string, string)>();
            var s = raw.StartsWith('?') ? raw[1..] : raw;
            if (string.IsNullOrEmpty(s)) return list;
            foreach (var part in s.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq >= 0)
                {
                    var k = Uri.UnescapeDataString(part[..eq].Replace('+', ' '));
                    var v = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
                    list.Add((k, v));
                }
                else
                {
                    list.Add((Uri.UnescapeDataString(part.Replace('+', ' ')), string.Empty));
                }
            }

            return list;
        }

        static string SerializeQueryString(List<(string Key, string Value)> pairs)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < pairs.Count; i++)
            {
                if (i > 0) sb.Append('&');
                sb.Append(Uri.EscapeDataString(pairs[i].Key));
                sb.Append('=');
                sb.Append(Uri.EscapeDataString(pairs[i].Value));
            }

            return sb.ToString();
        }

        searchParamsProto.DefineAccessor("size", (_, self, _) =>
            self.AsObject?.NativeHost is List<(string, string)> p ? JsValue.FromNumber(p.Count) : JsValue.Zero);

        searchParamsProto.DefineMethod("get", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not List<(string Key, string Value)> p || args.Length == 0) return JsValue.Null;
            var key = rt.ToJsString(args[0]);
            foreach (var (k, v) in p)
            {
                if (k == key) return JsValue.FromString(v);
            }

            return JsValue.Null;
        });

        searchParamsProto.DefineMethod("getAll", (rt, self, args) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is List<(string Key, string Value)> p && args.Length > 0)
            {
                var key = rt.ToJsString(args[0]);
                foreach (var (k, v) in p)
                {
                    if (k == key) arr.Items.Add(JsValue.FromString(v));
                }
            }

            return JsValue.FromArray(arr);
        });

        searchParamsProto.DefineMethod("has", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not List<(string Key, string Value)> p || args.Length == 0) return JsValue.False;
            var key = rt.ToJsString(args[0]);
            return JsValue.FromBoolean(p.Any(x => x.Key == key));
        });

        searchParamsProto.DefineMethod("set", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is List<(string Key, string Value)> p && args.Length >= 2)
            {
                var key = rt.ToJsString(args[0]);
                var val = rt.ToJsString(args[1]);
                var firstIdx = p.FindIndex(x => x.Key == key);
                p.RemoveAll(x => x.Key == key);
                if (firstIdx >= 0) p.Insert(firstIdx, (key, val));
                else p.Add((key, val));
            }

            return JsValue.Undefined;
        });

        searchParamsProto.DefineMethod("append", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is List<(string Key, string Value)> p && args.Length >= 2)
            {
                p.Add((rt.ToJsString(args[0]), rt.ToJsString(args[1])));
            }

            return JsValue.Undefined;
        });

        searchParamsProto.DefineMethod("delete", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is List<(string Key, string Value)> p && args.Length > 0)
            {
                var key = rt.ToJsString(args[0]);
                p.RemoveAll(x => x.Key == key);
            }

            return JsValue.Undefined;
        });

        searchParamsProto.DefineMethod("toString", (_, self, _) =>
            self.AsObject?.NativeHost is List<(string Key, string Value)> p
                ? JsValue.FromString(SerializeQueryString(p))
                : JsValue.EmptyString);

        searchParamsProto.DefineMethod("forEach", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is List<(string Key, string Value)> p && args.Length > 0 && args[0].IsCallable)
            {
                foreach (var (k, v) in p.ToArray())
                {
                    rt.Call(args[0], JsValue.Undefined, JsValue.FromString(v), JsValue.FromString(k), self);
                }
            }

            return JsValue.Undefined;
        });

        searchParamsProto.DefineMethod("entries", (_, self, _) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is List<(string Key, string Value)> p)
            {
                foreach (var (k, v) in p)
                {
                    arr.Items.Add(JsValue.FromArray(new JsArray([JsValue.FromString(k), JsValue.FromString(v)], ArrayPrototype)));
                }
            }

            return JsValue.FromArray(arr);
        });

        var uspCtor = new JsNativeFunction("URLSearchParams", (rt, self, args) =>
        {
            var obj = self.AsObject ?? new JsObject(searchParamsProto);
            obj.Prototype = searchParamsProto;
            obj.ClassName = "URLSearchParams";
            List<(string, string)> pairs;
            if (args.Length == 0 || args[0].IsNullOrUndefined)
            {
                pairs = [];
            }
            else if (args[0].IsString)
            {
                pairs = ParseQueryString(args[0].StringValue!);
            }
            else if (args[0].AsObject is { } initObj)
            {
                pairs = [];
                foreach (var k in initObj.OwnEnumerableKeys())
                {
                    pairs.Add((k, rt.ToJsString(initObj.GetProperty(k, rt))));
                }
            }
            else
            {
                pairs = ParseQueryString(rt.ToJsString(args[0]));
            }

            obj.NativeHost = pairs;
            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        uspCtor.DefineValue("prototype", JsValue.FromObject(searchParamsProto), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("URLSearchParams", JsValue.FromNativeFunction(uspCtor), enumerable: false);

        var urlProto = new JsObject(ObjectPrototype) { ClassName = "URL" };
        urlProto.DefineMethod("toString", (rt, self, _) => self.AsObject?.GetProperty("href", rt) ?? JsValue.EmptyString);

        var urlCtor = new JsNativeFunction("URL", (rt, self, args) =>
        {
            if (args.Length == 0) throw rt.CreateJsException("TypeError", "Invalid URL");
            var raw = rt.ToJsString(args[0]);
            Uri uri;
            if (args.Length > 1 && !args[1].IsUndefined)
            {
                var baseStr = rt.ToJsString(args[1]);
                if (!Uri.TryCreate(baseStr, UriKind.Absolute, out var baseUri) || !Uri.TryCreate(baseUri, raw, out uri!))
                {
                    throw rt.CreateJsException("TypeError", $"Invalid URL: {raw}");
                }
            }
            else if (!Uri.TryCreate(raw, UriKind.Absolute, out uri!))
            {
                throw rt.CreateJsException("TypeError", $"Invalid URL: {raw}");
            }

            var obj = self.AsObject ?? new JsObject(urlProto);
            obj.Prototype = urlProto;
            obj.ClassName = "URL";

            var spObj = new JsObject(searchParamsProto)
            {
                ClassName = "URLSearchParams",
                NativeHost = ParseQueryString(uri.Query),
            };

            obj.DefineValue("href", JsValue.FromString(uri.AbsoluteUri));
            obj.DefineValue("protocol", JsValue.FromString(uri.Scheme + ":"));
            obj.DefineValue("hostname", JsValue.FromString(uri.Host));
            obj.DefineValue("port", JsValue.FromString(uri.IsDefaultPort ? string.Empty : uri.Port.ToString(CultureInfo.InvariantCulture)));
            obj.DefineValue("host", JsValue.FromString(uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}"));
            obj.DefineValue("pathname", JsValue.FromString(uri.AbsolutePath));
            obj.DefineValue("search", JsValue.FromString(uri.Query));
            obj.DefineValue("hash", JsValue.FromString(uri.Fragment));
            obj.DefineValue("origin", JsValue.FromString($"{uri.Scheme}://{(uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}")}"));
            obj.DefineValue("searchParams", JsValue.FromObject(spObj));
            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        urlCtor.DefineMethod("createObjectURL", (rt, _, args) =>
        {
            var url = $"blob:dotbrowser/{Guid.NewGuid():N}";
            if (args.Length > 0 && args[0].AsObject is { } obj)
            {
                rt._blobObjectUrls[url] = obj;
            }
            return JsValue.FromString(url);
        });
        urlCtor.DefineMethod("revokeObjectURL", (rt, _, args) =>
        {
            if (args.Length > 0) rt._blobObjectUrls.Remove(rt.ToJsString(args[0]));
            return JsValue.Undefined;
        });
        urlCtor.DefineValue("prototype", JsValue.FromObject(urlProto), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("URL", JsValue.FromNativeFunction(urlCtor), enumerable: false);
    }

    private void RegisterGlobalFunctions()
    {
        GlobalObject.DefineValue("undefined", JsValue.Undefined, writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("NaN", JsValue.NaN, writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("Infinity", JsValue.FromNumber(double.PositiveInfinity), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("globalThis", JsValue.FromObject(GlobalObject), enumerable: false);

        GlobalObject.DefineMethod("parseInt", ParseIntBuiltin);
        GlobalObject.DefineMethod("parseFloat", ParseFloatBuiltin);
        GlobalObject.DefineMethod("isNaN", (_, _, args) => JsValue.FromBoolean(args.Length == 0 || double.IsNaN(args[0].ToNumber())));
        GlobalObject.DefineMethod("isFinite", (_, _, args) => JsValue.FromBoolean(args.Length > 0 && double.IsFinite(args[0].ToNumber())));

        GlobalObject.DefineMethod("encodeURIComponent", (rt, _, args) =>
            JsValue.FromString(Uri.EscapeDataString(args.Length > 0 ? rt.ToJsString(args[0]) : "undefined")));

        GlobalObject.DefineMethod("decodeURIComponent", (rt, _, args) =>
        {
            var s = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            try { return JsValue.FromString(Uri.UnescapeDataString(s)); }
            catch { throw rt.CreateJsException("URIError", "URI malformed"); }
        });

        GlobalObject.DefineMethod("encodeURI", (rt, _, args) =>
        {
            var s = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            var sb = new StringBuilder(s.Length);
            const string safe = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.!~*'();/?:@&=+$,#";
            foreach (var ch in s)
            {
                if (safe.Contains(ch)) sb.Append(ch);
                else sb.Append(Uri.EscapeDataString(ch.ToString()));
            }

            return JsValue.FromString(sb.ToString());
        });

        GlobalObject.DefineMethod("decodeURI", (rt, _, args) =>
        {
            var s = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            try { return JsValue.FromString(Uri.UnescapeDataString(s)); }
            catch { throw rt.CreateJsException("URIError", "URI malformed"); }
        });

        GlobalObject.DefineMethod("escape", (rt, _, args) =>
        {
            var s = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            var sb = new StringBuilder(s.Length);
            const string safe = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789@*_+-./";
            foreach (var ch in s)
            {
                if (ch < 128 && safe.Contains(ch))
                {
                    sb.Append(ch);
                }
                else if (ch <= 0xFF)
                {
                    sb.Append('%').Append(((int)ch).ToString("X2", CultureInfo.InvariantCulture));
                }
                else
                {
                    sb.Append("%u").Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
                }
            }

            return JsValue.FromString(sb.ToString());
        });

        GlobalObject.DefineMethod("unescape", (rt, _, args) =>
        {
            static int HexVal(char c) => c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => -1,
            };

            var s = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            var sb = new StringBuilder(s.Length);
            for (var i = 0; i < s.Length; i++)
            {
                var ch = s[i];
                if (ch == '%')
                {
                    if (i + 5 < s.Length && s[i + 1] == 'u')
                    {
                        var h1 = HexVal(s[i + 2]);
                        var h2 = HexVal(s[i + 3]);
                        var h3 = HexVal(s[i + 4]);
                        var h4 = HexVal(s[i + 5]);
                        if (h1 >= 0 && h2 >= 0 && h3 >= 0 && h4 >= 0)
                        {
                            sb.Append((char)((h1 << 12) | (h2 << 8) | (h3 << 4) | h4));
                            i += 5;
                            continue;
                        }
                    }
                    else if (i + 2 < s.Length)
                    {
                        var h1 = HexVal(s[i + 1]);
                        var h2 = HexVal(s[i + 2]);
                        if (h1 >= 0 && h2 >= 0)
                        {
                            sb.Append((char)((h1 << 4) | h2));
                            i += 2;
                            continue;
                        }
                    }
                }

                sb.Append(ch);
            }

            return JsValue.FromString(sb.ToString());
        });

        GlobalObject.DefineMethod("btoa", (rt, _, args) =>
        {
            var s = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var bytes = Encoding.Latin1.GetBytes(s);
            return JsValue.FromString(Convert.ToBase64String(bytes));
        });

        GlobalObject.DefineMethod("atob", (rt, _, args) =>
        {
            var s = args.Length > 0 ? rt.ToJsString(args[0]).Trim() : string.Empty;
            try
            {
                var bytes = Convert.FromBase64String(s);
                return JsValue.FromString(Encoding.Latin1.GetString(bytes));
            }
            catch (FormatException)
            {
                throw rt.CreateJsException("DOMException", "InvalidCharacterError: The string to be decoded is not correctly encoded.");
            }
        });

        GlobalObject.DefineMethod("eval", (rt, _, args) =>
            args.Length > 0 && args[0].IsString ? rt.Evaluate(args[0].StringValue!) : (args.Length > 0 ? args[0] : JsValue.Undefined));

        GlobalObject.DefineMethod("structuredClone", (rt, _, args) =>
        {
            if (args.Length == 0) return JsValue.Undefined;
            var seen = new Dictionary<JsObject, JsObject>(ReferenceEqualityComparer.Instance);
            return rt.StructuredCloneValue(args[0], seen);
        });
    }

    private JsValue StructuredCloneValue(JsValue value, Dictionary<JsObject, JsObject> seen)
    {
        if (value.IsPrimitive)
        {
            return value;
        }

        if (value.IsFunction)
        {
            throw CreateJsException("DataCloneError", "Function could not be cloned.");
        }

        if (value.ObjectValue is null)
        {
            return value;
        }

        if (seen.TryGetValue(value.ObjectValue, out var existing))
        {
            return JsValue.FromObject(existing);
        }

        if (value.ObjectValue is JsArrayBuffer ab)
        {
            var copy = new byte[ab.ByteLength];
            Buffer.BlockCopy(ab.Data, 0, copy, 0, ab.ByteLength);
            var clonedBuf = new JsArrayBuffer(copy, ArrayBufferPrototype);
            seen[ab] = clonedBuf;
            return JsValue.FromObject(clonedBuf);
        }

        if (value.ObjectValue is JsTypedArray ta)
        {
            var clonedBytes = ta.ToByteArrayCopy();
            var clonedBuf = new JsArrayBuffer(clonedBytes, ArrayBufferPrototype);
            var clonedTa = new JsTypedArray(ta.ElementKind, clonedBuf, 0, ta.Length, ta.Prototype);
            seen[ta] = clonedTa;
            return JsValue.FromObject(clonedTa);
        }

        if (value.ObjectValue is JsArray arr)
        {
            var clonedArr = new JsArray(arr.Items.Count, ArrayPrototype);
            seen[arr] = clonedArr;
            foreach (var item in arr.Items)
            {
                clonedArr.Items.Add(StructuredCloneValue(item, seen));
            }

            return JsValue.FromArray(clonedArr);
        }

        var obj = value.ObjectValue;
        if (obj.NativeHost is DateTimeOffset dto)
        {
            var clonedDate = new JsObject(DatePrototype) { ClassName = "Date", NativeHost = dto };
            seen[obj] = clonedDate;
            return JsValue.FromObject(clonedDate);
        }

        if (obj.NativeHost is JsRegExpHost re)
        {
            var clonedRe = CreateRegExp(re.Pattern, re.Flags);
            seen[obj] = clonedRe.ObjectValue!;
            return clonedRe;
        }

        if (obj.NativeHost is JsMapStorage map)
        {
            var clonedMapStorage = new JsMapStorage();
            var clonedMap = new JsObject(MapPrototype) { ClassName = "Map", NativeHost = clonedMapStorage };
            seen[obj] = clonedMap;
            foreach (var (k, v) in map.SnapshotEntries())
            {
                clonedMapStorage.Set(StructuredCloneValue(k, seen), StructuredCloneValue(v, seen));
            }

            return JsValue.FromObject(clonedMap);
        }

        if (obj.NativeHost is JsSetStorage set)
        {
            var clonedSetStorage = new JsSetStorage();
            var clonedSet = new JsObject(SetPrototype) { ClassName = "Set", NativeHost = clonedSetStorage };
            seen[obj] = clonedSet;
            foreach (var item in set.SnapshotItems())
            {
                clonedSetStorage.Add(StructuredCloneValue(item, seen));
            }

            return JsValue.FromObject(clonedSet);
        }

        var clonedObj = new JsObject(ObjectPrototype) { ClassName = obj.ClassName };
        seen[obj] = clonedObj;
        foreach (var k in obj.OwnEnumerableKeys())
        {
            clonedObj.DefineValue(k, StructuredCloneValue(obj.GetProperty(k, this), seen));
        }

        return JsValue.FromObject(clonedObj);
    }

    private void RegisterSymbolProxyReflectBuiltins()
    {
        SymbolPrototype.DefineMethod("toString", (_, self, _) =>
            self.SymbolValue is { } s ? JsValue.FromString(s.ToString()) : JsValue.FromString("Symbol()"));
        SymbolPrototype.DefineMethod("valueOf", (_, self, _) => self);

        JsSymbol MakeSymbol(string? desc)
        {
            var sym = new JsSymbol(desc, SymbolPrototype);
            _symbolsByPropKey[sym.PropertyKey] = sym;
            return sym;
        }

        var symCtor = new JsNativeFunction("Symbol", (rt, _, args) =>
        {
            var desc = args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : null;
            return JsValue.FromSymbol(MakeSymbol(desc));
        }, FunctionPrototype)
        {
            IsConstructor = false,
        };
        symCtor.DefineValue("prototype", JsValue.FromObject(SymbolPrototype), writable: false, enumerable: false, configurable: false);

        symCtor.DefineMethod("for", (rt, _, args) =>
        {
            var key = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            if (!_globalSymbolsByKey.TryGetValue(key, out var sym))
            {
                sym = MakeSymbol(key);
                _globalSymbolsByKey[key] = sym;
                _globalSymbolKeys[sym] = key;
            }

            return JsValue.FromSymbol(sym);
        });

        symCtor.DefineMethod("keyFor", (rt, _, args) =>
        {
            if (args.Length == 0 || args[0].Kind != JsValueKind.Symbol || args[0].SymbolValue is not { } sym)
            {
                throw rt.CreateJsException("TypeError", "Symbol.keyFor requires a symbol argument");
            }

            return _globalSymbolKeys.TryGetValue(sym, out var key) ? JsValue.FromString(key) : JsValue.Undefined;
        });

        SymbolIterator = MakeSymbol("Symbol.iterator");
        StringPrototype.DefineMethod(SymbolIterator.PropertyKey, (rt, self, _) =>
        {
            var s = rt.ToJsString(self);
            var pos = 0;
            var iter = new JsObject(ObjectPrototype) { ClassName = "String Iterator" };
            iter.DefineMethod("next", (_, _, _) =>
            {
                var res = new JsObject(ObjectPrototype);
                if (pos >= s.Length)
                {
                    res.DefineValue("value", JsValue.Undefined);
                    res.DefineValue("done", JsValue.True);
                    return JsValue.FromObject(res);
                }

                string ch;
                if (char.IsHighSurrogate(s[pos]) && pos + 1 < s.Length && char.IsLowSurrogate(s[pos + 1]))
                {
                    ch = s.Substring(pos, 2);
                    pos += 2;
                }
                else
                {
                    ch = s[pos].ToString();
                    pos++;
                }

                res.DefineValue("value", JsValue.FromString(ch));
                res.DefineValue("done", JsValue.False);
                return JsValue.FromObject(res);
            });
            iter.DefineMethod(SymbolIterator.PropertyKey, (_, itSelf, _) => itSelf);
            return JsValue.FromObject(iter);
        });
        symCtor.DefineValue("iterator", JsValue.FromSymbol(SymbolIterator), writable: false);
        symCtor.DefineValue("asyncIterator", JsValue.FromSymbol(MakeSymbol("Symbol.asyncIterator")), writable: false);
        symCtor.DefineValue("toStringTag", JsValue.FromSymbol(MakeSymbol("Symbol.toStringTag")), writable: false);
        symCtor.DefineValue("hasInstance", JsValue.FromSymbol(MakeSymbol("Symbol.hasInstance")), writable: false);
        symCtor.DefineValue("toPrimitive", JsValue.FromSymbol(MakeSymbol("Symbol.toPrimitive")), writable: false);
        symCtor.DefineValue("species", JsValue.FromSymbol(MakeSymbol("Symbol.species")), writable: false);
        SymbolMatch = MakeSymbol("Symbol.match");
        symCtor.DefineValue("match", JsValue.FromSymbol(SymbolMatch), writable: false);
        symCtor.DefineValue("matchAll", JsValue.FromSymbol(MakeSymbol("Symbol.matchAll")), writable: false);
        symCtor.DefineValue("replace", JsValue.FromSymbol(MakeSymbol("Symbol.replace")), writable: false);
        symCtor.DefineValue("search", JsValue.FromSymbol(MakeSymbol("Symbol.search")), writable: false);
        symCtor.DefineValue("split", JsValue.FromSymbol(MakeSymbol("Symbol.split")), writable: false);
        symCtor.DefineValue("isConcatSpreadable", JsValue.FromSymbol(MakeSymbol("Symbol.isConcatSpreadable")), writable: false);
        symCtor.DefineValue("unscopables", JsValue.FromSymbol(MakeSymbol("Symbol.unscopables")), writable: false);
        GlobalObject.DefineValue("Symbol", JsValue.FromNativeFunction(symCtor), enumerable: false);

        // Proxy
        var proxyCtor = new JsNativeFunction("Proxy", (rt, _, args) =>
        {
            if (args.Length < 2 || args[0].AsObject is not { } target || args[1].AsObject is not { } handler)
            {
                throw rt.CreateJsException("TypeError", "Cannot create proxy with a non-object as target or handler");
            }

            return JsValue.FromObject(new JsProxy(target, handler));
        }, FunctionPrototype);
        GlobalObject.DefineValue("Proxy", JsValue.FromNativeFunction(proxyCtor), enumerable: false);

        // Reflect
        var reflect = new JsObject(ObjectPrototype) { ClassName = "Reflect" };
        reflect.DefineMethod("get", (rt, _, args) =>
        {
            if (args.Length == 0 || args[0].AsObject is not { } target)
                throw rt.CreateJsException("TypeError", "Reflect.get called on non-object");
            var key = args.Length > 1 ? rt.ToPropertyKey(args[1]) : "undefined";
            var receiver = args.Length > 2 ? args[2] : args[0];
            return target.GetProperty(key, rt, receiver);
        });
        reflect.DefineMethod("set", (rt, _, args) =>
        {
            if (args.Length == 0 || args[0].AsObject is not { } target)
                throw rt.CreateJsException("TypeError", "Reflect.set called on non-object");
            var key = args.Length > 1 ? rt.ToPropertyKey(args[1]) : "undefined";
            var val = args.Length > 2 ? args[2] : JsValue.Undefined;
            var receiver = args.Length > 3 ? args[3] : args[0];
            target.SetProperty(key, val, rt, receiver);
            return JsValue.True;
        });
        reflect.DefineMethod("has", (rt, _, args) =>
        {
            if (args.Length == 0 || args[0].AsObject is not { } target)
                throw rt.CreateJsException("TypeError", "Reflect.has called on non-object");
            var key = args.Length > 1 ? rt.ToPropertyKey(args[1]) : "undefined";
            return JsValue.FromBoolean(target is JsProxy p ? p.HasPropertyWithRuntime(key, rt) : target.HasProperty(key));
        });
        reflect.DefineMethod("deleteProperty", (rt, _, args) =>
        {
            if (args.Length == 0 || args[0].AsObject is not { } target)
                throw rt.CreateJsException("TypeError", "Reflect.deleteProperty called on non-object");
            var key = args.Length > 1 ? rt.ToPropertyKey(args[1]) : "undefined";
            return JsValue.FromBoolean(target is JsProxy p ? p.DeletePropertyWithRuntime(key, rt) : target.DeleteProperty(key));
        });
        reflect.DefineMethod("apply", (rt, _, args) =>
        {
            if (args.Length < 3 || !args[0].IsCallable)
                throw rt.CreateJsException("TypeError", "Reflect.apply target is not callable");
            var callArgs = rt.GetIterableValues(args[2]).ToArray();
            return rt.Call(args[0], args[1], callArgs);
        });
        reflect.DefineMethod("construct", (rt, _, args) =>
        {
            if (args.Length < 2 || !args[0].IsCallable)
                throw rt.CreateJsException("TypeError", "Reflect.construct target is not a constructor");
            var ctorArgs = rt.GetIterableValues(args[1]).ToArray();
            return rt.Construct(args[0], ctorArgs);
        });
        reflect.DefineMethod("ownKeys", (rt, _, args) =>
        {
            if (args.Length == 0 || args[0].AsObject is not { } target)
                throw rt.CreateJsException("TypeError", "Reflect.ownKeys called on non-object");
            if (target is JsProxy proxy)
            {
                var trap = proxy.Handler.GetProperty("ownKeys", rt);
                if (trap.IsCallable)
                {
                    return rt.Call(trap, JsValue.FromObject(proxy.Handler), JsValue.FromObject(proxy.Target));
                }

                target = proxy.Target;
            }

            var arr = new JsArray(ArrayPrototype);
            foreach (var k in target.OwnAllKeys())
            {
                arr.Items.Add(rt.PropertyKeyToJsValue(k));
            }

            return JsValue.FromArray(arr);
        });
        reflect.DefineMethod("getPrototypeOf", (rt, _, args) =>
            args.Length > 0 && args[0].AsObject is { } o
                ? JsValue.FromObject(o.Prototype ?? (o is JsNativeFunction or JsFunction ? rt.FunctionPrototype : null))
                : JsValue.Null);
        reflect.DefineMethod("setPrototypeOf", (_, _, args) =>
        {
            if (args.Length >= 2 && args[0].AsObject is { } o)
            {
                o.Prototype = args[1].AsObject;
                return JsValue.True;
            }

            return JsValue.False;
        });
        GlobalObject.DefineValue("Reflect", JsValue.FromObject(reflect), enumerable: false);
    }

    private void RegisterWeakCollectionsBuiltins()
    {
        // WeakMap
        var wmProto = new JsObject(ObjectPrototype) { ClassName = "WeakMap" };
        wmProto.DefineMethod("get", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is ConditionalWeakTable<JsObject, JsValueBox> tbl &&
                args.Length > 0 && args[0].AsObject is { } key && tbl.TryGetValue(key, out var box))
            {
                return box.Value;
            }

            return JsValue.Undefined;
        });
        wmProto.DefineMethod("set", (rt, self, args) =>
        {
            if (args.Length == 0 || args[0].AsObject is not { } key)
                throw rt.CreateJsException("TypeError", "Invalid value used as weak map key");
            if (self.AsObject?.NativeHost is ConditionalWeakTable<JsObject, JsValueBox> tbl)
            {
                var val = args.Length > 1 ? args[1] : JsValue.Undefined;
                tbl.AddOrUpdate(key, new JsValueBox(val));
            }

            return self;
        });
        wmProto.DefineMethod("has", (_, self, args) =>
            self.AsObject?.NativeHost is ConditionalWeakTable<JsObject, JsValueBox> tbl &&
            args.Length > 0 && args[0].AsObject is { } key && tbl.TryGetValue(key, out JsValueBox? _)
                ? JsValue.True
                : JsValue.False);
        wmProto.DefineMethod("delete", (_, self, args) =>
            self.AsObject?.NativeHost is ConditionalWeakTable<JsObject, JsValueBox> tbl &&
            args.Length > 0 && args[0].AsObject is { } key && tbl.Remove(key)
                ? JsValue.True
                : JsValue.False);

        var wmCtor = new JsNativeFunction("WeakMap", (rt, self, args) =>
        {
            var obj = self.AsObject ?? new JsObject(wmProto);
            obj.Prototype = wmProto;
            obj.ClassName = "WeakMap";
            var tbl = new ConditionalWeakTable<JsObject, JsValueBox>();
            obj.NativeHost = tbl;
            if (args.Length > 0 && !args[0].IsNullOrUndefined)
            {
                foreach (var entry in rt.GetIterableValues(args[0]))
                {
                    var pair = rt.GetIterableValues(entry);
                    if (pair.Count >= 2 && pair[0].AsObject is { } k)
                    {
                        tbl.AddOrUpdate(k, new JsValueBox(pair[1]));
                    }
                }
            }

            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        wmCtor.DefineValue("prototype", JsValue.FromObject(wmProto), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("WeakMap", JsValue.FromNativeFunction(wmCtor), enumerable: false);

        // WeakSet
        var wsProto = new JsObject(ObjectPrototype) { ClassName = "WeakSet" };
        var marker = new object();
        wsProto.DefineMethod("add", (rt, self, args) =>
        {
            if (args.Length == 0 || args[0].AsObject is not { } key)
                throw rt.CreateJsException("TypeError", "Invalid value used in weak set");
            if (self.AsObject?.NativeHost is ConditionalWeakTable<JsObject, object> tbl)
            {
                tbl.AddOrUpdate(key, marker);
            }

            return self;
        });
        wsProto.DefineMethod("has", (_, self, args) =>
            self.AsObject?.NativeHost is ConditionalWeakTable<JsObject, object> tbl &&
            args.Length > 0 && args[0].AsObject is { } key && tbl.TryGetValue(key, out object? _)
                ? JsValue.True
                : JsValue.False);
        wsProto.DefineMethod("delete", (_, self, args) =>
            self.AsObject?.NativeHost is ConditionalWeakTable<JsObject, object> tbl &&
            args.Length > 0 && args[0].AsObject is { } key && tbl.Remove(key)
                ? JsValue.True
                : JsValue.False);

        var wsCtor = new JsNativeFunction("WeakSet", (rt, self, args) =>
        {
            var obj = self.AsObject ?? new JsObject(wsProto);
            obj.Prototype = wsProto;
            obj.ClassName = "WeakSet";
            var tbl = new ConditionalWeakTable<JsObject, object>();
            obj.NativeHost = tbl;
            if (args.Length > 0 && !args[0].IsNullOrUndefined)
            {
                foreach (var item in rt.GetIterableValues(args[0]))
                {
                    if (item.AsObject is { } k) tbl.AddOrUpdate(k, marker);
                }
            }

            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        wsCtor.DefineValue("prototype", JsValue.FromObject(wsProto), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("WeakSet", JsValue.FromNativeFunction(wsCtor), enumerable: false);
    }

    private void RegisterBinaryAndTextBuiltins()
    {
        // ArrayBuffer
        ArrayBufferPrototype.DefineMethod("slice", (_, self, args) =>
        {
            if (self.ObjectValue is not JsArrayBuffer ab) return JsValue.FromObject(new JsArrayBuffer(0, ArrayBufferPrototype));
            var start = args.Length > 0 && !args[0].IsUndefined ? ClampIndex(args[0].ToInt32(), ab.ByteLength) : 0;
            var end = args.Length > 1 && !args[1].IsUndefined ? ClampIndex(args[1].ToInt32(), ab.ByteLength) : ab.ByteLength;
            var len = Math.Max(0, end - start);
            var slice = new byte[len];
            if (len > 0) Buffer.BlockCopy(ab.Data, start, slice, 0, len);
            return JsValue.FromObject(new JsArrayBuffer(slice, ArrayBufferPrototype));
        });

        var abCtor = new JsNativeFunction("ArrayBuffer", (_, _, args) =>
        {
            var len = args.Length > 0 ? Math.Max(0, args[0].ToInt32()) : 0;
            return JsValue.FromObject(new JsArrayBuffer(len, ArrayBufferPrototype));
        }, FunctionPrototype);
        abCtor.DefineValue("prototype", JsValue.FromObject(ArrayBufferPrototype), writable: false, enumerable: false, configurable: false);
        abCtor.DefineMethod("isView", (_, _, args) => JsValue.FromBoolean(args.Length > 0 && args[0].ObjectValue is JsTypedArray));
        GlobalObject.DefineValue("ArrayBuffer", JsValue.FromNativeFunction(abCtor), enumerable: false);

        // Shared TypedArray prototype methods
        TypedArrayPrototype.DefineMethod("subarray", (_, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta) return JsValue.Undefined;
            var begin = args.Length > 0 && !args[0].IsUndefined ? ClampIndex(args[0].ToInt32(), ta.Length) : 0;
            var end = args.Length > 1 && !args[1].IsUndefined ? ClampIndex(args[1].ToInt32(), ta.Length) : ta.Length;
            var len = Math.Max(0, end - begin);
            return JsValue.FromObject(new JsTypedArray(ta.ElementKind, ta.Buffer, ta.ByteOffset + begin * ta.BytesPerElement, len, ta.Prototype));
        });

        TypedArrayPrototype.DefineMethod("slice", (_, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta) return JsValue.Undefined;
            var begin = args.Length > 0 && !args[0].IsUndefined ? ClampIndex(args[0].ToInt32(), ta.Length) : 0;
            var end = args.Length > 1 && !args[1].IsUndefined ? ClampIndex(args[1].ToInt32(), ta.Length) : ta.Length;
            var len = Math.Max(0, end - begin);
            var buf = new JsArrayBuffer(len * ta.BytesPerElement, ArrayBufferPrototype);
            var copy = new JsTypedArray(ta.ElementKind, buf, 0, len, ta.Prototype);
            for (var i = 0; i < len; i++) copy.SetElement(i, ta.GetElement(begin + i));
            return JsValue.FromObject(copy);
        });

        TypedArrayPrototype.DefineMethod("set", (rt, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta || args.Length == 0) return JsValue.Undefined;
            var offset = args.Length > 1 ? Math.Max(0, args[1].ToInt32()) : 0;
            var src = rt.GetIterableValues(args[0]);
            for (var i = 0; i < src.Count && offset + i < ta.Length; i++)
            {
                ta.SetElement(offset + i, src[i].ToNumber());
            }

            return JsValue.Undefined;
        });

        TypedArrayPrototype.DefineMethod("fill", (_, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta) return self;
            var val = args.Length > 0 ? args[0].ToNumber() : 0;
            var start = args.Length > 1 && !args[1].IsUndefined ? ClampIndex(args[1].ToInt32(), ta.Length) : 0;
            var end = args.Length > 2 && !args[2].IsUndefined ? ClampIndex(args[2].ToInt32(), ta.Length) : ta.Length;
            for (var i = start; i < end; i++) ta.SetElement(i, val);
            return self;
        });

        TypedArrayPrototype.DefineMethod("forEach", (rt, self, args) =>
        {
            if (self.ObjectValue is JsTypedArray ta && args.Length > 0 && args[0].IsCallable)
            {
                var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
                for (var i = 0; i < ta.Length; i++)
                {
                    rt.Call(args[0], thisArg, JsValue.FromNumber(ta.GetElement(i)), JsValue.FromNumber(i), self);
                }
            }

            return JsValue.Undefined;
        });

        TypedArrayPrototype.DefineMethod("map", (rt, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta || args.Length == 0 || !args[0].IsCallable) return JsValue.Undefined;
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var buf = new JsArrayBuffer(ta.Length * ta.BytesPerElement, ArrayBufferPrototype);
            var res = new JsTypedArray(ta.ElementKind, buf, 0, ta.Length, ta.Prototype);
            for (var i = 0; i < ta.Length; i++)
            {
                res.SetElement(i, rt.Call(args[0], thisArg, JsValue.FromNumber(ta.GetElement(i)), JsValue.FromNumber(i), self).ToNumber());
            }

            return JsValue.FromObject(res);
        });

        TypedArrayPrototype.DefineMethod("filter", (rt, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta || args.Length == 0 || !args[0].IsCallable) return JsValue.Undefined;
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var kept = new List<double>();
            for (var i = 0; i < ta.Length; i++)
            {
                var el = ta.GetElement(i);
                if (rt.Call(args[0], thisArg, JsValue.FromNumber(el), JsValue.FromNumber(i), self).ToBoolean()) kept.Add(el);
            }

            var buf = new JsArrayBuffer(kept.Count * ta.BytesPerElement, ArrayBufferPrototype);
            var res = new JsTypedArray(ta.ElementKind, buf, 0, kept.Count, ta.Prototype);
            for (var i = 0; i < kept.Count; i++) res.SetElement(i, kept[i]);
            return JsValue.FromObject(res);
        });

        TypedArrayPrototype.DefineMethod("reduce", (rt, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta || args.Length == 0 || !args[0].IsCallable)
                throw rt.CreateJsException("TypeError", "reduce callback is not a function");
            var start = 0;
            JsValue acc;
            if (args.Length > 1) acc = args[1];
            else if (ta.Length > 0) { acc = JsValue.FromNumber(ta.GetElement(0)); start = 1; }
            else throw rt.CreateJsException("TypeError", "Reduce of empty typed array with no initial value");
            for (var i = start; i < ta.Length; i++)
            {
                acc = rt.Call(args[0], JsValue.Undefined, acc, JsValue.FromNumber(ta.GetElement(i)), JsValue.FromNumber(i), self);
            }

            return acc;
        });

        TypedArrayPrototype.DefineMethod("join", (rt, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta) return JsValue.EmptyString;
            var sep = args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : ",";
            var sb = new StringBuilder();
            for (var i = 0; i < ta.Length; i++)
            {
                if (i > 0) sb.Append(sep);
                sb.Append(JsValue.FormatNumber(ta.GetElement(i)));
            }

            return JsValue.FromString(sb.ToString());
        });

        TypedArrayPrototype.DefineMethod("toString", (rt, self, _) =>
            rt.Call(TypedArrayPrototype.GetProperty("join", rt), self));

        TypedArrayPrototype.DefineMethod("indexOf", (_, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta || args.Length == 0) return JsValue.FromNumber(-1);
            var needle = args[0].ToNumber();
            var from = args.Length > 1 ? ClampIndex(args[1].ToInt32(), ta.Length) : 0;
            for (var i = from; i < ta.Length; i++)
            {
                if (ta.GetElement(i) == needle) return JsValue.FromNumber(i);
            }

            return JsValue.FromNumber(-1);
        });

        TypedArrayPrototype.DefineMethod("includes", (_, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta || args.Length == 0) return JsValue.False;
            var needle = args[0].ToNumber();
            var from = args.Length > 1 ? ClampIndex(args[1].ToInt32(), ta.Length) : 0;
            for (var i = from; i < ta.Length; i++)
            {
                var el = ta.GetElement(i);
                if (el == needle || (double.IsNaN(el) && double.IsNaN(needle))) return JsValue.True;
            }

            return JsValue.False;
        });

        TypedArrayPrototype.DefineMethod("at", (_, self, args) =>
        {
            if (self.ObjectValue is not JsTypedArray ta) return JsValue.Undefined;
            var idx = args.Length > 0 ? args[0].ToInt32() : 0;
            if (idx < 0) idx += ta.Length;
            return idx >= 0 && idx < ta.Length ? JsValue.FromNumber(ta.GetElement(idx)) : JsValue.Undefined;
        });

        void RegisterTypedArray(string name, JsTypedArrayKind kind)
        {
            var proto = new JsObject(TypedArrayPrototype) { ClassName = name };
            var bpe = JsTypedArray.GetBytesPerElement(kind);
            proto.DefineValue("BYTES_PER_ELEMENT", JsValue.FromNumber(bpe), writable: false);

            var ctor = new JsNativeFunction(name, (rt, _, args) =>
            {
                if (args.Length == 0 || args[0].IsUndefined)
                {
                    return JsValue.FromObject(new JsTypedArray(kind, new JsArrayBuffer(0, ArrayBufferPrototype), 0, 0, proto));
                }

                if (args[0].ObjectValue is JsArrayBuffer ab)
                {
                    var byteOffset = args.Length > 1 && !args[1].IsUndefined ? Math.Max(0, args[1].ToInt32()) : 0;
                    var length = args.Length > 2 && !args[2].IsUndefined
                        ? Math.Max(0, args[2].ToInt32())
                        : Math.Max(0, (ab.ByteLength - byteOffset) / bpe);
                    return JsValue.FromObject(new JsTypedArray(kind, ab, byteOffset, length, proto));
                }

                if (args[0].IsNumber)
                {
                    var len = Math.Max(0, args[0].ToInt32());
                    return JsValue.FromObject(new JsTypedArray(kind, new JsArrayBuffer(len * bpe, ArrayBufferPrototype), 0, len, proto));
                }

                var items = rt.GetIterableValues(args[0]);
                var buf = new JsArrayBuffer(items.Count * bpe, ArrayBufferPrototype);
                var ta = new JsTypedArray(kind, buf, 0, items.Count, proto);
                for (var i = 0; i < items.Count; i++) ta.SetElement(i, items[i].ToNumber());
                return JsValue.FromObject(ta);
            }, FunctionPrototype);

            ctor.DefineValue("prototype", JsValue.FromObject(proto), writable: false, enumerable: false, configurable: false);
            ctor.DefineValue("BYTES_PER_ELEMENT", JsValue.FromNumber(bpe), writable: false);
            ctor.DefineMethod("from", (rt, _, args) =>
            {
                var items = args.Length > 0 ? rt.GetIterableValues(args[0]) : [];
                var mapFn = args.Length > 1 && args[1].IsCallable ? args[1] : (JsValue?)null;
                var buf = new JsArrayBuffer(items.Count * bpe, ArrayBufferPrototype);
                var ta = new JsTypedArray(kind, buf, 0, items.Count, proto);
                for (var i = 0; i < items.Count; i++)
                {
                    var val = mapFn.HasValue ? rt.Call(mapFn.Value, JsValue.Undefined, items[i], JsValue.FromNumber(i)) : items[i];
                    ta.SetElement(i, val.ToNumber());
                }

                return JsValue.FromObject(ta);
            });
            ctor.DefineMethod("of", (_, _, args) =>
            {
                var buf = new JsArrayBuffer(args.Length * bpe, ArrayBufferPrototype);
                var ta = new JsTypedArray(kind, buf, 0, args.Length, proto);
                for (var i = 0; i < args.Length; i++) ta.SetElement(i, args[i].ToNumber());
                return JsValue.FromObject(ta);
            });

            GlobalObject.DefineValue(name, JsValue.FromNativeFunction(ctor), enumerable: false);
        }

        RegisterTypedArray("Int8Array", JsTypedArrayKind.Int8);
        RegisterTypedArray("Uint8Array", JsTypedArrayKind.Uint8);
        RegisterTypedArray("Uint8ClampedArray", JsTypedArrayKind.Uint8Clamped);
        RegisterTypedArray("Int16Array", JsTypedArrayKind.Int16);
        RegisterTypedArray("Uint16Array", JsTypedArrayKind.Uint16);
        RegisterTypedArray("Int32Array", JsTypedArrayKind.Int32);
        RegisterTypedArray("Uint32Array", JsTypedArrayKind.Uint32);
        RegisterTypedArray("Float32Array", JsTypedArrayKind.Float32);
        RegisterTypedArray("Float64Array", JsTypedArrayKind.Float64);

        // TextEncoder
        var teProto = new JsObject(ObjectPrototype) { ClassName = "TextEncoder" };
        teProto.DefineValue("encoding", JsValue.FromString("utf-8"), writable: false);
        teProto.DefineMethod("encode", (rt, _, args) =>
        {
            var str = args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : string.Empty;
            var bytes = Encoding.UTF8.GetBytes(str);
            var u8Proto = GlobalObject.GetProperty("Uint8Array", rt).AsObject?.GetProperty("prototype", rt).AsObject ?? TypedArrayPrototype;
            return JsValue.FromObject(new JsTypedArray(JsTypedArrayKind.Uint8, new JsArrayBuffer(bytes, ArrayBufferPrototype), 0, bytes.Length, u8Proto));
        });
        teProto.DefineMethod("encodeInto", (rt, _, args) =>
        {
            var str = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var written = 0;
            var read = 0;
            if (args.Length > 1 && args[1].ObjectValue is JsTypedArray ta)
            {
                var bytes = Encoding.UTF8.GetBytes(str);
                written = Math.Min(bytes.Length, ta.Length);
                for (var i = 0; i < written; i++) ta.SetElement(i, bytes[i]);
                read = Encoding.UTF8.GetCharCount(bytes, 0, written);
            }

            var res = new JsObject(ObjectPrototype);
            res.DefineValue("read", JsValue.FromNumber(read));
            res.DefineValue("written", JsValue.FromNumber(written));
            return JsValue.FromObject(res);
        });

        var teCtor = new JsNativeFunction("TextEncoder", (_, self, _) =>
        {
            var obj = self.AsObject ?? new JsObject(teProto);
            obj.Prototype = teProto;
            obj.ClassName = "TextEncoder";
            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        teCtor.DefineValue("prototype", JsValue.FromObject(teProto), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("TextEncoder", JsValue.FromNativeFunction(teCtor), enumerable: false);

        // TextDecoder
        var tdProto = new JsObject(ObjectPrototype) { ClassName = "TextDecoder" };
        tdProto.DefineMethod("decode", (_, self, args) =>
        {
            if (args.Length == 0 || args[0].IsNullOrUndefined) return JsValue.EmptyString;
            byte[] bytes;
            if (args[0].ObjectValue is JsTypedArray ta)
            {
                bytes = ta.ToByteArrayCopy();
            }
            else if (args[0].ObjectValue is JsArrayBuffer ab)
            {
                bytes = ab.Data;
            }
            else
            {
                return JsValue.EmptyString;
            }

            var enc = self.AsObject?.NativeHost as Encoding ?? Encoding.UTF8;
            return JsValue.FromString(enc.GetString(bytes));
        });

        var tdCtor = new JsNativeFunction("TextDecoder", (rt, self, args) =>
        {
            var label = args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]).Trim().ToLowerInvariant() : "utf-8";
            var (canonical, encoding) = label switch
            {
                "latin1" or "iso-8859-1" or "windows-1252" => ("windows-1252", Encoding.Latin1),
                "utf-16" or "utf-16le" => ("utf-16le", Encoding.Unicode),
                "utf-16be" => ("utf-16be", Encoding.BigEndianUnicode),
                "ascii" or "us-ascii" => ("utf-8", Encoding.ASCII),
                _ => ("utf-8", Encoding.UTF8),
            };
            var obj = self.AsObject ?? new JsObject(tdProto);
            obj.Prototype = tdProto;
            obj.ClassName = "TextDecoder";
            obj.NativeHost = encoding;
            obj.DefineValue("encoding", JsValue.FromString(canonical), writable: false);
            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        tdCtor.DefineValue("prototype", JsValue.FromObject(tdProto), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("TextDecoder", JsValue.FromNativeFunction(tdCtor), enumerable: false);
    }

    private void RegisterWebApiBuiltins()
    {
        // AbortSignal & AbortController
        AbortSignalPrototype.DefineAccessor("aborted", (_, self, _) =>
            self.AsObject?.NativeHost is JsAbortSignalState s ? JsValue.FromBoolean(s.Aborted) : JsValue.False);
        AbortSignalPrototype.DefineAccessor("reason", (_, self, _) =>
            self.AsObject?.NativeHost is JsAbortSignalState s ? s.Reason : JsValue.Undefined);
        AbortSignalPrototype.DefineAccessor("onabort",
            (_, self, _) => self.AsObject?.NativeHost is JsAbortSignalState s ? s.OnAbort : JsValue.Null,
            (_, self, args) =>
            {
                if (self.AsObject?.NativeHost is JsAbortSignalState s) s.OnAbort = args.Length > 0 ? args[0] : JsValue.Null;
                return JsValue.Undefined;
            });
        AbortSignalPrototype.DefineMethod("addEventListener", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsAbortSignalState s && args.Length >= 2 &&
                rt.ToJsString(args[0]).Equals("abort", StringComparison.OrdinalIgnoreCase) && args[1].IsCallable)
            {
                s.Listeners.Add(args[1]);
            }

            return JsValue.Undefined;
        });
        AbortSignalPrototype.DefineMethod("removeEventListener", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsAbortSignalState s && args.Length >= 2 &&
                rt.ToJsString(args[0]).Equals("abort", StringComparison.OrdinalIgnoreCase))
            {
                s.Listeners.RemoveAll(l => JsValue.StrictEquals(l, args[1]));
            }

            return JsValue.Undefined;
        });
        AbortSignalPrototype.DefineMethod("throwIfAborted", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsAbortSignalState s && s.Aborted)
            {
                throw new JsException(s.Reason);
            }

            return JsValue.Undefined;
        });

        var abortSignalCtor = new JsNativeFunction("AbortSignal", (_, self, _) =>
        {
            var obj = self.AsObject ?? new JsObject(AbortSignalPrototype);
            obj.Prototype = AbortSignalPrototype;
            obj.ClassName = "AbortSignal";
            obj.NativeHost = new JsAbortSignalState();
            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        abortSignalCtor.DefineValue("prototype", JsValue.FromObject(AbortSignalPrototype), writable: false, enumerable: false, configurable: false);
        abortSignalCtor.DefineMethod("abort", (rt, _, args) =>
        {
            var st = new JsAbortSignalState
            {
                Aborted = true,
                Reason = args.Length > 0 && !args[0].IsUndefined ? args[0] : rt.CreateError("AbortError", "signal is aborted without reason"),
            };
            return JsValue.FromObject(new JsObject(AbortSignalPrototype) { ClassName = "AbortSignal", NativeHost = st });
        });
        GlobalObject.DefineValue("AbortSignal", JsValue.FromNativeFunction(abortSignalCtor), enumerable: false);

        var acProto = new JsObject(ObjectPrototype) { ClassName = "AbortController" };
        acProto.DefineMethod("abort", (rt, self, args) =>
        {
            if (self.AsObject?.GetProperty("signal", rt).AsObject is { NativeHost: JsAbortSignalState st } sigObj && !st.Aborted)
            {
                st.Aborted = true;
                st.Reason = args.Length > 0 && !args[0].IsUndefined ? args[0] : rt.CreateError("AbortError", "This operation was aborted");
                var evt = new JsObject(ObjectPrototype) { ClassName = "Event" };
                evt.DefineValue("type", JsValue.FromString("abort"));
                evt.DefineValue("target", JsValue.FromObject(sigObj));
                var evtVal = JsValue.FromObject(evt);
                if (st.OnAbort.IsCallable) rt.Call(st.OnAbort, JsValue.FromObject(sigObj), evtVal);
                foreach (var listener in st.Listeners.ToArray())
                {
                    rt.Call(listener, JsValue.FromObject(sigObj), evtVal);
                }
            }

            return JsValue.Undefined;
        });

        var acCtor = new JsNativeFunction("AbortController", (_, self, _) =>
        {
            var obj = self.AsObject ?? new JsObject(acProto);
            obj.Prototype = acProto;
            obj.ClassName = "AbortController";
            var sig = new JsObject(AbortSignalPrototype) { ClassName = "AbortSignal", NativeHost = new JsAbortSignalState() };
            obj.DefineValue("signal", JsValue.FromObject(sig), writable: false);
            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        acCtor.DefineValue("prototype", JsValue.FromObject(acProto), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("AbortController", JsValue.FromNativeFunction(acCtor), enumerable: false);

        // Headers
        HeadersPrototype.DefineMethod("get", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsHeadersStorage hs || args.Length == 0) return JsValue.Null;
            return hs.Entries.TryGetValue(rt.ToJsString(args[0]), out var v) ? JsValue.FromString(v) : JsValue.Null;
        });
        HeadersPrototype.DefineMethod("has", (rt, self, args) =>
            JsValue.FromBoolean(self.AsObject?.NativeHost is JsHeadersStorage hs && args.Length > 0 && hs.Entries.ContainsKey(rt.ToJsString(args[0]))));
        HeadersPrototype.DefineMethod("set", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsHeadersStorage hs && args.Length >= 2)
                hs.Entries[rt.ToJsString(args[0]).ToLowerInvariant()] = rt.ToJsString(args[1]);
            return JsValue.Undefined;
        });
        HeadersPrototype.DefineMethod("append", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsHeadersStorage hs && args.Length >= 2)
            {
                var k = rt.ToJsString(args[0]).ToLowerInvariant();
                var v = rt.ToJsString(args[1]);
                hs.Entries[k] = hs.Entries.TryGetValue(k, out var existing) ? $"{existing}, {v}" : v;
            }

            return JsValue.Undefined;
        });
        HeadersPrototype.DefineMethod("delete", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsHeadersStorage hs && args.Length > 0)
                hs.Entries.Remove(rt.ToJsString(args[0]));
            return JsValue.Undefined;
        });
        HeadersPrototype.DefineMethod("forEach", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsHeadersStorage hs && args.Length > 0 && args[0].IsCallable)
            {
                var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
                foreach (var (k, v) in hs.Entries.ToArray())
                    rt.Call(args[0], thisArg, JsValue.FromString(v), JsValue.FromString(k.ToLowerInvariant()), self);
            }

            return JsValue.Undefined;
        });
        HeadersPrototype.DefineMethod("keys", (_, self, _) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsHeadersStorage hs)
                foreach (var k in hs.Entries.Keys) arr.Items.Add(JsValue.FromString(k.ToLowerInvariant()));
            return JsValue.FromArray(arr);
        });
        HeadersPrototype.DefineMethod("values", (_, self, _) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsHeadersStorage hs)
                foreach (var v in hs.Entries.Values) arr.Items.Add(JsValue.FromString(v));
            return JsValue.FromArray(arr);
        });
        HeadersPrototype.DefineMethod("entries", (_, self, _) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsHeadersStorage hs)
                foreach (var (k, v) in hs.Entries)
                    arr.Items.Add(JsValue.FromArray(new JsArray([JsValue.FromString(k.ToLowerInvariant()), JsValue.FromString(v)], ArrayPrototype)));
            return JsValue.FromArray(arr);
        });

        var headersCtor = new JsNativeFunction("Headers", (rt, self, args) =>
        {
            var obj = self.AsObject ?? new JsObject(HeadersPrototype);
            obj.Prototype = HeadersPrototype;
            obj.ClassName = "Headers";
            var storage = new JsHeadersStorage();
            obj.NativeHost = storage;
            if (args.Length > 0 && !args[0].IsNullOrUndefined)
            {
                if (args[0].AsObject?.NativeHost is JsHeadersStorage other)
                {
                    foreach (var (k, v) in other.Entries) storage.Entries[k] = v;
                }
                else if (args[0].IsArray)
                {
                    foreach (var item in rt.GetIterableValues(args[0]))
                    {
                        var pair = rt.GetIterableValues(item);
                        if (pair.Count >= 2) storage.Entries[rt.ToJsString(pair[0]).ToLowerInvariant()] = rt.ToJsString(pair[1]);
                    }
                }
                else if (args[0].AsObject is { } initObj)
                {
                    foreach (var k in initObj.OwnEnumerableKeys())
                        storage.Entries[k.ToLowerInvariant()] = rt.ToJsString(initObj.GetProperty(k, rt));
                }
            }

            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        headersCtor.DefineValue("prototype", JsValue.FromObject(HeadersPrototype), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("Headers", JsValue.FromNativeFunction(headersCtor), enumerable: false);

        // FormData
        FormDataPrototype.DefineMethod("append", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsFormDataStorage fd && args.Length >= 2)
                fd.Entries.Add((rt.ToJsString(args[0]), args[1].IsPrimitive ? JsValue.FromString(rt.ToJsString(args[1])) : args[1]));
            return JsValue.Undefined;
        });
        FormDataPrototype.DefineMethod("set", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsFormDataStorage fd && args.Length >= 2)
            {
                var name = rt.ToJsString(args[0]);
                var val = args[1].IsPrimitive ? JsValue.FromString(rt.ToJsString(args[1])) : args[1];
                var idx = fd.Entries.FindIndex(e => e.Name == name);
                fd.Entries.RemoveAll(e => e.Name == name);
                if (idx >= 0) fd.Entries.Insert(idx, (name, val));
                else fd.Entries.Add((name, val));
            }

            return JsValue.Undefined;
        });
        FormDataPrototype.DefineMethod("get", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsFormDataStorage fd || args.Length == 0) return JsValue.Null;
            var name = rt.ToJsString(args[0]);
            foreach (var (n, v) in fd.Entries) if (n == name) return v;
            return JsValue.Null;
        });
        FormDataPrototype.DefineMethod("getAll", (rt, self, args) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsFormDataStorage fd && args.Length > 0)
            {
                var name = rt.ToJsString(args[0]);
                foreach (var (n, v) in fd.Entries) if (n == name) arr.Items.Add(v);
            }

            return JsValue.FromArray(arr);
        });
        FormDataPrototype.DefineMethod("has", (rt, self, args) =>
            JsValue.FromBoolean(self.AsObject?.NativeHost is JsFormDataStorage fd && args.Length > 0 && fd.Entries.Any(e => e.Name == rt.ToJsString(args[0]))));
        FormDataPrototype.DefineMethod("delete", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsFormDataStorage fd && args.Length > 0)
            {
                var name = rt.ToJsString(args[0]);
                fd.Entries.RemoveAll(e => e.Name == name);
            }

            return JsValue.Undefined;
        });
        FormDataPrototype.DefineMethod("forEach", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsFormDataStorage fd && args.Length > 0 && args[0].IsCallable)
            {
                var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
                foreach (var (n, v) in fd.Entries.ToArray())
                    rt.Call(args[0], thisArg, v, JsValue.FromString(n), self);
            }

            return JsValue.Undefined;
        });
        FormDataPrototype.DefineMethod("keys", (_, self, _) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsFormDataStorage fd)
                foreach (var (n, _) in fd.Entries) arr.Items.Add(JsValue.FromString(n));
            return JsValue.FromArray(arr);
        });
        FormDataPrototype.DefineMethod("values", (_, self, _) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsFormDataStorage fd)
                foreach (var (_, v) in fd.Entries) arr.Items.Add(v);
            return JsValue.FromArray(arr);
        });
        FormDataPrototype.DefineMethod("entries", (_, self, _) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsFormDataStorage fd)
                foreach (var (n, v) in fd.Entries)
                    arr.Items.Add(JsValue.FromArray(new JsArray([JsValue.FromString(n), v], ArrayPrototype)));
            return JsValue.FromArray(arr);
        });

        var fdCtor = new JsNativeFunction("FormData", (_, self, args) =>
        {
            var obj = self.AsObject ?? new JsObject(FormDataPrototype);
            obj.Prototype = FormDataPrototype;
            obj.ClassName = "FormData";
            var storage = new JsFormDataStorage();
            obj.NativeHost = storage;
            if (args.Length > 0 && args[0].AsObject?.NativeHost is DomElement formEl)
            {
                foreach (var ctrl in CssSelector.QuerySelectorAll(formEl, "input, textarea, select"))
                {
                    if (ctrl.Disabled) continue;
                    var name = ctrl.GetAttribute("name");
                    if (string.IsNullOrEmpty(name)) continue;
                    if (ctrl.TagName == "input")
                    {
                        var t = (ctrl.GetAttribute("type") ?? "text").ToLowerInvariant();
                        if (t is "checkbox" or "radio" && !ctrl.Checked) continue;
                    }

                    storage.Entries.Add((name, JsValue.FromString(ctrl.Value)));
                }
            }

            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        fdCtor.DefineValue("prototype", JsValue.FromObject(FormDataPrototype), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("FormData", JsValue.FromNativeFunction(fdCtor), enumerable: false);

        // XMLHttpRequest
        var xhrProto = new JsObject(ObjectPrototype) { ClassName = "XMLHttpRequest" };
        xhrProto.DefineValue("UNSENT", JsValue.FromNumber(0), writable: false);
        xhrProto.DefineValue("OPENED", JsValue.FromNumber(1), writable: false);
        xhrProto.DefineValue("HEADERS_RECEIVED", JsValue.FromNumber(2), writable: false);
        xhrProto.DefineValue("LOADING", JsValue.FromNumber(3), writable: false);
        xhrProto.DefineValue("DONE", JsValue.FromNumber(4), writable: false);

        xhrProto.DefineAccessor("readyState", (_, self, _) => self.AsObject?.NativeHost is JsXhrState s ? JsValue.FromNumber(s.ReadyState) : JsValue.Zero);
        xhrProto.DefineAccessor("status", (_, self, _) => self.AsObject?.NativeHost is JsXhrState s ? JsValue.FromNumber(s.Status) : JsValue.Zero);
        xhrProto.DefineAccessor("statusText", (_, self, _) => self.AsObject?.NativeHost is JsXhrState s ? JsValue.FromString(s.StatusText) : JsValue.EmptyString);
        xhrProto.DefineAccessor("responseText", (_, self, _) => self.AsObject?.NativeHost is JsXhrState s ? JsValue.FromString(s.ResponseText) : JsValue.EmptyString);
        xhrProto.DefineAccessor("responseURL", (_, self, _) => self.AsObject?.NativeHost is JsXhrState s ? JsValue.FromString(s.ResponseUrl) : JsValue.EmptyString);
        xhrProto.DefineAccessor("responseType",
            (_, self, _) => self.AsObject?.NativeHost is JsXhrState s ? JsValue.FromString(s.ResponseType) : JsValue.EmptyString,
            (rt, self, args) =>
            {
                if (self.AsObject?.NativeHost is JsXhrState s && args.Length > 0) s.ResponseType = rt.ToJsString(args[0]);
                return JsValue.Undefined;
            });
        xhrProto.DefineAccessor("response", (rt, self, _) =>
        {
            if (self.AsObject?.NativeHost is not JsXhrState s) return JsValue.Null;
            if (string.Equals(s.ResponseType, "json", StringComparison.OrdinalIgnoreCase))
            {
                try { return rt.ParseJson(s.ResponseText); } catch { return JsValue.Null; }
            }

            return JsValue.FromString(s.ResponseText);
        });

        void FireXhrEvent(JsRuntime rt, JsValue xhrSelf, JsXhrState s, string type)
        {
            var evt = new JsObject(ObjectPrototype) { ClassName = "Event" };
            evt.DefineValue("type", JsValue.FromString(type));
            evt.DefineValue("target", xhrSelf);
            var evtVal = JsValue.FromObject(evt);
            var onProp = xhrSelf.AsObject?.GetProperty("on" + type, rt) ?? JsValue.Undefined;
            if (onProp.IsCallable) rt.Call(onProp, xhrSelf, evtVal);
            if (s.Listeners.TryGetValue(type, out var list))
            {
                foreach (var cb in list.ToArray()) rt.Call(cb, xhrSelf, evtVal);
            }
        }

        xhrProto.DefineMethod("open", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsXhrState s && args.Length >= 2)
            {
                s.Method = rt.ToJsString(args[0]).ToUpperInvariant();
                s.Url = rt.ToJsString(args[1]);
                s.Async = args.Length < 3 || args[2].ToBoolean();
                s.ReadyState = 1;
                s.Aborted = false;
                FireXhrEvent(rt, self, s, "readystatechange");
            }

            return JsValue.Undefined;
        });

        xhrProto.DefineMethod("setRequestHeader", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsXhrState s && args.Length >= 2)
                s.RequestHeaders[rt.ToJsString(args[0])] = rt.ToJsString(args[1]);
            return JsValue.Undefined;
        });

        xhrProto.DefineMethod("overrideMimeType", (_, _, _) => JsValue.Undefined);

        xhrProto.DefineMethod("getResponseHeader", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsXhrState s && args.Length > 0 &&
                s.ResponseHeaders.TryGetValue(rt.ToJsString(args[0]), out var val))
                return JsValue.FromString(val);
            return JsValue.Null;
        });

        xhrProto.DefineMethod("getAllResponseHeaders", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is not JsXhrState s) return JsValue.EmptyString;
            var sb = new StringBuilder();
            foreach (var (k, v) in s.ResponseHeaders) sb.Append(k.ToLowerInvariant()).Append(": ").Append(v).Append("\r\n");
            return JsValue.FromString(sb.ToString());
        });

        xhrProto.DefineMethod("addEventListener", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsXhrState s && args.Length >= 2 && args[1].IsCallable)
            {
                var type = rt.ToJsString(args[0]);
                if (!s.Listeners.TryGetValue(type, out var list)) { list = []; s.Listeners[type] = list; }
                list.Add(args[1]);
            }

            return JsValue.Undefined;
        });

        xhrProto.DefineMethod("removeEventListener", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsXhrState s && args.Length >= 2 && s.Listeners.TryGetValue(rt.ToJsString(args[0]), out var list))
                list.RemoveAll(cb => JsValue.StrictEquals(cb, args[1]));
            return JsValue.Undefined;
        });

        xhrProto.DefineMethod("abort", (rt, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsXhrState s)
            {
                s.Aborted = true;
                s.ReadyState = 0;
                FireXhrEvent(rt, self, s, "abort");
            }

            return JsValue.Undefined;
        });

        xhrProto.DefineMethod("send", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsXhrState s) return JsValue.Undefined;
            string? body = null;
            if (args.Length > 0 && !args[0].IsNullOrUndefined)
            {
                if (args[0].AsObject?.NativeHost is JsFormDataStorage fd)
                {
                    body = string.Join("&", fd.Entries.Select(e => $"{Uri.EscapeDataString(e.Name)}={Uri.EscapeDataString(rt.ToJsString(e.Value))}"));
                    if (!s.RequestHeaders.ContainsKey("Content-Type"))
                        s.RequestHeaders["Content-Type"] = "application/x-www-form-urlencoded";
                }
                else
                {
                    body = rt.ToJsString(args[0]);
                }
            }

            void CompleteWithResponse(JsFetchResponse resp)
            {
                if (s.Aborted) return;
                s.Status = resp.Status;
                s.StatusText = resp.StatusText;
                s.ResponseText = resp.Body;
                s.ResponseUrl = resp.Url;
                s.ResponseHeaders = resp.Headers.Comparer == StringComparer.OrdinalIgnoreCase
                    ? resp.Headers
                    : new Dictionary<string, string>(resp.Headers, StringComparer.OrdinalIgnoreCase);
                s.ReadyState = 4;
                FireXhrEvent(rt, self, s, "readystatechange");
                FireXhrEvent(rt, self, s, "load");
                FireXhrEvent(rt, self, s, "loadend");
            }

            void CompleteWithError()
            {
                if (s.Aborted) return;
                s.ReadyState = 4;
                s.Status = 0;
                FireXhrEvent(rt, self, s, "readystatechange");
                FireXhrEvent(rt, self, s, "error");
                FireXhrEvent(rt, self, s, "loadend");
            }

            void Perform()
            {
                if (s.Aborted) return;
                if (rt.Host.FetchSync is null)
                {
                    s.ReadyState = 4;
                    s.Status = 0;
                    FireXhrEvent(rt, self, s, "readystatechange");
                    FireXhrEvent(rt, self, s, "error");
                    return;
                }

                JsFetchResponse resp;
                try
                {
                    resp = rt.Host.FetchSync(s.Url, s.Method, s.RequestHeaders.Count > 0 ? s.RequestHeaders : null, body);
                }
                catch
                {
                    CompleteWithError();
                    return;
                }

                CompleteWithResponse(resp);
            }

            if (s.Async && rt.Host.FetchAsync is not null)
            {
                try
                {
                    var reqHeaders = s.RequestHeaders.Count > 0
                        ? new Dictionary<string, string>(s.RequestHeaders, StringComparer.OrdinalIgnoreCase)
                        : null;
                    var task = rt.Host.FetchAsync(s.Url, s.Method, reqHeaders, body);
                    rt.EnqueueAsyncFetch(task, CompleteWithResponse, _ => CompleteWithError());
                }
                catch
                {
                    rt.EnqueueMicrotask(CompleteWithError);
                }
            }
            else if (s.Async)
            {
                rt.EnqueueMicrotask(Perform);
            }
            else
            {
                Perform();
            }
            return JsValue.Undefined;
        });

        var xhrCtor = new JsNativeFunction("XMLHttpRequest", (_, self, _) =>
        {
            var obj = self.AsObject ?? new JsObject(xhrProto);
            obj.Prototype = xhrProto;
            obj.ClassName = "XMLHttpRequest";
            obj.NativeHost = new JsXhrState();
            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        xhrCtor.DefineValue("prototype", JsValue.FromObject(xhrProto), writable: false, enumerable: false, configurable: false);
        xhrCtor.DefineValue("UNSENT", JsValue.FromNumber(0), writable: false);
        xhrCtor.DefineValue("OPENED", JsValue.FromNumber(1), writable: false);
        xhrCtor.DefineValue("HEADERS_RECEIVED", JsValue.FromNumber(2), writable: false);
        xhrCtor.DefineValue("LOADING", JsValue.FromNumber(3), writable: false);
        xhrCtor.DefineValue("DONE", JsValue.FromNumber(4), writable: false);
        GlobalObject.DefineValue("XMLHttpRequest", JsValue.FromNativeFunction(xhrCtor), enumerable: false);

        // crypto
        var cryptoObj = new JsObject(ObjectPrototype) { ClassName = "Crypto" };
        cryptoObj.DefineMethod("randomUUID", (_, _, _) => JsValue.FromString(Guid.NewGuid().ToString("D")));
        cryptoObj.DefineMethod("getRandomValues", (rt, _, args) =>
        {
            if (args.Length == 0)
            {
                throw rt.CreateJsException("TypeError", "crypto.getRandomValues requires a TypedArray");
            }

            if (args[0].ObjectValue is JsTypedArray ta)
            {
                if (ta.ByteLength > 0)
                {
                    RandomNumberGenerator.Fill(ta.Buffer.Data.AsSpan(ta.ByteOffset, ta.ByteLength));
                }

                return args[0];
            }

            if (args[0].AsObject is { } viewObj)
            {
                var bufVal = viewObj.GetProperty("buffer", rt);
                if (bufVal.ObjectValue is JsArrayBuffer ab)
                {
                    var rawOffset = viewObj.GetProperty("byteOffset", rt);
                    var byteOffset = rawOffset.IsUndefined ? 0 : Math.Clamp(rawOffset.ToInt32(), 0, ab.Data.Length);
                    var rawLength = viewObj.GetProperty("byteLength", rt);
                    var maxLen = ab.Data.Length - byteOffset;
                    var byteLength = rawLength.IsUndefined ? maxLen : Math.Clamp(rawLength.ToInt32(), 0, maxLen);
                    if (byteLength > 0)
                    {
                        RandomNumberGenerator.Fill(ab.Data.AsSpan(byteOffset, byteLength));
                    }

                    return args[0];
                }

                if (bufVal.AsObject is not null)
                {
                    var lenVal = viewObj.GetProperty("length", rt);
                    if (lenVal.IsNumber && double.IsFinite(lenVal.NumberValue) && lenVal.NumberValue >= 0)
                    {
                        var len = (int)Math.Truncate(lenVal.NumberValue);
                        var bpeVal = viewObj.GetProperty("BYTES_PER_ELEMENT", rt);
                        var bpe = bpeVal.IsNumber && bpeVal.NumberValue is 1 or 2 or 4 ? (int)bpeVal.NumberValue : 1;
                        if (len * (long)bpe > 65536)
                        {
                            throw rt.CreateJsException("DOMException", "The ArrayBufferView's byte length exceeds the number of bytes of entropy available via this API (65536).");
                        }

                        if (len > 0)
                        {
                            var bytes = new byte[len * bpe];
                            RandomNumberGenerator.Fill(bytes);
                            for (var i = 0; i < len; i++)
                            {
                                double val = bpe switch
                                {
                                    2 => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2, 2)),
                                    4 => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4)),
                                    _ => bytes[i],
                                };
                                viewObj.SetProperty(i.ToString(CultureInfo.InvariantCulture), JsValue.FromNumber(val), rt);
                            }
                        }

                        return args[0];
                    }
                }
            }

            throw rt.CreateJsException("TypeError", "crypto.getRandomValues requires a TypedArray");
        });
        var subtleObj = new JsObject(ObjectPrototype) { ClassName = "SubtleCrypto" };
        subtleObj.DefineMethod("digest", (rt, _, args) =>
        {
            var promise = rt.CreatePromise(out var resolve, out var reject);
            if (args.Length < 2)
            {
                reject(rt.CreateError("TypeError", "SubtleCrypto.digest requires algorithm and data arguments"));
                return promise;
            }

            var algName = args[0].AsObject is { } algObj
                ? rt.ToJsString(algObj.GetProperty("name", rt))
                : rt.ToJsString(args[0]);

            byte[] inputBytes;
            if (args[1].AsObject is JsArrayBuffer ab)
            {
                inputBytes = ab.Data;
            }
            else if (args[1].AsObject is JsTypedArray ta)
            {
                inputBytes = ta.Buffer.Data.AsSpan(ta.ByteOffset, ta.ByteLength).ToArray();
            }
            else
            {
                reject(rt.CreateError("TypeError", "SubtleCrypto.digest data must be an ArrayBuffer or TypedArray"));
                return promise;
            }

            byte[] hash;
            switch (algName.ToUpperInvariant())
            {
                case "SHA-1":
                    hash = SHA1.HashData(inputBytes);
                    break;
                case "SHA-256":
                    hash = SHA256.HashData(inputBytes);
                    break;
                case "SHA-384":
                    hash = SHA384.HashData(inputBytes);
                    break;
                case "SHA-512":
                    hash = SHA512.HashData(inputBytes);
                    break;
                default:
                    reject(rt.CreateError("DOMException", $"Unsupported digest algorithm: {algName}"));
                    return promise;
            }

            resolve(JsValue.FromObject(new JsArrayBuffer(hash, rt.ArrayBufferPrototype)));
            return promise;
        });
        cryptoObj.DefineValue("subtle", JsValue.FromObject(subtleObj), writable: false, enumerable: true, configurable: true);
        GlobalObject.DefineValue("crypto", JsValue.FromObject(cryptoObj), enumerable: false);

        // performance (now, mark, measure, clearMarks, clearMeasures, getEntries*)
        var perfObj = new JsObject(ObjectPrototype) { ClassName = "Performance" };
        perfObj.DefineValue("timeOrigin", JsValue.FromNumber(_timeOriginMs), writable: false);
        perfObj.DefineMethod("now", (_, _, _) => JsValue.FromNumber(GetPerformanceNow()));
        perfObj.DefineMethod("mark", (rt, _, args) =>
        {
            var name = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var entry = new JsObject(ObjectPrototype) { ClassName = "PerformanceMark" };
            var startTime = GetPerformanceNow();
            entry.DefineValue("name", JsValue.FromString(name));
            entry.DefineValue("entryType", JsValue.FromString("mark"));
            entry.DefineValue("startTime", JsValue.FromNumber(startTime));
            entry.DefineValue("duration", JsValue.FromNumber(0));
            _performanceEntries.Add(entry);
            return JsValue.FromObject(entry);
        });
        perfObj.DefineMethod("measure", (rt, _, args) =>
        {
            var name = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var startName = args.Length > 1 && args[1].IsString ? args[1].StringValue : null;
            var endName = args.Length > 2 && args[2].IsString ? args[2].StringValue : null;
            double start = 0;
            double end = GetPerformanceNow();
            if (!string.IsNullOrEmpty(startName))
            {
                for (var i = _performanceEntries.Count - 1; i >= 0; i--)
                {
                    if (_performanceEntries[i].GetProperty("name").ToJsString() == startName)
                    {
                        start = _performanceEntries[i].GetProperty("startTime").ToNumber();
                        break;
                    }
                }
            }
            if (!string.IsNullOrEmpty(endName))
            {
                for (var i = _performanceEntries.Count - 1; i >= 0; i--)
                {
                    if (_performanceEntries[i].GetProperty("name").ToJsString() == endName)
                    {
                        end = _performanceEntries[i].GetProperty("startTime").ToNumber();
                        break;
                    }
                }
            }
            var entry = new JsObject(ObjectPrototype) { ClassName = "PerformanceMeasure" };
            entry.DefineValue("name", JsValue.FromString(name));
            entry.DefineValue("entryType", JsValue.FromString("measure"));
            entry.DefineValue("startTime", JsValue.FromNumber(start));
            entry.DefineValue("duration", JsValue.FromNumber(Math.Max(0, end - start)));
            _performanceEntries.Add(entry);
            return JsValue.FromObject(entry);
        });
        perfObj.DefineMethod("clearMarks", (rt, _, args) =>
        {
            var name = args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : null;
            _performanceEntries.RemoveAll(e => e.GetProperty("entryType").ToJsString() == "mark" && (name is null || e.GetProperty("name").ToJsString() == name));
            return JsValue.Undefined;
        });
        perfObj.DefineMethod("clearMeasures", (rt, _, args) =>
        {
            var name = args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : null;
            _performanceEntries.RemoveAll(e => e.GetProperty("entryType").ToJsString() == "measure" && (name is null || e.GetProperty("name").ToJsString() == name));
            return JsValue.Undefined;
        });
        perfObj.DefineMethod("getEntries", (_, _, _) =>
            JsValue.FromArray(new JsArray(_performanceEntries.Select(JsValue.FromObject), ArrayPrototype)));
        perfObj.DefineMethod("getEntriesByName", (rt, _, args) =>
        {
            var name = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var typeFilter = args.Length > 1 && !args[1].IsUndefined ? rt.ToJsString(args[1]) : null;
            var matched = _performanceEntries.Where(e =>
                e.GetProperty("name").ToJsString() == name &&
                (typeFilter is null || e.GetProperty("entryType").ToJsString() == typeFilter)).Select(JsValue.FromObject);
            return JsValue.FromArray(new JsArray(matched, ArrayPrototype));
        });
        perfObj.DefineMethod("getEntriesByType", (rt, _, args) =>
        {
            var typeName = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            var matched = _performanceEntries.Where(e => e.GetProperty("entryType").ToJsString() == typeName).Select(JsValue.FromObject);
            return JsValue.FromArray(new JsArray(matched, ArrayPrototype));
        });
        var timingObj = new JsObject(ObjectPrototype);
        timingObj.DefineValue("navigationStart", JsValue.FromNumber(_timeOriginMs));
        perfObj.DefineValue("timing", JsValue.FromObject(timingObj));
        GlobalObject.DefineValue("performance", JsValue.FromObject(perfObj), enumerable: false);

        // Blob & File
        RegisterBlobAndFile();

        // MessageChannel & MessagePort (used by React 18/19 scheduler)
        RegisterMessageChannel();
    }

    private sealed class JsBlobData(byte[] bytes, string type)
    {
        public byte[] Bytes { get; } = bytes;
        public string Type { get; } = type;
    }

    private void RegisterBlobAndFile()
    {
        var blobProto = new JsObject(ObjectPrototype) { ClassName = "Blob", IsPrototypeObject = true };
        blobProto.DefineAccessor("size", (_, self, _) =>
            JsValue.FromNumber(self.AsObject?.NativeHost is JsBlobData d ? d.Bytes.Length : 0));
        blobProto.DefineAccessor("type", (_, self, _) =>
            JsValue.FromString(self.AsObject?.NativeHost is JsBlobData d ? d.Type : string.Empty));
        blobProto.DefineMethod("text", (rt, self, _args) =>
        {
            var str = self.AsObject?.NativeHost is JsBlobData d ? Encoding.UTF8.GetString(d.Bytes) : string.Empty;
            var p = rt.CreatePromise(out var resolve, out _);
            resolve(JsValue.FromString(str));
            return p;
        });
        blobProto.DefineMethod("arrayBuffer", (rt, self, _args) =>
        {
            var bytes = self.AsObject?.NativeHost is JsBlobData d ? (byte[])d.Bytes.Clone() : [];
            var p = rt.CreatePromise(out var resolve, out _);
            resolve(JsValue.FromObject(new JsArrayBuffer(bytes, rt.ArrayBufferPrototype)));
            return p;
        });
        blobProto.DefineMethod("slice", (rt, self, args) =>
        {
            var src = self.AsObject?.NativeHost is JsBlobData d ? d.Bytes : [];
            var start = args.Length > 0 ? args[0].ToInt32() : 0;
            var end = args.Length > 1 && !args[1].IsUndefined ? args[1].ToInt32() : src.Length;
            if (start < 0) start = Math.Max(0, src.Length + start);
            if (end < 0) end = Math.Max(0, src.Length + end);
            start = Math.Clamp(start, 0, src.Length);
            end = Math.Clamp(end, start, src.Length);
            var sliceType = args.Length > 2 && !args[2].IsUndefined ? rt.ToJsString(args[2]) : string.Empty;
            var sliced = src[start..end];
            return JsValue.FromObject(new JsObject(blobProto) { ClassName = "Blob", NativeHost = new JsBlobData(sliced, sliceType) });
        });

        byte[] CollectBlobBytes(JsRuntime rt, JsValue[] args, int partsIdx)
        {
            if (args.Length <= partsIdx || args[partsIdx].IsNullOrUndefined) return [];
            using var ms = new MemoryStream();
            foreach (var part in rt.GetIterableValues(args[partsIdx]))
            {
                if (part.AsObject?.NativeHost is JsBlobData bd)
                    ms.Write(bd.Bytes);
                else if (part.AsObject is JsArrayBuffer ab)
                    ms.Write(ab.Data);
                else if (part.AsObject is JsTypedArray ta)
                    ms.Write(ta.Buffer.Data, ta.ByteOffset, ta.ByteLength);
                else
                    ms.Write(Encoding.UTF8.GetBytes(rt.ToJsString(part)));
            }
            return ms.ToArray();
        }

        var blobCtor = new JsNativeFunction("Blob", (rt, _, args) =>
        {
            var bytes = CollectBlobBytes(rt, args, 0);
            var type = args.Length > 1 && args[1].AsObject is { } opts ? rt.ToJsString(opts.GetProperty("type", rt)).ToLowerInvariant() : string.Empty;
            if (type == "undefined") type = string.Empty;
            return JsValue.FromObject(new JsObject(blobProto) { ClassName = "Blob", NativeHost = new JsBlobData(bytes, type) });
        }, FunctionPrototype);
        blobCtor.DefineValue("prototype", JsValue.FromObject(blobProto), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("Blob", JsValue.FromNativeFunction(blobCtor), enumerable: false);

        var fileProto = new JsObject(blobProto) { ClassName = "File", IsPrototypeObject = true };
        var fileCtor = new JsNativeFunction("File", (rt, _, args) =>
        {
            var bytes = CollectBlobBytes(rt, args, 0);
            var name = args.Length > 1 ? rt.ToJsString(args[1]) : string.Empty;
            var type = string.Empty;
            var lastModified = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (args.Length > 2 && args[2].AsObject is { } opts)
            {
                var t = opts.GetProperty("type", rt);
                if (!t.IsUndefined) type = rt.ToJsString(t).ToLowerInvariant();
                var lm = opts.GetProperty("lastModified", rt);
                if (!lm.IsUndefined) lastModified = (long)lm.ToNumber();
            }
            var file = new JsObject(fileProto) { ClassName = "File", NativeHost = new JsBlobData(bytes, type) };
            file.DefineValue("name", JsValue.FromString(name));
            file.DefineValue("lastModified", JsValue.FromNumber(lastModified));
            return JsValue.FromObject(file);
        }, FunctionPrototype);
        fileCtor.DefineValue("prototype", JsValue.FromObject(fileProto), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("File", JsValue.FromNativeFunction(fileCtor), enumerable: false);
    }

    private void RegisterMessageChannel()
    {
        var portProto = new JsObject(ObjectPrototype) { ClassName = "MessagePort", IsPrototypeObject = true };
        var mcCtor = new JsNativeFunction("MessageChannel", (rt, _, _) =>
        {
            var port1 = new JsObject(portProto) { ClassName = "MessagePort" };
            var port2 = new JsObject(portProto) { ClassName = "MessagePort" };
            var p1Listeners = new List<JsValue>();
            var p2Listeners = new List<JsValue>();

            void SetupPort(JsObject port, JsObject other, List<JsValue> myListeners, List<JsValue> otherListeners)
            {
                port.DefineValue("onmessage", JsValue.Null);
                port.DefineMethod("start", (_, _, _) => JsValue.Undefined);
                port.DefineMethod("close", (_, _, _) => JsValue.Undefined);
                port.DefineMethod("addEventListener", (r, _, args) =>
                {
                    if (args.Length >= 2 && r.ToJsString(args[0]) == "message" && args[1].IsCallable)
                        myListeners.Add(args[1]);
                    return JsValue.Undefined;
                });
                port.DefineMethod("removeEventListener", (r, _, args) =>
                {
                    if (args.Length >= 2 && r.ToJsString(args[0]) == "message")
                        myListeners.RemoveAll(l => JsValue.StrictEquals(l, args[1]));
                    return JsValue.Undefined;
                });
                port.DefineMethod("postMessage", (r, _, args) =>
                {
                    var data = args.Length > 0 ? args[0] : JsValue.Undefined;
                    var evt = new JsObject(r.ObjectPrototype) { ClassName = "MessageEvent" };
                    evt.DefineValue("type", JsValue.FromString("message"));
                    evt.DefineValue("data", data);
                    r.EnqueueMacrotask(() =>
                    {
                        var handler = other.GetProperty("onmessage", r);
                        if (handler.IsCallable) r.Call(handler, JsValue.FromObject(other), JsValue.FromObject(evt));
                        foreach (var l in otherListeners.ToArray())
                        {
                            if (l.IsCallable) r.Call(l, JsValue.FromObject(other), JsValue.FromObject(evt));
                        }
                    });
                    return JsValue.Undefined;
                });
            }

            SetupPort(port1, port2, p1Listeners, p2Listeners);
            SetupPort(port2, port1, p2Listeners, p1Listeners);

            var ch = new JsObject(ObjectPrototype) { ClassName = "MessageChannel" };
            ch.DefineValue("port1", JsValue.FromObject(port1));
            ch.DefineValue("port2", JsValue.FromObject(port2));
            return JsValue.FromObject(ch);
        }, FunctionPrototype);
        GlobalObject.DefineValue("MessageChannel", JsValue.FromNativeFunction(mcCtor), enumerable: false);
    }

    private void RegisterIntlBuiltins()
    {
        static string CanonicalizeLocale(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "en-US";
            var parts = raw.Trim().Replace('_', '-').Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return "en-US";
            parts[0] = parts[0].ToLowerInvariant();
            for (var i = 1; i < parts.Length; i++)
            {
                if (parts[i].Length == 2) parts[i] = parts[i].ToUpperInvariant();
                else if (parts[i].Length == 4) parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i][1..].ToLowerInvariant();
                else parts[i] = parts[i].ToLowerInvariant();
            }
            return string.Join('-', parts);
        }

        string ResolvePrimaryLocale(JsValue localesVal)
        {
            if (localesVal.IsNullOrUndefined) return "en-US";
            if (localesVal.IsString) return CanonicalizeLocale(localesVal.StringValue!);
            if (localesVal.AsObject is JsArray arr && arr.Items.Count > 0) return CanonicalizeLocale(ToJsString(arr.Items[0]));
            if (localesVal.AsObject is not null)
            {
                var first = GetMemberValue(localesVal, "0");
                if (!first.IsNullOrUndefined) return CanonicalizeLocale(ToJsString(first));
            }
            return "en-US";
        }

        JsArray CanonicalLocalesArray(JsValue localesVal)
        {
            var res = new JsArray(ArrayPrototype);
            if (localesVal.IsNullOrUndefined) return res;
            if (localesVal.IsString)
            {
                res.Items.Add(JsValue.FromString(CanonicalizeLocale(localesVal.StringValue!)));
                return res;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in GetIterableValues(localesVal))
            {
                var loc = CanonicalizeLocale(ToJsString(item));
                if (seen.Add(loc)) res.Items.Add(JsValue.FromString(loc));
            }
            return res;
        }

        JsObject MakePart(string type, string value)
        {
            var p = new JsObject(ObjectPrototype);
            p.DefineValue("type", JsValue.FromString(type));
            p.DefineValue("value", JsValue.FromString(value));
            return p;
        }

        string GetOptString(JsValue opts, string key, string fallback)
        {
            if (opts.AsObject is null) return fallback;
            var v = opts.AsObject.GetProperty(key, this);
            return v.IsNullOrUndefined ? fallback : ToJsString(v);
        }

        int? GetOptInt(JsValue opts, string key)
        {
            if (opts.AsObject is null) return null;
            var v = opts.AsObject.GetProperty(key, this);
            return v.IsNullOrUndefined ? null : (int)Math.Clamp(v.ToNumber(), 0, 20);
        }

        bool GetOptBool(JsValue opts, string key, bool fallback)
        {
            if (opts.AsObject is null) return fallback;
            var v = opts.AsObject.GetProperty(key, this);
            return v.IsNullOrUndefined ? fallback : v.ToBoolean();
        }

        JsNativeFunction MakeIntlCtor(string name, Func<JsRuntime, JsValue[], JsObject> factory)
        {
            var proto = new JsObject(ObjectPrototype);
            proto.DefineValue("constructor", JsValue.Undefined);
            var ctor = new JsNativeFunction(name, (rt, _, args) => JsValue.FromObject(factory(rt, args)), FunctionPrototype);
            proto.DefineValue("constructor", JsValue.FromNativeFunction(ctor), writable: true, enumerable: false, configurable: true);
            ctor.DefineValue("prototype", JsValue.FromObject(proto), writable: false, enumerable: false, configurable: false);
            ctor.DefineMethod("supportedLocalesOf", (_, _, args) =>
                JsValue.FromArray(args.Length > 0 ? CanonicalLocalesArray(args[0]) : new JsArray(ArrayPrototype)));
            return ctor;
        }

        var intl = new JsObject(ObjectPrototype) { ClassName = "Intl" };

        intl.DefineMethod("getCanonicalLocales", (_, _, args) =>
            JsValue.FromArray(args.Length > 0 ? CanonicalLocalesArray(args[0]) : new JsArray(ArrayPrototype)));

        intl.DefineMethod("supportedValuesOf", (rt, _, args) =>
        {
            var key = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
            string[] values = key switch
            {
                "calendar" => ["gregory"],
                "currency" => ["USD", "EUR", "GBP"],
                "timeZone" => ["UTC"],
                "numberingSystem" => ["latn"],
                "unit" => ["second", "minute", "hour", "day", "week", "month", "year"],
                _ => [],
            };
            var arr = new JsArray(rt.ArrayPrototype);
            foreach (var v in values) arr.Items.Add(JsValue.FromString(v));
            return JsValue.FromArray(arr);
        });

        // 1. Intl.NumberFormat
        var nfCtor = MakeIntlCtor("NumberFormat", (rt, args) =>
        {
            var locale = args.Length > 0 ? ResolvePrimaryLocale(args[0]) : "en-US";
            var opts = args.Length > 1 ? args[1] : JsValue.Undefined;
            var style = GetOptString(opts, "style", "decimal");
            var currency = GetOptString(opts, "currency", "USD");
            var useGrouping = GetOptBool(opts, "useGrouping", true);
            var minFrac = GetOptInt(opts, "minimumFractionDigits");
            var maxFrac = GetOptInt(opts, "maximumFractionDigits");

            string FormatNum(double n)
            {
                if (double.IsNaN(n)) return "NaN";
                if (double.IsPositiveInfinity(n)) return "∞";
                if (double.IsNegativeInfinity(n)) return "-∞";
                var scaled = style == "percent" ? n * 100.0 : n;
                var minF = minFrac ?? (style == "currency" ? 2 : 0);
                var maxF = maxFrac ?? Math.Max(minF, style == "percent" ? 0 : 3);
                var fmt = useGrouping
                    ? $"#,##0.{new string('0', minF)}{new string('#', Math.Max(0, maxF - minF))}"
                    : $"0.{new string('0', minF)}{new string('#', Math.Max(0, maxF - minF))}";
                if (minF == 0 && maxF == 0) fmt = useGrouping ? "#,##0" : "0";
                var numStr = scaled.ToString(fmt, CultureInfo.InvariantCulture);
                if (style == "percent") return numStr + "%";
                if (style == "currency")
                {
                    var sym = currency.ToUpperInvariant() switch
                    {
                        "USD" => "$",
                        "EUR" => "€",
                        "GBP" => "£",
                        _ => currency + " ",
                    };
                    return scaled < 0 ? "-" + sym + Math.Abs(scaled).ToString(fmt, CultureInfo.InvariantCulture) : sym + numStr;
                }
                return numStr;
            }

            var obj = new JsObject(ObjectPrototype);
            obj.DefineMethod("format", (_, _, a) => JsValue.FromString(FormatNum(a.Length > 0 ? a[0].ToNumber() : double.NaN)));
            obj.DefineMethod("formatToParts", (r, _, a) =>
            {
                var n = a.Length > 0 ? a[0].ToNumber() : double.NaN;
                var arr = new JsArray(r.ArrayPrototype);
                if (style == "currency")
                {
                    var sym = currency.ToUpperInvariant() switch { "USD" => "$", "EUR" => "€", "GBP" => "£", _ => currency };
                    arr.Items.Add(JsValue.FromObject(MakePart("currency", sym)));
                }
                arr.Items.Add(JsValue.FromObject(MakePart("integer", FormatNum(n))));
                if (style == "percent") arr.Items.Add(JsValue.FromObject(MakePart("percentSign", "%")));
                return JsValue.FromArray(arr);
            });
            obj.DefineMethod("resolvedOptions", (_, _, _) =>
            {
                var res = new JsObject(ObjectPrototype);
                res.DefineValue("locale", JsValue.FromString(locale));
                res.DefineValue("numberingSystem", JsValue.FromString("latn"));
                res.DefineValue("style", JsValue.FromString(style));
                if (style == "currency") res.DefineValue("currency", JsValue.FromString(currency));
                res.DefineValue("useGrouping", JsValue.FromBoolean(useGrouping));
                if (minFrac.HasValue) res.DefineValue("minimumFractionDigits", JsValue.FromNumber(minFrac.Value));
                if (maxFrac.HasValue) res.DefineValue("maximumFractionDigits", JsValue.FromNumber(maxFrac.Value));
                return JsValue.FromObject(res);
            });
            return obj;
        });
        intl.DefineValue("NumberFormat", JsValue.FromNativeFunction(nfCtor));

        // 2. Intl.DateTimeFormat
        var dtfCtor = MakeIntlCtor("DateTimeFormat", (rt, args) =>
        {
            var locale = args.Length > 0 ? ResolvePrimaryLocale(args[0]) : "en-US";
            var opts = args.Length > 1 ? args[1] : JsValue.Undefined;
            var timeZone = GetOptString(opts, "timeZone", "UTC");

            DateTimeOffset ToDto(JsValue[] a)
            {
                if (a.Length == 0 || a[0].IsUndefined) return DateTimeOffset.UtcNow;
                if (a[0].AsObject?.NativeHost is DateTimeOffset dto) return dto.ToUniversalTime();
                var ms = a[0].ToNumber();
                if (double.IsNaN(ms) || double.IsInfinity(ms)) return DateTimeOffset.UnixEpoch;
                return DateTimeOffset.FromUnixTimeMilliseconds((long)ms);
            }

            var obj = new JsObject(ObjectPrototype);
            obj.DefineMethod("format", (_, _, a) =>
            {
                var dto = ToDto(a);
                return JsValue.FromString(dto.ToString("M/d/yyyy", CultureInfo.InvariantCulture));
            });
            obj.DefineMethod("formatToParts", (r, _, a) =>
            {
                var dto = ToDto(a);
                var arr = new JsArray(r.ArrayPrototype);
                arr.Items.Add(JsValue.FromObject(MakePart("month", dto.Month.ToString(CultureInfo.InvariantCulture))));
                arr.Items.Add(JsValue.FromObject(MakePart("literal", "/")));
                arr.Items.Add(JsValue.FromObject(MakePart("day", dto.Day.ToString(CultureInfo.InvariantCulture))));
                arr.Items.Add(JsValue.FromObject(MakePart("literal", "/")));
                arr.Items.Add(JsValue.FromObject(MakePart("year", dto.Year.ToString(CultureInfo.InvariantCulture))));
                return JsValue.FromArray(arr);
            });
            obj.DefineMethod("resolvedOptions", (_, _, _) =>
            {
                var res = new JsObject(ObjectPrototype);
                res.DefineValue("locale", JsValue.FromString(locale));
                res.DefineValue("calendar", JsValue.FromString("gregory"));
                res.DefineValue("numberingSystem", JsValue.FromString("latn"));
                res.DefineValue("timeZone", JsValue.FromString(timeZone));
                return JsValue.FromObject(res);
            });
            return obj;
        });
        intl.DefineValue("DateTimeFormat", JsValue.FromNativeFunction(dtfCtor));

        // 3. Intl.PluralRules
        var prCtor = MakeIntlCtor("PluralRules", (rt, args) =>
        {
            var locale = args.Length > 0 ? ResolvePrimaryLocale(args[0]) : "en-US";
            var opts = args.Length > 1 ? args[1] : JsValue.Undefined;
            var type = GetOptString(opts, "type", "cardinal");
            var obj = new JsObject(ObjectPrototype);
            obj.DefineMethod("select", (_, _, a) =>
            {
                var n = a.Length > 0 ? a[0].ToNumber() : double.NaN;
                return JsValue.FromString(Math.Abs(n) == 1.0 ? "one" : "other");
            });
            obj.DefineMethod("resolvedOptions", (_, _, _) =>
            {
                var res = new JsObject(ObjectPrototype);
                res.DefineValue("locale", JsValue.FromString(locale));
                res.DefineValue("type", JsValue.FromString(type));
                return JsValue.FromObject(res);
            });
            return obj;
        });
        intl.DefineValue("PluralRules", JsValue.FromNativeFunction(prCtor));

        // 4. Intl.RelativeTimeFormat
        var rtfCtor = MakeIntlCtor("RelativeTimeFormat", (rt, args) =>
        {
            var locale = args.Length > 0 ? ResolvePrimaryLocale(args[0]) : "en-US";
            var opts = args.Length > 1 ? args[1] : JsValue.Undefined;
            var style = GetOptString(opts, "style", "long");
            var numeric = GetOptString(opts, "numeric", "always");
            var obj = new JsObject(ObjectPrototype);
            obj.DefineMethod("format", (r, _, a) =>
            {
                var val = a.Length > 0 ? a[0].ToNumber() : 0;
                var unit = a.Length > 1 ? r.ToJsString(a[1]) : "second";
                var absVal = Math.Abs(val);
                var unitLabel = absVal == 1 ? unit.TrimEnd('s') : (unit.EndsWith('s') ? unit : unit + "s");
                var numStr = absVal.ToString(CultureInfo.InvariantCulture);
                return JsValue.FromString(val < 0 ? $"{numStr} {unitLabel} ago" : $"in {numStr} {unitLabel}");
            });
            obj.DefineMethod("formatToParts", (r, _, a) =>
            {
                var val = a.Length > 0 ? a[0].ToNumber() : 0;
                var unit = a.Length > 1 ? r.ToJsString(a[1]) : "second";
                var absVal = Math.Abs(val);
                var unitLabel = absVal == 1 ? unit.TrimEnd('s') : (unit.EndsWith('s') ? unit : unit + "s");
                var arr = new JsArray(r.ArrayPrototype);
                if (val >= 0) arr.Items.Add(JsValue.FromObject(MakePart("literal", "in ")));
                arr.Items.Add(JsValue.FromObject(MakePart("integer", absVal.ToString(CultureInfo.InvariantCulture))));
                arr.Items.Add(JsValue.FromObject(MakePart("literal", val < 0 ? $" {unitLabel} ago" : $" {unitLabel}")));
                return JsValue.FromArray(arr);
            });
            obj.DefineMethod("resolvedOptions", (_, _, _) =>
            {
                var res = new JsObject(ObjectPrototype);
                res.DefineValue("locale", JsValue.FromString(locale));
                res.DefineValue("style", JsValue.FromString(style));
                res.DefineValue("numeric", JsValue.FromString(numeric));
                res.DefineValue("numberingSystem", JsValue.FromString("latn"));
                return JsValue.FromObject(res);
            });
            return obj;
        });
        intl.DefineValue("RelativeTimeFormat", JsValue.FromNativeFunction(rtfCtor));

        // 5. Intl.Collator
        var colCtor = MakeIntlCtor("Collator", (rt, args) =>
        {
            var locale = args.Length > 0 ? ResolvePrimaryLocale(args[0]) : "en-US";
            var opts = args.Length > 1 ? args[1] : JsValue.Undefined;
            var sensitivity = GetOptString(opts, "sensitivity", "variant");
            var comparer = sensitivity is "base" or "accent" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var obj = new JsObject(ObjectPrototype);
            obj.DefineMethod("compare", (r, _, a) =>
            {
                var s1 = a.Length > 0 ? r.ToJsString(a[0]) : string.Empty;
                var s2 = a.Length > 1 ? r.ToJsString(a[1]) : string.Empty;
                var cmp = comparer.Compare(s1, s2);
                return JsValue.FromNumber(cmp < 0 ? -1 : cmp > 0 ? 1 : 0);
            });
            obj.DefineMethod("resolvedOptions", (_, _, _) =>
            {
                var res = new JsObject(ObjectPrototype);
                res.DefineValue("locale", JsValue.FromString(locale));
                res.DefineValue("sensitivity", JsValue.FromString(sensitivity));
                return JsValue.FromObject(res);
            });
            return obj;
        });
        intl.DefineValue("Collator", JsValue.FromNativeFunction(colCtor));

        // 6. Intl.ListFormat
        var lfCtor = MakeIntlCtor("ListFormat", (rt, args) =>
        {
            var locale = args.Length > 0 ? ResolvePrimaryLocale(args[0]) : "en-US";
            var opts = args.Length > 1 ? args[1] : JsValue.Undefined;
            var type = GetOptString(opts, "type", "conjunction");
            var style = GetOptString(opts, "style", "long");
            var conj = type == "disjunction" ? "or" : "and";
            var obj = new JsObject(ObjectPrototype);
            obj.DefineMethod("format", (r, _, a) =>
            {
                if (a.Length == 0 || a[0].IsNullOrUndefined) return JsValue.EmptyString;
                var items = r.GetIterableValues(a[0]).Select(r.ToJsString).ToList();
                return JsValue.FromString(items.Count switch
                {
                    0 => string.Empty,
                    1 => items[0],
                    2 => $"{items[0]} {conj} {items[1]}",
                    _ => $"{string.Join(", ", items[..^1])}, {conj} {items[^1]}",
                });
            });
            obj.DefineMethod("formatToParts", (r, _, a) =>
            {
                var arr = new JsArray(r.ArrayPrototype);
                if (a.Length == 0 || a[0].IsNullOrUndefined) return JsValue.FromArray(arr);
                var items = r.GetIterableValues(a[0]).Select(r.ToJsString).ToList();
                for (var i = 0; i < items.Count; i++)
                {
                    arr.Items.Add(JsValue.FromObject(MakePart("element", items[i])));
                    if (i < items.Count - 1)
                    {
                        var sep = items.Count == 2 ? $" {conj} " : (i == items.Count - 2 ? $", {conj} " : ", ");
                        arr.Items.Add(JsValue.FromObject(MakePart("literal", sep)));
                    }
                }
                return JsValue.FromArray(arr);
            });
            obj.DefineMethod("resolvedOptions", (_, _, _) =>
            {
                var res = new JsObject(ObjectPrototype);
                res.DefineValue("locale", JsValue.FromString(locale));
                res.DefineValue("type", JsValue.FromString(type));
                res.DefineValue("style", JsValue.FromString(style));
                return JsValue.FromObject(res);
            });
            return obj;
        });
        intl.DefineValue("ListFormat", JsValue.FromNativeFunction(lfCtor));

        // 7. Intl.DisplayNames
        var dnCtor = MakeIntlCtor("DisplayNames", (rt, args) =>
        {
            var locale = args.Length > 0 ? ResolvePrimaryLocale(args[0]) : "en-US";
            var opts = args.Length > 1 ? args[1] : JsValue.Undefined;
            var type = GetOptString(opts, "type", "language");
            var style = GetOptString(opts, "style", "long");
            var obj = new JsObject(ObjectPrototype);
            obj.DefineMethod("of", (r, _, a) => a.Length > 0 ? JsValue.FromString(r.ToJsString(a[0])) : JsValue.Undefined);
            obj.DefineMethod("resolvedOptions", (_, _, _) =>
            {
                var res = new JsObject(ObjectPrototype);
                res.DefineValue("locale", JsValue.FromString(locale));
                res.DefineValue("type", JsValue.FromString(type));
                res.DefineValue("style", JsValue.FromString(style));
                return JsValue.FromObject(res);
            });
            return obj;
        });
        intl.DefineValue("DisplayNames", JsValue.FromNativeFunction(dnCtor));

        // 8. Intl.Segmenter
        var segCtor = MakeIntlCtor("Segmenter", (rt, args) =>
        {
            var locale = args.Length > 0 ? ResolvePrimaryLocale(args[0]) : "en-US";
            var opts = args.Length > 1 ? args[1] : JsValue.Undefined;
            var granularity = GetOptString(opts, "granularity", "grapheme");
            var obj = new JsObject(ObjectPrototype);
            obj.DefineMethod("segment", (r, _, a) =>
            {
                var input = a.Length > 0 ? r.ToJsString(a[0]) : string.Empty;
                var segList = new List<JsValue>();
                if (granularity == "word")
                {
                    var i = 0;
                    while (i < input.Length)
                    {
                        var start = i;
                        var isWord = char.IsLetterOrDigit(input[i]) || input[i] == '_';
                        while (i < input.Length && (char.IsLetterOrDigit(input[i]) || input[i] == '_') == isWord) i++;
                        var entry = new JsObject(ObjectPrototype);
                        entry.DefineValue("segment", JsValue.FromString(input[start..i]));
                        entry.DefineValue("index", JsValue.FromNumber(start));
                        entry.DefineValue("input", JsValue.FromString(input));
                        entry.DefineValue("isWordLike", JsValue.FromBoolean(isWord));
                        segList.Add(JsValue.FromObject(entry));
                    }
                }
                else
                {
                    for (var i = 0; i < input.Length; i++)
                    {
                        var entry = new JsObject(ObjectPrototype);
                        entry.DefineValue("segment", JsValue.FromString(input[i].ToString()));
                        entry.DefineValue("index", JsValue.FromNumber(i));
                        entry.DefineValue("input", JsValue.FromString(input));
                        segList.Add(JsValue.FromObject(entry));
                    }
                }

                var segsObj = new JsObject(ObjectPrototype);
                segsObj.DefineMethod(SymbolIterator.PropertyKey, (ir, _, _) =>
                {
                    var cursor = 0;
                    var iter = new JsObject(ir.ObjectPrototype);
                    iter.DefineMethod("next", (nr, _, _) =>
                    {
                        var step = new JsObject(nr.ObjectPrototype);
                        if (cursor < segList.Count)
                        {
                            step.DefineValue("value", segList[cursor++]);
                            step.DefineValue("done", JsValue.False);
                        }
                        else
                        {
                            step.DefineValue("value", JsValue.Undefined);
                            step.DefineValue("done", JsValue.True);
                        }
                        return JsValue.FromObject(step);
                    });
                    iter.DefineMethod(ir.SymbolIterator.PropertyKey, (_, self, _) => self);
                    return JsValue.FromObject(iter);
                });
                return JsValue.FromObject(segsObj);
            });
            obj.DefineMethod("resolvedOptions", (_, _, _) =>
            {
                var res = new JsObject(ObjectPrototype);
                res.DefineValue("locale", JsValue.FromString(locale));
                res.DefineValue("granularity", JsValue.FromString(granularity));
                return JsValue.FromObject(res);
            });
            return obj;
        });
        intl.DefineValue("Segmenter", JsValue.FromNativeFunction(segCtor));

        GlobalObject.DefineValue("Intl", JsValue.FromObject(intl), enumerable: false);
    }

    private static JsValue ParseIntBuiltin(JsRuntime rt, JsValue _, JsValue[] args)
    {
        if (args.Length == 0) return JsValue.NaN;
        var s = rt.ToJsString(args[0]).TrimStart();
        if (s.Length == 0) return JsValue.NaN;

        var sign = 1;
        var idx = 0;
        if (s[0] == '-') { sign = -1; idx = 1; }
        else if (s[0] == '+') { idx = 1; }

        var radix = args.Length > 1 && !args[1].IsUndefined ? args[1].ToInt32() : 0;
        if (radix == 0)
        {
            if (idx + 1 < s.Length && s[idx] == '0' && (s[idx + 1] == 'x' || s[idx + 1] == 'X'))
            {
                radix = 16;
                idx += 2;
            }
            else
            {
                radix = 10;
            }
        }
        else if (radix == 16 && idx + 1 < s.Length && s[idx] == '0' && (s[idx + 1] == 'x' || s[idx + 1] == 'X'))
        {
            idx += 2;
        }

        if (radix < 2 || radix > 36) return JsValue.NaN;

        double acc = 0;
        var anyDigit = false;
        while (idx < s.Length)
        {
            var ch = s[idx++];
            int digit;
            if (ch >= '0' && ch <= '9') digit = ch - '0';
            else if (ch >= 'a' && ch <= 'z') digit = ch - 'a' + 10;
            else if (ch >= 'A' && ch <= 'Z') digit = ch - 'A' + 10;
            else break;

            if (digit >= radix) break;
            acc = acc * radix + digit;
            anyDigit = true;
        }

        return anyDigit ? JsValue.FromNumber(sign * acc) : JsValue.NaN;
    }

    private static JsValue ParseFloatBuiltin(JsRuntime rt, JsValue _, JsValue[] args)
    {
        if (args.Length == 0) return JsValue.NaN;
        var s = rt.ToJsString(args[0]).TrimStart();
        if (s.Length == 0) return JsValue.NaN;
        if (s.StartsWith("Infinity", StringComparison.Ordinal)) return JsValue.FromNumber(double.PositiveInfinity);
        if (s.StartsWith("+Infinity", StringComparison.Ordinal)) return JsValue.FromNumber(double.PositiveInfinity);
        if (s.StartsWith("-Infinity", StringComparison.Ordinal)) return JsValue.FromNumber(double.NegativeInfinity);

        // Scan longest valid float prefix
        var end = 0;
        if (end < s.Length && (s[end] == '+' || s[end] == '-')) end++;
        var hasDigits = false;
        while (end < s.Length && char.IsAsciiDigit(s[end])) { end++; hasDigits = true; }
        if (end < s.Length && s[end] == '.')
        {
            end++;
            while (end < s.Length && char.IsAsciiDigit(s[end])) { end++; hasDigits = true; }
        }

        if (hasDigits && end < s.Length && (s[end] == 'e' || s[end] == 'E'))
        {
            var expStart = end++;
            if (end < s.Length && (s[end] == '+' || s[end] == '-')) end++;
            var hasExpDigits = false;
            while (end < s.Length && char.IsAsciiDigit(s[end])) { end++; hasExpDigits = true; }
            if (!hasExpDigits) end = expStart;
        }

        if (!hasDigits) return JsValue.NaN;
        return double.TryParse(s.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out var val)
            ? JsValue.FromNumber(val)
            : JsValue.NaN;
    }

    private static double ArgNum(JsValue[] args, int index) =>
        index < args.Length ? args[index].ToNumber() : double.NaN;

    private static int ClampIndex(int index, int length)
    {
        if (index < 0) return Math.Max(0, length + index);
        return Math.Min(index, length);
    }
}
