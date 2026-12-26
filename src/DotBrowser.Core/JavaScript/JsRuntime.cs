using System.Buffers;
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
    public JsEnvironment? Parent { get; }
    public bool IsFunctionScope { get; }
    public JsObject? GlobalObject { get; }
    public JsValue? ThisBinding { get; set; }
    public JsValue? SuperClass { get; set; }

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
        }
    }

    public void DefineLet(string name, JsValue value, bool isConst = false)
    {
        _bindings[name] = new JsBinding(value, isConst);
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

internal sealed class JsMapStorage
{
    public List<(JsValue Key, JsValue Value)> Entries { get; } = [];

    public int FindIndex(JsValue key)
    {
        for (var i = 0; i < Entries.Count; i++)
        {
            if (JsValue.SameValueZero(Entries[i].Key, key))
            {
                return i;
            }
        }

        return -1;
    }
}

internal sealed class JsSetStorage
{
    public List<JsValue> Items { get; } = [];

    public int FindIndex(JsValue item)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (JsValue.SameValueZero(Items[i], item))
            {
                return i;
            }
        }

        return -1;
    }
}

internal sealed class JsRegExpHost
{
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
        Global = flags.Contains('g');
        IgnoreCase = flags.Contains('i');
        Multiline = flags.Contains('m');
        DotAll = flags.Contains('s');
        Sticky = flags.Contains('y');

        var options = RegexOptions.ECMAScript;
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

        Regex = new Regex(pattern, options, TimeSpan.FromMilliseconds(250));
    }
}

public sealed class JsRuntime
{
    private const int MaxCallDepth = 512;
    private const int MaxTimers = 1024;
    private const int MaxScriptCacheEntries = 256;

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

    private int _callDepth;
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
    private readonly Dictionary<string, JsBytecodeChunk> _scriptCache = new(StringComparer.Ordinal);
    private readonly BytecodeVm _vm;

    public JsRuntime(JsHostCallbacks? host = null, int maxSteps = 500_000)
    {
        Host = host ?? new JsHostCallbacks();
        MaxSteps = maxSteps;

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

        StepCount = 0;
        if (UseBytecodeVm)
        {
            if (!_scriptCache.TryGetValue(code, out var chunk))
            {
                var vmParser = new JsParser(code);
                var vmProgram = vmParser.ParseProgram();
                chunk = BytecodeCompiler.CompileScript(vmProgram);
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

    public void DrainMicrotasks()
    {
        var guard = 0;
        while (_microtasks.Count > 0 && guard < 10_000)
        {
            guard++;
            var task = _microtasks.Dequeue();
            task();
        }
    }

    public void DrainMicrotasksAndTimers() => DrainMicrotasksAndTimers(256);

    public void DrainMicrotasksAndTimers(int maxTurns)
    {
        DrainMicrotasks();

        var ticks = 0;
        while (ticks < maxTurns)
        {
            if (!StepNextTimer(allowIntervals: true))
            {
                break;
            }

            ticks++;
        }

        _timers.RemoveAll(t => t.Cancelled);
    }

    private bool StepNextTimer(bool allowIntervals)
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

                    throw CreateJsException("TypeError", $"Cannot read properties of {(target.IsNull ? "null" : "undefined")}");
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

            var guard = 0;
            while (ps.Status == JsPromiseState.StatusKind.Pending && guard < 256)
            {
                TickStep();
                DrainMicrotasks();
                if (ps.Status != JsPromiseState.StatusKind.Pending)
                {
                    break;
                }

                if (!StepNextTimer(allowIntervals: true))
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

                return JsValue.FromBoolean(right.AsObject.HasProperty(propKey));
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
        while (proto is not null)
        {
            if (ReferenceEquals(proto, targetProto))
            {
                return true;
            }

            proto = proto.Prototype;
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

                throw CreateJsException("TypeError", $"Cannot read properties of {(receiver.IsNull ? "null" : "undefined")}");
            }

            var propKey = mem.Computed
                ? ToPropertyKey(EvalExpr(mem.Property, env))
                : ((JsLiteralExpr)mem.Property).Value.ToJsString();
            var callee = GetMemberValue(receiver, propKey);
            if (callee.IsNullOrUndefined && call.Optional)
            {
                return JsValue.Undefined;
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
            return obj.GetProperty(key, this, target);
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
            foreach (var ch in s)
            {
                chars.Add(JsValue.FromString(ch.ToString()));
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
            return [.. set.Items];
        }

        if (value.AsObject?.NativeHost is JsMapStorage map)
        {
            var list = new List<JsValue>(map.Entries.Count);
            foreach (var (k, v) in map.Entries)
            {
                list.Add(JsValue.FromArray(new JsArray([k, v], ArrayPrototype)));
            }

            return list;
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

    public JsValue CreateError(string name, string message)
    {
        var err = new JsObject(ErrorPrototype) { ClassName = name };
        err.DefineValue("name", JsValue.FromString(name));
        err.DefineValue("message", JsValue.FromString(message));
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
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ConvertJsonElement(doc.RootElement);
        }
        catch (JsonException ex)
        {
            throw CreateJsException("SyntaxError", $"JSON.parse: {ex.Message}");
        }
    }

    private JsValue ConvertJsonElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Undefined => JsValue.Undefined,
        JsonValueKind.Null => JsValue.Null,
        JsonValueKind.True => JsValue.True,
        JsonValueKind.False => JsValue.False,
        JsonValueKind.Number => JsValue.FromNumber(el.GetDouble()),
        JsonValueKind.String => JsValue.FromString(el.GetString()),
        JsonValueKind.Array => ConvertJsonArray(el),
        JsonValueKind.Object => ConvertJsonObject(el),
        _ => JsValue.Undefined,
    };

    private JsValue ConvertJsonArray(JsonElement el)
    {
        var arr = new JsArray(ArrayPrototype);
        foreach (var item in el.EnumerateArray())
        {
            arr.Items.Add(ConvertJsonElement(item));
        }

        return JsValue.FromArray(arr);
    }

    private JsValue ConvertJsonObject(JsonElement el)
    {
        var obj = new JsObject(ObjectPrototype);
        foreach (var prop in el.EnumerateObject())
        {
            obj.DefineValue(prop.Name, ConvertJsonElement(prop.Value));
        }

        return JsValue.FromObject(obj);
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
        WriteJsonValue(writer, string.Empty, value, replacer, visited);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private void WriteJsonValue(Utf8JsonWriter writer, string key, JsValue value, JsValue? replacer, HashSet<JsObject> visited)
    {
        if (value.AsObject is { } toJsonTarget)
        {
            var toJson = toJsonTarget.GetProperty("toJSON", this);
            if (toJson.IsCallable)
            {
                value = Call(toJson, value, JsValue.FromString(key));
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

                writer.WriteStartArray();
                for (var i = 0; i < arr.Items.Count; i++)
                {
                    WriteJsonValue(writer, i.ToString(CultureInfo.InvariantCulture), arr.Items[i], replacer, visited);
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
                    WriteJsonValue(writer, propKey, propVal, replacer, visited);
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

        var obj = new JsObject(RegExpPrototype)
        {
            ClassName = "RegExp",
            NativeHost = host,
        };
        obj.DefineValue("source", JsValue.FromString(pattern), writable: false);
        obj.DefineValue("flags", JsValue.FromString(flags), writable: false);
        obj.DefineValue("global", JsValue.FromBoolean(host.Global), writable: false);
        obj.DefineValue("ignoreCase", JsValue.FromBoolean(host.IgnoreCase), writable: false);
        obj.DefineValue("multiline", JsValue.FromBoolean(host.Multiline), writable: false);
        obj.DefineAccessor(
            "lastIndex",
            (_, self, _) => self.AsObject?.NativeHost is JsRegExpHost h ? JsValue.FromNumber(h.LastIndex) : JsValue.Zero,
            (_, self, args) =>
            {
                if (self.AsObject?.NativeHost is JsRegExpHost h)
                {
                    h.LastIndex = args.Length > 0 ? Math.Max(0, args[0].ToInt32()) : 0;
                }

                return JsValue.Undefined;
            });
        return JsValue.FromObject(obj);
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
        RegisterErrorBuiltins();
        RegisterPromiseBuiltin();
        RegisterConsoleAndTimers();
        RegisterUrlBuiltins();
        RegisterGlobalFunctions();
    }

    private void RegisterObjectBuiltins()
    {
        ObjectPrototype.DefineMethod("hasOwnProperty", (_, self, args) =>
        {
            if (self.AsObject is null || args.Length == 0)
            {
                return JsValue.False;
            }

            return JsValue.FromBoolean(self.AsObject.HasOwnProperty(ToJsString(args[0])));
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

        var objCtor = new JsNativeFunction("Object", (_, _, args) =>
        {
            if (args.Length > 0 && args[0].AsObject is not null)
            {
                return args[0];
            }

            return JsValue.FromObject(new JsObject(ObjectPrototype));
        }, FunctionPrototype);

        objCtor.DefineValue("prototype", JsValue.FromObject(ObjectPrototype), writable: false, enumerable: false, configurable: false);
        ObjectPrototype.DefineValue("constructor", JsValue.FromNativeFunction(objCtor), writable: true, enumerable: false, configurable: true);

        objCtor.DefineMethod("keys", (_, _, args) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (args.Length > 0 && args[0].AsObject is { } o)
            {
                foreach (var k in o.OwnEnumerableKeys())
                {
                    arr.Items.Add(JsValue.FromString(k));
                }
            }

            return JsValue.FromArray(arr);
        });

        objCtor.DefineMethod("values", (rt, _, args) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (args.Length > 0 && args[0].AsObject is { } o)
            {
                foreach (var k in o.OwnEnumerableKeys())
                {
                    arr.Items.Add(o.GetProperty(k, rt));
                }
            }

            return JsValue.FromArray(arr);
        });

        objCtor.DefineMethod("entries", (rt, _, args) =>
        {
            var arr = new JsArray(ArrayPrototype);
            if (args.Length > 0 && args[0].AsObject is { } o)
            {
                foreach (var k in o.OwnEnumerableKeys())
                {
                    arr.Items.Add(JsValue.FromArray(new JsArray([JsValue.FromString(k), o.GetProperty(k, rt)], ArrayPrototype)));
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
                    foreach (var k in src.OwnEnumerableKeys())
                    {
                        target.SetProperty(k, src.GetProperty(k, rt), rt);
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
                foreach (var k in props.OwnEnumerableKeys())
                {
                    var descObj = props.GetProperty(k, rt).AsObject;
                    if (descObj is not null)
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
                ApplyPropertyDescriptor(target, rt.ToJsString(args[1]), descObj, rt);
                return args[0];
            }

            throw rt.CreateJsException("TypeError", "Object.defineProperty called on non-object");
        });

        objCtor.DefineMethod("getOwnPropertyDescriptor", (rt, _, args) =>
        {
            if (args.Length >= 2 && args[0].AsObject is { } target && target.TryGetOwnDescriptor(rt.ToPropertyKey(args[1]), out var desc) && desc is not null)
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
                return JsValue.FromObject(res);
            }

            return JsValue.Undefined;
        });

        objCtor.DefineMethod("getPrototypeOf", (_, _, args) =>
            args.Length > 0 && args[0].AsObject is { } o ? JsValue.FromObject(o.Prototype) : JsValue.Null);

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
            args.Length >= 2 && args[0].AsObject is { } o ? JsValue.FromBoolean(o.HasOwnProperty(rt.ToJsString(args[1]))) : JsValue.False);

        objCtor.DefineMethod("freeze", (_, _, args) => args.Length > 0 ? args[0] : JsValue.Undefined);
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
        var desc = new JsPropertyDescriptor
        {
            Enumerable = descObj.HasOwnProperty("enumerable") && descObj.GetProperty("enumerable", rt).ToBoolean(),
            Configurable = descObj.HasOwnProperty("configurable") && descObj.GetProperty("configurable", rt).ToBoolean(),
        };

        if (descObj.HasOwnProperty("get") || descObj.HasOwnProperty("set"))
        {
            if (descObj.HasOwnProperty("get"))
            {
                desc.Getter = descObj.GetProperty("get", rt);
            }

            if (descObj.HasOwnProperty("set"))
            {
                desc.Setter = descObj.GetProperty("set", rt);
            }
        }
        else
        {
            desc.Value = descObj.HasOwnProperty("value") ? descObj.GetProperty("value", rt) : JsValue.Undefined;
            desc.Writable = descObj.HasOwnProperty("writable") && descObj.GetProperty("writable", rt).ToBoolean();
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
            var items = rt.GetIterableValues(self);
            var len = items.Count;
            var start = args.Length > 0 && !args[0].IsUndefined ? ClampIndex(args[0].ToInt32(), len) : 0;
            var end = args.Length > 1 && !args[1].IsUndefined ? ClampIndex(args[1].ToInt32(), len) : len;
            var res = new JsArray(ArrayPrototype);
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
            var items = rt.GetIterableValues(self);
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
            var items = rt.GetIterableValues(self);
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
            var items = rt.GetIterableValues(self);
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
            var items = rt.GetIterableValues(self);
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
            var items = rt.GetIterableValues(self);
            var idx = args.Length > 0 ? args[0].ToInt32() : 0;
            if (idx < 0) idx += items.Count;
            return idx >= 0 && idx < items.Count ? items[idx] : JsValue.Undefined;
        });

        ArrayPrototype.DefineMethod("forEach", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.Undefined;
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var items = rt.GetIterableValues(self);
            for (var i = 0; i < items.Count; i++)
            {
                rt.Call(fn, thisArg, items[i], JsValue.FromNumber(i), self);
            }

            return JsValue.Undefined;
        });

        ArrayPrototype.DefineMethod("map", (rt, self, args) =>
        {
            var items = rt.GetIterableValues(self);
            var res = new JsArray(items.Count, ArrayPrototype);
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.FromArray(res);
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            for (var i = 0; i < items.Count; i++)
            {
                res.Items.Add(rt.Call(fn, thisArg, items[i], JsValue.FromNumber(i), self));
            }

            return JsValue.FromArray(res);
        });

        ArrayPrototype.DefineMethod("filter", (rt, self, args) =>
        {
            var items = rt.GetIterableValues(self);
            var res = new JsArray(ArrayPrototype);
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.FromArray(res);
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            for (var i = 0; i < items.Count; i++)
            {
                if (rt.Call(fn, thisArg, items[i], JsValue.FromNumber(i), self).ToBoolean())
                {
                    res.Items.Add(items[i]);
                }
            }

            return JsValue.FromArray(res);
        });

        ArrayPrototype.DefineMethod("find", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.Undefined;
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var items = rt.GetIterableValues(self);
            for (var i = 0; i < items.Count; i++)
            {
                if (rt.Call(fn, thisArg, items[i], JsValue.FromNumber(i), self).ToBoolean())
                {
                    return items[i];
                }
            }

            return JsValue.Undefined;
        });

        ArrayPrototype.DefineMethod("findIndex", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) return JsValue.FromNumber(-1);
            var fn = args[0];
            var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
            var items = rt.GetIterableValues(self);
            for (var i = 0; i < items.Count; i++)
            {
                if (rt.Call(fn, thisArg, items[i], JsValue.FromNumber(i), self).ToBoolean())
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
            var items = rt.GetIterableValues(self);
            for (var i = 0; i < items.Count; i++)
            {
                if (rt.Call(fn, thisArg, items[i], JsValue.FromNumber(i), self).ToBoolean())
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
            var items = rt.GetIterableValues(self);
            for (var i = 0; i < items.Count; i++)
            {
                if (!rt.Call(fn, thisArg, items[i], JsValue.FromNumber(i), self).ToBoolean())
                {
                    return JsValue.False;
                }
            }

            return JsValue.True;
        });

        ArrayPrototype.DefineMethod("reduce", (rt, self, args) =>
        {
            if (args.Length == 0 || !args[0].IsCallable) throw rt.CreateJsException("TypeError", "reduce callback is not a function");
            var items = rt.GetIterableValues(self);
            var fn = args[0];
            var start = 0;
            JsValue acc;
            if (args.Length > 1)
            {
                acc = args[1];
            }
            else if (items.Count > 0)
            {
                acc = items[0];
                start = 1;
            }
            else
            {
                throw rt.CreateJsException("TypeError", "Reduce of empty array with no initial value");
            }

            for (var i = start; i < items.Count; i++)
            {
                acc = rt.Call(fn, JsValue.Undefined, acc, items[i], JsValue.FromNumber(i), self);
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

    private void RegisterStringBuiltins()
    {
        var strCtor = new JsNativeFunction("String", (rt, _, args) =>
            JsValue.FromString(args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty), FunctionPrototype);
        strCtor.DefineValue("prototype", JsValue.FromObject(StringPrototype), writable: false, enumerable: false, configurable: false);
        StringPrototype.DefineValue("constructor", JsValue.FromNativeFunction(strCtor), writable: true, enumerable: false, configurable: true);

        strCtor.DefineMethod("fromCharCode", (_, _, args) =>
        {
            var chars = new char[args.Length];
            for (var i = 0; i < args.Length; i++) chars[i] = (char)(args[i].ToInt32() & 0xFFFF);
            return JsValue.FromString(new string(chars));
        });

        strCtor.DefineMethod("fromCodePoint", (_, _, args) =>
        {
            var sb = new StringBuilder();
            foreach (var a in args) sb.Append(char.ConvertFromUtf32(a.ToInt32()));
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
            return idx >= 0 && idx < s.Length ? JsValue.FromNumber(char.ConvertToUtf32(s, idx)) : JsValue.Undefined;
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
            var search = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            var pos = args.Length > 1 ? Math.Clamp(args[1].ToInt32(), 0, s.Length) : 0;
            return JsValue.FromBoolean(s.IndexOf(search, pos, StringComparison.Ordinal) >= 0);
        });

        StringPrototype.DefineMethod("startsWith", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
            var search = args.Length > 0 ? rt.ToJsString(args[0]) : "undefined";
            var pos = args.Length > 1 ? Math.Clamp(args[1].ToInt32(), 0, s.Length) : 0;
            return JsValue.FromBoolean(s.AsSpan(pos).StartsWith(search, StringComparison.Ordinal));
        });

        StringPrototype.DefineMethod("endsWith", (rt, self, args) =>
        {
            var s = rt.ToJsString(self);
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

        StringPrototype.DefineMethod("toString", (rt, self, _) => JsValue.FromString(rt.ToJsString(self)));
        StringPrototype.DefineMethod("valueOf", (rt, self, _) => JsValue.FromString(rt.ToJsString(self)));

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
                    var cbArgs = new List<JsValue>(m.Groups.Count + 2);
                    for (var g = 0; g < m.Groups.Count; g++)
                    {
                        cbArgs.Add(m.Groups[g].Success ? JsValue.FromString(m.Groups[g].Value) : JsValue.Undefined);
                    }

                    cbArgs.Add(JsValue.FromNumber(m.Index));
                    cbArgs.Add(JsValue.FromString(s));
                    return rt.ToJsString(rt.Call(replacement, JsValue.Undefined, [.. cbArgs]));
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
        var numCtor = new JsNativeFunction("Number", (_, _, args) =>
            JsValue.FromNumber(args.Length > 0 ? args[0].ToNumber() : 0.0), FunctionPrototype);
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

        NumberPrototype.DefineMethod("toFixed", (_, self, args) =>
        {
            var d = self.ToNumber();
            var digits = args.Length > 0 ? Math.Clamp(args[0].ToInt32(), 0, 20) : 0;
            if (double.IsNaN(d) || double.IsInfinity(d)) return JsValue.FromString(JsValue.FormatNumber(d));
            return JsValue.FromString(d.ToString($"F{digits}", CultureInfo.InvariantCulture));
        });

        NumberPrototype.DefineMethod("toPrecision", (_, self, args) =>
        {
            var d = self.ToNumber();
            if (args.Length == 0 || args[0].IsUndefined) return JsValue.FromString(JsValue.FormatNumber(d));
            var p = Math.Clamp(args[0].ToInt32(), 1, 21);
            return JsValue.FromString(d.ToString($"G{p}", CultureInfo.InvariantCulture));
        });

        NumberPrototype.DefineMethod("toString", (_, self, args) =>
        {
            var d = self.ToNumber();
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

        NumberPrototype.DefineMethod("valueOf", (_, self, _) => JsValue.FromNumber(self.ToNumber()));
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
        var boolCtor = new JsNativeFunction("Boolean", (_, _, args) =>
            JsValue.FromBoolean(args.Length > 0 && args[0].ToBoolean()), FunctionPrototype);
        boolCtor.DefineValue("prototype", JsValue.FromObject(BooleanPrototype), writable: false, enumerable: false, configurable: false);
        BooleanPrototype.DefineMethod("toString", (_, self, _) => JsValue.FromString(self.ToBoolean() ? "true" : "false"));
        BooleanPrototype.DefineMethod("valueOf", (_, self, _) => JsValue.FromBoolean(self.ToBoolean()));
        GlobalObject.DefineValue("Boolean", JsValue.FromNativeFunction(boolCtor), enumerable: false);
    }

    private void RegisterMathBuiltin()
    {
        var math = new JsObject(ObjectPrototype) { ClassName = "Math" };
        math.DefineValue("PI", JsValue.FromNumber(Math.PI), writable: false);
        math.DefineValue("E", JsValue.FromNumber(Math.E), writable: false);
        math.DefineValue("LN2", JsValue.FromNumber(Math.Log(2)), writable: false);
        math.DefineValue("LN10", JsValue.FromNumber(Math.Log(10)), writable: false);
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
            double sum = 0;
            foreach (var v in a)
            {
                var n = v.ToNumber();
                sum += n * n;
            }

            return JsValue.FromNumber(Math.Sqrt(sum));
        });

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
        DatePrototype.DefineMethod("getTime", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromNumber(dto.ToUnixTimeMilliseconds()) : JsValue.NaN);
        DatePrototype.DefineMethod("valueOf", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromNumber(dto.ToUnixTimeMilliseconds()) : JsValue.NaN);
        DatePrototype.DefineMethod("toISOString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));
        DatePrototype.DefineMethod("toJSON", (rt, self, _) => rt.Call(DatePrototype.GetProperty("toISOString", rt), self));
        DatePrototype.DefineMethod("toUTCString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));
        DatePrototype.DefineMethod("toString", (_, self, _) =>
            self.AsObject?.NativeHost is DateTimeOffset dto ? JsValue.FromString(dto.ToString("ddd MMM dd yyyy HH:mm:ss 'GMT'zzz", CultureInfo.InvariantCulture)) : JsValue.FromString("Invalid Date"));
        DatePrototype.DefineMethod("getFullYear", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.Year) : JsValue.NaN);
        DatePrototype.DefineMethod("getMonth", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.Month - 1) : JsValue.NaN);
        DatePrototype.DefineMethod("getDate", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.Day) : JsValue.NaN);
        DatePrototype.DefineMethod("getDay", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber((int)d.DayOfWeek) : JsValue.NaN);
        DatePrototype.DefineMethod("getHours", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.Hour) : JsValue.NaN);
        DatePrototype.DefineMethod("getMinutes", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.Minute) : JsValue.NaN);
        DatePrototype.DefineMethod("getSeconds", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.Second) : JsValue.NaN);
        DatePrototype.DefineMethod("getMilliseconds", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.Millisecond) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCFullYear", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Year) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCMonth", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Month - 1) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCDate", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Day) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCDay", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber((int)d.UtcDateTime.DayOfWeek) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCHours", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Hour) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCMinutes", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Minute) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCSeconds", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Second) : JsValue.NaN);
        DatePrototype.DefineMethod("getUTCMilliseconds", (_, self, _) => self.AsObject?.NativeHost is DateTimeOffset d ? JsValue.FromNumber(d.UtcDateTime.Millisecond) : JsValue.NaN);

        var dateCtor = new JsNativeFunction("Date", (_, self, args) =>
        {
            DateTimeOffset dto;
            if (args.Length == 0)
            {
                dto = DateTimeOffset.UtcNow;
            }
            else if (args.Length == 1)
            {
                if (args[0].IsString && DateTimeOffset.TryParse(args[0].StringValue, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    dto = parsed;
                }
                else
                {
                    var ms = (long)args[0].ToNumber();
                    dto = DateTimeOffset.FromUnixTimeMilliseconds(ms);
                }
            }
            else
            {
                var y = args[0].ToInt32();
                if (y >= 0 && y < 100) y += 1900;
                var m = args[1].ToInt32() + 1;
                var d = args.Length > 2 ? args[2].ToInt32() : 1;
                var h = args.Length > 3 ? args[3].ToInt32() : 0;
                var min = args.Length > 4 ? args[4].ToInt32() : 0;
                var sec = args.Length > 5 ? args[5].ToInt32() : 0;
                var ms = args.Length > 6 ? args[6].ToInt32() : 0;
                dto = new DateTimeOffset(y, Math.Clamp(m, 1, 12), Math.Clamp(d, 1, 31), h, min, sec, ms, TimeSpan.Zero);
            }

            if (self.AsObject is { } target)
            {
                target.Prototype = DatePrototype;
                target.ClassName = "Date";
                target.NativeHost = dto;
                return self;
            }

            return JsValue.FromString(dto.ToString("R", CultureInfo.InvariantCulture));
        }, FunctionPrototype);

        dateCtor.DefineValue("prototype", JsValue.FromObject(DatePrototype), writable: false, enumerable: false, configurable: false);
        dateCtor.DefineMethod("now", (_, _, _) => JsValue.FromNumber(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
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
        RegExpPrototype.DefineMethod("test", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsRegExpHost re) return JsValue.False;
            var input = args.Length > 0 ? rt.ToJsString(args[0]) : string.Empty;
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
            self.AsObject?.NativeHost is JsMapStorage m ? JsValue.FromNumber(m.Entries.Count) : JsValue.Zero);

        MapPrototype.DefineMethod("get", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsMapStorage m) return JsValue.Undefined;
            var key = args.Length > 0 ? args[0] : JsValue.Undefined;
            var idx = m.FindIndex(key);
            return idx >= 0 ? m.Entries[idx].Value : JsValue.Undefined;
        });

        MapPrototype.DefineMethod("set", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsMapStorage m) return self;
            var key = args.Length > 0 ? args[0] : JsValue.Undefined;
            var val = args.Length > 1 ? args[1] : JsValue.Undefined;
            var idx = m.FindIndex(key);
            if (idx >= 0) m.Entries[idx] = (key, val);
            else m.Entries.Add((key, val));
            return self;
        });

        MapPrototype.DefineMethod("has", (_, self, args) =>
            self.AsObject?.NativeHost is JsMapStorage m && m.FindIndex(args.Length > 0 ? args[0] : JsValue.Undefined) >= 0 ? JsValue.True : JsValue.False);

        MapPrototype.DefineMethod("delete", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsMapStorage m) return JsValue.False;
            var idx = m.FindIndex(args.Length > 0 ? args[0] : JsValue.Undefined);
            if (idx < 0) return JsValue.False;
            m.Entries.RemoveAt(idx);
            return JsValue.True;
        });

        MapPrototype.DefineMethod("clear", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsMapStorage m) m.Entries.Clear();
            return JsValue.Undefined;
        });

        MapPrototype.DefineMethod("forEach", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsMapStorage m && args.Length > 0 && args[0].IsCallable)
            {
                var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
                foreach (var (k, v) in m.Entries.ToArray())
                {
                    rt.Call(args[0], thisArg, v, k, self);
                }
            }

            return JsValue.Undefined;
        });

        MapPrototype.DefineMethod("keys", (_, self, _) =>
        {
            var res = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsMapStorage m)
            {
                foreach (var (k, _) in m.Entries) res.Items.Add(k);
            }

            return JsValue.FromArray(res);
        });

        MapPrototype.DefineMethod("values", (_, self, _) =>
        {
            var res = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsMapStorage m)
            {
                foreach (var (_, v) in m.Entries) res.Items.Add(v);
            }

            return JsValue.FromArray(res);
        });

        MapPrototype.DefineMethod("entries", (_, self, _) =>
        {
            var res = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsMapStorage m)
            {
                foreach (var (k, v) in m.Entries)
                {
                    res.Items.Add(JsValue.FromArray(new JsArray([k, v], ArrayPrototype)));
                }
            }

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
                        var idx = storage.FindIndex(pair[0]);
                        if (idx >= 0) storage.Entries[idx] = (pair[0], pair[1]);
                        else storage.Entries.Add((pair[0], pair[1]));
                    }
                }
            }

            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        mapCtor.DefineValue("prototype", JsValue.FromObject(MapPrototype), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("Map", JsValue.FromNativeFunction(mapCtor), enumerable: false);

        // Set
        SetPrototype.DefineAccessor("size", (_, self, _) =>
            self.AsObject?.NativeHost is JsSetStorage s ? JsValue.FromNumber(s.Items.Count) : JsValue.Zero);

        SetPrototype.DefineMethod("add", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsSetStorage s)
            {
                var item = args.Length > 0 ? args[0] : JsValue.Undefined;
                if (s.FindIndex(item) < 0) s.Items.Add(item);
            }

            return self;
        });

        SetPrototype.DefineMethod("has", (_, self, args) =>
            self.AsObject?.NativeHost is JsSetStorage s && s.FindIndex(args.Length > 0 ? args[0] : JsValue.Undefined) >= 0 ? JsValue.True : JsValue.False);

        SetPrototype.DefineMethod("delete", (_, self, args) =>
        {
            if (self.AsObject?.NativeHost is not JsSetStorage s) return JsValue.False;
            var idx = s.FindIndex(args.Length > 0 ? args[0] : JsValue.Undefined);
            if (idx < 0) return JsValue.False;
            s.Items.RemoveAt(idx);
            return JsValue.True;
        });

        SetPrototype.DefineMethod("clear", (_, self, _) =>
        {
            if (self.AsObject?.NativeHost is JsSetStorage s) s.Items.Clear();
            return JsValue.Undefined;
        });

        SetPrototype.DefineMethod("forEach", (rt, self, args) =>
        {
            if (self.AsObject?.NativeHost is JsSetStorage s && args.Length > 0 && args[0].IsCallable)
            {
                var thisArg = args.Length > 1 ? args[1] : JsValue.Undefined;
                foreach (var item in s.Items.ToArray())
                {
                    rt.Call(args[0], thisArg, item, item, self);
                }
            }

            return JsValue.Undefined;
        });

        SetPrototype.DefineMethod("values", (_, self, _) =>
            self.AsObject?.NativeHost is JsSetStorage s ? JsValue.FromArray(new JsArray(s.Items, ArrayPrototype)) : JsValue.FromArray(new JsArray(ArrayPrototype)));
        SetPrototype.DefineMethod("keys", (_, self, _) =>
            self.AsObject?.NativeHost is JsSetStorage s ? JsValue.FromArray(new JsArray(s.Items, ArrayPrototype)) : JsValue.FromArray(new JsArray(ArrayPrototype)));
        SetPrototype.DefineMethod("entries", (_, self, _) =>
        {
            var res = new JsArray(ArrayPrototype);
            if (self.AsObject?.NativeHost is JsSetStorage s)
            {
                foreach (var item in s.Items) res.Items.Add(JsValue.FromArray(new JsArray([item, item], ArrayPrototype)));
            }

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
                    if (storage.FindIndex(item) < 0) storage.Items.Add(item);
                }
            }

            return JsValue.FromObject(obj);
        }, FunctionPrototype);
        setCtor.DefineValue("prototype", JsValue.FromObject(SetPrototype), writable: false, enumerable: false, configurable: false);
        GlobalObject.DefineValue("Set", JsValue.FromNativeFunction(setCtor), enumerable: false);
    }

    private void RegisterErrorBuiltins()
    {
        ErrorPrototype.DefineValue("name", JsValue.FromString("Error"));
        ErrorPrototype.DefineValue("message", JsValue.EmptyString);
        ErrorPrototype.DefineMethod("toString", (rt, self, _) =>
        {
            if (self.AsObject is not { } obj) return JsValue.FromString("Error");
            var name = rt.ToJsString(obj.GetProperty("name", rt));
            var msg = rt.ToJsString(obj.GetProperty("message", rt));
            return JsValue.FromString(string.IsNullOrEmpty(msg) ? name : $"{name}: {msg}");
        });

        foreach (var errName in new[] { "Error", "TypeError", "ReferenceError", "SyntaxError", "RangeError", "URIError" })
        {
            var captured = errName;
            var proto = captured == "Error" ? ErrorPrototype : new JsObject(ErrorPrototype) { ClassName = captured };
            proto.DefineValue("name", JsValue.FromString(captured));

            var ctor = new JsNativeFunction(captured, (rt, _, args) =>
            {
                var msg = args.Length > 0 && !args[0].IsUndefined ? rt.ToJsString(args[0]) : string.Empty;
                var obj = new JsObject(proto) { ClassName = captured };
                obj.DefineValue("name", JsValue.FromString(captured));
                obj.DefineValue("message", JsValue.FromString(msg));
                return JsValue.FromObject(obj);
            }, FunctionPrototype);

            ctor.DefineValue("prototype", JsValue.FromObject(proto), writable: false, enumerable: false, configurable: false);
            GlobalObject.DefineValue(captured, JsValue.FromNativeFunction(ctor), enumerable: false);
        }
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
            foreach (var (k, v) in map.Entries)
            {
                clonedMapStorage.Entries.Add((StructuredCloneValue(k, seen), StructuredCloneValue(v, seen)));
            }

            return JsValue.FromObject(clonedMap);
        }

        if (obj.NativeHost is JsSetStorage set)
        {
            var clonedSetStorage = new JsSetStorage();
            var clonedSet = new JsObject(SetPrototype) { ClassName = "Set", NativeHost = clonedSetStorage };
            seen[obj] = clonedSet;
            foreach (var item in set.Items)
            {
                clonedSetStorage.Items.Add(StructuredCloneValue(item, seen));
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

        symCtor.DefineValue("iterator", JsValue.FromSymbol(MakeSymbol("Symbol.iterator")), writable: false);
        symCtor.DefineValue("asyncIterator", JsValue.FromSymbol(MakeSymbol("Symbol.asyncIterator")), writable: false);
        symCtor.DefineValue("toStringTag", JsValue.FromSymbol(MakeSymbol("Symbol.toStringTag")), writable: false);
        symCtor.DefineValue("hasInstance", JsValue.FromSymbol(MakeSymbol("Symbol.hasInstance")), writable: false);
        symCtor.DefineValue("toPrimitive", JsValue.FromSymbol(MakeSymbol("Symbol.toPrimitive")), writable: false);
        symCtor.DefineValue("species", JsValue.FromSymbol(MakeSymbol("Symbol.species")), writable: false);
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
        reflect.DefineMethod("getPrototypeOf", (_, _, args) =>
            args.Length > 0 && args[0].AsObject is { } o ? JsValue.FromObject(o.Prototype) : JsValue.Null);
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

                try
                {
                    var resp = rt.Host.FetchSync(s.Url, s.Method, s.RequestHeaders.Count > 0 ? s.RequestHeaders : null, body);
                    s.Status = resp.Status;
                    s.StatusText = resp.StatusText;
                    s.ResponseText = resp.Body;
                    s.ResponseUrl = resp.Url;
                    s.ResponseHeaders = new Dictionary<string, string>(resp.Headers, StringComparer.OrdinalIgnoreCase);
                    s.ReadyState = 4;
                    FireXhrEvent(rt, self, s, "readystatechange");
                    FireXhrEvent(rt, self, s, "load");
                    FireXhrEvent(rt, self, s, "loadend");
                }
                catch
                {
                    s.ReadyState = 4;
                    s.Status = 0;
                    FireXhrEvent(rt, self, s, "readystatechange");
                    FireXhrEvent(rt, self, s, "error");
                    FireXhrEvent(rt, self, s, "loadend");
                }
            }

            if (s.Async) rt.EnqueueMicrotask(Perform);
            else Perform();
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
            if (args.Length == 0 || args[0].ObjectValue is not JsTypedArray ta)
                throw rt.CreateJsException("TypeError", "crypto.getRandomValues requires a TypedArray");
            if (ta.ByteLength > 0)
            {
                RandomNumberGenerator.Fill(ta.Buffer.Data.AsSpan(ta.ByteOffset, ta.ByteLength));
            }

            return args[0];
        });
        GlobalObject.DefineValue("crypto", JsValue.FromObject(cryptoObj), enumerable: false);

        // performance
        var perfObj = new JsObject(ObjectPrototype) { ClassName = "Performance" };
        perfObj.DefineValue("timeOrigin", JsValue.FromNumber(_timeOriginMs), writable: false);
        perfObj.DefineMethod("now", (_, _, _) => JsValue.FromNumber(GetPerformanceNow()));
        GlobalObject.DefineValue("performance", JsValue.FromObject(perfObj), enumerable: false);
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
