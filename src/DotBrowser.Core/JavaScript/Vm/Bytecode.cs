namespace DotBrowser.Core.JavaScript.Vm;

/// <summary>
/// Compact single-byte opcodes for the DotJS stack-based bytecode virtual machine.
/// Every instruction is a fixed-width <see cref="JsInstruction"/> (Op, A, B).
/// </summary>
internal enum JsOpCode : byte
{
    // ---------- Constants & Literals ----------

    /// <summary>Push chunk.Constants[A].</summary>
    LoadConst,
    /// <summary>Parse JSON string in chunk.Constants[A] via runtime.ParseJson and push result.</summary>
    LoadJsonConst,
    /// <summary>Push JsValue.Undefined.</summary>
    LoadUndefined,
    /// <summary>Push JsValue.Null.</summary>
    LoadNull,
    /// <summary>Push JsValue.True.</summary>
    LoadTrue,
    /// <summary>Push JsValue.False.</summary>
    LoadFalse,
    /// <summary>Push JsValue.FromNumber(A) (inline signed 32-bit integer).</summary>
    LoadInt,
    /// <summary>Push current frame's thisArg.</summary>
    LoadThis,
    /// <summary>Push current frame's superClass (or Undefined if none).</summary>
    LoadSuper,
    /// <summary>Push current frame's callee JsFunction (for named function expressions).</summary>
    LoadCallee,
    /// <summary>Create RegExp from Constants[A] (pattern) and Constants[B] (flags); push it.</summary>
    NewRegex,

    // ---------- Stack Manipulation ----------

    /// <summary>Pop and discard top of stack.</summary>
    Pop,
    /// <summary>Duplicate top of stack: [a] -&gt; [a, a].</summary>
    Dup,
    /// <summary>Duplicate top two stack values: [a, b] -&gt; [a, b, a, b].</summary>
    Dup2,
    /// <summary>Swap top two stack values: [a, b] -&gt; [b, a].</summary>
    Swap,

    // ---------- Locals, Cells, Upvalues, Globals ----------

    /// <summary>Push local slot A.</summary>
    LoadLocal,
    /// <summary>Store peek() into local slot A; leave value on stack.</summary>
    StoreLocal,
    /// <summary>Pop value and store into local slot A.</summary>
    StoreLocalPop,
    /// <summary>Pop value and initialize local slot A.</summary>
    InitLocal,
    /// <summary>Pop value, allocate fresh JsVmCell(val, isConst: B != 0), store in frame.Cells[A].</summary>
    InitLocalCell,
    /// <summary>Push frame.Cells[A].Value.</summary>
    LoadLocalCell,
    /// <summary>Write peek() into frame.Cells[A].Value (TypeError if IsConst); leave value on stack.</summary>
    StoreLocalCell,
    /// <summary>Pop value and write into frame.Cells[A].Value (TypeError if IsConst).</summary>
    StoreLocalCellPop,
    /// <summary>Push frame.Upvalues[A].Value.</summary>
    LoadUpvalue,
    /// <summary>Write peek() into frame.Upvalues[A].Value (TypeError if IsConst); leave value on stack.</summary>
    StoreUpvalue,
    /// <summary>Pop value and write into frame.Upvalues[A].Value (TypeError if IsConst).</summary>
    StoreUpvaluePop,
    /// <summary>Load global chunk.GlobalCaches[A] (checks GlobalEnvironment then GlobalObject; ReferenceError if undeclared).</summary>
    LoadGlobalIC,
    /// <summary>Store peek() into global chunk.GlobalCaches[A] (TypeError if const in GlobalEnvironment); leave value on stack.</summary>
    StoreGlobalIC,
    /// <summary>Pop value and store into global chunk.GlobalCaches[A] (TypeError if const in GlobalEnvironment).</summary>
    StoreGlobalICPop,
    /// <summary>
    /// Define top-level global var chunk.Names[A] on GlobalObject.
    /// If B == 0: pop value and set GlobalObject[name] = val.
    /// If B == 1: do not pop; define GlobalObject[name] = Undefined only if !GlobalObject.HasOwnProperty(name).
    /// </summary>
    DefineGlobalVar,
    /// <summary>Pop value and declare lexical binding chunk.Names[A] in GlobalEnvironment (isConst: B != 0).</summary>
    DeclareGlobalLet,
    /// <summary>Push typeof global chunk.GlobalCaches[A] without throwing ReferenceError if undeclared.</summary>
    TypeOfGlobal,

    // ---------- Specialized Hot-Loop Ops ----------

    /// <summary>Increment local slot A by signed delta B (numeric fast path). Stack effect: 0.</summary>
    IncLocal,
    /// <summary>Increment frame.Cells[A].Value by signed delta B (TypeError if IsConst). Stack effect: 0.</summary>
    IncLocalCell,
    /// <summary>Add local[B] into local[A] (numeric fast path). Stack effect: 0.</summary>
    AddLocal,
    /// <summary>Compare local[A &amp; 0xFFFF] &lt; local[A &gt;&gt; 16]; jump to IP B if true (TickStep on backward jump). Stack effect: 0.</summary>
    JumpIfLocalLessLocal,
    /// <summary>Compare local[A &amp; 0xFFFF] &lt; Constants[A &gt;&gt; 16]; jump to IP B if true (TickStep on backward jump). Stack effect: 0.</summary>
    JumpIfLocalLessConst,
    /// <summary>Push local[A &amp; 0xFFFF][local[A &gt;&gt; 16]] (fast span path for JsArray + Number). Stack effect: +1.</summary>
    GetElemLocal,
    /// <summary>Pop val; store into local[A &amp; 0xFFFF][local[A &gt;&gt; 16]] (fast span path for JsArray + Number). Stack effect: -1.</summary>
    SetElemLocalPop,
    /// <summary>Push local[A][GetCaches[B].Key] via PropertyGetCache. Stack effect: +1.</summary>
    LoadLocalPropIC,
    /// <summary>Pop val; set local[A][SetCaches[B].Key] = val via PropertySetCache. Stack effect: -1.</summary>
    SetLocalPropICPop,
    /// <summary>Pop right, pop left; if (left &lt; right) jump to IP A (TickStep on backward jump).</summary>
    JumpIfLess,
    /// <summary>Pop right, pop left; if (left &lt;= right) jump to IP A (TickStep on backward jump).</summary>
    JumpIfLessOrEqual,
    /// <summary>Pop right, pop left; if (left &gt; right) jump to IP A (TickStep on backward jump).</summary>
    JumpIfGreater,
    /// <summary>Pop right, pop left; if (left &gt;= right) jump to IP A (TickStep on backward jump).</summary>
    JumpIfGreaterOrEqual,

    // ---------- Binary / Comparison / Unary ----------

    Add,
    Sub,
    Mul,
    Div,
    Mod,
    Exp,
    BitAnd,
    BitOr,
    BitXor,
    Shl,
    Shr,
    Ushr,
    Neg,
    Pos,
    Not,
    BitNot,
    TypeOf,
    Void,
    Lt,
    Lte,
    Gt,
    Gte,
    Eq,
    Neq,
    StrictEq,
    StrictNeq,
    In,
    InstanceOf,

    // ---------- Control Flow ----------

    /// <summary>Unconditional jump to IP A (TickStep if A &lt;= currentIp).</summary>
    Jump,
    /// <summary>Pop value; jump to IP A if !val.ToBoolean().</summary>
    JumpIfFalse,
    /// <summary>Pop value; jump to IP A if val.ToBoolean().</summary>
    JumpIfTrue,
    /// <summary>Pop value; jump to IP A if val.IsNullOrUndefined.</summary>
    JumpIfNullish,
    /// <summary>Pop value; jump to IP A if !val.IsNullOrUndefined.</summary>
    JumpIfNotNullish,
    /// <summary>Unwind B enclosing try-handlers (running any finally blocks) then jump to IP A.</summary>
    JumpUnwind,
    /// <summary>Pop return value; run any enclosing finally blocks in current frame, then return.</summary>
    Return,
    /// <summary>Pop thrown value and throw/unwind JsException.</summary>
    Throw,
    /// <summary>Throw TypeError("Assignment to constant variable.").</summary>
    ThrowConstError,

    // ---------- Properties & Elements ----------

    /// <summary>Pop obj; push obj[chunk.GetCaches[A].Key] via PropertyGetCache.</summary>
    GetPropIC,
    /// <summary>Stack [obj, val] -&gt; pop val, pop obj, set obj[chunk.SetCaches[A].Key] = val via PropertySetCache, push val.</summary>
    SetPropIC,
    /// <summary>Pop obj; if obj.IsNullOrUndefined push Undefined, else GetPropIC(A).</summary>
    GetPropOptionalIC,
    /// <summary>Pop key, pop obj; push obj[key] (fast path for JsArray/JsTypedArray integer indices).</summary>
    GetElem,
    /// <summary>Stack [obj, key, val] -&gt; pop val, pop key, pop obj, set obj[key] = val, push val.</summary>
    SetElem,
    /// <summary>Pop key, pop obj; if obj.IsNullOrUndefined push Undefined, else GetElem.</summary>
    GetElemOptional,
    /// <summary>
    /// Read super.prototype[key] with receiver=this.
    /// If A &gt;= 0: key = chunk.Names[A]. If A &lt; 0: pop key from stack. Push result.
    /// </summary>
    GetSuperProp,
    /// <summary>Pop obj; delete chunk.Names[A]; push boolean.</summary>
    DeleteProp,
    /// <summary>Pop key, pop obj; delete key from obj; push boolean.</summary>
    DeleteElem,

    // ---------- Calls & Closures ----------

    /// <summary>
    /// Create JsFunction from chunk.NestedChunks[A] capturing upvalues per nested.UpvalueDescs.
    /// If nested.IsArrow, captures lexical BoundThis = frame.ThisArg and SuperClass = frame.SuperClass.
    /// Push function.
    /// </summary>
    CreateClosure,
    /// <summary>Stack [callee, arg0..argA-1] -&gt; call with thisArg=Undefined, push result.</summary>
    Call,
    /// <summary>Stack [callee, arg0..argA-1] -&gt; if callee.IsNullOrUndefined pop &amp; push Undefined, else Call(A).</summary>
    CallOptional,
    /// <summary>Stack [thisArg, callee, arg0..argA-1] -&gt; call callee with thisArg, push result.</summary>
    CallWithThis,
    /// <summary>Stack [thisArg, callee, arg0..argA-1] -&gt; if callee.IsNullOrUndefined pop &amp; push Undefined, else CallWithThis(A).</summary>
    CallWithThisOptional,
    /// <summary>Stack [receiver, arg0..argB-1] -&gt; lookup receiver[chunk.GetCaches[A].Key] via IC, call with thisArg=receiver, push result.</summary>
    CallMethodIC,
    /// <summary>Stack [receiver, arg0..argB-1] -&gt; if receiver or method is nullish pop &amp; push Undefined, else CallMethodIC(A, B).</summary>
    CallMethodOptionalIC,
    /// <summary>Stack [thisArg, callee, argsArray] -&gt; if A != 0 and callee.IsNullOrUndefined push Undefined, else call callee(thisArg, argsArray.Items), push result.</summary>
    CallSpread,
    /// <summary>Stack [callee, arg0..argA-1] -&gt; construct new callee(args), push result.</summary>
    Construct,
    /// <summary>Stack [callee, argsArray] -&gt; construct new callee(...argsArray), push result.</summary>
    ConstructSpread,

    // ---------- Objects, Arrays, Templates, Classes, Iterators, Async, Exceptions ----------

    /// <summary>Push new JsObject(ObjectPrototype).</summary>
    NewObject,
    /// <summary>Pop A values (elem0..elemA-1), push new JsArray.</summary>
    NewArray,
    /// <summary>Stack [arr, val] -&gt; pop val, append to arr, keep arr on stack.</summary>
    ArrayPush,
    /// <summary>Stack [arr, iterable] -&gt; pop iterable, append iterated items to arr, keep arr on stack.</summary>
    ArraySpread,
    /// <summary>Stack [obj, src] -&gt; pop src, copy own enumerable props onto obj, keep obj on stack.</summary>
    ObjectSpread,
    /// <summary>Stack [srcObj, exclKey0..exclKeyA-1] -&gt; pop A keys and srcObj, push new JsObject with own enumerable props excluding those keys.</summary>
    ObjectRest,
    /// <summary>
    /// Define writable/enumerable/configurable property on obj (keeps obj on stack).
    /// If A &gt;= 0: stack [obj, val] -&gt; key = chunk.Names[A].
    /// If A &lt; 0: stack [obj, key, val] -&gt; computed key.
    /// </summary>
    DefineProp,
    /// <summary>Define enumerable/configurable getter on obj (keeps obj on stack). A &gt;= 0: [obj, fn]; A &lt; 0: [obj, key, fn].</summary>
    DefineGetter,
    /// <summary>Define enumerable/configurable setter on obj (keeps obj on stack). A &gt;= 0: [obj, fn]; A &lt; 0: [obj, key, fn].</summary>
    DefineSetter,
    /// <summary>Pop A values (oldest to newest), concatenate ToJsString(), push string.</summary>
    BuildTemplate,
    /// <summary>
    /// Create class constructor from chunk.NestedChunks[B].
    /// If A != 0: pop superVal, wire ctor.SuperClass, ctor.Prototype = superVal, proto.Prototype = superVal.prototype.
    /// Marks ctor.prototype.IsPrototypeObject = true. Push ctorFn.
    /// </summary>
    CreateClass,
    /// <summary>
    /// Define non-enumerable class member on targetObj, setting fn.SuperClass = ctorFn.SuperClass.
    /// B: 0 = method, 1 = getter, 2 = setter.
    /// If A &gt;= 0: stack [ctorFn, targetObj, fn] -&gt; [ctorFn, targetObj].
    /// If A &lt; 0: stack [ctorFn, targetObj, key, fn] -&gt; [ctorFn, targetObj].
    /// </summary>
    DefineClassMethod,
    /// <summary>Pop target, push JsArray of enumerable string keys for for..in.</summary>
    GetForInKeys,
    /// <summary>Pop iterable, push iterator state handle.</summary>
    GetIterator,
    /// <summary>Advance iterator in local slot A; if exhausted jump to IP B (stack unchanged), else push next value.</summary>
    IteratorNext,
    /// <summary>Drain remaining items from iterator in local slot A into new JsArray and push it.</summary>
    IteratorRest,
    /// <summary>Pop value, push runtime.UnwrapPromise(val).</summary>
    Await,
    /// <summary>Pop value and suspend current generator frame (A = 1 for yield* delegation).</summary>
    Yield,
    /// <summary>Pop specifier and push a Promise for dynamic import().</summary>
    DynamicImport,
    /// <summary>Push import.meta object ({ url }).</summary>
    ImportMeta,
    /// <summary>Push exception handler chunk.ExceptionHandlers[A] onto VM try stack.</summary>
    PushTry,
    /// <summary>
    /// If A == 0: pop top try handler (normal exit when no finally).
    /// If A == 1: mark top try handler InFinally=true, Pending=None, and jump to handler.FinallyIp.
    /// </summary>
    PopTry,
    /// <summary>Pop top try handler and replay pending Throw / Return / JumpUnwind completion, or fall through if None.</summary>
    EndFinally,
    /// <summary>Push JsArray of current frame's arguments.</summary>
    LoadArguments,
    /// <summary>Push JsArray of current frame's arguments from index A onward.</summary>
    LoadRestArgs,
    /// <summary>Execute fallback AST statement (JsStmt)chunk.FallbackAst[A]. If B != 0, push statement completion value.</summary>
    FallbackAstStmt,
    /// <summary>Evaluate fallback AST expression (JsExpr)chunk.FallbackAst[A] and push result.</summary>
    FallbackAstExpr,
}

internal readonly struct JsInstruction
{
    public readonly JsOpCode Op;
    public readonly int A;
    public readonly int B;

    public JsInstruction(JsOpCode op, int a = 0, int b = 0)
    {
        Op = op;
        A = a;
        B = b;
    }

    public override string ToString() => $"{Op}({A}, {B})";
}

internal readonly record struct JsExceptionHandler(
    int TryStart,
    int TryEnd,
    int CatchIp,
    int FinallyIp,
    int CatchLocalSlot,
    int StackDepth);

internal readonly record struct JsUpvalueDesc(bool IsLocal, int Index);

internal sealed class JsLazyCompileState
{
    public readonly Lock SyncRoot = new();
    public Func<JsBytecodeChunk>? CompileAction;
    public JsBytecodeChunk? CompiledTemplate;
}

internal sealed class JsBytecodeChunk
{
    private bool _isCompiled = true;
    private JsLazyCompileState? _lazyState;

    public JsInstruction[] Code { get; internal set; } = [];
    public JsValue[] Constants { get; internal set; } = [];
    public object[] FallbackAst { get; internal set; } = [];
    public string[] Names { get; internal set; } = [];
    public JsBytecodeChunk[] NestedChunks { get; internal set; } = [];
    public JsExceptionHandler[] ExceptionHandlers { get; internal set; } = [];
    public PropertyGetCache[] GetCaches { get; internal set; } = [];
    public PropertySetCache[] SetCaches { get; internal set; } = [];
    public GlobalVarCache[] GlobalCaches { get; internal set; } = [];
    public int LocalCount { get; internal set; }
    public int ParamCount { get; init; }
    public int DeclaredLength { get; init; }
    public int MaxStackDepth { get; internal set; } = 32;
    public JsUpvalueDesc[] UpvalueDescs { get; init; } = [];
    public bool[] LocalIsCell { get; internal set; } = [];
    public string[] LocalNames { get; internal set; } = [];
    public bool HasLocalCells { get; internal set; }
    public bool HasRestParam { get; init; }
    public bool IsAsync { get; init; }
    public bool IsGenerator { get; init; }
    public bool IsArrow { get; init; }
    public bool IsScript { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool NeedsArguments { get; internal set; }
    public bool IsFastCall { get; internal set; }

    public bool IsCompiled => Volatile.Read(ref _isCompiled);

    internal static JsBytecodeChunk CreateLazy(
        string name,
        int paramCount,
        int declaredLength,
        JsUpvalueDesc[] upvalueDescs,
        bool hasRestParam,
        bool isAsync,
        bool isGenerator,
        bool isArrow,
        Func<JsBytecodeChunk> compileAction)
    {
        return new JsBytecodeChunk
        {
            _isCompiled = false,
            _lazyState = new JsLazyCompileState { CompileAction = compileAction },
            Name = name,
            ParamCount = paramCount,
            DeclaredLength = declaredLength,
            UpvalueDescs = upvalueDescs,
            HasRestParam = hasRestParam,
            IsAsync = isAsync,
            IsGenerator = isGenerator,
            IsArrow = isArrow,
            IsScript = false,
        };
    }

    internal void EnsureCompiled()
    {
        if (Volatile.Read(ref _isCompiled))
        {
            return;
        }

        var state = _lazyState;
        if (state is null)
        {
            return;
        }

        JsBytecodeChunk template;
        lock (state.SyncRoot)
        {
            if (Volatile.Read(ref _isCompiled))
            {
                return;
            }

            if (state.CompiledTemplate is null)
            {
                var action = state.CompileAction!;
                state.CompiledTemplate = action();
                state.CompileAction = null; // Release AST / source closure immediately!
            }

            template = state.CompiledTemplate;
            ApplyTemplate(template);
            _lazyState = null;
            Volatile.Write(ref _isCompiled, true);
        }
    }

    private void ApplyTemplate(JsBytecodeChunk template)
    {
        Code = template.Code;
        Constants = template.Constants;
        FallbackAst = template.FallbackAst;
        Names = template.Names;
        ExceptionHandlers = template.ExceptionHandlers;
        LocalCount = template.LocalCount;
        MaxStackDepth = template.MaxStackDepth;
        LocalIsCell = template.LocalIsCell;
        LocalNames = template.LocalNames;
        HasLocalCells = template.HasLocalCells;
        NeedsArguments = template.NeedsArguments;
        IsFastCall = template.IsFastCall;

        GetCaches = CloneGetCaches(template.GetCaches);
        SetCaches = CloneSetCaches(template.SetCaches);
        GlobalCaches = CloneGlobalCaches(template.GlobalCaches);
        NestedChunks = CloneNestedChunks(template.NestedChunks);
    }

    /// <summary>
    /// Creates a per-runtime shallow clone sharing immutable bytecode/constants/names
    /// while allocating fresh inline caches so compiled scripts can be safely cached
    /// across navigations in <see cref="JsCompiledScriptCache"/>.
    /// </summary>
    internal JsBytecodeChunk CloneForRuntime()
    {
        if (!Volatile.Read(ref _isCompiled))
        {
            var state = _lazyState;
            if (state is not null)
            {
                return new JsBytecodeChunk
                {
                    _isCompiled = false,
                    _lazyState = state,
                    Name = Name,
                    ParamCount = ParamCount,
                    DeclaredLength = DeclaredLength,
                    UpvalueDescs = UpvalueDescs,
                    HasRestParam = HasRestParam,
                    IsAsync = IsAsync,
                    IsGenerator = IsGenerator,
                    IsArrow = IsArrow,
                    IsScript = IsScript,
                };
            }
        }

        return new JsBytecodeChunk
        {
            _isCompiled = true,
            Code = Code,
            Constants = Constants,
            FallbackAst = FallbackAst,
            Names = Names,
            NestedChunks = CloneNestedChunks(NestedChunks),
            ExceptionHandlers = ExceptionHandlers,
            GetCaches = CloneGetCaches(GetCaches),
            SetCaches = CloneSetCaches(SetCaches),
            GlobalCaches = CloneGlobalCaches(GlobalCaches),
            LocalCount = LocalCount,
            ParamCount = ParamCount,
            DeclaredLength = DeclaredLength,
            MaxStackDepth = MaxStackDepth,
            UpvalueDescs = UpvalueDescs,
            LocalIsCell = LocalIsCell,
            LocalNames = LocalNames,
            HasLocalCells = HasLocalCells,
            HasRestParam = HasRestParam,
            IsAsync = IsAsync,
            IsGenerator = IsGenerator,
            IsArrow = IsArrow,
            IsScript = IsScript,
            Name = Name,
            NeedsArguments = NeedsArguments,
            IsFastCall = IsFastCall,
        };
    }

    private static PropertyGetCache[] CloneGetCaches(PropertyGetCache[] src)
    {
        if (src.Length == 0) return [];
        var dst = new PropertyGetCache[src.Length];
        for (var i = 0; i < src.Length; i++)
        {
            dst[i] = new PropertyGetCache(src[i].Key);
        }

        return dst;
    }

    private static PropertySetCache[] CloneSetCaches(PropertySetCache[] src)
    {
        if (src.Length == 0) return [];
        var dst = new PropertySetCache[src.Length];
        for (var i = 0; i < src.Length; i++)
        {
            dst[i] = new PropertySetCache(src[i].Key);
        }

        return dst;
    }

    private static GlobalVarCache[] CloneGlobalCaches(GlobalVarCache[] src)
    {
        if (src.Length == 0) return [];
        var dst = new GlobalVarCache[src.Length];
        for (var i = 0; i < src.Length; i++)
        {
            dst[i] = new GlobalVarCache(src[i].Name);
        }

        return dst;
    }

    private static JsBytecodeChunk[] CloneNestedChunks(JsBytecodeChunk[] src)
    {
        if (src.Length == 0) return [];
        var dst = new JsBytecodeChunk[src.Length];
        for (var i = 0; i < src.Length; i++)
        {
            dst[i] = src[i].CloneForRuntime();
        }

        return dst;
    }
}
