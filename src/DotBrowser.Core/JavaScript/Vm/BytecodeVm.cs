using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace DotBrowser.Core.JavaScript.Vm;

internal sealed class JsVmIterator
{
    public readonly List<JsValue> Items;
    public int Index;

    public JsVmIterator(List<JsValue> items)
    {
        Items = items;
    }
}

internal sealed class JsGeneratorState
{
    public required JsFunction Function { get; init; }
    public required JsBytecodeChunk Chunk { get; init; }
    public required JsValue ThisArg { get; init; }
    public required JsValue[] InitialArgs { get; init; }
    public bool Started;
    public bool Done;
    public bool DidYield;
    public bool IsDelegate;
    public bool IsAsync { get; init; }
    public JsValue YieldedValue = JsValue.Undefined;
    public JsValue[]? SavedStack;
    public int SavedIp;
    public JsVmCell[]? SavedCells;
    public object[]? SavedTryEntries;
    public JsValue? DelegateObject;
    public JsVmIterator? DelegateArrayIter;
}

internal sealed class BytecodeVm
{
    private const int InitialStackSize = 2048;
    private const int InitialFrames = 64;
    private const int MaxFrames = 4096;
    private const int InitialTryStackSize = 64;

    private enum PendingCompletionKind : byte
    {
        None,
        Throw,
        Return,
        JumpUnwind,
    }

    private struct CallFrame
    {
        public JsBytecodeChunk Chunk;
        public JsFunction? Callee;
        public JsValue ThisArg;
        public JsValue? SuperClass;
        public JsVmCell[]? Upvalues;
        public JsVmCell[]? Cells;
        public JsValue[]? RawArgs;
        public int BaseSlot;
        public int Ip;
        public int TryBase;
        public bool IsConstruct;
    }

    private struct TryEntry
    {
        public JsExceptionHandler Handler;
        public int FrameIndex;
        public bool InCatch;
        public bool InFinally;
        public PendingCompletionKind Pending;
        public JsValue PendingValue;
        public int PendingJumpIp;
        public int PendingJumpCount;
    }

    private readonly JsRuntime _runtime;
    private JsValue[] _stack = new JsValue[InitialStackSize];
    private int _sp;
    private int _stackHighWater;
    private CallFrame[] _frames = new CallFrame[InitialFrames];
    private int _fp;
    private TryEntry[] _tryStack = new TryEntry[InitialTryStackSize];
    private int _tryTop;
    private JsGeneratorState? _activeGenerator;

    public BytecodeVm(JsRuntime runtime)
    {
        _runtime = runtime;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureStack(int needed)
    {
        var required = _sp + needed;
        if (required > _stack.Length)
        {
            GrowStack(required);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowStack(int required)
    {
        var newSize = _stack.Length * 2;
        while (newSize < required)
        {
            newSize *= 2;
        }

        Array.Resize(ref _stack, newSize);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowFrames()
    {
        var newSize = Math.Min(_frames.Length * 2, MaxFrames);
        Array.Resize(ref _frames, newSize);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowTryStack()
    {
        Array.Resize(ref _tryStack, _tryStack.Length * 2);
    }

    private void UnwindTo(int targetFp, int targetSp, int targetTryTop)
    {
        if (_sp > _stackHighWater)
        {
            _stackHighWater = _sp;
        }

        if (_fp > targetFp)
        {
            Array.Clear(_frames, targetFp, _fp - targetFp);
            _fp = targetFp;
        }

        if (_tryTop > targetTryTop)
        {
            Array.Clear(_tryStack, targetTryTop, _tryTop - targetTryTop);
            _tryTop = targetTryTop;
        }

        _sp = targetSp;
    }

    private void ClearTopLevelIfEmpty()
    {
        if (_fp != 0)
        {
            return;
        }

        if (_sp > _stackHighWater)
        {
            _stackHighWater = _sp;
        }

        if (_stackHighWater > 0)
        {
            Array.Clear(_stack, 0, Math.Min(_stackHighWater, _stack.Length));
            _stackHighWater = 0;
        }

        if (_stack.Length > InitialStackSize * 4)
        {
            _stack = new JsValue[InitialStackSize];
        }

        if (_frames.Length > InitialFrames * 4)
        {
            _frames = new CallFrame[InitialFrames];
        }

        if (_tryStack.Length > InitialTryStackSize * 2)
        {
            _tryStack = new TryEntry[InitialTryStackSize];
        }
    }

    internal string FormatStackTrace(string errorName, string message, int skipFrames = 0)
    {
        var sb = new StringBuilder(128);
        sb.Append(string.IsNullOrEmpty(errorName) ? "Error" : errorName);
        if (!string.IsNullOrEmpty(message))
        {
            sb.Append(": ");
            sb.Append(message);
        }

        var appended = 0;
        var startIdx = _fp - 1 - skipFrames;
        for (var i = startIdx; i >= 0 && appended < 25; i--)
        {
            ref var frame = ref _frames[i];
            var fnName = frame.Callee?.Name;
            if (string.IsNullOrEmpty(fnName))
            {
                fnName = frame.Chunk?.Name;
            }

            if (string.IsNullOrEmpty(fnName))
            {
                fnName = frame.Chunk is { IsScript: true } ? "<script>" : "<anonymous>";
            }

            sb.Append("\n    at ");
            sb.Append(fnName);
            sb.Append(" (<script>:0:0)");
            appended++;
        }

        if (appended == 0)
        {
            sb.Append("\n    at <anonymous> (<script>:0:0)");
        }

        return sb.ToString();
    }

    public JsValue ExecuteScript(JsBytecodeChunk chunk)
    {
        if (!chunk.IsCompiled) chunk.EnsureCompiled();
        var entryFp = _fp;
        var savedSp = _sp;
        var savedTryTop = _tryTop;
        try
        {
            PushFrame(
                chunk,
                callee: null,
                thisArg: JsValue.FromObject(_runtime.GlobalObject),
                superClass: null,
                upvalues: null,
                rawArgs: null,
                baseSlot: _sp,
                isConstruct: false);
            return RunLoop(entryFp);
        }
        catch
        {
            UnwindTo(entryFp, savedSp, savedTryTop);
            throw;
        }
        finally
        {
            ClearTopLevelIfEmpty();
        }
    }

    public JsValue InvokeFunction(JsFunction fn, JsBytecodeChunk chunk, JsValue thisArg, JsValue[] args, bool isConstruct = false)
    {
        if (!chunk.IsCompiled) chunk.EnsureCompiled();
        var effectiveArgs = CombineBoundArgs(fn.BoundArgs, args);
        var effectiveThis = isConstruct
            ? thisArg
            : (fn.BoundThis ?? (fn.IsArrow ? thisArg : (thisArg.IsNullOrUndefined ? JsValue.FromObject(_runtime.GlobalObject) : thisArg)));

        if (chunk.IsGenerator && !isConstruct)
        {
            return CreateGeneratorObject(fn, chunk, effectiveThis, effectiveArgs);
        }

        if (chunk.IsAsync && !isConstruct)
        {
            return RunAsyncFunction(fn, chunk, effectiveThis, effectiveArgs);
        }

        return InvokeCompiledSync(fn, chunk, effectiveThis, effectiveArgs, isConstruct);
    }

    private JsValue CreateGeneratorObject(JsFunction fn, JsBytecodeChunk chunk, JsValue thisArg, JsValue[] args)
    {
        var state = new JsGeneratorState
        {
            Function = fn,
            Chunk = chunk,
            ThisArg = thisArg,
            InitialArgs = args,
        };

        var genObj = new JsObject(_runtime.ObjectPrototype)
        {
            ClassName = "Generator",
            NativeHost = state,
        };

        genObj.DefineMethod("next", (rt, _, callArgs) =>
        {
            var sent = callArgs.Length > 0 ? callArgs[0] : JsValue.Undefined;
            return ResumeGenerator(state, sent);
        });

        genObj.DefineMethod("return", (rt, _, callArgs) =>
        {
            var val = callArgs.Length > 0 ? callArgs[0] : JsValue.Undefined;
            state.Done = true;
            state.DelegateObject = null;
            state.DelegateArrayIter = null;
            state.SavedStack = null;
            state.SavedCells = null;
            state.SavedTryEntries = null;
            return MakeIterResult(val, true);
        });

        genObj.DefineMethod("throw", (rt, _, callArgs) =>
        {
            var err = callArgs.Length > 0 ? callArgs[0] : JsValue.Undefined;
            state.Done = true;
            state.DelegateObject = null;
            state.DelegateArrayIter = null;
            throw new JsException(err);
        });

        genObj.DefineMethod(rtSymbolIteratorKey(), (_, thisVal, _) => thisVal);
        return JsValue.FromObject(genObj);

        string rtSymbolIteratorKey() =>
            _runtime.SymbolIterator.PropertyKey;
    }

    private JsValue MakeIterResult(JsValue value, bool done)
    {
        var obj = new JsObject(_runtime.ObjectPrototype);
        obj.SetProperty("value", value);
        obj.SetProperty("done", done ? JsValue.True : JsValue.False);
        return JsValue.FromObject(obj);
    }

    private JsValue ResumeGenerator(JsGeneratorState state, JsValue sentValue)
    {
        if (state.Done)
        {
            return MakeIterResult(JsValue.Undefined, true);
        }

        // Handle active yield* delegation
        if (state.DelegateArrayIter is { } delArr)
        {
            if (delArr.Index < delArr.Items.Count)
            {
                return MakeIterResult(delArr.Items[delArr.Index++], false);
            }
            state.DelegateArrayIter = null;
            sentValue = JsValue.Undefined;
        }
        else if (state.DelegateObject is { } delObj && delObj.AsObject is { } delTarget)
        {
            var nextFn = delTarget.GetProperty("next", _runtime);
            if (nextFn.IsCallable)
            {
                var step = _runtime.Call(nextFn, delObj, sentValue);
                if (step.AsObject is { } stepObj)
                {
                    if (!stepObj.GetProperty("done", _runtime).ToBoolean())
                    {
                        return MakeIterResult(stepObj.GetProperty("value", _runtime), false);
                    }
                    sentValue = stepObj.GetProperty("value", _runtime);
                }
            }
            state.DelegateObject = null;
        }

        var prevGen = _activeGenerator;
        var entryFp = _fp;
        var savedSp = _sp;
        var savedTryTop = _tryTop;
        state.DidYield = false;
        state.IsDelegate = false;
        state.YieldedValue = JsValue.Undefined;
        _activeGenerator = state;

        try
        {
            var baseSlot = _sp;
            if (!state.Started)
            {
                state.Started = true;
                var chunk = state.Chunk;
                EnsureStack(chunk.LocalCount + chunk.MaxStackDepth);
                var copyCount = Math.Min(state.InitialArgs.Length, chunk.ParamCount);
                for (var i = 0; i < copyCount; i++)
                {
                    _stack[baseSlot + i] = state.InitialArgs[i];
                }
                for (var i = copyCount; i < chunk.LocalCount; i++)
                {
                    _stack[baseSlot + i] = JsValue.Undefined;
                }
                _sp = baseSlot + chunk.LocalCount;
                var rawArgs = (chunk.NeedsArguments || chunk.HasRestParam) ? state.InitialArgs : null;
                PushFrame(
                    chunk,
                    callee: state.Function,
                    thisArg: state.ThisArg,
                    superClass: state.Function.SuperClass,
                    upvalues: state.Function.Upvalues,
                    rawArgs: rawArgs,
                    baseSlot: baseSlot,
                    isConstruct: false,
                    skipLocalInit: true);
            }
            else
            {
                var saved = state.SavedStack ?? [];
                EnsureStack(Math.Max(saved.Length, state.Chunk.LocalCount) + state.Chunk.MaxStackDepth);
                Array.Copy(saved, 0, _stack, baseSlot, saved.Length);
                _sp = baseSlot + saved.Length;
                _stack[_sp++] = sentValue;

                PushFrame(
                    state.Chunk,
                    callee: state.Function,
                    thisArg: state.ThisArg,
                    superClass: state.Function.SuperClass,
                    upvalues: state.Function.Upvalues,
                    rawArgs: (state.Chunk.NeedsArguments || state.Chunk.HasRestParam) ? state.InitialArgs : null,
                    baseSlot: baseSlot,
                    isConstruct: false,
                    skipLocalInit: true);
                _frames[entryFp].Ip = state.SavedIp;
                _frames[entryFp].Cells = state.SavedCells;

                if (state.SavedTryEntries is { Length: > 0 } savedTries)
                {
                    for (var i = 0; i < savedTries.Length; i++)
                    {
                        if (_tryTop >= _tryStack.Length) GrowTryStack();
                        var entry = (TryEntry)savedTries[i];
                        entry.FrameIndex = entryFp;
                        _tryStack[_tryTop++] = entry;
                    }
                }
            }

            var ret = RunLoop(entryFp);
            if (state.DidYield)
            {
                state.DidYield = false;
                if (state.IsDelegate)
                {
                    state.IsDelegate = false;
                    var delVal = state.YieldedValue;
                    if (delVal.AsObject is { } dobj && dobj.GetProperty(_runtime.SymbolIterator.PropertyKey, _runtime).IsCallable)
                    {
                        var iterFn = dobj.GetProperty(_runtime.SymbolIterator.PropertyKey, _runtime);
                        var iter = _runtime.Call(iterFn, delVal);
                        state.DelegateObject = iter;
                        return ResumeGenerator(state, JsValue.Undefined);
                    }
                    var items = _runtime.GetIterableValues(delVal);
                    state.DelegateArrayIter = new JsVmIterator(items);
                    return ResumeGenerator(state, JsValue.Undefined);
                }

                return MakeIterResult(state.YieldedValue, false);
            }

            state.Done = true;
            state.SavedStack = null;
            state.SavedCells = null;
            state.SavedTryEntries = null;
            return MakeIterResult(ret, true);
        }
        catch
        {
            state.Done = true;
            state.SavedStack = null;
            state.SavedCells = null;
            state.SavedTryEntries = null;
            UnwindTo(entryFp, savedSp, savedTryTop);
            throw;
        }
        finally
        {
            _activeGenerator = prevGen;
            ClearTopLevelIfEmpty();
        }
    }

    private JsValue RunAsyncFunction(JsFunction fn, JsBytecodeChunk chunk, JsValue thisArg, JsValue[] args)
    {
        var promise = _runtime.CreatePromise(out var resolve, out var reject);
        var state = new JsGeneratorState
        {
            Function = fn,
            Chunk = chunk,
            ThisArg = thisArg,
            InitialArgs = args,
            IsAsync = true,
        };
        StepAsync(state, JsValue.Undefined, isThrow: false, resolve, reject);
        return promise;
    }

    private void StepAsync(JsGeneratorState state, JsValue sentValue, bool isThrow, Action<JsValue> resolve, Action<JsValue> reject)
    {
        bool yielded;
        JsValue result;
        try
        {
            ResumeAsyncStep(state, sentValue, isThrow, out yielded, out result);
        }
        catch (JsException ex)
        {
            reject(ex.ThrownValue);
            return;
        }

        if (!yielded)
        {
            resolve(result);
            return;
        }

        if (result.AsObject is { } awObj && awObj.GetProperty("then", _runtime) is { IsCallable: true } thenFn)
        {
            var settled = false;
            var onFulfilled = new JsNativeFunction(string.Empty, (_, _, a) =>
            {
                if (settled) return JsValue.Undefined;
                settled = true;
                StepAsync(state, a.Length > 0 ? a[0] : JsValue.Undefined, isThrow: false, resolve, reject);
                return JsValue.Undefined;
            }, _runtime.FunctionPrototype);
            var onRejected = new JsNativeFunction(string.Empty, (_, _, a) =>
            {
                if (settled) return JsValue.Undefined;
                settled = true;
                StepAsync(state, a.Length > 0 ? a[0] : JsValue.Undefined, isThrow: true, resolve, reject);
                return JsValue.Undefined;
            }, _runtime.FunctionPrototype);

            try
            {
                _runtime.Call(thenFn, result, JsValue.FromNativeFunction(onFulfilled), JsValue.FromNativeFunction(onRejected));
            }
            catch (JsException ex)
            {
                if (!settled)
                {
                    settled = true;
                    StepAsync(state, ex.ThrownValue, isThrow: true, resolve, reject);
                }
            }
        }
        else
        {
            _runtime.EnqueueMicrotask(() => StepAsync(state, result, isThrow: false, resolve, reject));
        }
    }

    private void ResumeAsyncStep(JsGeneratorState state, JsValue sentValue, bool isThrow, out bool didSuspend, out JsValue result)
    {
        if (state.Done)
        {
            didSuspend = false;
            result = JsValue.Undefined;
            return;
        }

        var prevGen = _activeGenerator;
        var entryFp = _fp;
        var savedSp = _sp;
        var savedTryTop = _tryTop;
        state.DidYield = false;
        state.IsDelegate = false;
        state.YieldedValue = JsValue.Undefined;
        _activeGenerator = state;

        try
        {
            var baseSlot = _sp;
            if (!state.Started)
            {
                state.Started = true;
                var chunk = state.Chunk;
                EnsureStack(chunk.LocalCount + chunk.MaxStackDepth);
                var copyCount = Math.Min(state.InitialArgs.Length, chunk.ParamCount);
                for (var i = 0; i < copyCount; i++)
                {
                    _stack[baseSlot + i] = state.InitialArgs[i];
                }
                for (var i = copyCount; i < chunk.LocalCount; i++)
                {
                    _stack[baseSlot + i] = JsValue.Undefined;
                }
                _sp = baseSlot + chunk.LocalCount;
                var rawArgs = (chunk.NeedsArguments || chunk.HasRestParam) ? state.InitialArgs : null;
                PushFrame(
                    chunk,
                    callee: state.Function,
                    thisArg: state.ThisArg,
                    superClass: state.Function.SuperClass,
                    upvalues: state.Function.Upvalues,
                    rawArgs: rawArgs,
                    baseSlot: baseSlot,
                    isConstruct: false,
                    skipLocalInit: true);
            }
            else
            {
                var saved = state.SavedStack ?? [];
                EnsureStack(Math.Max(saved.Length, state.Chunk.LocalCount) + state.Chunk.MaxStackDepth);
                Array.Copy(saved, 0, _stack, baseSlot, saved.Length);
                _sp = baseSlot + saved.Length;
                if (!isThrow)
                {
                    _stack[_sp++] = sentValue;
                }

                PushFrame(
                    state.Chunk,
                    callee: state.Function,
                    thisArg: state.ThisArg,
                    superClass: state.Function.SuperClass,
                    upvalues: state.Function.Upvalues,
                    rawArgs: (state.Chunk.NeedsArguments || state.Chunk.HasRestParam) ? state.InitialArgs : null,
                    baseSlot: baseSlot,
                    isConstruct: false,
                    skipLocalInit: true);
                _frames[entryFp].Ip = state.SavedIp;
                _frames[entryFp].Cells = state.SavedCells;

                if (state.SavedTryEntries is { Length: > 0 } savedTries)
                {
                    for (var i = 0; i < savedTries.Length; i++)
                    {
                        if (_tryTop >= _tryStack.Length) GrowTryStack();
                        var entry = (TryEntry)savedTries[i];
                        entry.FrameIndex = entryFp;
                        _tryStack[_tryTop++] = entry;
                    }
                }

                if (isThrow && !HandleThrow(sentValue, entryFp))
                {
                    state.Done = true;
                    state.SavedStack = null;
                    state.SavedCells = null;
                    state.SavedTryEntries = null;
                    UnwindTo(entryFp, savedSp, savedTryTop);
                    throw new JsException(sentValue);
                }
            }

            var ret = RunLoop(entryFp);
            if (state.DidYield)
            {
                state.DidYield = false;
                didSuspend = true;
                result = state.YieldedValue;
                return;
            }

            state.Done = true;
            state.SavedStack = null;
            state.SavedCells = null;
            state.SavedTryEntries = null;
            didSuspend = false;
            result = ret;
        }
        catch
        {
            state.Done = true;
            state.SavedStack = null;
            state.SavedCells = null;
            state.SavedTryEntries = null;
            UnwindTo(entryFp, savedSp, savedTryTop);
            throw;
        }
        finally
        {
            _activeGenerator = prevGen;
            ClearTopLevelIfEmpty();
        }
    }

    private JsValue InvokeCompiledSync(JsFunction fn, JsBytecodeChunk chunk, JsValue thisArg, JsValue[] args, bool isConstruct)
    {
        if (!chunk.IsCompiled) chunk.EnsureCompiled();
        var entryFp = _fp;
        var savedSp = _sp;
        var savedTryTop = _tryTop;
        try
        {
            var baseSlot = _sp;
            EnsureStack(chunk.LocalCount + chunk.MaxStackDepth);
            var copyCount = Math.Min(args.Length, chunk.ParamCount);
            for (var i = 0; i < copyCount; i++)
            {
                _stack[baseSlot + i] = args[i];
            }

            for (var i = copyCount; i < chunk.LocalCount; i++)
            {
                _stack[baseSlot + i] = JsValue.Undefined;
            }

            _sp = baseSlot + chunk.LocalCount;
            var rawArgs = (chunk.NeedsArguments || chunk.HasRestParam) ? args : null;

            PushFrame(
                chunk,
                callee: fn,
                thisArg: thisArg,
                superClass: fn.SuperClass,
                upvalues: fn.Upvalues,
                rawArgs: rawArgs,
                baseSlot: baseSlot,
                isConstruct: isConstruct,
                skipLocalInit: true);

            return RunLoop(entryFp);
        }
        catch
        {
            UnwindTo(entryFp, savedSp, savedTryTop);
            throw;
        }
        finally
        {
            ClearTopLevelIfEmpty();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushFrame(
        JsBytecodeChunk chunk,
        JsFunction? callee,
        JsValue thisArg,
        JsValue? superClass,
        JsVmCell[]? upvalues,
        JsValue[]? rawArgs,
        int baseSlot,
        bool isConstruct,
        bool skipLocalInit = false)
    {
        if (_fp >= MaxFrames)
        {
            throw _runtime.CreateJsException("RangeError", "Maximum call stack size exceeded.");
        }

        if (_fp >= _frames.Length)
        {
            GrowFrames();
        }

        if (!skipLocalInit)
        {
            EnsureStack(chunk.LocalCount + chunk.MaxStackDepth);
            for (var i = 0; i < chunk.LocalCount; i++)
            {
                _stack[baseSlot + i] = JsValue.Undefined;
            }

            _sp = baseSlot + chunk.LocalCount;
        }

        ref var f = ref _frames[_fp++];
        f.Chunk = chunk;
        f.Callee = callee;
        f.ThisArg = thisArg;
        f.SuperClass = superClass;
        f.Upvalues = upvalues;
        f.Cells = chunk.HasLocalCells ? new JsVmCell[chunk.LocalCount] : null;
        f.RawArgs = rawArgs;
        f.BaseSlot = baseSlot;
        f.Ip = 0;
        f.TryBase = _tryTop;
        f.IsConstruct = isConstruct;
    }

    private JsValue RunLoop(int entryFp)
    {
        var globalObj = _runtime.GlobalObject;
        var globalEnv = _runtime.GlobalEnvironment;

        while (_fp > entryFp)
        {
            try
            {
                ref var frame = ref _frames[_fp - 1];
                var chunk = frame.Chunk;
                var code = chunk.Code;
                var constants = chunk.Constants;
                var getCaches = chunk.GetCaches;
                var setCaches = chunk.SetCaches;
                var globalCaches = chunk.GlobalCaches;
                var baseSlot = frame.BaseSlot;
                var ip = frame.Ip;

                while (true)
                {
                    var instr = code[ip++];
                    switch (instr.Op)
                    {
                        // ---------- Constants & Literals ----------
                        case JsOpCode.LoadConst:
                            _stack[_sp++] = constants[instr.A];
                            break;

                        case JsOpCode.LoadJsonConst:
                            frame.Ip = ip;
                            _stack[_sp++] = _runtime.ParseJson(constants[instr.A].StringValue!);
                            break;

                        case JsOpCode.LoadUndefined:
                            _stack[_sp++] = JsValue.Undefined;
                            break;

                        case JsOpCode.LoadNull:
                            _stack[_sp++] = JsValue.Null;
                            break;

                        case JsOpCode.LoadTrue:
                            _stack[_sp++] = JsValue.True;
                            break;

                        case JsOpCode.LoadFalse:
                            _stack[_sp++] = JsValue.False;
                            break;

                        case JsOpCode.LoadInt:
                            _stack[_sp++] = JsValue.FromNumber(instr.A);
                            break;

                        case JsOpCode.LoadThis:
                            _stack[_sp++] = frame.ThisArg;
                            break;

                        case JsOpCode.LoadSuper:
                            _stack[_sp++] = frame.SuperClass ?? JsValue.Undefined;
                            break;

                        case JsOpCode.LoadCallee:
                            _stack[_sp++] = frame.Callee is not null ? JsValue.FromFunction(frame.Callee) : JsValue.Undefined;
                            break;

                        case JsOpCode.NewRegex:
                            _stack[_sp++] = _runtime.CreateRegExp(constants[instr.A].StringValue!, constants[instr.B].StringValue!);
                            break;

                        // ---------- Stack Manipulation ----------
                        case JsOpCode.Pop:
                            _sp--;
                            break;

                        case JsOpCode.Dup:
                            _stack[_sp] = _stack[_sp - 1];
                            _sp++;
                            break;

                        case JsOpCode.Dup2:
                            _stack[_sp] = _stack[_sp - 2];
                            _stack[_sp + 1] = _stack[_sp - 1];
                            _sp += 2;
                            break;

                        case JsOpCode.Swap:
                        {
                            var tmp = _stack[_sp - 1];
                            _stack[_sp - 1] = _stack[_sp - 2];
                            _stack[_sp - 2] = tmp;
                            break;
                        }

                        // ---------- Locals, Cells, Upvalues, Globals ----------
                        case JsOpCode.LoadLocal:
                            _stack[_sp++] = _stack[baseSlot + instr.A];
                            break;

                        case JsOpCode.StoreLocal:
                            _stack[baseSlot + instr.A] = _stack[_sp - 1];
                            break;

                        case JsOpCode.StoreLocalPop:
                            _stack[baseSlot + instr.A] = _stack[--_sp];
                            break;

                        case JsOpCode.InitLocal:
                            _stack[baseSlot + instr.A] = _stack[--_sp];
                            break;

                        case JsOpCode.InitLocalCell:
                        {
                            var val = _stack[--_sp];
                            var isConst = instr.B != 0;
                            var existing = frame.Cells![instr.A];
                            if (existing is not null && !existing.Initialized)
                            {
                                existing.Value = val;
                                existing.IsConst = isConst;
                                existing.Initialized = true;
                            }
                            else
                            {
                                frame.Cells[instr.A] = new JsVmCell(val, isConst, initialized: true);
                            }

                            break;
                        }

                        case JsOpCode.LoadLocalCell:
                        {
                            var cell = frame.Cells![instr.A];
                            _stack[_sp++] = cell is not null ? cell.Value : JsValue.Undefined;
                            break;
                        }

                        case JsOpCode.StoreLocalCell:
                        {
                            var cell = frame.Cells![instr.A] ??= new JsVmCell(JsValue.Undefined, isConst: false, initialized: false);
                            if (cell.IsConst)
                            {
                                frame.Ip = ip;
                                throw _runtime.CreateJsException("TypeError", "Assignment to constant variable.");
                            }

                            cell.Value = _stack[_sp - 1];
                            break;
                        }

                        case JsOpCode.StoreLocalCellPop:
                        {
                            var cell = frame.Cells![instr.A] ??= new JsVmCell(JsValue.Undefined, isConst: false, initialized: false);
                            if (cell.IsConst)
                            {
                                frame.Ip = ip;
                                throw _runtime.CreateJsException("TypeError", "Assignment to constant variable.");
                            }

                            cell.Value = _stack[--_sp];
                            break;
                        }

                        case JsOpCode.LoadUpvalue:
                            _stack[_sp++] = frame.Upvalues![instr.A].Value;
                            break;

                        case JsOpCode.StoreUpvalue:
                        {
                            var cell = frame.Upvalues![instr.A];
                            if (cell.IsConst)
                            {
                                frame.Ip = ip;
                                throw _runtime.CreateJsException("TypeError", "Assignment to constant variable.");
                            }

                            cell.Value = _stack[_sp - 1];
                            break;
                        }

                        case JsOpCode.StoreUpvaluePop:
                        {
                            var cell = frame.Upvalues![instr.A];
                            if (cell.IsConst)
                            {
                                frame.Ip = ip;
                                throw _runtime.CreateJsException("TypeError", "Assignment to constant variable.");
                            }

                            cell.Value = _stack[--_sp];
                            break;
                        }

                        case JsOpCode.LoadGlobalIC:
                        {
                            ref var gc = ref globalCaches[instr.A];
                            var envVer = globalEnv.GlobalEnvVersion;
                            if (gc.CheckedEnvVersion == envVer && gc.TryGet(globalObj, out var fastGlobal))
                            {
                                _stack[_sp++] = fastGlobal;
                            }
                            else if (globalEnv.OwnBindingCount > 0 && globalEnv.TryGetOwnBinding(gc.Name, out var lexVal))
                            {
                                _stack[_sp++] = lexVal;
                            }
                            else if (gc.TryGet(globalObj, out var fastGlobal2))
                            {
                                gc.CheckedEnvVersion = envVer;
                                _stack[_sp++] = fastGlobal2;
                            }
                            else
                            {
                                frame.Ip = ip;
                                _stack[_sp++] = LoadGlobalSlow(ref gc, envVer);
                            }

                            break;
                        }

                        case JsOpCode.StoreGlobalIC:
                        {
                            ref var gc = ref globalCaches[instr.A];
                            var val = _stack[_sp - 1];
                            var envVer = globalEnv.GlobalEnvVersion;
                            if (gc.CheckedEnvVersion == envVer && gc.TrySet(globalObj, val))
                            {
                                break;
                            }

                            if (globalEnv.OwnBindingCount > 0 && globalEnv.TrySetOwnBinding(gc.Name, val, _runtime))
                            {
                                break;
                            }

                            if (gc.TrySet(globalObj, val))
                            {
                                gc.CheckedEnvVersion = envVer;
                                break;
                            }

                            frame.Ip = ip;
                            StoreGlobalSlow(ref gc, val, envVer);
                            break;
                        }

                        case JsOpCode.StoreGlobalICPop:
                        {
                            ref var gc = ref globalCaches[instr.A];
                            var val = _stack[--_sp];
                            var envVer = globalEnv.GlobalEnvVersion;
                            if (gc.CheckedEnvVersion == envVer && gc.TrySet(globalObj, val))
                            {
                                break;
                            }

                            if (globalEnv.OwnBindingCount > 0 && globalEnv.TrySetOwnBinding(gc.Name, val, _runtime))
                            {
                                break;
                            }

                            if (gc.TrySet(globalObj, val))
                            {
                                gc.CheckedEnvVersion = envVer;
                                break;
                            }

                            frame.Ip = ip;
                            StoreGlobalSlow(ref gc, val, envVer);
                            break;
                        }

                        case JsOpCode.DefineGlobalVar:
                        {
                            var name = chunk.Names[instr.A];
                            if (instr.B == 0)
                            {
                                var val = _stack[--_sp];
                                frame.Ip = ip;
                                globalObj.SetProperty(name, val, _runtime);
                            }
                            else if (!globalObj.HasOwnProperty(name))
                            {
                                globalObj.SetProperty(name, JsValue.Undefined, _runtime);
                            }

                            break;
                        }

                        case JsOpCode.DeclareGlobalLet:
                        {
                            var name = chunk.Names[instr.A];
                            var val = _stack[--_sp];
                            globalEnv.DefineLet(name, val, isConst: instr.B != 0);
                            break;
                        }

                        case JsOpCode.TypeOfGlobal:
                        {
                            ref var gc = ref globalCaches[instr.A];
                            JsValue val;
                            if (globalEnv.OwnBindingCount > 0 && globalEnv.TryGetOwnBinding(gc.Name, out val))
                            {
                                _stack[_sp++] = JsValue.FromString(val.TypeOf());
                            }
                            else if (gc.TryGet(globalObj, out val))
                            {
                                _stack[_sp++] = JsValue.FromString(val.TypeOf());
                            }
                            else if (gc.Name == "undefined")
                            {
                                _stack[_sp++] = JsValue.FromString("undefined");
                            }
                            else if (globalObj.HasProperty(gc.Name))
                            {
                                frame.Ip = ip;
                                val = globalObj.GetProperty(gc.Name, _runtime);
                                gc.Update(globalObj);
                                _stack[_sp++] = JsValue.FromString(val.TypeOf());
                            }
                            else
                            {
                                _stack[_sp++] = JsValue.FromString("undefined");
                            }

                            break;
                        }

                        // ---------- Specialized Hot-Loop Ops ----------
                        case JsOpCode.IncLocal:
                        {
                            var slot = baseSlot + instr.A;
                            var cur = _stack[slot];
                            _stack[slot] = cur.IsNumber
                                ? JsValue.FromNumber(cur.NumberValue + instr.B)
                                : JsValue.FromNumber(cur.ToNumber() + instr.B);
                            break;
                        }

                        case JsOpCode.IncLocalCell:
                        {
                            var cell = frame.Cells![instr.A] ??= new JsVmCell(JsValue.Undefined, isConst: false, initialized: false);
                            if (cell.IsConst)
                            {
                                frame.Ip = ip;
                                throw _runtime.CreateJsException("TypeError", "Assignment to constant variable.");
                            }

                            cell.Value = cell.Value.IsNumber
                                ? JsValue.FromNumber(cell.Value.NumberValue + instr.B)
                                : JsValue.FromNumber(cell.Value.ToNumber() + instr.B);
                            break;
                        }

                        case JsOpCode.AddLocal:
                        {
                            var dstSlot = baseSlot + instr.A;
                            var l = _stack[dstSlot];
                            var r = _stack[baseSlot + instr.B];
                            if (l.IsNumber && r.IsNumber)
                            {
                                _stack[dstSlot] = JsValue.FromNumber(l.NumberValue + r.NumberValue);
                            }
                            else if (l.StringValue is { } ls && r.StringValue is { } rs)
                            {
                                _stack[dstSlot] = JsValue.FromString(ls + rs);
                            }
                            else
                            {
                                frame.Ip = ip;
                                _stack[dstSlot] = AddSlow(l, r);
                            }

                            break;
                        }

                        case JsOpCode.JumpIfLocalLessLocal:
                        {
                            var l = _stack[baseSlot + (instr.A & 0xFFFF)];
                            var r = _stack[baseSlot + (instr.A >>> 16)];
                            var cond = (l.IsNumber && r.IsNumber)
                                ? l.NumberValue < r.NumberValue
                                : CompareLess(l, r);
                            if (cond)
                            {
                                if (instr.B < ip) _runtime.TickStep();
                                ip = instr.B;
                            }

                            break;
                        }

                        case JsOpCode.JumpIfLocalLessConst:
                        {
                            var l = _stack[baseSlot + (instr.A & 0xFFFF)];
                            var r = constants[instr.A >>> 16];
                            var cond = (l.IsNumber && r.IsNumber)
                                ? l.NumberValue < r.NumberValue
                                : CompareLess(l, r);
                            if (cond)
                            {
                                if (instr.B < ip) _runtime.TickStep();
                                ip = instr.B;
                            }

                            break;
                        }

                        case JsOpCode.GetElemLocal:
                        {
                            var objVal = _stack[baseSlot + (instr.A & 0xFFFF)];
                            var keyVal = _stack[baseSlot + (instr.A >>> 16)];
                            if (keyVal.IsNumber)
                            {
                                var d = keyVal.NumberValue;
                                var idx = (int)d;
                                if (idx >= 0 && idx == d)
                                {
                                    if (objVal.ArrayValue is { } arr)
                                    {
                                        var span = CollectionsMarshal.AsSpan(arr.Items);
                                        _stack[_sp++] = (uint)idx < (uint)span.Length ? span[idx] : JsValue.Undefined;
                                        break;
                                    }

                                    if (objVal.ObjectValue is JsTypedArray ta)
                                    {
                                        _stack[_sp++] = idx < ta.Length ? JsValue.FromNumber(ta.GetElement(idx)) : JsValue.Undefined;
                                        break;
                                    }

                                    if (objVal.StringValue is { } s)
                                    {
                                        _stack[_sp++] = idx < s.Length ? JsValue.FromString(s[idx].ToString()) : JsValue.Undefined;
                                        break;
                                    }
                                }
                            }

                            frame.Ip = ip;
                            if (objVal.IsNullOrUndefined)
                            {
                                throw _runtime.CreateJsException("TypeError", $"Cannot read properties of {(objVal.IsNull ? "null" : "undefined")}");
                            }

                            _stack[_sp++] = _runtime.GetMemberValue(objVal, _runtime.ToPropertyKey(keyVal));
                            break;
                        }

                        case JsOpCode.SetElemLocalPop:
                        {
                            var val = _stack[--_sp];
                            var objVal = _stack[baseSlot + (instr.A & 0xFFFF)];
                            var keyVal = _stack[baseSlot + (instr.A >>> 16)];
                            if (keyVal.IsNumber)
                            {
                                var d = keyVal.NumberValue;
                                var idx = (int)d;
                                if (idx >= 0 && idx == d)
                                {
                                    if (objVal.ArrayValue is { } arr)
                                    {
                                        var items = arr.Items;
                                        var span = CollectionsMarshal.AsSpan(items);
                                        if ((uint)idx < (uint)span.Length)
                                        {
                                            span[idx] = val;
                                        }
                                        else if (idx == items.Count)
                                        {
                                            items.Add(val);
                                        }
                                        else
                                        {
                                            while (items.Count < idx) items.Add(JsValue.Undefined);
                                            items.Add(val);
                                        }

                                        break;
                                    }

                                    if (objVal.ObjectValue is JsTypedArray ta)
                                    {
                                        if (idx < ta.Length) ta.SetElement(idx, val.ToNumber());
                                        break;
                                    }
                                }
                            }

                            frame.Ip = ip;
                            if (objVal.AsObject is not { } targetObj)
                            {
                                throw _runtime.CreateJsException("TypeError", "Cannot set property of null or undefined.");
                            }

                            targetObj.SetProperty(_runtime.ToPropertyKey(keyVal), val, _runtime);
                            break;
                        }

                        case JsOpCode.LoadLocalPropIC:
                        {
                            ref var cache = ref getCaches[instr.B];
                            var target = _stack[baseSlot + instr.A];
                            if (target.ObjectValue is { } targetObj && cache.TryGet(targetObj, out var fastVal))
                            {
                                _stack[_sp++] = fastVal;
                            }
                            else
                            {
                                frame.Ip = ip;
                                _stack[_sp++] = GetPropSlow(target, ref cache);
                            }

                            break;
                        }

                        case JsOpCode.SetLocalPropICPop:
                        {
                            var val = _stack[--_sp];
                            ref var cache = ref setCaches[instr.B];
                            var target = _stack[baseSlot + instr.A];
                            if (target.ObjectValue is { } targetObj && cache.TrySet(targetObj, val))
                            {
                                break;
                            }

                            frame.Ip = ip;
                            SetPropSlow(target, val, ref cache);
                            break;
                        }

                        case JsOpCode.JumpIfLess:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[--_sp];
                            var cond = (l.IsNumber && r.IsNumber)
                                ? l.NumberValue < r.NumberValue
                                : CompareLess(l, r);
                            if (cond)
                            {
                                if (instr.A < ip) _runtime.TickStep();
                                ip = instr.A;
                            }

                            break;
                        }

                        case JsOpCode.JumpIfLessOrEqual:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[--_sp];
                            var cond = (l.IsNumber && r.IsNumber)
                                ? l.NumberValue <= r.NumberValue
                                : CompareLessOrEqual(l, r);
                            if (cond)
                            {
                                if (instr.A < ip) _runtime.TickStep();
                                ip = instr.A;
                            }

                            break;
                        }

                        case JsOpCode.JumpIfGreater:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[--_sp];
                            var cond = (l.IsNumber && r.IsNumber)
                                ? l.NumberValue > r.NumberValue
                                : CompareGreater(l, r);
                            if (cond)
                            {
                                if (instr.A < ip) _runtime.TickStep();
                                ip = instr.A;
                            }

                            break;
                        }

                        case JsOpCode.JumpIfGreaterOrEqual:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[--_sp];
                            var cond = (l.IsNumber && r.IsNumber)
                                ? l.NumberValue >= r.NumberValue
                                : CompareGreaterOrEqual(l, r);
                            if (cond)
                            {
                                if (instr.A < ip) _runtime.TickStep();
                                ip = instr.A;
                            }

                            break;
                        }

                        // ---------- Binary / Comparison / Unary ----------
                        case JsOpCode.Add:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            if (l.IsNumber && r.IsNumber)
                            {
                                _stack[_sp - 1] = JsValue.FromNumber(l.NumberValue + r.NumberValue);
                            }
                            else if (l.StringValue is { } ls && r.StringValue is { } rs)
                            {
                                _stack[_sp - 1] = JsValue.FromString(ls + rs);
                            }
                            else
                            {
                                frame.Ip = ip;
                                _stack[_sp - 1] = AddSlow(l, r);
                            }

                            break;
                        }

                        case JsOpCode.Sub:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromNumber(
                                (l.IsNumber ? l.NumberValue : l.ToNumber()) -
                                (r.IsNumber ? r.NumberValue : r.ToNumber()));
                            break;
                        }

                        case JsOpCode.Mul:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromNumber(
                                (l.IsNumber ? l.NumberValue : l.ToNumber()) *
                                (r.IsNumber ? r.NumberValue : r.ToNumber()));
                            break;
                        }

                        case JsOpCode.Div:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromNumber(
                                (l.IsNumber ? l.NumberValue : l.ToNumber()) /
                                (r.IsNumber ? r.NumberValue : r.ToNumber()));
                            break;
                        }

                        case JsOpCode.Mod:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromNumber(
                                (l.IsNumber ? l.NumberValue : l.ToNumber()) %
                                (r.IsNumber ? r.NumberValue : r.ToNumber()));
                            break;
                        }

                        case JsOpCode.Exp:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromNumber(Math.Pow(l.ToNumber(), r.ToNumber()));
                            break;
                        }

                        case JsOpCode.BitAnd:
                        {
                            var r = _stack[--_sp];
                            _stack[_sp - 1] = JsValue.FromNumber(_stack[_sp - 1].ToInt32() & r.ToInt32());
                            break;
                        }

                        case JsOpCode.BitOr:
                        {
                            var r = _stack[--_sp];
                            _stack[_sp - 1] = JsValue.FromNumber(_stack[_sp - 1].ToInt32() | r.ToInt32());
                            break;
                        }

                        case JsOpCode.BitXor:
                        {
                            var r = _stack[--_sp];
                            _stack[_sp - 1] = JsValue.FromNumber(_stack[_sp - 1].ToInt32() ^ r.ToInt32());
                            break;
                        }

                        case JsOpCode.Shl:
                        {
                            var r = _stack[--_sp];
                            _stack[_sp - 1] = JsValue.FromNumber(_stack[_sp - 1].ToInt32() << (r.ToInt32() & 0x1F));
                            break;
                        }

                        case JsOpCode.Shr:
                        {
                            var r = _stack[--_sp];
                            _stack[_sp - 1] = JsValue.FromNumber(_stack[_sp - 1].ToInt32() >> (r.ToInt32() & 0x1F));
                            break;
                        }

                        case JsOpCode.Ushr:
                        {
                            var r = _stack[--_sp];
                            _stack[_sp - 1] = JsValue.FromNumber(_stack[_sp - 1].ToUInt32() >> (r.ToInt32() & 0x1F));
                            break;
                        }

                        case JsOpCode.Neg:
                        {
                            var v = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromNumber(-(v.IsNumber ? v.NumberValue : v.ToNumber()));
                            break;
                        }

                        case JsOpCode.Pos:
                        {
                            var v = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromNumber(v.IsNumber ? v.NumberValue : v.ToNumber());
                            break;
                        }

                        case JsOpCode.Not:
                            _stack[_sp - 1] = JsValue.FromBoolean(!_stack[_sp - 1].ToBoolean());
                            break;

                        case JsOpCode.BitNot:
                            _stack[_sp - 1] = JsValue.FromNumber(~_stack[_sp - 1].ToInt32());
                            break;

                        case JsOpCode.TypeOf:
                            _stack[_sp - 1] = JsValue.FromString(_stack[_sp - 1].TypeOf());
                            break;

                        case JsOpCode.Void:
                            _stack[_sp - 1] = JsValue.Undefined;
                            break;

                        case JsOpCode.Lt:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromBoolean(
                                (l.IsNumber && r.IsNumber)
                                    ? l.NumberValue < r.NumberValue
                                    : CompareLess(l, r));
                            break;
                        }

                        case JsOpCode.Lte:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromBoolean(
                                (l.IsNumber && r.IsNumber)
                                    ? l.NumberValue <= r.NumberValue
                                    : CompareLessOrEqual(l, r));
                            break;
                        }

                        case JsOpCode.Gt:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromBoolean(
                                (l.IsNumber && r.IsNumber)
                                    ? l.NumberValue > r.NumberValue
                                    : CompareGreater(l, r));
                            break;
                        }

                        case JsOpCode.Gte:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            _stack[_sp - 1] = JsValue.FromBoolean(
                                (l.IsNumber && r.IsNumber)
                                    ? l.NumberValue >= r.NumberValue
                                    : CompareGreaterOrEqual(l, r));
                            break;
                        }

                        case JsOpCode.Eq:
                        {
                            var r = _stack[--_sp];
                            _stack[_sp - 1] = JsValue.FromBoolean(JsValue.AbstractEquals(_stack[_sp - 1], r));
                            break;
                        }

                        case JsOpCode.Neq:
                        {
                            var r = _stack[--_sp];
                            _stack[_sp - 1] = JsValue.FromBoolean(!JsValue.AbstractEquals(_stack[_sp - 1], r));
                            break;
                        }

                        case JsOpCode.StrictEq:
                        {
                            var r = _stack[--_sp];
                            _stack[_sp - 1] = JsValue.FromBoolean(JsValue.StrictEquals(_stack[_sp - 1], r));
                            break;
                        }

                        case JsOpCode.StrictNeq:
                        {
                            var r = _stack[--_sp];
                            _stack[_sp - 1] = JsValue.FromBoolean(!JsValue.StrictEquals(_stack[_sp - 1], r));
                            break;
                        }

                        case JsOpCode.In:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            frame.Ip = ip;
                            if (r.AsObject is null)
                            {
                                throw _runtime.CreateJsException("TypeError", "Cannot use 'in' operator to search in a non-object.");
                            }

                            var propKey = _runtime.ToPropertyKey(l);
                            bool has;
                            if (r.AsObject is JsProxy proxy)
                            {
                                has = proxy.HasPropertyWithRuntime(propKey, _runtime);
                            }
                            else
                            {
                                has = r.AsObject.HasProperty(propKey);
                                if (!has && r.AsObject.Prototype is null && r.Kind is JsValueKind.NativeFunction or JsValueKind.Function)
                                {
                                    has = _runtime.FunctionPrototype.HasProperty(propKey);
                                }
                            }
                            _stack[_sp - 1] = JsValue.FromBoolean(has);
                            break;
                        }

                        case JsOpCode.InstanceOf:
                        {
                            var r = _stack[--_sp];
                            var l = _stack[_sp - 1];
                            frame.Ip = ip;
                            _stack[_sp - 1] = JsValue.FromBoolean(_runtime.IsInstanceOf(l, r));
                            break;
                        }

                        // ---------- Control Flow ----------
                        case JsOpCode.Jump:
                            if (instr.A < ip) _runtime.TickStep();
                            ip = instr.A;
                            break;

                        case JsOpCode.JumpIfFalse:
                            if (!_stack[--_sp].ToBoolean())
                            {
                                if (instr.A < ip) _runtime.TickStep();
                                ip = instr.A;
                            }

                            break;

                        case JsOpCode.JumpIfTrue:
                            if (_stack[--_sp].ToBoolean())
                            {
                                if (instr.A < ip) _runtime.TickStep();
                                ip = instr.A;
                            }

                            break;

                        case JsOpCode.JumpIfNullish:
                            if (_stack[--_sp].IsNullOrUndefined)
                            {
                                if (instr.A < ip) _runtime.TickStep();
                                ip = instr.A;
                            }

                            break;

                        case JsOpCode.JumpIfNotNullish:
                            if (!_stack[--_sp].IsNullOrUndefined)
                            {
                                if (instr.A < ip) _runtime.TickStep();
                                ip = instr.A;
                            }

                            break;

                        case JsOpCode.JumpUnwind:
                        {
                            frame.Ip = ip;
                            var nextIp = BeginJumpUnwind(instr.A, instr.B);
                            if (nextIp < ip) _runtime.TickStep();
                            ip = nextIp;
                            frame.Ip = ip;
                            break;
                        }

                        case JsOpCode.Return:
                        {
                            var retVal = _stack[--_sp];
                            frame.Ip = ip;
                            if (CompleteReturn(retVal, entryFp, out var finalVal))
                            {
                                return finalVal;
                            }

                            goto ReloadFrame;
                        }

                        case JsOpCode.Throw:
                        {
                            var thrown = _stack[--_sp];
                            frame.Ip = ip;
                            throw new JsException(thrown);
                        }

                        case JsOpCode.ThrowConstError:
                            frame.Ip = ip;
                            throw _runtime.CreateJsException("TypeError", "Assignment to constant variable.");

                        // ---------- Properties & Elements ----------
                        case JsOpCode.GetPropIC:
                        {
                            ref var cache = ref getCaches[instr.A];
                            var target = _stack[_sp - 1];
                            if (target.ObjectValue is { } targetObj && cache.TryGet(targetObj, out var fastVal))
                            {
                                _stack[_sp - 1] = fastVal;
                            }
                            else
                            {
                                frame.Ip = ip;
                                _stack[_sp - 1] = GetPropSlow(target, ref cache);
                            }

                            break;
                        }

                        case JsOpCode.GetPropOptionalIC:
                        {
                            var target = _stack[_sp - 1];
                            if (target.IsNullOrUndefined)
                            {
                                _stack[_sp - 1] = JsValue.Undefined;
                            }
                            else
                            {
                                ref var cache = ref getCaches[instr.A];
                                if (target.ObjectValue is { } targetObj && cache.TryGet(targetObj, out var fastVal))
                                {
                                    _stack[_sp - 1] = fastVal;
                                }
                                else
                                {
                                    frame.Ip = ip;
                                    _stack[_sp - 1] = GetPropSlow(target, ref cache);
                                }
                            }

                            break;
                        }

                        case JsOpCode.SetPropIC:
                        {
                            var val = _stack[--_sp];
                            var target = _stack[_sp - 1];
                            ref var cache = ref setCaches[instr.A];
                            if (target.ObjectValue is { } targetObj && cache.TrySet(targetObj, val))
                            {
                                _stack[_sp - 1] = val;
                            }
                            else
                            {
                                frame.Ip = ip;
                                SetPropSlow(target, val, ref cache);
                                _stack[_sp - 1] = val;
                            }

                            break;
                        }

                        case JsOpCode.GetElem:
                        {
                            var keyVal = _stack[--_sp];
                            var objVal = _stack[_sp - 1];
                            if (keyVal.IsNumber)
                            {
                                var d = keyVal.NumberValue;
                                var idx = (int)d;
                                if (idx >= 0 && idx == d)
                                {
                                    if (objVal.ArrayValue is { } arr)
                                    {
                                        var span = CollectionsMarshal.AsSpan(arr.Items);
                                        _stack[_sp - 1] = (uint)idx < (uint)span.Length ? span[idx] : JsValue.Undefined;
                                        break;
                                    }

                                    if (objVal.ObjectValue is JsTypedArray ta)
                                    {
                                        _stack[_sp - 1] = idx < ta.Length ? JsValue.FromNumber(ta.GetElement(idx)) : JsValue.Undefined;
                                        break;
                                    }

                                    if (objVal.StringValue is { } s)
                                    {
                                        _stack[_sp - 1] = idx < s.Length ? JsValue.FromString(s[idx].ToString()) : JsValue.Undefined;
                                        break;
                                    }
                                }
                            }

                            frame.Ip = ip;
                            if (objVal.IsNullOrUndefined)
                            {
                                throw _runtime.CreateJsException("TypeError", $"Cannot read properties of {(objVal.IsNull ? "null" : "undefined")}");
                            }

                            _stack[_sp - 1] = _runtime.GetMemberValue(objVal, _runtime.ToPropertyKey(keyVal));
                            break;
                        }

                        case JsOpCode.GetElemOptional:
                        {
                            var keyVal = _stack[--_sp];
                            var objVal = _stack[_sp - 1];
                            if (objVal.IsNullOrUndefined)
                            {
                                _stack[_sp - 1] = JsValue.Undefined;
                            }
                            else if (objVal.ArrayValue is { } arr && keyVal.IsNumber)
                            {
                                var d = keyVal.NumberValue;
                                var idx = (int)d;
                                if (idx >= 0 && idx == d)
                                {
                                    var span = CollectionsMarshal.AsSpan(arr.Items);
                                    _stack[_sp - 1] = (uint)idx < (uint)span.Length ? span[idx] : JsValue.Undefined;
                                    break;
                                }

                                frame.Ip = ip;
                                _stack[_sp - 1] = _runtime.GetMemberValue(objVal, _runtime.ToPropertyKey(keyVal));
                            }
                            else
                            {
                                frame.Ip = ip;
                                _stack[_sp - 1] = _runtime.GetMemberValue(objVal, _runtime.ToPropertyKey(keyVal));
                            }

                            break;
                        }

                        case JsOpCode.SetElem:
                        {
                            var val = _stack[--_sp];
                            var keyVal = _stack[--_sp];
                            var objVal = _stack[_sp - 1];
                            if (keyVal.IsNumber)
                            {
                                var d = keyVal.NumberValue;
                                var idx = (int)d;
                                if (idx >= 0 && idx == d)
                                {
                                    if (objVal.ArrayValue is { } arr)
                                    {
                                        var items = arr.Items;
                                        var span = CollectionsMarshal.AsSpan(items);
                                        if ((uint)idx < (uint)span.Length)
                                        {
                                            span[idx] = val;
                                        }
                                        else if (idx == items.Count)
                                        {
                                            items.Add(val);
                                        }
                                        else
                                        {
                                            while (items.Count < idx) items.Add(JsValue.Undefined);
                                            items.Add(val);
                                        }

                                        _stack[_sp - 1] = val;
                                        break;
                                    }

                                    if (objVal.ObjectValue is JsTypedArray ta)
                                    {
                                        if (idx < ta.Length) ta.SetElement(idx, val.ToNumber());
                                        _stack[_sp - 1] = val;
                                        break;
                                    }
                                }
                            }

                            frame.Ip = ip;
                            if (objVal.AsObject is not { } targetObj)
                            {
                                throw _runtime.CreateJsException("TypeError", "Cannot set property of null or undefined.");
                            }

                            targetObj.SetProperty(_runtime.ToPropertyKey(keyVal), val, _runtime);
                            _stack[_sp - 1] = val;
                            break;
                        }

                        case JsOpCode.GetSuperProp:
                        {
                            frame.Ip = ip;
                            var key = instr.A >= 0 ? chunk.Names[instr.A] : _runtime.ToPropertyKey(_stack[--_sp]);
                            var superProto = frame.SuperClass?.AsObject?.GetProperty("prototype", _runtime).AsObject;
                            _stack[_sp++] = superProto is not null
                                ? superProto.GetProperty(key, _runtime, frame.ThisArg)
                                : JsValue.Undefined;
                            break;
                        }

                        case JsOpCode.DeleteProp:
                        {
                            var target = _stack[_sp - 1];
                            var key = chunk.Names[instr.A];
                            frame.Ip = ip;
                            if (target.AsObject is JsProxy proxy)
                            {
                                _stack[_sp - 1] = JsValue.FromBoolean(proxy.DeletePropertyWithRuntime(key, _runtime));
                            }
                            else if (target.AsObject is { } obj)
                            {
                                _stack[_sp - 1] = JsValue.FromBoolean(obj.DeleteProperty(key));
                            }
                            else
                            {
                                _stack[_sp - 1] = JsValue.True;
                            }

                            break;
                        }

                        case JsOpCode.DeleteElem:
                        {
                            var keyVal = _stack[--_sp];
                            var target = _stack[_sp - 1];
                            frame.Ip = ip;
                            var key = _runtime.ToPropertyKey(keyVal);
                            if (target.AsObject is JsProxy proxy)
                            {
                                _stack[_sp - 1] = JsValue.FromBoolean(proxy.DeletePropertyWithRuntime(key, _runtime));
                            }
                            else if (target.AsObject is { } obj)
                            {
                                _stack[_sp - 1] = JsValue.FromBoolean(obj.DeleteProperty(key));
                            }
                            else
                            {
                                _stack[_sp - 1] = JsValue.True;
                            }

                            break;
                        }

                        // ---------- Calls & Closures ----------
                        case JsOpCode.CreateClosure:
                            _stack[_sp++] = JsValue.FromFunction(CreateClosureFunction(chunk.NestedChunks[instr.A], ref frame));
                            break;

                        case JsOpCode.Call:
                        {
                            var argc = instr.A;
                            var callBase = _sp - 1 - argc;
                            var callee = _stack[callBase];
                            frame.Ip = ip;
                            if (DispatchCall(callee, JsValue.Undefined, callBase, callBase + 1, argc, isConstruct: false))
                            {
                                goto ReloadFrame;
                            }

                            break;
                        }

                        case JsOpCode.CallOptional:
                        {
                            var argc = instr.A;
                            var callBase = _sp - 1 - argc;
                            var callee = _stack[callBase];
                            if (callee.IsNullOrUndefined)
                            {
                                _sp = callBase;
                                _stack[_sp++] = JsValue.Undefined;
                                break;
                            }

                            frame.Ip = ip;
                            if (DispatchCall(callee, JsValue.Undefined, callBase, callBase + 1, argc, isConstruct: false))
                            {
                                goto ReloadFrame;
                            }

                            break;
                        }

                        case JsOpCode.CallWithThis:
                        {
                            var argc = instr.A;
                            var callBase = _sp - 2 - argc;
                            var thisArg = _stack[callBase];
                            var callee = _stack[callBase + 1];
                            frame.Ip = ip;
                            if (DispatchCall(callee, thisArg, callBase, callBase + 2, argc, isConstruct: false))
                            {
                                goto ReloadFrame;
                            }

                            break;
                        }

                        case JsOpCode.CallWithThisOptional:
                        {
                            var argc = instr.A;
                            var callBase = _sp - 2 - argc;
                            var thisArg = _stack[callBase];
                            var callee = _stack[callBase + 1];
                            if (callee.IsNullOrUndefined)
                            {
                                _sp = callBase;
                                _stack[_sp++] = JsValue.Undefined;
                                break;
                            }

                            frame.Ip = ip;
                            if (DispatchCall(callee, thisArg, callBase, callBase + 2, argc, isConstruct: false))
                            {
                                goto ReloadFrame;
                            }

                            break;
                        }

                        case JsOpCode.CallMethodIC:
                        {
                            var argc = instr.B;
                            var callBase = _sp - 1 - argc;
                            var receiver = _stack[callBase];
                            ref var cache = ref getCaches[instr.A];
                            JsValue method;
                            if (receiver.ObjectValue is { } recvObj && cache.TryGet(recvObj, out method))
                            {
                                // Fast PIC hit
                            }
                            else
                            {
                                frame.Ip = ip;
                                method = GetPropSlow(receiver, ref cache);
                            }

                            frame.Ip = ip;
                            if (method.IsNullOrUndefined)
                            {
                                throw _runtime.CreateJsException("TypeError", $"{cache.Key} is not a function");
                            }

                            if (DispatchCall(method, receiver, callBase, callBase + 1, argc, isConstruct: false))
                            {
                                goto ReloadFrame;
                            }

                            break;
                        }

                        case JsOpCode.CallMethodOptionalIC:
                        {
                            var argc = instr.B;
                            var callBase = _sp - 1 - argc;
                            var receiver = _stack[callBase];
                            if (receiver.IsNullOrUndefined)
                            {
                                _sp = callBase;
                                _stack[_sp++] = JsValue.Undefined;
                                break;
                            }

                            ref var cache = ref getCaches[instr.A];
                            JsValue method;
                            if (receiver.ObjectValue is { } recvObj && cache.TryGet(recvObj, out method))
                            {
                                // Fast PIC hit
                            }
                            else
                            {
                                frame.Ip = ip;
                                method = GetPropSlow(receiver, ref cache);
                            }

                            if (method.IsNullOrUndefined)
                            {
                                _sp = callBase;
                                _stack[_sp++] = JsValue.Undefined;
                                break;
                            }

                            frame.Ip = ip;
                            if (method.IsNullOrUndefined)
                            {
                                throw _runtime.CreateJsException("TypeError", $"{cache.Key} is not a function");
                            }

                            if (DispatchCall(method, receiver, callBase, callBase + 1, argc, isConstruct: false))
                            {
                                goto ReloadFrame;
                            }

                            break;
                        }

                        case JsOpCode.CallSpread:
                        {
                            var argsArrVal = _stack[--_sp];
                            var callee = _stack[--_sp];
                            var thisArg = _stack[--_sp];
                            if (instr.A != 0 && callee.IsNullOrUndefined)
                            {
                                _stack[_sp++] = JsValue.Undefined;
                                break;
                            }

                            frame.Ip = ip;
                            var args = argsArrVal.ArrayValue is { } arr
                                ? arr.Items.ToArray()
                                : _runtime.GetIterableValues(argsArrVal).ToArray();
                            var res = _runtime.Call(callee, thisArg, args);
                            _stack[_sp++] = res;
                            break;
                        }

                        case JsOpCode.Construct:
                        {
                            var argc = instr.A;
                            var callBase = _sp - 1 - argc;
                            var callee = _stack[callBase];
                            frame.Ip = ip;
                            if (DispatchConstruct(callee, callBase, callBase + 1, argc))
                            {
                                goto ReloadFrame;
                            }

                            break;
                        }

                        case JsOpCode.ConstructSpread:
                        {
                            var argsArrVal = _stack[--_sp];
                            var callee = _stack[--_sp];
                            frame.Ip = ip;
                            var args = argsArrVal.ArrayValue is { } arr
                                ? arr.Items.ToArray()
                                : _runtime.GetIterableValues(argsArrVal).ToArray();
                            var res = _runtime.Construct(callee, args);
                            _stack[_sp++] = res;
                            break;
                        }

                        // ---------- Objects, Arrays, Templates, Classes, Iterators, Async, Try ----------
                        case JsOpCode.NewObject:
                            _stack[_sp++] = JsValue.FromObject(new JsObject(_runtime.ObjectPrototype));
                            break;

                        case JsOpCode.NewArray:
                        {
                            var count = instr.A;
                            var arr = new JsArray(count, _runtime.ArrayPrototype);
                            var start = _sp - count;
                            for (var i = 0; i < count; i++)
                            {
                                arr.Items.Add(_stack[start + i]);
                            }

                            _sp = start;
                            _stack[_sp++] = JsValue.FromArray(arr);
                            break;
                        }

                        case JsOpCode.ArrayPush:
                        {
                            var val = _stack[--_sp];
                            _stack[_sp - 1].ArrayValue!.Items.Add(val);
                            break;
                        }

                        case JsOpCode.ArraySpread:
                        {
                            var iterable = _stack[--_sp];
                            var arr = _stack[_sp - 1].ArrayValue!;
                            frame.Ip = ip;
                            if (iterable.IsArray && iterable.ArrayValue is { } srcArr)
                            {
                                arr.Items.AddRange(srcArr.Items);
                            }
                            else
                            {
                                arr.Items.AddRange(_runtime.GetIterableValues(iterable));
                            }

                            break;
                        }

                        case JsOpCode.ObjectSpread:
                        {
                            var src = _stack[--_sp];
                            var dst = _stack[_sp - 1].ObjectValue!;
                            frame.Ip = ip;
                            if (src.AsObject is { } srcObj)
                            {
                                foreach (var k in srcObj.OwnEnumerableKeys())
                                {
                                    dst.SetProperty(k, srcObj.GetProperty(k, _runtime), _runtime);
                                }
                            }

                            break;
                        }

                        case JsOpCode.ObjectRest:
                        {
                            var exclCount = instr.A;
                            var excl = new HashSet<string>(StringComparer.Ordinal);
                            var keysStart = _sp - exclCount;
                            frame.Ip = ip;
                            for (var i = 0; i < exclCount; i++)
                            {
                                excl.Add(_runtime.ToPropertyKey(_stack[keysStart + i]));
                            }

                            _sp = keysStart;
                            var srcVal = _stack[--_sp];
                            var restObj = new JsObject(_runtime.ObjectPrototype);
                            if (srcVal.AsObject is { } srcObj)
                            {
                                foreach (var k in srcObj.OwnEnumerableKeys())
                                {
                                    if (!excl.Contains(k))
                                    {
                                        restObj.DefineValue(k, srcObj.GetProperty(k, _runtime));
                                    }
                                }
                            }

                            _stack[_sp++] = JsValue.FromObject(restObj);
                            break;
                        }

                        case JsOpCode.DefineProp:
                        {
                            var val = _stack[--_sp];
                            string key;
                            if (instr.A >= 0)
                            {
                                key = chunk.Names[instr.A];
                            }
                            else
                            {
                                frame.Ip = ip;
                                key = _runtime.ToPropertyKey(_stack[--_sp]);
                            }

                            _stack[_sp - 1].ObjectValue!.DefineValue(key, val);
                            break;
                        }

                        case JsOpCode.DefineGetter:
                        case JsOpCode.DefineSetter:
                        {
                            var fnVal = _stack[--_sp];
                            string key;
                            if (instr.A >= 0)
                            {
                                key = chunk.Names[instr.A];
                            }
                            else
                            {
                                frame.Ip = ip;
                                key = _runtime.ToPropertyKey(_stack[--_sp]);
                            }

                            _runtime.DefineAccessorOnObject(
                                _stack[_sp - 1].ObjectValue!,
                                key,
                                fnVal,
                                isGetter: instr.Op == JsOpCode.DefineGetter,
                                enumerable: true);
                            break;
                        }

                        case JsOpCode.BuildTemplate:
                        {
                            var count = instr.A;
                            var start = _sp - count;
                            frame.Ip = ip;
                            var sb = new StringBuilder();
                            for (var i = 0; i < count; i++)
                            {
                                sb.Append(_runtime.ToJsString(_stack[start + i]));
                            }

                            _sp = start;
                            _stack[_sp++] = JsValue.FromString(sb.ToString());
                            break;
                        }

                        case JsOpCode.CreateClass:
                        {
                            frame.Ip = ip;
                            JsValue? superVal = instr.A != 0 ? _stack[--_sp] : null;
                            var ctorChunk = chunk.NestedChunks[instr.B];
                            var ctorFn = CreateClosureFunction(ctorChunk, ref frame);
                            ctorFn.IsClassConstructor = true;
                            ctorFn.SuperClass = superVal;

                            var proto = ctorFn.GetProperty("prototype", _runtime).AsObject!;
                            proto.IsPrototypeObject = true;

                            if (superVal is { AsObject: { } superObj })
                            {
                                ctorFn.Prototype = superObj;
                                proto.Prototype = superObj.GetProperty("prototype", _runtime).AsObject ?? _runtime.ObjectPrototype;
                            }

                            _stack[_sp++] = JsValue.FromFunction(ctorFn);
                            break;
                        }

                        case JsOpCode.DefineClassMethod:
                        {
                            var fnVal = _stack[--_sp];
                            string key;
                            if (instr.A >= 0)
                            {
                                key = chunk.Names[instr.A];
                            }
                            else
                            {
                                frame.Ip = ip;
                                key = _runtime.ToPropertyKey(_stack[--_sp]);
                            }

                            var targetObj = _stack[_sp - 1].AsObject!;
                            var ctorFn = _stack[_sp - 2].FunctionValue!;
                            if (fnVal.FunctionValue is { } mfn)
                            {
                                mfn.SuperClass = ctorFn.SuperClass;
                            }

                            if (instr.B == 1)
                            {
                                _runtime.DefineAccessorOnObject(targetObj, key, fnVal, isGetter: true, enumerable: false);
                            }
                            else if (instr.B == 2)
                            {
                                _runtime.DefineAccessorOnObject(targetObj, key, fnVal, isGetter: false, enumerable: false);
                            }
                            else
                            {
                                targetObj.DefineValue(key, fnVal, writable: true, enumerable: false, configurable: true);
                            }

                            break;
                        }

                        case JsOpCode.GetForInKeys:
                        {
                            var target = _stack[_sp - 1];
                            var arr = new JsArray(_runtime.ArrayPrototype);
                            if (target.IsString)
                            {
                                var len = target.StringValue!.Length;
                                for (var i = 0; i < len; i++)
                                {
                                    arr.Items.Add(JsValue.FromString(i.ToString(CultureInfo.InvariantCulture)));
                                }
                            }
                            else if (target.AsObject is { } obj)
                            {
                                foreach (var k in obj.AllEnumerableKeys())
                                {
                                    arr.Items.Add(JsValue.FromString(k));
                                }
                            }

                            _stack[_sp - 1] = JsValue.FromArray(arr);
                            break;
                        }

                        case JsOpCode.GetIterator:
                        {
                            var iterable = _stack[_sp - 1];
                            frame.Ip = ip;
                            var items = _runtime.GetIterableValues(iterable);
                            _stack[_sp - 1] = JsValue.FromObject(new JsObject(null) { NativeHost = new JsVmIterator(items) });
                            break;
                        }

                        case JsOpCode.IteratorNext:
                        {
                            var iterObj = _stack[baseSlot + instr.A].ObjectValue!;
                            var it = (JsVmIterator)iterObj.NativeHost!;
                            if (it.Index < it.Items.Count)
                            {
                                _stack[_sp++] = it.Items[it.Index++];
                            }
                            else
                            {
                                ip = instr.B;
                            }

                            break;
                        }

                        case JsOpCode.IteratorRest:
                        {
                            var iterObj = _stack[baseSlot + instr.A].ObjectValue!;
                            var it = (JsVmIterator)iterObj.NativeHost!;
                            var rest = new JsArray(_runtime.ArrayPrototype);
                            while (it.Index < it.Items.Count)
                            {
                                rest.Items.Add(it.Items[it.Index++]);
                            }

                            _stack[_sp++] = JsValue.FromArray(rest);
                            break;
                        }

                        case JsOpCode.Await:
                        {
                            if (_activeGenerator is { IsAsync: true } asyncGen && _fp - 1 == entryFp)
                            {
                                var awaited = _stack[--_sp];
                                var stackLen = _sp - baseSlot;
                                var snapshot = new JsValue[stackLen];
                                Array.Copy(_stack, baseSlot, snapshot, 0, stackLen);
                                asyncGen.SavedStack = snapshot;
                                asyncGen.SavedIp = ip;
                                asyncGen.SavedCells = frame.Cells;
                                var tryCount = _tryTop - frame.TryBase;
                                if (tryCount > 0)
                                {
                                    var tries = new object[tryCount];
                                    for (var ti = 0; ti < tryCount; ti++)
                                    {
                                        tries[ti] = _tryStack[frame.TryBase + ti];
                                    }
                                    asyncGen.SavedTryEntries = tries;
                                }
                                else
                                {
                                    asyncGen.SavedTryEntries = null;
                                }
                                asyncGen.DidYield = true;
                                asyncGen.IsDelegate = false;
                                asyncGen.YieldedValue = awaited;
                                UnwindTo(entryFp, baseSlot, frame.TryBase);
                                return awaited;
                            }

                            frame.Ip = ip;
                            _stack[_sp - 1] = _runtime.UnwrapPromise(_stack[_sp - 1]);
                            break;
                        }

                        case JsOpCode.Yield:
                        {
                            var yielded = _stack[--_sp];
                            var gen = _activeGenerator;
                            if (gen is { IsAsync: false } && _fp - 1 == entryFp)
                            {
                                var stackLen = _sp - baseSlot;
                                var snapshot = new JsValue[stackLen];
                                Array.Copy(_stack, baseSlot, snapshot, 0, stackLen);
                                gen.SavedStack = snapshot;
                                gen.SavedIp = ip;
                                gen.SavedCells = frame.Cells;
                                var tryCount = _tryTop - frame.TryBase;
                                if (tryCount > 0)
                                {
                                    var tries = new object[tryCount];
                                    for (var ti = 0; ti < tryCount; ti++)
                                    {
                                        tries[ti] = _tryStack[frame.TryBase + ti];
                                    }
                                    gen.SavedTryEntries = tries;
                                }
                                else
                                {
                                    gen.SavedTryEntries = null;
                                }
                                gen.DidYield = true;
                                gen.IsDelegate = instr.A != 0;
                                gen.YieldedValue = yielded;
                                UnwindTo(entryFp, baseSlot, frame.TryBase);
                                return yielded;
                            }
                            _stack[_sp++] = yielded;
                            break;
                        }

                        case JsOpCode.DynamicImport:
                        {
                            var spec = _runtime.ToJsString(_stack[_sp - 1]);
                            var err = _runtime.CreateError("TypeError", $"Dynamic import('{spec}') is not supported.");
                            var p = _runtime.CreatePromise(out _, out var reject);
                            reject(err);
                            _stack[_sp - 1] = p;
                            break;
                        }

                        case JsOpCode.ImportMeta:
                        {
                            var meta = new JsObject(_runtime.ObjectPrototype);
                            meta.SetProperty("url", JsValue.FromString(_runtime.Host.GetUrl?.Invoke() ?? string.Empty));
                            _stack[_sp++] = JsValue.FromObject(meta);
                            break;
                        }

                        case JsOpCode.PushTry:
                        {
                            if (_tryTop >= _tryStack.Length)
                            {
                                GrowTryStack();
                            }

                            ref var te = ref _tryStack[_tryTop++];
                            te.Handler = chunk.ExceptionHandlers[instr.A];
                            te.FrameIndex = _fp - 1;
                            te.InCatch = false;
                            te.InFinally = false;
                            te.Pending = PendingCompletionKind.None;
                            te.PendingValue = JsValue.Undefined;
                            te.PendingJumpIp = 0;
                            te.PendingJumpCount = 0;
                            break;
                        }

                        case JsOpCode.PopTry:
                        {
                            if (instr.A == 0)
                            {
                                _tryStack[--_tryTop] = default;
                            }
                            else
                            {
                                ref var te = ref _tryStack[_tryTop - 1];
                                te.InFinally = true;
                                te.Pending = PendingCompletionKind.None;
                                ip = te.Handler.FinallyIp;
                            }

                            break;
                        }

                        case JsOpCode.EndFinally:
                        {
                            var te = _tryStack[--_tryTop];
                            _tryStack[_tryTop] = default;
                            frame.Ip = ip;
                            switch (te.Pending)
                            {
                                case PendingCompletionKind.None:
                                    break;
                                case PendingCompletionKind.Throw:
                                    throw new JsException(te.PendingValue);
                                case PendingCompletionKind.Return:
                                    if (CompleteReturn(te.PendingValue, entryFp, out var finVal))
                                    {
                                        return finVal;
                                    }

                                    goto ReloadFrame;
                                case PendingCompletionKind.JumpUnwind:
                                    ip = BeginJumpUnwind(te.PendingJumpIp, te.PendingJumpCount);
                                    frame.Ip = ip;
                                    break;
                            }

                            break;
                        }

                        case JsOpCode.LoadArguments:
                        {
                            var raw = frame.RawArgs ?? [];
                            _stack[_sp++] = JsValue.FromArray(new JsArray(raw, _runtime.ArrayPrototype));
                            break;
                        }

                        case JsOpCode.LoadRestArgs:
                        {
                            var raw = frame.RawArgs ?? [];
                            var startIdx = instr.A;
                            var rest = new JsArray(_runtime.ArrayPrototype);
                            for (var i = startIdx; i < raw.Length; i++)
                            {
                                rest.Items.Add(raw[i]);
                            }

                            _stack[_sp++] = JsValue.FromArray(rest);
                            break;
                        }

                        case JsOpCode.FallbackAstStmt:
                        {
                            frame.Ip = ip;
                            var stmt = (JsStmt)chunk.FallbackAst[instr.A];
                            var env = BuildFallbackEnvironment(ref frame);
                            var res = _runtime.ExecStmtFallback(stmt, env);
                            SyncBackFallbackEnvironment(ref frame, env);
                            if (instr.B != 0)
                            {
                                _stack[_sp++] = res.Value;
                            }

                            break;
                        }

                        case JsOpCode.FallbackAstExpr:
                        {
                            frame.Ip = ip;
                            var expr = (JsExpr)chunk.FallbackAst[instr.A];
                            var env = BuildFallbackEnvironment(ref frame);
                            var val = _runtime.EvalExprFallback(expr, env);
                            SyncBackFallbackEnvironment(ref frame, env);
                            _stack[_sp++] = val;
                            break;
                        }

                        default:
                            frame.Ip = ip;
                            throw _runtime.CreateJsException("Error", $"Unknown bytecode opcode: {instr.Op}");
                    }
                }

                ReloadFrame:;
            }
            catch (JsException ex)
            {
                if (!HandleThrow(ex.ThrownValue, entryFp))
                {
                    throw;
                }
            }
        }

        return JsValue.Undefined;
    }

    // ---------- Call / Construct Dispatch ----------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool DispatchCall(JsValue callee, JsValue thisArg, int callBase, int argsStart, int argc, bool isConstruct)
    {
        _runtime.TickStep();

        if (callee.FunctionValue is { CompiledChunk: JsBytecodeChunk calleeChunk } fn &&
            !calleeChunk.IsAsync &&
            !calleeChunk.IsGenerator &&
            fn.BoundArgs is null)
        {
            if (!calleeChunk.IsCompiled)
            {
                calleeChunk.EnsureCompiled();
            }

            var effectiveThis = isConstruct
                ? thisArg
                : (fn.BoundThis ?? (fn.IsArrow ? thisArg : (thisArg.IsNullOrUndefined ? JsValue.FromObject(_runtime.GlobalObject) : thisArg)));

            if (calleeChunk.IsFastCall)
            {
                var fastNeeded = callBase + calleeChunk.LocalCount + calleeChunk.MaxStackDepth;
                if (fastNeeded > _stack.Length)
                {
                    GrowStack(fastNeeded);
                }

                var fastCopy = Math.Min(argc, calleeChunk.ParamCount);
                for (var i = 0; i < fastCopy; i++)
                {
                    _stack[callBase + i] = _stack[argsStart + i];
                }

                for (var i = fastCopy; i < calleeChunk.LocalCount; i++)
                {
                    _stack[callBase + i] = JsValue.Undefined;
                }

                _sp = callBase + calleeChunk.LocalCount;
                if (_fp >= MaxFrames)
                {
                    throw _runtime.CreateJsException("RangeError", "Maximum call stack size exceeded.");
                }

                if (_fp >= _frames.Length)
                {
                    GrowFrames();
                }

                ref var ff = ref _frames[_fp++];
                ff.Chunk = calleeChunk;
                ff.Callee = fn;
                ff.ThisArg = effectiveThis;
                ff.SuperClass = fn.SuperClass;
                ff.Upvalues = fn.Upvalues;
                ff.Cells = null;
                ff.RawArgs = null;
                ff.BaseSlot = callBase;
                ff.Ip = 0;
                ff.TryBase = _tryTop;
                ff.IsConstruct = isConstruct;
                return true;
            }

            JsValue[]? rawArgs = null;
            if (calleeChunk.NeedsArguments || calleeChunk.HasRestParam)
            {
                rawArgs = new JsValue[argc];
                for (var i = 0; i < argc; i++) rawArgs[i] = _stack[argsStart + i];
            }

            var needed = calleeChunk.LocalCount + calleeChunk.MaxStackDepth;
            if (callBase + needed > _stack.Length)
            {
                GrowStack(callBase + needed);
            }

            var copyCount = Math.Min(argc, calleeChunk.ParamCount);
            for (var i = 0; i < copyCount; i++)
            {
                _stack[callBase + i] = _stack[argsStart + i];
            }

            for (var i = copyCount; i < calleeChunk.LocalCount; i++)
            {
                _stack[callBase + i] = JsValue.Undefined;
            }

            _sp = callBase + calleeChunk.LocalCount;
            PushFrame(
                calleeChunk,
                callee: fn,
                thisArg: effectiveThis,
                superClass: fn.SuperClass,
                upvalues: fn.Upvalues,
                rawArgs: rawArgs,
                baseSlot: callBase,
                isConstruct: isConstruct,
                skipLocalInit: true);
            return true;
        }

        // Slow path: native function, async function, bound-args function, proxy, or AST function
        JsValue[] args;
        if (argc == 0)
        {
            args = [];
        }
        else
        {
            args = new JsValue[argc];
            for (var i = 0; i < argc; i++) args[i] = _stack[argsStart + i];
        }

        _sp = callBase;
        var result = _runtime.Call(callee, thisArg, args);
        _stack[_sp++] = result;
        return false;
    }

    private bool DispatchConstruct(JsValue callee, int callBase, int argsStart, int argc)
    {
        if (callee.FunctionValue is { CompiledChunk: JsBytecodeChunk calleeChunk, IsArrow: false } fn &&
            !calleeChunk.IsAsync &&
            !calleeChunk.IsGenerator &&
            fn.BoundArgs is null &&
            fn.NativeHost is null)
        {
            var proto = fn.GetProperty("prototype", _runtime).AsObject ?? _runtime.ObjectPrototype;
            var instance = new JsObject(proto)
            {
                ClassName = string.IsNullOrEmpty(fn.Name) ? "Object" : fn.Name,
            };
            return DispatchCall(callee, JsValue.FromObject(instance), callBase, argsStart, argc, isConstruct: true);
        }

        JsValue[] args;
        if (argc == 0)
        {
            args = [];
        }
        else
        {
            args = new JsValue[argc];
            for (var i = 0; i < argc; i++) args[i] = _stack[argsStart + i];
        }

        _sp = callBase;
        var result = _runtime.Construct(callee, args);
        _stack[_sp++] = result;
        return false;
    }

    private JsFunction CreateClosureFunction(JsBytecodeChunk nested, ref CallFrame frame)
    {
        JsVmCell[]? upvalues = null;
        if (nested.UpvalueDescs.Length > 0)
        {
            upvalues = new JsVmCell[nested.UpvalueDescs.Length];
            for (var i = 0; i < nested.UpvalueDescs.Length; i++)
            {
                var desc = nested.UpvalueDescs[i];
                upvalues[i] = desc.IsLocal
                    ? (frame.Cells![desc.Index] ??= new JsVmCell(JsValue.Undefined, isConst: false, initialized: false))
                    : (frame.Upvalues![desc.Index] ??= new JsVmCell(JsValue.Undefined, isConst: false, initialized: false));
            }
        }

        var fn = new JsFunction(
            nested.Name,
            [],
            [],
            _runtime.GlobalEnvironment,
            _runtime.FunctionPrototype,
            _runtime.ObjectPrototype,
            isArrow: nested.IsArrow,
            isAsync: nested.IsAsync,
            declaredLength: nested.DeclaredLength)
        {
            CompiledChunk = nested,
            Upvalues = upvalues,
        };

        if (nested.IsArrow)
        {
            fn.BoundThis = frame.ThisArg;
            fn.SuperClass = frame.SuperClass;
        }

        return fn;
    }

    // ---------- Unwinding Helpers ----------

    private int BeginJumpUnwind(int targetIp, int tryCount)
    {
        ref var frame = ref _frames[_fp - 1];
        while (tryCount > 0 && _tryTop > frame.TryBase)
        {
            ref var te = ref _tryStack[_tryTop - 1];
            if (!te.InFinally && te.Handler.FinallyIp >= 0)
            {
                te.InFinally = true;
                te.Pending = PendingCompletionKind.JumpUnwind;
                te.PendingJumpIp = targetIp;
                te.PendingJumpCount = tryCount - 1;
                _sp = frame.BaseSlot + frame.Chunk.LocalCount + te.Handler.StackDepth;
                return te.Handler.FinallyIp;
            }

            _tryStack[--_tryTop] = default;
            tryCount--;
        }

        return targetIp;
    }

    private bool CompleteReturn(JsValue retVal, int entryFp, out JsValue topLevelResult)
    {
        topLevelResult = JsValue.Undefined;
        ref var frame = ref _frames[_fp - 1];

        while (_tryTop > frame.TryBase)
        {
            ref var te = ref _tryStack[_tryTop - 1];
            if (!te.InFinally && te.Handler.FinallyIp >= 0)
            {
                te.InFinally = true;
                te.Pending = PendingCompletionKind.Return;
                te.PendingValue = retVal;
                if (_sp > _stackHighWater) _stackHighWater = _sp;
                _sp = frame.BaseSlot + frame.Chunk.LocalCount + te.Handler.StackDepth;
                frame.Ip = te.Handler.FinallyIp;
                return false;
            }

            _tryStack[--_tryTop] = default;
        }

        var finalRet = (frame.IsConstruct && retVal.AsObject is null) ? frame.ThisArg : retVal;
        var baseSlot = frame.BaseSlot;
        if (_sp > _stackHighWater) _stackHighWater = _sp;
        _frames[--_fp] = default;
        _sp = baseSlot;

        if (_fp == entryFp)
        {
            topLevelResult = finalRet;
            return true;
        }

        _stack[_sp++] = finalRet;
        return false;
    }

    private bool HandleThrow(JsValue thrownValue, int entryFp)
    {
        while (_fp > entryFp)
        {
            ref var frame = ref _frames[_fp - 1];
            while (_tryTop > frame.TryBase)
            {
                ref var te = ref _tryStack[_tryTop - 1];
                if (!te.InCatch && !te.InFinally && te.Handler.CatchIp >= 0)
                {
                    te.InCatch = true;
                    if (_sp > _stackHighWater) _stackHighWater = _sp;
                    _sp = frame.BaseSlot + frame.Chunk.LocalCount + te.Handler.StackDepth;
                    var slot = te.Handler.CatchLocalSlot;
                    if (slot >= 0)
                    {
                        if (frame.Chunk.HasLocalCells && frame.Chunk.LocalIsCell[slot])
                        {
                            var existing = frame.Cells![slot];
                            if (existing is not null && !existing.Initialized)
                            {
                                existing.Value = thrownValue;
                                existing.IsConst = false;
                                existing.Initialized = true;
                            }
                            else
                            {
                                frame.Cells[slot] = new JsVmCell(thrownValue, isConst: false, initialized: true);
                            }
                        }
                        else
                        {
                            _stack[frame.BaseSlot + slot] = thrownValue;
                        }
                    }

                    frame.Ip = te.Handler.CatchIp;
                    return true;
                }

                if (!te.InFinally && te.Handler.FinallyIp >= 0)
                {
                    te.InFinally = true;
                    te.Pending = PendingCompletionKind.Throw;
                    te.PendingValue = thrownValue;
                    if (_sp > _stackHighWater) _stackHighWater = _sp;
                    _sp = frame.BaseSlot + frame.Chunk.LocalCount + te.Handler.StackDepth;
                    frame.Ip = te.Handler.FinallyIp;
                    return true;
                }

                _tryStack[--_tryTop] = default;
            }

            var unwoundBase = frame.BaseSlot;
            if (_sp > _stackHighWater) _stackHighWater = _sp;
            _frames[--_fp] = default;
            _sp = unwoundBase;
        }

        return false;
    }

    // ---------- Slow Paths ----------

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue LoadGlobalSlow(ref GlobalVarCache gc, int envVersion)
    {
        if (gc.Name == "undefined")
        {
            return JsValue.Undefined;
        }

        var globalObj = _runtime.GlobalObject;
        if (globalObj.HasProperty(gc.Name))
        {
            var val = globalObj.GetProperty(gc.Name, _runtime);
            gc.Update(globalObj);
            gc.CheckedEnvVersion = envVersion;
            return val;
        }

        throw _runtime.CreateJsException("ReferenceError", $"{gc.Name} is not defined");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void StoreGlobalSlow(ref GlobalVarCache gc, JsValue val, int envVersion)
    {
        var globalObj = _runtime.GlobalObject;
        globalObj.SetProperty(gc.Name, val, _runtime);
        gc.Update(globalObj);
        gc.CheckedEnvVersion = envVersion;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue GetPropSlow(JsValue target, ref PropertyGetCache cache)
    {
        if (target.IsNullOrUndefined)
        {
            throw _runtime.CreateJsException("TypeError", $"Cannot read properties of {(target.IsNull ? "null" : "undefined")} (reading '{cache.Key}')");
        }

        var val = _runtime.GetMemberValue(target, cache.Key);
        if (target.ObjectValue is { FastShapeId: not 0 } obj)
        {
            cache.Update(obj, val);
        }

        return val;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SetPropSlow(JsValue target, JsValue val, ref PropertySetCache cache)
    {
        if (target.AsObject is not { } obj)
        {
            throw _runtime.CreateJsException("TypeError", "Cannot set property of null or undefined.");
        }

        var beforeShape = obj.FastShape;
        var beforeShapeId = obj.FastShapeId;
        var protoVersion = JsShape.ProtoVersion;

        obj.SetProperty(cache.Key, val, _runtime);

        if (!cache.Megamorphic && beforeShapeId != 0)
        {
            var afterShape = obj.FastShape;
            if (afterShape is not null)
            {
                if (afterShape.ShapeId == beforeShapeId && afterShape.TryGetSlot(cache.Key, out var overwriteSlot))
                {
                    cache.RecordOverwrite(beforeShapeId, overwriteSlot);
                }
                else if (afterShape.SlotCount <= JsShape.MaxFastProperties &&
                         ReferenceEquals(afterShape.Parent, beforeShape) &&
                         afterShape.TryGetSlot(cache.Key, out var newSlot))
                {
                    cache.RecordTransition(beforeShapeId, afterShape, newSlot, protoVersion);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue AddSlow(JsValue left, JsValue right)
    {
        var lp = _runtime.ToPrimitive(left);
        var rp = _runtime.ToPrimitive(right);
        if (lp.IsString || rp.IsString)
        {
            return JsValue.FromString(_runtime.ToJsString(lp) + _runtime.ToJsString(rp));
        }

        return JsValue.FromNumber(lp.ToNumber() + rp.ToNumber());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CompareLess(JsValue left, JsValue right) =>
        _runtime.CompareRelational(left, right, static (a, b) => a < b, static (a, b) => string.CompareOrdinal(a, b) < 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CompareLessOrEqual(JsValue left, JsValue right) =>
        _runtime.CompareRelational(left, right, static (a, b) => a <= b, static (a, b) => string.CompareOrdinal(a, b) <= 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CompareGreater(JsValue left, JsValue right) =>
        _runtime.CompareRelational(left, right, static (a, b) => a > b, static (a, b) => string.CompareOrdinal(a, b) > 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CompareGreaterOrEqual(JsValue left, JsValue right) =>
        _runtime.CompareRelational(left, right, static (a, b) => a >= b, static (a, b) => string.CompareOrdinal(a, b) >= 0);

    private JsEnvironment BuildFallbackEnvironment(ref CallFrame frame)
    {
        var env = new JsEnvironment(_runtime.GlobalEnvironment, isFunctionScope: true)
        {
            ThisBinding = frame.ThisArg,
            SuperClass = frame.SuperClass,
        };

        var names = frame.Chunk.LocalNames;
        var hasCells = frame.Chunk.HasLocalCells;
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            if (string.IsNullOrEmpty(name)) continue;
            var val = hasCells && frame.Chunk.LocalIsCell[i] && frame.Cells is not null && frame.Cells[i] is not null
                ? frame.Cells[i].Value
                : _stack[frame.BaseSlot + i];
            env.DefineLet(name, val);
        }

        return env;
    }

    private void SyncBackFallbackEnvironment(ref CallFrame frame, JsEnvironment env)
    {
        var names = frame.Chunk.LocalNames;
        var hasCells = frame.Chunk.HasLocalCells;
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            if (string.IsNullOrEmpty(name)) continue;
            if (env.TryGetOwnBinding(name, out var val))
            {
                if (hasCells && frame.Chunk.LocalIsCell[i] && frame.Cells is not null && frame.Cells[i] is not null)
                {
                    frame.Cells[i].Value = val;
                }
                else
                {
                    _stack[frame.BaseSlot + i] = val;
                }
            }
        }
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
}
