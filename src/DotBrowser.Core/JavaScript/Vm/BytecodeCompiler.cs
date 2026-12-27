namespace DotBrowser.Core.JavaScript.Vm;

/// <summary>
/// Compiles DotJS AST (<see cref="JsStmt"/> / <see cref="JsExpr"/>) into compact
/// <see cref="JsBytecodeChunk"/> bytecode with lexical scope resolution, var/function hoisting,
/// closure upvalue capture analysis, per-iteration <c>for (let)</c> cell allocation,
/// constant folding, loop inversion, fused relational jumps, and inline caches.
/// </summary>
internal static class BytecodeCompiler
{
    internal static JsBytecodeChunk CompileScript(IReadOnlyList<JsStmt> program)
    {
        var rootFn = new FunctionScope(
            parent: null,
            enclosingLexical: null,
            name: "<script>",
            isScript: true,
            isArrow: false,
            isAsync: false,
            parameters: [],
            body: program,
            expressionBody: null,
            instanceFields: null,
            hasSuperClass: false);

        var analyzer = new ScopeAnalyzer();
        analyzer.AnalyzeScript(rootFn, program);

        var emitter = new ChunkEmitter(rootFn);
        return emitter.EmitChunk();
    }

    // =========================================================================
    // Scope & Binding Metadata (Passes 1 & 2)
    // =========================================================================

    private enum BindingKind
    {
        Local,
        GlobalVar,
        GlobalLet,
        CalleeSelf,
    }

    private sealed class LocalSlotInfo
    {
        public int Slot;
        public string Name;
        public bool IsConst;
        public bool IsCaptured;

        public LocalSlotInfo(int slot, string name, bool isConst)
        {
            Slot = slot;
            Name = name;
            IsConst = isConst;
        }
    }

    private sealed class Binding
    {
        public string Name { get; }
        public BindingKind Kind { get; }
        public JsVarKind VarKind { get; }
        public FunctionScope OwnerFunction { get; }
        public int LocalSlot { get; }
        public bool IsCaptured { get; set; }
        public bool IsConst => VarKind == JsVarKind.Const;

        public Binding(string name, BindingKind kind, JsVarKind varKind, FunctionScope ownerFunction, int localSlot)
        {
            Name = name;
            Kind = kind;
            VarKind = varKind;
            OwnerFunction = ownerFunction;
            LocalSlot = localSlot;
        }
    }

    private sealed class UpvalueEntry
    {
        public int Index { get; }
        public string Name { get; }
        public bool IsLocal { get; }
        public int ParentIndex { get; }
        public bool IsConst { get; }
        public Binding Target { get; }

        public UpvalueEntry(int index, string name, bool isLocal, int parentIndex, bool isConst, Binding target)
        {
            Index = index;
            Name = name;
            IsLocal = isLocal;
            ParentIndex = parentIndex;
            IsConst = isConst;
            Target = target;
        }
    }

    private sealed class LexicalScope
    {
        public FunctionScope Owner { get; }
        public LexicalScope? Parent { get; }
        public bool IsScriptTopLevel { get; }
        public bool IsFunctionRoot { get; }
        public Dictionary<string, Binding> Bindings { get; } = new(StringComparer.Ordinal);
        public List<JsFunctionDeclStmt> HoistedFunctions { get; } = [];
        public List<string> HoistedGlobalVars { get; } = [];
        public List<Binding> HoistedLocalVars { get; } = [];

        public LexicalScope(FunctionScope owner, LexicalScope? parent, bool isScriptTopLevel = false, bool isFunctionRoot = false)
        {
            Owner = owner;
            Parent = parent;
            IsScriptTopLevel = isScriptTopLevel;
            IsFunctionRoot = isFunctionRoot;
        }

        public Binding DeclareLocal(string name, JsVarKind varKind, BindingKind kind = BindingKind.Local)
        {
            if (Bindings.TryGetValue(name, out var existing))
            {
                return existing;
            }

            var slot = Owner.AddLocal(name, varKind == JsVarKind.Const);
            var binding = new Binding(name, kind, varKind, Owner, slot);
            Bindings[name] = binding;
            return binding;
        }

        public Binding DeclareGlobal(string name, JsVarKind varKind, BindingKind kind)
        {
            if (Bindings.TryGetValue(name, out var existing))
            {
                return existing;
            }

            var binding = new Binding(name, kind, varKind, Owner, localSlot: -1);
            Bindings[name] = binding;
            return binding;
        }

        public Binding? Resolve(string name, bool createCalleeSelf = false)
        {
            var cur = this;
            while (cur is not null)
            {
                if (cur.Bindings.TryGetValue(name, out var b))
                {
                    return b;
                }

                if (cur.IsFunctionRoot)
                {
                    if (name == "arguments" && !cur.Owner.IsArrow && !cur.Owner.IsScript)
                    {
                        return null;
                    }

                    if (cur.Owner.IsNamedFuncExpr && cur.Owner.Name == name)
                    {
                        if (cur.Owner.CalleeSelfBinding is null && createCalleeSelf)
                        {
                            var slot = cur.Owner.AddLocal(cur.Owner.Name, isConst: true);
                            cur.Owner.CalleeSelfBinding = new Binding(cur.Owner.Name, BindingKind.CalleeSelf, JsVarKind.Const, cur.Owner, slot);
                            cur.Owner.NeedsCalleeSelf = true;
                        }

                        if (cur.Owner.CalleeSelfBinding is { } selfB)
                        {
                            return selfB;
                        }
                    }
                }

                cur = cur.Parent;
            }

            return null;
        }
    }

    private sealed class FunctionScope
    {
        public FunctionScope? Parent { get; }
        public string Name { get; }
        public bool IsScript { get; }
        public bool IsArrow { get; }
        public bool IsAsync { get; }
        public bool IsGenerator { get; }
        public IReadOnlyList<JsParam> Parameters { get; }
        public IReadOnlyList<JsStmt> Body { get; }
        public JsExpr? ExpressionBody { get; }
        public List<JsClassMember>? InstanceFields { get; }
        public bool HasSuperClass { get; }
        public bool IsNamedFuncExpr { get; }
        public JsSourceSlice? SourceSlice { get; }

        public int ParamCount { get; set; }
        public bool HasRestParam { get; set; }
        public bool NeedsArguments { get; set; }
        public Binding? CapturedArgumentsBinding { get; set; }
        public Binding? CalleeSelfBinding { get; set; }
        public bool NeedsCalleeSelf { get; set; }

        public List<LocalSlotInfo> Locals { get; } = [];
        public List<UpvalueEntry> Upvalues { get; } = [];
        public LexicalScope RootScope { get; }
        public Dictionary<object, LexicalScope> NodeScopes { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<object, FunctionScope> ChildFunctions { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<JsForStmt, List<Binding>> ForLetBindings { get; } = new(ReferenceEqualityComparer.Instance);

        public FunctionScope(
            FunctionScope? parent,
            LexicalScope? enclosingLexical,
            string name,
            bool isScript,
            bool isArrow,
            bool isAsync,
            IReadOnlyList<JsParam> parameters,
            IReadOnlyList<JsStmt> body,
            JsExpr? expressionBody,
            List<JsClassMember>? instanceFields,
            bool hasSuperClass,
            bool isNamedFuncExpr = false,
            bool isGenerator = false,
            JsSourceSlice? sourceSlice = null)
        {
            Parent = parent;
            Name = name;
            IsScript = isScript;
            IsArrow = isArrow;
            IsAsync = isAsync;
            IsGenerator = isGenerator;
            Parameters = parameters;
            Body = body;
            ExpressionBody = expressionBody;
            InstanceFields = instanceFields;
            HasSuperClass = hasSuperClass;
            IsNamedFuncExpr = isNamedFuncExpr && !isArrow && !string.IsNullOrEmpty(name);
            SourceSlice = sourceSlice;

            RootScope = new LexicalScope(this, enclosingLexical, isScriptTopLevel: isScript, isFunctionRoot: !isScript);
        }

        public int AddLocal(string name, bool isConst)
        {
            var slot = Locals.Count;
            Locals.Add(new LocalSlotInfo(slot, name, isConst));
            return slot;
        }

        public int EnsureUpvalue(Binding target)
        {
            for (var i = 0; i < Upvalues.Count; i++)
            {
                if (ReferenceEquals(Upvalues[i].Target, target))
                {
                    return i;
                }
            }

            int parentIndex;
            bool isLocal;
            if (ReferenceEquals(Parent, target.OwnerFunction))
            {
                isLocal = true;
                parentIndex = target.LocalSlot;
                target.IsCaptured = true;
                target.OwnerFunction.Locals[target.LocalSlot].IsCaptured = true;
            }
            else
            {
                isLocal = false;
                parentIndex = Parent!.EnsureUpvalue(target);
            }

            var idx = Upvalues.Count;
            Upvalues.Add(new UpvalueEntry(idx, target.Name, isLocal, parentIndex, target.IsConst, target));
            return idx;
        }

        public FunctionScope? FindEnclosingNonArrowFunction()
        {
            var cur = this;
            while (cur is not null)
            {
                if (!cur.IsArrow)
                {
                    return cur.IsScript ? null : cur;
                }

                cur = cur.Parent;
            }

            return null;
        }
    }

    // =========================================================================
    // Scope & Closure Capture Analyzer
    // =========================================================================

    private sealed class ScopeAnalyzer
    {
        public void AnalyzeScript(FunctionScope scriptFn, IReadOnlyList<JsStmt> program)
        {
            HoistScopeDeclarations(scriptFn, program);
            DeclareBlockLevelBindings(scriptFn.RootScope, program);
            AnalyzeStatements(scriptFn, scriptFn.RootScope, program);
        }

        public void AnalyzeStandaloneFunction(FunctionScope fn)
        {
            AnalyzeFunction(fn);
        }

        private void AnalyzeFunction(FunctionScope fn)
        {
            // Fixed parameters occupy slots 0..ParamCount-1 (Wait: CalleeSelf may have taken slot 0 if allocated in ctor!
            // NO! Fixed parameters MUST occupy slots 0..ParamCount-1 because VM copies arg[0..ParamCount-1] into locals[0..ParamCount-1]!)
            // Note: We ensure CalleeSelf is allocated AFTER fixed parameters!
            // Let's double check: CalleeScope in constructor allocated a slot BEFORE params. Let's NOT allocate CalleeSelf in ctor!
            // Instead we reserve fixed params first in AnalyzeFunction and allocate CalleeSelf after params.
            var fixedCount = 0;
            for (var i = 0; i < fn.Parameters.Count; i++)
            {
                if (fn.Parameters[i].IsRest)
                {
                    fn.HasRestParam = true;
                    break;
                }

                fixedCount++;
            }

            fn.ParamCount = fixedCount;

            // Reserve slots 0..ParamCount-1 strictly for fixed params.
            for (var i = 0; i < fixedCount; i++)
            {
                var p = fn.Parameters[i];
                if (p.Pattern is JsIdentPattern id && !fn.RootScope.Bindings.ContainsKey(id.Name))
                {
                    fn.RootScope.DeclareLocal(id.Name, JsVarKind.Let);
                }
                else
                {
                    // Raw arg slot (temp holder for destructured or duplicate param)
                    fn.AddLocal(string.Empty, isConst: false);
                }
            }

            // Declare identifiers inside destructured fixed params and rest param.
            for (var i = 0; i < fn.Parameters.Count; i++)
            {
                var p = fn.Parameters[i];
                if (p.IsRest || p.Pattern is not JsIdentPattern)
                {
                    DeclarePatternBindings(fn.RootScope, p.Pattern, JsVarKind.Let);
                }
            }

            // Analyze parameter default expressions & computed keys.
            foreach (var p in fn.Parameters)
            {
                if (p.DefaultValue is not null)
                {
                    AnalyzeExpr(fn, fn.RootScope, p.DefaultValue);
                }

                AnalyzePatternExprs(fn, fn.RootScope, p.Pattern);
            }

            // Analyze class instance field initializers (emitted at start of ctor).
            if (fn.InstanceFields is not null)
            {
                foreach (var field in fn.InstanceFields)
                {
                    if (field.ComputedKey is not null)
                    {
                        AnalyzeExpr(fn, fn.RootScope, field.ComputedKey);
                    }

                    if (field.FieldInit is not null)
                    {
                        AnalyzeExpr(fn, fn.RootScope, field.FieldInit);
                    }
                }
            }

            if (fn.ExpressionBody is not null)
            {
                AnalyzeExpr(fn, fn.RootScope, fn.ExpressionBody);
            }
            else
            {
                HoistScopeDeclarations(fn, fn.Body);
                DeclareBlockLevelBindings(fn.RootScope, fn.Body);
                AnalyzeStatements(fn, fn.RootScope, fn.Body);
            }
        }

        private void HoistScopeDeclarations(FunctionScope fn, IReadOnlyList<JsStmt> statements)
        {
            foreach (var stmt in statements)
            {
                switch (stmt)
                {
                    case JsFunctionDeclStmt fd:
                    {
                        fn.RootScope.HoistedFunctions.Add(fd);
                        if (fn.IsScript)
                        {
                            fn.RootScope.DeclareGlobal(fd.Name, JsVarKind.Var, BindingKind.GlobalVar);
                        }
                        else
                        {
                            fn.RootScope.DeclareLocal(fd.Name, JsVarKind.Var);
                        }

                        break;
                    }
                    case JsVarDeclStmt { Kind: JsVarKind.Var } vd:
                        HoistVarDeclarators(fn, vd.Declarators);
                        break;
                    case JsBlockStmt blk:
                        HoistVarOnly(fn, blk.Statements);
                        break;
                    case JsIfStmt ifs:
                        HoistVarOnly(fn, [ifs.Consequent]);
                        if (ifs.Alternate is not null)
                        {
                            HoistVarOnly(fn, [ifs.Alternate]);
                        }

                        break;
                    case JsForStmt fors:
                        if (fors.Init is JsVarDeclStmt { Kind: JsVarKind.Var } fvd)
                        {
                            HoistVarDeclarators(fn, fvd.Declarators);
                        }

                        HoistVarOnly(fn, [fors.Body]);
                        break;
                    case JsForInStmt fin:
                        if (fin.VarKind == JsVarKind.Var)
                        {
                            HoistPatternVars(fn, fin.Left);
                        }

                        HoistVarOnly(fn, [fin.Body]);
                        break;
                    case JsForOfStmt fof:
                        if (fof.VarKind == JsVarKind.Var)
                        {
                            HoistPatternVars(fn, fof.Left);
                        }

                        HoistVarOnly(fn, [fof.Body]);
                        break;
                    case JsWhileStmt wh:
                        HoistVarOnly(fn, [wh.Body]);
                        break;
                    case JsDoWhileStmt dw:
                        HoistVarOnly(fn, [dw.Body]);
                        break;
                    case JsSwitchStmt sw:
                        foreach (var c in sw.Cases)
                        {
                            HoistVarOnly(fn, c.Consequent);
                        }

                        break;
                    case JsLabeledStmt lbl:
                        HoistVarOnly(fn, [lbl.Body]);
                        break;
                    case JsTryStmt tr:
                        HoistVarOnly(fn, tr.Block);
                        if (tr.CatchBlock is not null)
                        {
                            HoistVarOnly(fn, tr.CatchBlock);
                        }

                        if (tr.FinallyBlock is not null)
                        {
                            HoistVarOnly(fn, tr.FinallyBlock);
                        }

                        break;
                }
            }
        }

        private void HoistVarOnly(FunctionScope fn, IReadOnlyList<JsStmt> statements)
        {
            foreach (var stmt in statements)
            {
                switch (stmt)
                {
                    case JsVarDeclStmt { Kind: JsVarKind.Var } vd:
                        HoistVarDeclarators(fn, vd.Declarators);
                        break;
                    case JsBlockStmt blk:
                        HoistVarOnly(fn, blk.Statements);
                        break;
                    case JsIfStmt ifs:
                        HoistVarOnly(fn, [ifs.Consequent]);
                        if (ifs.Alternate is not null)
                        {
                            HoistVarOnly(fn, [ifs.Alternate]);
                        }

                        break;
                    case JsWhileStmt wh:
                        HoistVarOnly(fn, [wh.Body]);
                        break;
                    case JsDoWhileStmt dw:
                        HoistVarOnly(fn, [dw.Body]);
                        break;
                    case JsForStmt fors:
                        if (fors.Init is JsVarDeclStmt { Kind: JsVarKind.Var } fvd)
                        {
                            HoistVarDeclarators(fn, fvd.Declarators);
                        }

                        HoistVarOnly(fn, [fors.Body]);
                        break;
                    case JsForInStmt fin:
                        if (fin.VarKind == JsVarKind.Var)
                        {
                            HoistPatternVars(fn, fin.Left);
                        }

                        HoistVarOnly(fn, [fin.Body]);
                        break;
                    case JsForOfStmt fof:
                        if (fof.VarKind == JsVarKind.Var)
                        {
                            HoistPatternVars(fn, fof.Left);
                        }

                        HoistVarOnly(fn, [fof.Body]);
                        break;
                    case JsSwitchStmt sw:
                        foreach (var c in sw.Cases)
                        {
                            HoistVarOnly(fn, c.Consequent);
                        }

                        break;
                    case JsLabeledStmt lbl:
                        HoistVarOnly(fn, [lbl.Body]);
                        break;
                    case JsTryStmt tr:
                        HoistVarOnly(fn, tr.Block);
                        if (tr.CatchBlock is not null)
                        {
                            HoistVarOnly(fn, tr.CatchBlock);
                        }

                        if (tr.FinallyBlock is not null)
                        {
                            HoistVarOnly(fn, tr.FinallyBlock);
                        }

                        break;
                }
            }
        }

        private void HoistVarDeclarators(FunctionScope fn, IReadOnlyList<JsVarDeclarator> declarators)
        {
            foreach (var d in declarators)
            {
                HoistPatternVars(fn, d.Pattern);
            }
        }

        private void HoistPatternVars(FunctionScope fn, JsPattern pattern)
        {
            switch (pattern)
            {
                case JsIdentPattern id:
                    if (fn.IsScript)
                    {
                        if (!fn.RootScope.Bindings.ContainsKey(id.Name))
                        {
                            fn.RootScope.DeclareGlobal(id.Name, JsVarKind.Var, BindingKind.GlobalVar);
                            fn.RootScope.HoistedGlobalVars.Add(id.Name);
                        }
                    }
                    else
                    {
                        if (!fn.RootScope.Bindings.ContainsKey(id.Name))
                        {
                            var b = fn.RootScope.DeclareLocal(id.Name, JsVarKind.Var);
                            fn.RootScope.HoistedLocalVars.Add(b);
                        }
                    }

                    break;
                case JsDefaultPattern dp:
                    HoistPatternVars(fn, dp.Pattern);
                    break;
                case JsArrayPattern ap:
                    foreach (var el in ap.Elements)
                    {
                        if (el is not null)
                        {
                            HoistPatternVars(fn, el);
                        }
                    }

                    if (ap.Rest is not null)
                    {
                        HoistPatternVars(fn, ap.Rest);
                    }

                    break;
                case JsObjectPattern op:
                    foreach (var prop in op.Properties)
                    {
                        HoistPatternVars(fn, prop.Target);
                    }

                    if (op.RestName is not null)
                    {
                        HoistPatternVars(fn, new JsIdentPattern(op.RestName));
                    }

                    break;
            }
        }

        private void DeclareBlockLevelBindings(LexicalScope scope, IReadOnlyList<JsStmt> statements)
        {
            foreach (var stmt in statements)
            {
                switch (stmt)
                {
                    case JsVarDeclStmt { Kind: JsVarKind.Let or JsVarKind.Const } vd:
                        foreach (var d in vd.Declarators)
                        {
                            DeclarePatternBindings(scope, d.Pattern, vd.Kind);
                        }

                        break;
                    case JsClassDeclStmt cls:
                        if (scope.IsScriptTopLevel)
                        {
                            scope.DeclareGlobal(cls.Name, JsVarKind.Let, BindingKind.GlobalLet);
                        }
                        else
                        {
                            scope.DeclareLocal(cls.Name, JsVarKind.Let);
                        }

                        break;
                    case JsFunctionDeclStmt fd when !scope.IsFunctionRoot && !scope.IsScriptTopLevel:
                        scope.DeclareLocal(fd.Name, JsVarKind.Let);
                        break;
                }
            }
        }

        private List<Binding> DeclarePatternBindings(LexicalScope scope, JsPattern pattern, JsVarKind kind)
        {
            var list = new List<Binding>();
            CollectPatternBindings(scope, pattern, kind, list);
            return list;
        }

        private void CollectPatternBindings(LexicalScope scope, JsPattern pattern, JsVarKind kind, List<Binding> list)
        {
            switch (pattern)
            {
                case JsIdentPattern id:
                {
                    Binding b;
                    if (scope.IsScriptTopLevel)
                    {
                        b = scope.DeclareGlobal(id.Name, kind, kind == JsVarKind.Var ? BindingKind.GlobalVar : BindingKind.GlobalLet);
                    }
                    else
                    {
                        b = scope.DeclareLocal(id.Name, kind);
                    }

                    list.Add(b);
                    break;
                }
                case JsDefaultPattern dp:
                    CollectPatternBindings(scope, dp.Pattern, kind, list);
                    break;
                case JsArrayPattern ap:
                    foreach (var el in ap.Elements)
                    {
                        if (el is not null)
                        {
                            CollectPatternBindings(scope, el, kind, list);
                        }
                    }

                    if (ap.Rest is not null)
                    {
                        CollectPatternBindings(scope, ap.Rest, kind, list);
                    }

                    break;
                case JsObjectPattern op:
                    foreach (var prop in op.Properties)
                    {
                        CollectPatternBindings(scope, prop.Target, kind, list);
                    }

                    if (op.RestName is not null)
                    {
                        CollectPatternBindings(scope, new JsIdentPattern(op.RestName), kind, list);
                    }

                    break;
            }
        }

        private void AnalyzeStatements(FunctionScope fn, LexicalScope scope, IReadOnlyList<JsStmt> statements)
        {
            // First analyze hoisted functions in this scope if any
            if (ReferenceEquals(scope, fn.RootScope) && scope.HoistedFunctions.Count > 0)
            {
                foreach (var fd in scope.HoistedFunctions)
                {
                    AnalyzeFunctionDecl(fn, scope, fd);
                }
            }

            foreach (var stmt in statements)
            {
                AnalyzeStmt(fn, scope, stmt);
            }
        }

        private void AnalyzeFunctionDecl(FunctionScope parentFn, LexicalScope scope, JsFunctionDeclStmt fd)
        {
            if (parentFn.ChildFunctions.ContainsKey(fd))
            {
                return;
            }

            var child = CreateChildFunction(
                parentFn,
                scope,
                fd.Name,
                isArrow: false,
                isAsync: fd.IsAsync,
                parameters: fd.Params,
                body: fd.Body,
                expressionBody: null,
                instanceFields: null,
                hasSuperClass: false,
                isNamedFuncExpr: false,
                isGenerator: fd.IsGenerator,
                sourceSlice: fd.SourceSlice);
            parentFn.ChildFunctions[fd] = child;
            AnalyzeFunction(child);
        }

        private static FunctionScope CreateChildFunction(
            FunctionScope parentFn,
            LexicalScope enclosingScope,
            string name,
            bool isArrow,
            bool isAsync,
            IReadOnlyList<JsParam> parameters,
            IReadOnlyList<JsStmt> body,
            JsExpr? expressionBody,
            List<JsClassMember>? instanceFields,
            bool hasSuperClass,
            bool isNamedFuncExpr,
            bool isGenerator = false,
            JsSourceSlice? sourceSlice = null)
        {
            // Note: do NOT pass isNamedFuncExpr to ctor so fixed param slots are always 0..ParamCount-1!
            // We create CalleeSelf binding lazily after fixed params if needed.
            var child = new FunctionScope(
                parentFn,
                enclosingScope,
                name,
                isScript: false,
                isArrow: isArrow,
                isAsync: isAsync,
                parameters: parameters,
                body: body,
                expressionBody: expressionBody,
                instanceFields: instanceFields,
                hasSuperClass: hasSuperClass,
                isNamedFuncExpr: isNamedFuncExpr,
                isGenerator: isGenerator,
                sourceSlice: sourceSlice);
            return child;
        }

        private void AnalyzeStmt(FunctionScope fn, LexicalScope scope, JsStmt stmt)
        {
            switch (stmt)
            {
                case JsEmptyStmt:
                    break;
                case JsBlockStmt blk:
                {
                    var blkScope = new LexicalScope(fn, scope);
                    fn.NodeScopes[blk] = blkScope;
                    DeclareBlockLevelBindings(blkScope, blk.Statements);
                    foreach (var s in blk.Statements)
                    {
                        AnalyzeStmt(fn, blkScope, s);
                    }

                    break;
                }
                case JsExprStmt es:
                    AnalyzeExpr(fn, scope, es.Expression);
                    break;
                case JsVarDeclStmt vd:
                    foreach (var d in vd.Declarators)
                    {
                        if (d.Init is not null)
                        {
                            AnalyzeExpr(fn, scope, d.Init);
                        }

                        AnalyzePatternExprs(fn, scope, d.Pattern);
                    }

                    break;
                case JsFunctionDeclStmt fd:
                    if (!fn.ChildFunctions.ContainsKey(fd))
                    {
                        AnalyzeFunctionDecl(fn, scope, fd);
                    }

                    break;
                case JsClassDeclStmt cls:
                    AnalyzeClass(fn, scope, cls, cls.Name, cls.SuperClass, cls.Members);
                    break;
                case JsIfStmt ifs:
                    AnalyzeExpr(fn, scope, ifs.Test);
                    AnalyzeStmt(fn, scope, ifs.Consequent);
                    if (ifs.Alternate is not null)
                    {
                        AnalyzeStmt(fn, scope, ifs.Alternate);
                    }

                    break;
                case JsWhileStmt wh:
                    AnalyzeExpr(fn, scope, wh.Test);
                    AnalyzeStmt(fn, scope, wh.Body);
                    break;
                case JsDoWhileStmt dw:
                    AnalyzeStmt(fn, scope, dw.Body);
                    AnalyzeExpr(fn, scope, dw.Test);
                    break;
                case JsForStmt fors:
                {
                    var forScope = new LexicalScope(fn, scope);
                    fn.NodeScopes[fors] = forScope;
                    if (fors.Init is JsVarDeclStmt { Kind: JsVarKind.Let or JsVarKind.Const } vd)
                    {
                        var letBindings = new List<Binding>();
                        foreach (var d in vd.Declarators)
                        {
                            letBindings.AddRange(DeclarePatternBindings(forScope, d.Pattern, vd.Kind));
                        }

                        fn.ForLetBindings[fors] = letBindings;
                    }

                    if (fors.Init is not null)
                    {
                        AnalyzeStmt(fn, forScope, fors.Init);
                    }

                    if (fors.Test is not null)
                    {
                        AnalyzeExpr(fn, forScope, fors.Test);
                    }

                    if (fors.Update is not null)
                    {
                        AnalyzeExpr(fn, forScope, fors.Update);
                    }

                    AnalyzeStmt(fn, forScope, fors.Body);
                    break;
                }
                case JsForInStmt fin:
                {
                    AnalyzeExpr(fn, scope, fin.Right);
                    var forScope = new LexicalScope(fn, scope);
                    fn.NodeScopes[fin] = forScope;
                    if (fin.VarKind is JsVarKind.Let or JsVarKind.Const)
                    {
                        DeclarePatternBindings(forScope, fin.Left, fin.VarKind.Value);
                    }

                    if (fin.VarKind.HasValue)
                    {
                        AnalyzePatternExprs(fn, forScope, fin.Left);
                    }
                    else if (fin.LeftExpr is not null)
                    {
                        AnalyzeExpr(fn, forScope, fin.LeftExpr);
                    }

                    AnalyzeStmt(fn, forScope, fin.Body);
                    break;
                }
                case JsForOfStmt fof:
                {
                    AnalyzeExpr(fn, scope, fof.Right);
                    var forScope = new LexicalScope(fn, scope);
                    fn.NodeScopes[fof] = forScope;
                    if (fof.VarKind is JsVarKind.Let or JsVarKind.Const)
                    {
                        DeclarePatternBindings(forScope, fof.Left, fof.VarKind.Value);
                    }

                    if (fof.VarKind.HasValue)
                    {
                        AnalyzePatternExprs(fn, forScope, fof.Left);
                    }
                    else if (fof.LeftExpr is not null)
                    {
                        AnalyzeExpr(fn, forScope, fof.LeftExpr);
                    }

                    AnalyzeStmt(fn, forScope, fof.Body);
                    break;
                }
                case JsSwitchStmt sw:
                {
                    AnalyzeExpr(fn, scope, sw.Discriminant);
                    var swScope = new LexicalScope(fn, scope);
                    fn.NodeScopes[sw] = swScope;
                    foreach (var c in sw.Cases)
                    {
                        DeclareBlockLevelBindings(swScope, c.Consequent);
                    }

                    foreach (var c in sw.Cases)
                    {
                        if (c.Test is not null)
                        {
                            AnalyzeExpr(fn, swScope, c.Test);
                        }

                        foreach (var s in c.Consequent)
                        {
                            AnalyzeStmt(fn, swScope, s);
                        }
                    }

                    break;
                }
                case JsLabeledStmt lbl:
                    AnalyzeStmt(fn, scope, lbl.Body);
                    break;
                case JsReturnStmt ret:
                    if (ret.Argument is not null)
                    {
                        AnalyzeExpr(fn, scope, ret.Argument);
                    }

                    break;
                case JsThrowStmt thr:
                    AnalyzeExpr(fn, scope, thr.Argument);
                    break;
                case JsTryStmt tr:
                {
                    var tryScope = new LexicalScope(fn, scope);
                    fn.NodeScopes[tr.Block] = tryScope;
                    DeclareBlockLevelBindings(tryScope, tr.Block);
                    foreach (var s in tr.Block)
                    {
                        AnalyzeStmt(fn, tryScope, s);
                    }

                    if (tr.CatchBlock is not null)
                    {
                        var catchScope = new LexicalScope(fn, scope);
                        fn.NodeScopes[tr] = catchScope;
                        if (tr.CatchParam is not null)
                        {
                            DeclarePatternBindings(catchScope, tr.CatchParam, JsVarKind.Let);
                            AnalyzePatternExprs(fn, catchScope, tr.CatchParam);
                        }

                        DeclareBlockLevelBindings(catchScope, tr.CatchBlock);
                        foreach (var s in tr.CatchBlock)
                        {
                            AnalyzeStmt(fn, catchScope, s);
                        }
                    }

                    if (tr.FinallyBlock is not null)
                    {
                        var finScope = new LexicalScope(fn, scope);
                        fn.NodeScopes[tr.FinallyBlock] = finScope;
                        DeclareBlockLevelBindings(finScope, tr.FinallyBlock);
                        foreach (var s in tr.FinallyBlock)
                        {
                            AnalyzeStmt(fn, finScope, s);
                        }
                    }

                    break;
                }
            }
        }

        private void AnalyzeClass(
            FunctionScope fn,
            LexicalScope scope,
            object astNode,
            string name,
            JsExpr? superClass,
            IReadOnlyList<JsClassMember> members)
        {
            if (superClass is not null)
            {
                AnalyzeExpr(fn, scope, superClass);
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

            IReadOnlyList<JsParam> ctorParams;
            IReadOnlyList<JsStmt> ctorBody;
            if (ctorExpr is not null)
            {
                ctorParams = ctorExpr.Params;
                ctorBody = ctorExpr.Body;
            }
            else
            {
                ctorParams = [];
                ctorBody = superClass is not null
                    ? [new JsExprStmt(new JsCallExpr(new JsSuperExpr(), [new JsSpreadExpr(new JsIdentExpr("arguments"))], Optional: false))]
                    : [];
            }

            var memberScope = scope;
            if (!string.IsNullOrEmpty(name))
            {
                memberScope = new LexicalScope(fn, scope);
                memberScope.DeclareLocal(name, JsVarKind.Const);
                fn.NodeScopes[astNode] = memberScope;
            }

            var ctorFn = CreateChildFunction(
                fn,
                memberScope,
                name,
                isArrow: false,
                isAsync: false,
                parameters: ctorParams,
                body: ctorBody,
                expressionBody: null,
                instanceFields: instanceFields.Count > 0 ? instanceFields : null,
                hasSuperClass: superClass is not null,
                isNamedFuncExpr: false);
            fn.ChildFunctions[astNode] = ctorFn;
            AnalyzeFunction(ctorFn);

            foreach (var m in members)
            {
                if (!m.IsStatic && m.Key == "constructor")
                {
                    continue;
                }

                if (m.ComputedKey is not null)
                {
                    AnalyzeExpr(fn, scope, m.ComputedKey);
                }

                if (m.IsStaticBlock && m.StaticBlockBody is not null)
                {
                    var sbFn = CreateChildFunction(
                        fn,
                        memberScope,
                        string.Empty,
                        isArrow: false,
                        isAsync: false,
                        parameters: [],
                        body: m.StaticBlockBody,
                        expressionBody: null,
                        instanceFields: null,
                        hasSuperClass: superClass is not null,
                        isNamedFuncExpr: false);
                    fn.ChildFunctions[m] = sbFn;
                    AnalyzeFunction(sbFn);
                }
                else if (m.Method is not null)
                {
                    var methodFn = CreateChildFunction(
                        fn,
                        memberScope,
                        m.Key,
                        isArrow: false,
                        isAsync: m.Method.IsAsync,
                        parameters: m.Method.Params,
                        body: m.Method.Body,
                        expressionBody: null,
                        instanceFields: null,
                        hasSuperClass: superClass is not null,
                        isNamedFuncExpr: false,
                        isGenerator: m.Method.IsGenerator);
                    fn.ChildFunctions[m] = methodFn;
                    AnalyzeFunction(methodFn);
                }
                else if (m.IsStatic && m.FieldInit is not null)
                {
                    AnalyzeExpr(fn, memberScope, m.FieldInit);
                }
            }
        }

        private void AnalyzePatternExprs(FunctionScope fn, LexicalScope scope, JsPattern pattern)
        {
            switch (pattern)
            {
                case JsDefaultPattern dp:
                    AnalyzeExpr(fn, scope, dp.DefaultValue);
                    AnalyzePatternExprs(fn, scope, dp.Pattern);
                    break;
                case JsArrayPattern ap:
                    foreach (var el in ap.Elements)
                    {
                        if (el is not null)
                        {
                            AnalyzePatternExprs(fn, scope, el);
                        }
                    }

                    if (ap.Rest is not null)
                    {
                        AnalyzePatternExprs(fn, scope, ap.Rest);
                    }

                    break;
                case JsObjectPattern op:
                    foreach (var prop in op.Properties)
                    {
                        if (prop.ComputedKey is not null)
                        {
                            AnalyzeExpr(fn, scope, prop.ComputedKey);
                        }

                        AnalyzePatternExprs(fn, scope, prop.Target);
                    }

                    break;
            }
        }

        private void AnalyzeExpr(FunctionScope fn, LexicalScope scope, JsExpr expr)
        {
            switch (expr)
            {
                case JsIdentExpr id:
                    ResolveReference(fn, scope, id.Name);
                    break;
                case JsTemplateExpr tpl:
                    foreach (var e in tpl.Expressions)
                    {
                        AnalyzeExpr(fn, scope, e);
                    }

                    break;
                case JsSpreadExpr sp:
                    AnalyzeExpr(fn, scope, sp.Argument);
                    break;
                case JsArrayExpr arr:
                    foreach (var el in arr.Elements)
                    {
                        if (el is not null)
                        {
                            AnalyzeExpr(fn, scope, el);
                        }
                    }

                    break;
                case JsObjectExpr obj:
                    foreach (var p in obj.Properties)
                    {
                        if (p.ComputedKey is not null)
                        {
                            AnalyzeExpr(fn, scope, p.ComputedKey);
                        }

                        AnalyzeExpr(fn, scope, p.Value);
                    }

                    break;
                case JsFunctionExpr fe:
                {
                    var child = CreateChildFunction(
                        fn,
                        scope,
                        fe.Name ?? string.Empty,
                        isArrow: fe.IsArrow,
                        isAsync: fe.IsAsync,
                        parameters: fe.Params,
                        body: fe.Body,
                        expressionBody: fe.ExpressionBody,
                        instanceFields: null,
                        hasSuperClass: false,
                        isNamedFuncExpr: !fe.IsArrow && !string.IsNullOrEmpty(fe.Name),
                        isGenerator: fe.IsGenerator,
                        sourceSlice: fe.SourceSlice);
                    fn.ChildFunctions[fe] = child;
                    AnalyzeFunction(child);
                    break;
                }
                case JsClassExpr cls:
                    AnalyzeClass(fn, scope, cls, cls.Name ?? string.Empty, cls.SuperClass, cls.Members);
                    break;
                case JsUnaryExpr un:
                    AnalyzeExpr(fn, scope, un.Argument);
                    break;
                case JsBinaryExpr bin:
                    AnalyzeExpr(fn, scope, bin.Left);
                    AnalyzeExpr(fn, scope, bin.Right);
                    break;
                case JsLogicalExpr log:
                    AnalyzeExpr(fn, scope, log.Left);
                    AnalyzeExpr(fn, scope, log.Right);
                    break;
                case JsConditionalExpr cond:
                    AnalyzeExpr(fn, scope, cond.Test);
                    AnalyzeExpr(fn, scope, cond.Consequent);
                    AnalyzeExpr(fn, scope, cond.Alternate);
                    break;
                case JsAssignExpr assign:
                    AnalyzeExpr(fn, scope, assign.Left);
                    AnalyzeExpr(fn, scope, assign.Right);
                    break;
                case JsSequenceExpr seq:
                    foreach (var e in seq.Expressions)
                    {
                        AnalyzeExpr(fn, scope, e);
                    }

                    break;
                case JsMemberExpr mem:
                    AnalyzeExpr(fn, scope, mem.Object);
                    if (mem.Computed)
                    {
                        AnalyzeExpr(fn, scope, mem.Property);
                    }

                    break;
                case JsCallExpr call:
                    if (call.Callee is JsIdentExpr { Name: "eval" })
                    {
                        fn.NeedsArguments = true;
                    }

                    AnalyzeExpr(fn, scope, call.Callee);
                    foreach (var arg in call.Arguments)
                    {
                        AnalyzeExpr(fn, scope, arg);
                    }

                    break;
                case JsNewExpr nw:
                    AnalyzeExpr(fn, scope, nw.Callee);
                    foreach (var arg in nw.Arguments)
                    {
                        AnalyzeExpr(fn, scope, arg);
                    }

                    break;
                case JsAwaitExpr aw:
                    AnalyzeExpr(fn, scope, aw.Argument);
                    break;
                case JsYieldExpr y:
                    if (y.Argument is not null)
                    {
                        AnalyzeExpr(fn, scope, y.Argument);
                    }
                    break;
                case JsDynamicImportExpr di:
                    AnalyzeExpr(fn, scope, di.Specifier);
                    break;
                case JsImportMetaExpr:
                    break;
            }
        }

        private void ResolveReference(FunctionScope currentFn, LexicalScope scope, string name)
        {
            var binding = scope.Resolve(name, createCalleeSelf: true);
            if (binding is null)
            {
                // Special case: implicit 'arguments' in non-arrow function (or arrow inheriting from enclosing non-arrow)
                if (name == "arguments")
                {
                    var owner = currentFn.FindEnclosingNonArrowFunction();
                    if (owner is not null)
                    {
                        owner.NeedsArguments = true;
                        if (!ReferenceEquals(owner, currentFn))
                        {
                            // Arrow function referencing enclosing 'arguments' -> capture it as a cell!
                            if (owner.CapturedArgumentsBinding is null)
                            {
                                var slot = owner.AddLocal("arguments", isConst: false);
                                owner.CapturedArgumentsBinding = new Binding("arguments", BindingKind.Local, JsVarKind.Let, owner, slot)
                                {
                                    IsCaptured = true,
                                };
                                owner.Locals[slot].IsCaptured = true;
                            }

                            currentFn.EnsureUpvalue(owner.CapturedArgumentsBinding);
                        }
                    }

                    return;
                }

                return;
            }

            if (binding.Kind is BindingKind.GlobalVar or BindingKind.GlobalLet)
            {
                return;
            }

            if (!ReferenceEquals(binding.OwnerFunction, currentFn))
            {
                currentFn.EnsureUpvalue(binding);
            }
        }
    }

    // =========================================================================
    // Bytecode Emitter (Pass 3)
    // =========================================================================

    private sealed class ControlTarget
    {
        public string? Label { get; }
        public bool IsLoop { get; }
        public int BreakLabel { get; }
        public int ContinueLabel { get; }
        public int TryDepth { get; }

        public ControlTarget(string? label, bool isLoop, int breakLabel, int continueLabel, int tryDepth)
        {
            Label = label;
            IsLoop = isLoop;
            BreakLabel = breakLabel;
            ContinueLabel = continueLabel;
            TryDepth = tryDepth;
        }
    }

    private sealed class ChunkEmitter
    {
        private readonly FunctionScope _fn;
        private readonly List<JsInstruction> _code = [];
        private readonly List<JsValue> _constants = [];
        private readonly Dictionary<string, int> _stringConstMap = new(StringComparer.Ordinal);
        private readonly Dictionary<long, int> _numberConstMap = new();
        private readonly List<object> _fallbackAst = [];
        private readonly List<string> _names = [];
        private readonly Dictionary<string, int> _nameMap = new(StringComparer.Ordinal);
        private readonly List<JsBytecodeChunk> _nestedChunks = [];
        private readonly List<JsExceptionHandler> _exceptionHandlers = [];
        private readonly List<PropertyGetCache> _getCaches = [];
        private readonly List<PropertySetCache> _setCaches = [];
        private readonly List<GlobalVarCache> _globalCaches = [];
        private readonly Dictionary<string, int> _globalCacheMap = new(StringComparer.Ordinal);

        // Label management for forward/backward jumps
        private readonly List<int> _labelTargets = [];
        private readonly List<(int InstrIndex, int LabelId)> _jumpPatches = [];
        private readonly List<(int InstrIndex, int LabelId)> _jumpPatchesB = [];

        private readonly List<ControlTarget> _controlStack = [];
        private int _currentTryDepth;
        private int _scriptResultSlot = -1;

        public ChunkEmitter(FunctionScope fn)
        {
            _fn = fn;
        }

        private int CurrentIp => _code.Count;

        public JsBytecodeChunk EmitChunk()
        {
            if (_fn.IsScript)
            {
                EmitScriptPrologueAndBody();
            }
            else
            {
                EmitFunctionPrologueAndBody();
            }

            PatchLabels();

            var localCount = _fn.Locals.Count;
            var hasCells = false;
            for (var i = 0; i < localCount; i++)
            {
                if (_fn.Locals[i].IsCaptured)
                {
                    hasCells = true;
                    break;
                }
            }

            bool[] localIsCell;
            if (hasCells)
            {
                localIsCell = new bool[localCount];
                for (var i = 0; i < localCount; i++)
                {
                    localIsCell[i] = _fn.Locals[i].IsCaptured;
                }
            }
            else
            {
                localIsCell = [];
            }

            string[] localNames;
            if (_fallbackAst.Count > 0 && localCount > 0)
            {
                localNames = new string[localCount];
                for (var i = 0; i < localCount; i++)
                {
                    localNames[i] = _fn.Locals[i].Name;
                }
            }
            else
            {
                localNames = [];
            }

            JsUpvalueDesc[] upvalueDescs;
            if (_fn.Upvalues.Count > 0)
            {
                upvalueDescs = new JsUpvalueDesc[_fn.Upvalues.Count];
                for (var i = 0; i < _fn.Upvalues.Count; i++)
                {
                    upvalueDescs[i] = new JsUpvalueDesc(_fn.Upvalues[i].IsLocal, _fn.Upvalues[i].ParentIndex);
                }
            }
            else
            {
                upvalueDescs = [];
            }

            var declaredLength = 0;
            if (!_fn.IsScript)
            {
                foreach (var p in _fn.Parameters)
                {
                    if (p.IsRest || p.DefaultValue is not null)
                    {
                        break;
                    }

                    declaredLength++;
                }
            }

            var codeArr = _code.Count == 0 ? [] : _code.ToArray();
            var needsArgs = _fn.NeedsArguments || _fallbackAst.Count > 0;
            var maxStack = ComputeMaxStackDepth(codeArr);
            var isFastCall = !_fn.IsScript && !_fn.IsAsync && !_fn.IsGenerator && !hasCells && !_fn.HasRestParam && !needsArgs;

            return new JsBytecodeChunk
            {
                Code = codeArr,
                Constants = _constants.Count == 0 ? [] : [.. _constants],
                FallbackAst = _fallbackAst.Count == 0 ? [] : [.. _fallbackAst],
                Names = _names.Count == 0 ? [] : [.. _names],
                NestedChunks = _nestedChunks.Count == 0 ? [] : [.. _nestedChunks],
                ExceptionHandlers = _exceptionHandlers.Count == 0 ? [] : [.. _exceptionHandlers],
                GetCaches = _getCaches.Count == 0 ? [] : [.. _getCaches],
                SetCaches = _setCaches.Count == 0 ? [] : [.. _setCaches],
                GlobalCaches = _globalCaches.Count == 0 ? [] : [.. _globalCaches],
                LocalCount = localCount,
                ParamCount = _fn.ParamCount,
                DeclaredLength = declaredLength,
                MaxStackDepth = maxStack,
                UpvalueDescs = upvalueDescs,
                LocalIsCell = localIsCell,
                LocalNames = localNames,
                HasLocalCells = hasCells,
                HasRestParam = _fn.HasRestParam,
                IsAsync = _fn.IsAsync,
                IsGenerator = _fn.IsGenerator,
                IsArrow = _fn.IsArrow,
                IsScript = _fn.IsScript,
                Name = _fn.Name,
                NeedsArguments = needsArgs,
                IsFastCall = isFastCall,
            };
        }

        private void EmitScriptPrologueAndBody()
        {
            _scriptResultSlot = AllocateTempLocal();
            Emit(JsOpCode.LoadUndefined);
            Emit(JsOpCode.InitLocal, _scriptResultSlot);

            // Hoist global var declarations (only define Undefined if not already on GlobalObject)
            foreach (var varName in _fn.RootScope.HoistedGlobalVars)
            {
                Emit(JsOpCode.DefineGlobalVar, AddName(varName), 1);
            }

            // Hoist top-level function declarations onto GlobalObject
            foreach (var fd in _fn.RootScope.HoistedFunctions)
            {
                var nestedIdx = CompileChildFunction(_fn.ChildFunctions[fd]);
                Emit(JsOpCode.CreateClosure, nestedIdx);
                Emit(JsOpCode.DefineGlobalVar, AddName(fd.Name), 0);
            }

            // Determine where completion value tracking is needed (skip hot loops before final expr!)
            var lastUncondExprIdx = -1;
            for (var i = _fn.Body.Count - 1; i >= 0; i--)
            {
                if (_fn.Body[i] is JsExprStmt)
                {
                    lastUncondExprIdx = i;
                    break;
                }
            }

            for (var i = 0; i < _fn.Body.Count; i++)
            {
                var needCompletion = i >= lastUncondExprIdx;
                EmitStmt(_fn.Body[i], _fn.RootScope, needCompletion, labels: null);
            }

            Emit(JsOpCode.LoadLocal, _scriptResultSlot);
            Emit(JsOpCode.Return);
        }

        private void EmitFunctionPrologueAndBody()
        {
            // 1. Named function expression self-binding
            if (_fn.NeedsCalleeSelf && _fn.CalleeSelfBinding is { } selfBinding)
            {
                Emit(JsOpCode.LoadCallee);
                if (selfBinding.IsCaptured)
                {
                    Emit(JsOpCode.InitLocalCell, selfBinding.LocalSlot, 1);
                }
                else
                {
                    Emit(JsOpCode.InitLocal, selfBinding.LocalSlot);
                }
            }

            // 2. Captured 'arguments' cell for inner arrow functions
            if (_fn.CapturedArgumentsBinding is { } argBinding)
            {
                Emit(JsOpCode.LoadArguments);
                Emit(JsOpCode.InitLocalCell, argBinding.LocalSlot, 0);
            }

            // 3. Parameters: defaults, destructuring, rest, and boxing captured simple params
            for (var i = 0; i < _fn.Parameters.Count; i++)
            {
                var p = _fn.Parameters[i];
                if (p.IsRest)
                {
                    Emit(JsOpCode.LoadRestArgs, _fn.ParamCount);
                    EmitBindPattern(p.Pattern, _fn.RootScope, JsVarKind.Let, isAssignment: false);
                    break;
                }

                if (p.Pattern is JsIdentPattern id &&
                    _fn.RootScope.Bindings.TryGetValue(id.Name, out var paramBinding) &&
                    paramBinding.LocalSlot == i)
                {
                    // Simple parameter already copied into locals[i] by VM
                    if (p.DefaultValue is not null)
                    {
                        var skipLabel = DefineLabel();
                        Emit(JsOpCode.LoadLocal, i);
                        Emit(JsOpCode.LoadUndefined);
                        Emit(JsOpCode.StrictEq);
                        EmitJump(JsOpCode.JumpIfFalse, skipLabel);
                        EmitExpr(p.DefaultValue, _fn.RootScope);
                        Emit(JsOpCode.StoreLocalPop, i);
                        MarkLabel(skipLabel);
                    }

                    if (paramBinding.IsCaptured)
                    {
                        Emit(JsOpCode.LoadLocal, i);
                        Emit(JsOpCode.InitLocalCell, i, 0);
                    }
                }
                else
                {
                    // Destructured or duplicate parameter: raw arg is in locals[i]
                    Emit(JsOpCode.LoadLocal, i);
                    if (p.DefaultValue is not null)
                    {
                        var keepLabel = DefineLabel();
                        Emit(JsOpCode.Dup);
                        Emit(JsOpCode.LoadUndefined);
                        Emit(JsOpCode.StrictEq);
                        EmitJump(JsOpCode.JumpIfFalse, keepLabel);
                        Emit(JsOpCode.Pop);
                        EmitExpr(p.DefaultValue, _fn.RootScope);
                        MarkLabel(keepLabel);
                    }

                    EmitBindPattern(p.Pattern, _fn.RootScope, JsVarKind.Let, isAssignment: false);
                }
            }

            // 4. Class instance field initializers (if this chunk is a class constructor)
            if (_fn.InstanceFields is not null)
            {
                foreach (var field in _fn.InstanceFields)
                {
                    Emit(JsOpCode.LoadThis);
                    if (field.ComputedKey is not null)
                    {
                        EmitExpr(field.ComputedKey, _fn.RootScope);
                        if (field.FieldInit is not null)
                        {
                            EmitExpr(field.FieldInit, _fn.RootScope);
                        }
                        else
                        {
                            Emit(JsOpCode.LoadUndefined);
                        }

                        Emit(JsOpCode.SetElem);
                        Emit(JsOpCode.Pop);
                    }
                    else
                    {
                        if (field.FieldInit is not null)
                        {
                            EmitExpr(field.FieldInit, _fn.RootScope);
                        }
                        else
                        {
                            Emit(JsOpCode.LoadUndefined);
                        }

                        Emit(JsOpCode.SetPropIC, AddSetCache(field.Key));
                        Emit(JsOpCode.Pop);
                    }
                }
            }

            // 5. Expression-bodied arrow function
            if (_fn.ExpressionBody is not null)
            {
                EmitExpr(_fn.ExpressionBody, _fn.RootScope);
                Emit(JsOpCode.Return);
                return;
            }

            // 6. Initialize hoisted local vars (Undefined; boxed into cell if captured)
            foreach (var varBinding in _fn.RootScope.HoistedLocalVars)
            {
                Emit(JsOpCode.LoadUndefined);
                if (varBinding.IsCaptured)
                {
                    Emit(JsOpCode.InitLocalCell, varBinding.LocalSlot, 0);
                }
                else
                {
                    Emit(JsOpCode.InitLocal, varBinding.LocalSlot);
                }
            }

            // 7. Initialize hoisted function declarations
            foreach (var fd in _fn.RootScope.HoistedFunctions)
            {
                var nestedIdx = CompileChildFunction(_fn.ChildFunctions[fd]);
                Emit(JsOpCode.CreateClosure, nestedIdx);
                var b = _fn.RootScope.Bindings[fd.Name];
                if (b.IsCaptured)
                {
                    Emit(JsOpCode.InitLocalCell, b.LocalSlot, 0);
                }
                else
                {
                    Emit(JsOpCode.InitLocal, b.LocalSlot);
                }
            }

            // 8. Emit body statements
            foreach (var stmt in _fn.Body)
            {
                EmitStmt(stmt, _fn.RootScope, needCompletion: false, labels: null);
            }

            // 9. Implicit return undefined (always emit unconditionally because a prior if/switch/loop
            //    may have marked a forward jump target right after a Return at CurrentIp!)
            Emit(JsOpCode.LoadUndefined);
            Emit(JsOpCode.Return);
        }

        // =====================================================================
        // Statement Emission
        // =====================================================================

        private void EmitStmt(JsStmt stmt, LexicalScope scope, bool needCompletion, List<string>? labels)
        {
            switch (stmt)
            {
                case JsEmptyStmt:
                    break;

                case JsLabeledStmt lbl:
                {
                    var nextLabels = labels ?? [];
                    nextLabels.Add(lbl.Label);
                    if (IsLoopOrSwitch(lbl.Body) || lbl.Body is JsLabeledStmt)
                    {
                        EmitStmt(lbl.Body, scope, needCompletion, nextLabels);
                    }
                    else
                    {
                        var breakLabel = DefineLabel();
                        foreach (var l in nextLabels)
                        {
                            _controlStack.Add(new ControlTarget(l, isLoop: false, breakLabel, -1, _currentTryDepth));
                        }

                        EmitStmt(lbl.Body, scope, needCompletion, labels: null);
                        _controlStack.RemoveRange(_controlStack.Count - nextLabels.Count, nextLabels.Count);
                        MarkLabel(breakLabel);
                    }

                    break;
                }

                case JsBlockStmt blk:
                {
                    var blkScope = _fn.NodeScopes[blk];
                    foreach (var s in blk.Statements)
                    {
                        EmitStmt(s, blkScope, needCompletion, labels: null);
                    }

                    break;
                }

                case JsExprStmt es:
                {
                    if (!needCompletion && TryEmitDiscardedExpr(es.Expression, scope))
                    {
                        break;
                    }

                    EmitExpr(es.Expression, scope);
                    if (needCompletion)
                    {
                        Emit(JsOpCode.StoreLocalPop, _scriptResultSlot);
                    }
                    else
                    {
                        Emit(JsOpCode.Pop);
                    }

                    break;
                }

                case JsVarDeclStmt vd:
                {
                    foreach (var d in vd.Declarators)
                    {
                        if (vd.Kind == JsVarKind.Var)
                        {
                            if (d.Init is not null)
                            {
                                EmitExpr(d.Init, scope);
                                EmitBindPattern(d.Pattern, scope, JsVarKind.Var, isAssignment: false);
                            }
                        }
                        else
                        {
                            if (d.Init is not null)
                            {
                                EmitExpr(d.Init, scope);
                            }
                            else
                            {
                                Emit(JsOpCode.LoadUndefined);
                            }

                            EmitBindPattern(d.Pattern, scope, vd.Kind, isAssignment: false);
                        }
                    }

                    break;
                }

                case JsFunctionDeclStmt fd:
                {
                    // Top-level/function-root function decls are already hoisted and initialized at scope entry.
                    if (!scope.IsFunctionRoot && !scope.IsScriptTopLevel)
                    {
                        var nestedIdx = CompileChildFunction(_fn.ChildFunctions[fd]);
                        Emit(JsOpCode.CreateClosure, nestedIdx);
                        var b = scope.Bindings[fd.Name];
                        if (b.IsCaptured)
                        {
                            Emit(JsOpCode.InitLocalCell, b.LocalSlot, 0);
                        }
                        else
                        {
                            Emit(JsOpCode.InitLocal, b.LocalSlot);
                        }
                    }

                    break;
                }

                case JsClassDeclStmt cls:
                {
                    EmitClass(cls, cls.SuperClass, cls.Members, scope);
                    var b = scope.Bindings[cls.Name];
                    if (b.Kind == BindingKind.GlobalLet)
                    {
                        Emit(JsOpCode.DeclareGlobalLet, AddName(cls.Name), 0);
                    }
                    else if (b.IsCaptured)
                    {
                        Emit(JsOpCode.InitLocalCell, b.LocalSlot, 0);
                    }
                    else
                    {
                        Emit(JsOpCode.InitLocal, b.LocalSlot);
                    }

                    break;
                }

                case JsIfStmt ifs:
                {
                    if (ifs.Alternate is null)
                    {
                        var endLabel = DefineLabel();
                        EmitJumpIfFalse(ifs.Test, scope, endLabel);
                        EmitStmt(ifs.Consequent, scope, needCompletion, labels: null);
                        MarkLabel(endLabel);
                    }
                    else
                    {
                        var elseLabel = DefineLabel();
                        var endLabel = DefineLabel();
                        EmitJumpIfFalse(ifs.Test, scope, elseLabel);
                        EmitStmt(ifs.Consequent, scope, needCompletion, labels: null);
                        EmitJump(JsOpCode.Jump, endLabel);
                        MarkLabel(elseLabel);
                        EmitStmt(ifs.Alternate, scope, needCompletion, labels: null);
                        MarkLabel(endLabel);
                    }

                    break;
                }

                case JsWhileStmt wh:
                {
                    // Loop inversion: Jump L_test; L_body: <body>; L_test: EmitJumpIfTrue(test, L_body); L_break:
                    var bodyLabel = DefineLabel();
                    var testLabel = DefineLabel();
                    var breakLabel = DefineLabel();

                    PushLoopTargets(labels, breakLabel, testLabel);

                    EmitJump(JsOpCode.Jump, testLabel);
                    MarkLabel(bodyLabel);
                    EmitStmt(wh.Body, scope, needCompletion, labels: null);
                    MarkLabel(testLabel);
                    EmitJumpIfTrue(wh.Test, scope, bodyLabel);
                    MarkLabel(breakLabel);

                    PopLoopTargets(labels);
                    break;
                }

                case JsDoWhileStmt dw:
                {
                    var bodyLabel = DefineLabel();
                    var continueLabel = DefineLabel();
                    var breakLabel = DefineLabel();

                    PushLoopTargets(labels, breakLabel, continueLabel);

                    MarkLabel(bodyLabel);
                    EmitStmt(dw.Body, scope, needCompletion, labels: null);
                    MarkLabel(continueLabel);
                    EmitJumpIfTrue(dw.Test, scope, bodyLabel);
                    MarkLabel(breakLabel);

                    PopLoopTargets(labels);
                    break;
                }

                case JsForStmt fors:
                {
                    var forScope = _fn.NodeScopes[fors];
                    if (fors.Init is not null)
                    {
                        EmitStmt(fors.Init, forScope, needCompletion: false, labels: null);
                    }

                    // Identify captured `for (let ...)` bindings that need a fresh cell per iteration
                    List<Binding>? capturedLetBindings = null;
                    if (_fn.ForLetBindings.TryGetValue(fors, out var letList))
                    {
                        foreach (var b in letList)
                        {
                            if (b.Kind == BindingKind.Local && b.IsCaptured)
                            {
                                capturedLetBindings ??= [];
                                capturedLetBindings.Add(b);
                            }
                        }
                    }

                    var bodyLabel = DefineLabel();
                    var continueLabel = DefineLabel();
                    var testLabel = DefineLabel();
                    var breakLabel = DefineLabel();

                    PushLoopTargets(labels, breakLabel, continueLabel);

                    if (fors.Test is not null)
                    {
                        EmitJump(JsOpCode.Jump, testLabel);
                    }

                    MarkLabel(bodyLabel);
                    EmitStmt(fors.Body, forScope, needCompletion, labels: null);

                    MarkLabel(continueLabel);
                    if (capturedLetBindings is not null)
                    {
                        // ES6 per-iteration lexical environment: copy current value into a fresh JsVmCell
                        foreach (var b in capturedLetBindings)
                        {
                            Emit(JsOpCode.LoadLocalCell, b.LocalSlot);
                            Emit(JsOpCode.InitLocalCell, b.LocalSlot, b.IsConst ? 1 : 0);
                        }
                    }

                    if (fors.Update is not null)
                    {
                        if (!TryEmitDiscardedExpr(fors.Update, forScope))
                        {
                            EmitExpr(fors.Update, forScope);
                            Emit(JsOpCode.Pop);
                        }
                    }

                    MarkLabel(testLabel);
                    if (fors.Test is not null)
                    {
                        EmitJumpIfTrue(fors.Test, forScope, bodyLabel);
                    }
                    else
                    {
                        EmitJump(JsOpCode.Jump, bodyLabel);
                    }

                    MarkLabel(breakLabel);
                    PopLoopTargets(labels);
                    break;
                }

                case JsForInStmt fin:
                {
                    var forScope = _fn.NodeScopes[fin];
                    var keysSlot = AllocateTempLocal();
                    var idxSlot = AllocateTempLocal();
                    var lenSlot = AllocateTempLocal();

                    EmitExpr(fin.Right, scope);
                    Emit(JsOpCode.GetForInKeys);
                    Emit(JsOpCode.Dup);
                    Emit(JsOpCode.StoreLocalPop, keysSlot);
                    Emit(JsOpCode.GetPropIC, AddGetCache("length"));
                    Emit(JsOpCode.StoreLocalPop, lenSlot);
                    Emit(JsOpCode.LoadInt, 0);
                    Emit(JsOpCode.InitLocal, idxSlot);

                    var bodyLabel = DefineLabel();
                    var continueLabel = DefineLabel();
                    var testLabel = DefineLabel();
                    var breakLabel = DefineLabel();

                    PushLoopTargets(labels, breakLabel, continueLabel);

                    EmitJump(JsOpCode.Jump, testLabel);
                    MarkLabel(bodyLabel);

                    Emit(JsOpCode.LoadLocal, keysSlot);
                    Emit(JsOpCode.LoadLocal, idxSlot);
                    Emit(JsOpCode.GetElem);
                    if (fin.VarKind.HasValue)
                    {
                        EmitBindPattern(fin.Left, forScope, fin.VarKind.Value, isAssignment: false);
                    }
                    else if (fin.LeftExpr is not null)
                    {
                        EmitAssignDestructure(fin.LeftExpr, forScope);
                    }
                    else
                    {
                        Emit(JsOpCode.Pop);
                    }

                    EmitStmt(fin.Body, forScope, needCompletion, labels: null);

                    MarkLabel(continueLabel);
                    Emit(JsOpCode.IncLocal, idxSlot, 1);
                    MarkLabel(testLabel);
                    Emit(JsOpCode.LoadLocal, idxSlot);
                    Emit(JsOpCode.LoadLocal, lenSlot);
                    EmitJump(JsOpCode.JumpIfLess, bodyLabel);

                    MarkLabel(breakLabel);
                    PopLoopTargets(labels);
                    break;
                }

                case JsForOfStmt fof:
                {
                    var forScope = _fn.NodeScopes[fof];
                    var iterSlot = AllocateTempLocal();

                    EmitExpr(fof.Right, scope);
                    if (fof.IsAwait)
                    {
                        Emit(JsOpCode.Await);
                    }
                    Emit(JsOpCode.GetIterator);
                    Emit(JsOpCode.StoreLocalPop, iterSlot);

                    var loopLabel = DefineLabel();
                    var breakLabel = DefineLabel();

                    PushLoopTargets(labels, breakLabel, loopLabel);

                    MarkLabel(loopLabel);
                    EmitIteratorNext(iterSlot, breakLabel);
                    if (fof.IsAwait)
                    {
                        Emit(JsOpCode.Await);
                    }
                    if (fof.VarKind.HasValue)
                    {
                        EmitBindPattern(fof.Left, forScope, fof.VarKind.Value, isAssignment: false);
                    }
                    else if (fof.LeftExpr is not null)
                    {
                        EmitAssignDestructure(fof.LeftExpr, forScope);
                    }
                    else
                    {
                        Emit(JsOpCode.Pop);
                    }

                    EmitStmt(fof.Body, forScope, needCompletion, labels: null);
                    EmitJump(JsOpCode.Jump, loopLabel);

                    MarkLabel(breakLabel);
                    PopLoopTargets(labels);
                    break;
                }

                case JsSwitchStmt sw:
                {
                    var swScope = _fn.NodeScopes[sw];
                    var discSlot = AllocateTempLocal();
                    EmitExpr(sw.Discriminant, scope);
                    Emit(JsOpCode.StoreLocalPop, discSlot);

                    var breakLabel = DefineLabel();
                    var caseLabels = new int[sw.Cases.Count];
                    var defaultIdx = -1;
                    for (var i = 0; i < sw.Cases.Count; i++)
                    {
                        caseLabels[i] = DefineLabel();
                        if (sw.Cases[i].Test is null)
                        {
                            defaultIdx = i;
                        }
                    }

                    PushSwitchTargets(labels, breakLabel);

                    // Case dispatch table
                    for (var i = 0; i < sw.Cases.Count; i++)
                    {
                        if (sw.Cases[i].Test is { } testExpr)
                        {
                            Emit(JsOpCode.LoadLocal, discSlot);
                            EmitExpr(testExpr, swScope);
                            Emit(JsOpCode.StrictEq);
                            EmitJump(JsOpCode.JumpIfTrue, caseLabels[i]);
                        }
                    }

                    EmitJump(JsOpCode.Jump, defaultIdx >= 0 ? caseLabels[defaultIdx] : breakLabel);

                    // Case bodies (with natural fallthrough)
                    for (var i = 0; i < sw.Cases.Count; i++)
                    {
                        MarkLabel(caseLabels[i]);
                        foreach (var s in sw.Cases[i].Consequent)
                        {
                            EmitStmt(s, swScope, needCompletion, labels: null);
                        }
                    }

                    MarkLabel(breakLabel);
                    PopSwitchTargets(labels);
                    break;
                }

                case JsBreakStmt brk:
                {
                    var target = FindControlTarget(brk.Label, requireLoop: false);
                    if (target is not null)
                    {
                        var unwind = _currentTryDepth - target.TryDepth;
                        if (unwind > 0)
                        {
                            EmitJumpUnwind(target.BreakLabel, unwind);
                        }
                        else
                        {
                            EmitJump(JsOpCode.Jump, target.BreakLabel);
                        }
                    }

                    break;
                }

                case JsContinueStmt cont:
                {
                    var target = FindControlTarget(cont.Label, requireLoop: true);
                    if (target is not null)
                    {
                        var unwind = _currentTryDepth - target.TryDepth;
                        if (unwind > 0)
                        {
                            EmitJumpUnwind(target.ContinueLabel, unwind);
                        }
                        else
                        {
                            EmitJump(JsOpCode.Jump, target.ContinueLabel);
                        }
                    }

                    break;
                }

                case JsReturnStmt ret:
                {
                    if (ret.Argument is not null)
                    {
                        EmitExpr(ret.Argument, scope);
                    }
                    else
                    {
                        Emit(JsOpCode.LoadUndefined);
                    }

                    Emit(JsOpCode.Return);
                    break;
                }

                case JsThrowStmt thr:
                {
                    EmitExpr(thr.Argument, scope);
                    Emit(JsOpCode.Throw);
                    break;
                }

                case JsTryStmt tr:
                {
                    var hasCatch = tr.CatchBlock is not null;
                    var hasFinally = tr.FinallyBlock is not null;
                    if (!hasCatch && !hasFinally)
                    {
                        var plainScope = _fn.NodeScopes[tr.Block];
                        foreach (var s in tr.Block)
                        {
                            EmitStmt(s, plainScope, needCompletion, labels: null);
                        }

                        break;
                    }

                    var handlerIdx = _exceptionHandlers.Count;
                    _exceptionHandlers.Add(default);

                    Emit(JsOpCode.PushTry, handlerIdx);
                    var tryStart = CurrentIp;
                    _currentTryDepth++;

                    var tryScope = _fn.NodeScopes[tr.Block];
                    foreach (var s in tr.Block)
                    {
                        EmitStmt(s, tryScope, needCompletion, labels: null);
                    }

                    var tryEnd = CurrentIp;
                    var afterLabel = DefineLabel();

                    if (hasFinally)
                    {
                        Emit(JsOpCode.PopTry, 1); // enters finally with Pending = None
                    }
                    else
                    {
                        Emit(JsOpCode.PopTry, 0);
                        EmitJump(JsOpCode.Jump, afterLabel);
                    }

                    var catchIp = -1;
                    var catchLocalSlot = -1;
                    if (hasCatch)
                    {
                        catchIp = CurrentIp;
                        var catchScope = _fn.NodeScopes[tr];
                        if (tr.CatchParam is JsIdentPattern catchId &&
                            catchScope.Bindings.TryGetValue(catchId.Name, out var catchBinding) &&
                            catchBinding.Kind == BindingKind.Local &&
                            !catchBinding.IsCaptured)
                        {
                            catchLocalSlot = catchBinding.LocalSlot;
                        }
                        else if (tr.CatchParam is not null)
                        {
                            // Use a raw temp slot so captured or destructured catch params always allocate fresh cells
                            catchLocalSlot = AllocateTempLocal();
                            Emit(JsOpCode.LoadLocal, catchLocalSlot);
                            EmitBindPattern(tr.CatchParam, catchScope, JsVarKind.Let, isAssignment: false);
                        }

                        foreach (var s in tr.CatchBlock!)
                        {
                            EmitStmt(s, catchScope, needCompletion, labels: null);
                        }

                        if (hasFinally)
                        {
                            Emit(JsOpCode.PopTry, 1);
                        }
                        else
                        {
                            Emit(JsOpCode.PopTry, 0);
                        }
                    }

                    var finallyIp = -1;
                    if (hasFinally)
                    {
                        finallyIp = CurrentIp;
                        var finScope = _fn.NodeScopes[tr.FinallyBlock!];
                        foreach (var s in tr.FinallyBlock!)
                        {
                            EmitStmt(s, finScope, needCompletion: false, labels: null);
                        }

                        Emit(JsOpCode.EndFinally);
                    }

                    _currentTryDepth--;
                    MarkLabel(afterLabel);

                    _exceptionHandlers[handlerIdx] = new JsExceptionHandler(
                        TryStart: tryStart,
                        TryEnd: tryEnd,
                        CatchIp: catchIp,
                        FinallyIp: finallyIp,
                        CatchLocalSlot: catchLocalSlot,
                        StackDepth: 0);
                    break;
                }

                default:
                {
                    var fbIdx = AddFallbackAst(stmt);
                    Emit(JsOpCode.FallbackAstStmt, fbIdx, needCompletion ? 1 : 0);
                    if (needCompletion)
                    {
                        Emit(JsOpCode.StoreLocalPop, _scriptResultSlot);
                    }

                    break;
                }
            }
        }

        // =====================================================================
        // Specialized Discarded-Expression Emission (Hot-Loop IncLocal etc.)
        // =====================================================================

        private bool TryEmitDiscardedExpr(JsExpr expr, LexicalScope scope)
        {
            switch (expr)
            {
                case JsSequenceExpr seq:
                    foreach (var e in seq.Expressions)
                    {
                        if (!TryEmitDiscardedExpr(e, scope))
                        {
                            EmitExpr(e, scope);
                            Emit(JsOpCode.Pop);
                        }
                    }

                    return true;

                case JsUnaryExpr { Op: "++" or "--", Argument: JsIdentExpr id } un:
                {
                    var delta = un.Op == "++" ? 1 : -1;
                    var resolved = ResolveVar(scope, id.Name);
                    if (resolved.Kind == ResolvedKind.Local)
                    {
                        if (resolved.IsConst)
                        {
                            Emit(JsOpCode.ThrowConstError);
                            return true;
                        }

                        Emit(resolved.IsCaptured ? JsOpCode.IncLocalCell : JsOpCode.IncLocal, resolved.Index, delta);
                        return true;
                    }

                    return false;
                }

                case JsAssignExpr { Op: "=", Left: JsIdentExpr id } assign:
                {
                    var resolved = ResolveVar(scope, id.Name);
                    if (resolved.Kind == ResolvedKind.Local && resolved.IsConst)
                    {
                        EmitExpr(assign.Right, scope);
                        Emit(JsOpCode.Pop);
                        Emit(JsOpCode.ThrowConstError);
                        return true;
                    }

                    EmitExpr(assign.Right, scope);
                    EmitStoreResolved(resolved, pop: true);
                    return true;
                }

                case JsAssignExpr { Op: "=", Left: JsMemberExpr { Computed: true, Optional: false, Object: JsIdentExpr arrId, Property: JsIdentExpr idxId } } assign
                    when IsPureExpression(assign.Right):
                {
                    var arrRes = ResolveVar(scope, arrId.Name);
                    var idxRes = ResolveVar(scope, idxId.Name);
                    if (arrRes.Kind == ResolvedKind.Local && !arrRes.IsCaptured && arrRes.Index <= 0xFFFF &&
                        idxRes.Kind == ResolvedKind.Local && !idxRes.IsCaptured && idxRes.Index <= 0xFFFF)
                    {
                        EmitExpr(assign.Right, scope);
                        Emit(JsOpCode.SetElemLocalPop, arrRes.Index | (idxRes.Index << 16));
                        return true;
                    }

                    return false;
                }

                case JsAssignExpr { Op: "=", Left: JsMemberExpr { Computed: false, Optional: false, Object: JsIdentExpr objId, Property: JsLiteralExpr propLit } } assign
                    when IsPureExpression(assign.Right):
                {
                    var objRes = ResolveVar(scope, objId.Name);
                    if (objRes.Kind == ResolvedKind.Local && !objRes.IsCaptured)
                    {
                        EmitExpr(assign.Right, scope);
                        Emit(JsOpCode.SetLocalPropICPop, objRes.Index, AddSetCache(propLit.Value.ToJsString()));
                        return true;
                    }

                    return false;
                }

                case JsAssignExpr { Op: "+=", Left: JsIdentExpr dstId, Right: JsIdentExpr srcId }:
                {
                    var dstRes = ResolveVar(scope, dstId.Name);
                    var srcRes = ResolveVar(scope, srcId.Name);
                    if (dstRes.Kind == ResolvedKind.Local && !dstRes.IsCaptured && !dstRes.IsConst &&
                        srcRes.Kind == ResolvedKind.Local && !srcRes.IsCaptured)
                    {
                        Emit(JsOpCode.AddLocal, dstRes.Index, srcRes.Index);
                        return true;
                    }

                    if (dstRes.Kind == ResolvedKind.Local && dstRes.IsConst)
                    {
                        EmitLoadResolved(srcRes);
                        Emit(JsOpCode.Pop);
                        Emit(JsOpCode.ThrowConstError);
                        return true;
                    }

                    EmitLoadResolved(dstRes);
                    EmitLoadResolved(srcRes);
                    Emit(JsOpCode.Add);
                    EmitStoreResolved(dstRes, pop: true);
                    return true;
                }

                case JsAssignExpr { Op: not ("=" or "??=" or "||=" or "&&="), Left: JsIdentExpr id } assign:
                {
                    var resolved = ResolveVar(scope, id.Name);
                    if (resolved.Kind == ResolvedKind.Local && resolved.IsConst)
                    {
                        EmitExpr(assign.Right, scope);
                        Emit(JsOpCode.Pop);
                        Emit(JsOpCode.ThrowConstError);
                        return true;
                    }

                    EmitLoadResolved(resolved);
                    EmitExpr(assign.Right, scope);
                    EmitCompoundBinaryOp(assign.Op);
                    EmitStoreResolved(resolved, pop: true);
                    return true;
                }
            }

            return false;
        }

        // =====================================================================
        // Conditional Jump Helpers (Fused Relational Jumps)
        // =====================================================================

        private void EmitJumpIfTrue(JsExpr cond, LexicalScope scope, int targetLabel)
        {
            if (TryFoldConstant(cond, out var folded))
            {
                if (folded.ToBoolean())
                {
                    EmitJump(JsOpCode.Jump, targetLabel);
                }

                return;
            }

            if (cond is JsUnaryExpr { Op: "!", Prefix: true } notExpr)
            {
                EmitJumpIfFalse(notExpr.Argument, scope, targetLabel);
                return;
            }

            if (cond is JsBinaryExpr bin)
            {
                if (bin.Op == "<" && bin.Left is JsIdentExpr leftId)
                {
                    var leftRes = ResolveVar(scope, leftId.Name);
                    if (leftRes.Kind == ResolvedKind.Local && !leftRes.IsCaptured && leftRes.Index <= 0xFFFF)
                    {
                        if (bin.Right is JsIdentExpr rightId)
                        {
                            var rightRes = ResolveVar(scope, rightId.Name);
                            if (rightRes.Kind == ResolvedKind.Local && !rightRes.IsCaptured && rightRes.Index <= 0xFFFF)
                            {
                                EmitJumpB(JsOpCode.JumpIfLocalLessLocal, leftRes.Index | (rightRes.Index << 16), targetLabel);
                                return;
                            }
                        }
                        else if (TryFoldConstant(bin.Right, out var rightConst))
                        {
                            var constIdx = AddConstant(rightConst);
                            if (constIdx <= 0xFFFF)
                            {
                                EmitJumpB(JsOpCode.JumpIfLocalLessConst, leftRes.Index | (constIdx << 16), targetLabel);
                                return;
                            }
                        }
                    }
                }

                JsOpCode? fused = bin.Op switch
                {
                    "<" => JsOpCode.JumpIfLess,
                    "<=" => JsOpCode.JumpIfLessOrEqual,
                    ">" => JsOpCode.JumpIfGreater,
                    ">=" => JsOpCode.JumpIfGreaterOrEqual,
                    _ => null,
                };

                if (fused.HasValue)
                {
                    EmitExpr(bin.Left, scope);
                    EmitExpr(bin.Right, scope);
                    EmitJump(fused.Value, targetLabel);
                    return;
                }
            }

            EmitExpr(cond, scope);
            EmitJump(JsOpCode.JumpIfTrue, targetLabel);
        }

        private void EmitJumpIfFalse(JsExpr cond, LexicalScope scope, int targetLabel)
        {
            if (TryFoldConstant(cond, out var folded))
            {
                if (!folded.ToBoolean())
                {
                    EmitJump(JsOpCode.Jump, targetLabel);
                }

                return;
            }

            if (cond is JsUnaryExpr { Op: "!", Prefix: true } notExpr)
            {
                EmitJumpIfTrue(notExpr.Argument, scope, targetLabel);
                return;
            }

            EmitExpr(cond, scope);
            EmitJump(JsOpCode.JumpIfFalse, targetLabel);
        }

        // =====================================================================
        // Expression Emission
        // =====================================================================

        private void EmitExpr(JsExpr expr, LexicalScope scope)
        {
            if (TryFoldConstant(expr, out var folded))
            {
                EmitConstant(folded);
                return;
            }

            switch (expr)
            {
                case JsLiteralExpr lit:
                    EmitConstant(lit.Value);
                    break;

                case JsJsonLiteralExpr jl:
                    Emit(JsOpCode.LoadJsonConst, AddConstant(JsValue.FromString(jl.RawJson)));
                    break;

                case JsRegexExpr rx:
                {
                    var patIdx = AddConstant(JsValue.FromString(rx.Pattern));
                    var flagsIdx = AddConstant(JsValue.FromString(rx.Flags));
                    Emit(JsOpCode.NewRegex, patIdx, flagsIdx);
                    break;
                }

                case JsThisExpr:
                    Emit(JsOpCode.LoadThis);
                    break;

                case JsSuperExpr:
                    Emit(JsOpCode.LoadSuper);
                    break;

                case JsIdentExpr id:
                    EmitLoadIdentifier(scope, id.Name);
                    break;

                case JsTemplateExpr tpl:
                {
                    if (tpl.Expressions.Count == 0)
                    {
                        EmitConstant(JsValue.FromString(tpl.Quasis.Count > 0 ? tpl.Quasis[0] : string.Empty));
                        break;
                    }

                    var partCount = 0;
                    for (var i = 0; i < tpl.Quasis.Count; i++)
                    {
                        if (tpl.Quasis[i].Length > 0)
                        {
                            EmitConstant(JsValue.FromString(tpl.Quasis[i]));
                            partCount++;
                        }

                        if (i < tpl.Expressions.Count)
                        {
                            EmitExpr(tpl.Expressions[i], scope);
                            partCount++;
                        }
                    }

                    if (partCount == 0)
                    {
                        EmitConstant(JsValue.EmptyString);
                    }
                    else
                    {
                        Emit(JsOpCode.BuildTemplate, partCount);
                    }

                    break;
                }

                case JsArrayExpr arr:
                {
                    var hasSpread = false;
                    foreach (var el in arr.Elements)
                    {
                        if (el is JsSpreadExpr)
                        {
                            hasSpread = true;
                            break;
                        }
                    }

                    if (!hasSpread)
                    {
                        foreach (var el in arr.Elements)
                        {
                            if (el is null)
                            {
                                Emit(JsOpCode.LoadUndefined);
                            }
                            else
                            {
                                EmitExpr(el, scope);
                            }
                        }

                        Emit(JsOpCode.NewArray, arr.Elements.Count);
                    }
                    else
                    {
                        Emit(JsOpCode.NewArray, 0);
                        foreach (var el in arr.Elements)
                        {
                            if (el is JsSpreadExpr sp)
                            {
                                EmitExpr(sp.Argument, scope);
                                Emit(JsOpCode.ArraySpread);
                            }
                            else if (el is null)
                            {
                                Emit(JsOpCode.LoadUndefined);
                                Emit(JsOpCode.ArrayPush);
                            }
                            else
                            {
                                EmitExpr(el, scope);
                                Emit(JsOpCode.ArrayPush);
                            }
                        }
                    }

                    break;
                }

                case JsObjectExpr obj:
                {
                    Emit(JsOpCode.NewObject);
                    foreach (var prop in obj.Properties)
                    {
                        if (prop.IsSpread)
                        {
                            EmitExpr(prop.Value, scope);
                            Emit(JsOpCode.ObjectSpread);
                            continue;
                        }

                        int nameIdx;
                        if (prop.ComputedKey is not null)
                        {
                            EmitExpr(prop.ComputedKey, scope);
                            nameIdx = -1;
                        }
                        else
                        {
                            nameIdx = AddName(prop.Key ?? string.Empty);
                        }

                        EmitExpr(prop.Value, scope);
                        switch (prop.Kind)
                        {
                            case JsPropKind.Get:
                                Emit(JsOpCode.DefineGetter, nameIdx);
                                break;
                            case JsPropKind.Set:
                                Emit(JsOpCode.DefineSetter, nameIdx);
                                break;
                            default:
                                Emit(JsOpCode.DefineProp, nameIdx);
                                break;
                        }
                    }

                    break;
                }

                case JsFunctionExpr fe:
                {
                    var nestedIdx = CompileChildFunction(_fn.ChildFunctions[fe]);
                    Emit(JsOpCode.CreateClosure, nestedIdx);
                    break;
                }

                case JsClassExpr cls:
                    EmitClass(cls, cls.SuperClass, cls.Members, scope);
                    break;

                case JsSequenceExpr seq:
                {
                    if (seq.Expressions.Count == 0)
                    {
                        Emit(JsOpCode.LoadUndefined);
                        break;
                    }

                    for (var i = 0; i < seq.Expressions.Count - 1; i++)
                    {
                        if (!TryEmitDiscardedExpr(seq.Expressions[i], scope))
                        {
                            EmitExpr(seq.Expressions[i], scope);
                            Emit(JsOpCode.Pop);
                        }
                    }

                    EmitExpr(seq.Expressions[^1], scope);
                    break;
                }

                case JsConditionalExpr cond:
                {
                    var altLabel = DefineLabel();
                    var endLabel = DefineLabel();
                    EmitJumpIfFalse(cond.Test, scope, altLabel);
                    EmitExpr(cond.Consequent, scope);
                    EmitJump(JsOpCode.Jump, endLabel);
                    MarkLabel(altLabel);
                    EmitExpr(cond.Alternate, scope);
                    MarkLabel(endLabel);
                    break;
                }

                case JsLogicalExpr log:
                {
                    var endLabel = DefineLabel();
                    EmitExpr(log.Left, scope);
                    Emit(JsOpCode.Dup);
                    switch (log.Op)
                    {
                        case "&&":
                            EmitJump(JsOpCode.JumpIfFalse, endLabel);
                            break;
                        case "||":
                            EmitJump(JsOpCode.JumpIfTrue, endLabel);
                            break;
                        case "??":
                            EmitJump(JsOpCode.JumpIfNotNullish, endLabel);
                            break;
                    }

                    Emit(JsOpCode.Pop);
                    EmitExpr(log.Right, scope);
                    MarkLabel(endLabel);
                    break;
                }

                case JsUnaryExpr un:
                    EmitUnary(un, scope);
                    break;

                case JsBinaryExpr bin:
                    EmitBinary(bin, scope);
                    break;

                case JsAssignExpr assign:
                    EmitAssign(assign, scope);
                    break;

                case JsMemberExpr mem:
                    EmitMember(mem, scope);
                    break;

                case JsCallExpr call:
                    EmitCall(call, scope);
                    break;

                case JsNewExpr nw:
                    EmitNew(nw, scope);
                    break;

                case JsAwaitExpr aw:
                    EmitExpr(aw.Argument, scope);
                    Emit(JsOpCode.Await);
                    break;

                case JsYieldExpr y:
                    if (y.Argument is not null)
                    {
                        EmitExpr(y.Argument, scope);
                    }
                    else
                    {
                        Emit(JsOpCode.LoadUndefined);
                    }
                    Emit(JsOpCode.Yield, y.Delegate ? 1 : 0);
                    break;

                case JsDynamicImportExpr di:
                    EmitExpr(di.Specifier, scope);
                    Emit(JsOpCode.DynamicImport);
                    break;

                case JsImportMetaExpr:
                    Emit(JsOpCode.ImportMeta);
                    break;

                default:
                    Emit(JsOpCode.FallbackAstExpr, AddFallbackAst(expr));
                    break;
            }
        }

        private void EmitUnary(JsUnaryExpr un, LexicalScope scope)
        {
            switch (un.Op)
            {
                case "typeof":
                {
                    if (un.Argument is JsIdentExpr id)
                    {
                        var resolved = ResolveVar(scope, id.Name);
                        if (resolved.Kind == ResolvedKind.Global)
                        {
                            Emit(JsOpCode.TypeOfGlobal, resolved.Index);
                            return;
                        }
                    }

                    EmitExpr(un.Argument, scope);
                    Emit(JsOpCode.TypeOf);
                    return;
                }

                case "void":
                    EmitExpr(un.Argument, scope);
                    Emit(JsOpCode.Void);
                    return;

                case "delete":
                {
                    if (un.Argument is JsMemberExpr mem)
                    {
                        EmitExpr(mem.Object, scope);
                        if (!mem.Computed && mem.Property is JsLiteralExpr lit)
                        {
                            Emit(JsOpCode.DeleteProp, AddName(lit.Value.ToJsString()));
                        }
                        else
                        {
                            EmitExpr(mem.Property, scope);
                            Emit(JsOpCode.DeleteElem);
                        }

                        return;
                    }

                    Emit(JsOpCode.LoadTrue);
                    return;
                }

                case "++" or "--":
                {
                    var delta = un.Op == "++" ? 1 : -1;
                    if (un.Argument is JsIdentExpr id)
                    {
                        var resolved = ResolveVar(scope, id.Name);
                        if (resolved.Kind == ResolvedKind.Local)
                        {
                            if (resolved.IsConst)
                            {
                                Emit(JsOpCode.ThrowConstError);
                                return;
                            }

                            if (un.Prefix)
                            {
                                Emit(resolved.IsCaptured ? JsOpCode.IncLocalCell : JsOpCode.IncLocal, resolved.Index, delta);
                                Emit(resolved.IsCaptured ? JsOpCode.LoadLocalCell : JsOpCode.LoadLocal, resolved.Index);
                            }
                            else
                            {
                                Emit(resolved.IsCaptured ? JsOpCode.LoadLocalCell : JsOpCode.LoadLocal, resolved.Index);
                                Emit(JsOpCode.Pos);
                                Emit(resolved.IsCaptured ? JsOpCode.IncLocalCell : JsOpCode.IncLocal, resolved.Index, delta);
                            }

                            return;
                        }

                        // Upvalue or Global
                        EmitLoadResolved(resolved);
                        Emit(JsOpCode.Pos);
                        if (un.Prefix)
                        {
                            Emit(JsOpCode.LoadInt, 1);
                            Emit(delta > 0 ? JsOpCode.Add : JsOpCode.Sub);
                            EmitStoreResolved(resolved, pop: false);
                        }
                        else
                        {
                            Emit(JsOpCode.Dup);
                            Emit(JsOpCode.LoadInt, 1);
                            Emit(delta > 0 ? JsOpCode.Add : JsOpCode.Sub);
                            EmitStoreResolved(resolved, pop: true);
                        }

                        return;
                    }

                    if (un.Argument is JsMemberExpr mem)
                    {
                        var objSlot = AllocateTempLocal();
                        EmitExpr(mem.Object, scope);
                        Emit(JsOpCode.StoreLocalPop, objSlot);

                        if (!mem.Computed && mem.Property is JsLiteralExpr lit)
                        {
                            var propName = lit.Value.ToJsString();
                            var getIc = AddGetCache(propName);
                            var setIc = AddSetCache(propName);

                            if (un.Prefix)
                            {
                                Emit(JsOpCode.LoadLocal, objSlot);
                                Emit(JsOpCode.LoadLocal, objSlot);
                                Emit(JsOpCode.GetPropIC, getIc);
                                Emit(JsOpCode.Pos);
                                Emit(JsOpCode.LoadInt, 1);
                                Emit(delta > 0 ? JsOpCode.Add : JsOpCode.Sub);
                                Emit(JsOpCode.SetPropIC, setIc);
                            }
                            else
                            {
                                var oldSlot = AllocateTempLocal();
                                Emit(JsOpCode.LoadLocal, objSlot);
                                Emit(JsOpCode.GetPropIC, getIc);
                                Emit(JsOpCode.Pos);
                                Emit(JsOpCode.Dup);
                                Emit(JsOpCode.StoreLocalPop, oldSlot);
                                Emit(JsOpCode.LoadLocal, objSlot);
                                Emit(JsOpCode.Swap);
                                Emit(JsOpCode.LoadInt, 1);
                                Emit(delta > 0 ? JsOpCode.Add : JsOpCode.Sub);
                                Emit(JsOpCode.SetPropIC, setIc);
                                Emit(JsOpCode.Pop);
                                Emit(JsOpCode.LoadLocal, oldSlot);
                            }
                        }
                        else
                        {
                            var keySlot = AllocateTempLocal();
                            EmitExpr(mem.Property, scope);
                            Emit(JsOpCode.StoreLocalPop, keySlot);

                            if (un.Prefix)
                            {
                                Emit(JsOpCode.LoadLocal, objSlot);
                                Emit(JsOpCode.LoadLocal, keySlot);
                                Emit(JsOpCode.LoadLocal, objSlot);
                                Emit(JsOpCode.LoadLocal, keySlot);
                                Emit(JsOpCode.GetElem);
                                Emit(JsOpCode.Pos);
                                Emit(JsOpCode.LoadInt, 1);
                                Emit(delta > 0 ? JsOpCode.Add : JsOpCode.Sub);
                                Emit(JsOpCode.SetElem);
                            }
                            else
                            {
                                var oldSlot = AllocateTempLocal();
                                Emit(JsOpCode.LoadLocal, objSlot);
                                Emit(JsOpCode.LoadLocal, keySlot);
                                Emit(JsOpCode.GetElem);
                                Emit(JsOpCode.Pos);
                                Emit(JsOpCode.Dup);
                                Emit(JsOpCode.StoreLocalPop, oldSlot);
                                Emit(JsOpCode.LoadInt, 1);
                                Emit(delta > 0 ? JsOpCode.Add : JsOpCode.Sub);
                                var newSlot = AllocateTempLocal();
                                Emit(JsOpCode.StoreLocalPop, newSlot);
                                Emit(JsOpCode.LoadLocal, objSlot);
                                Emit(JsOpCode.LoadLocal, keySlot);
                                Emit(JsOpCode.LoadLocal, newSlot);
                                Emit(JsOpCode.SetElem);
                                Emit(JsOpCode.Pop);
                                Emit(JsOpCode.LoadLocal, oldSlot);
                            }
                        }

                        return;
                    }

                    // Fallback for exotic update target
                    Emit(JsOpCode.FallbackAstExpr, AddFallbackAst(un));
                    return;
                }

                default:
                    EmitExpr(un.Argument, scope);
                    Emit(un.Op switch
                    {
                        "-" => JsOpCode.Neg,
                        "+" => JsOpCode.Pos,
                        "!" => JsOpCode.Not,
                        "~" => JsOpCode.BitNot,
                        _ => JsOpCode.Pos,
                    });
                    return;
            }
        }

        private void EmitBinary(JsBinaryExpr bin, LexicalScope scope)
        {
            EmitExpr(bin.Left, scope);
            EmitExpr(bin.Right, scope);
            Emit(bin.Op switch
            {
                "+" => JsOpCode.Add,
                "-" => JsOpCode.Sub,
                "*" => JsOpCode.Mul,
                "/" => JsOpCode.Div,
                "%" => JsOpCode.Mod,
                "**" => JsOpCode.Exp,
                "&" => JsOpCode.BitAnd,
                "|" => JsOpCode.BitOr,
                "^" => JsOpCode.BitXor,
                "<<" => JsOpCode.Shl,
                ">>" => JsOpCode.Shr,
                ">>>" => JsOpCode.Ushr,
                "<" => JsOpCode.Lt,
                "<=" => JsOpCode.Lte,
                ">" => JsOpCode.Gt,
                ">=" => JsOpCode.Gte,
                "==" => JsOpCode.Eq,
                "!=" => JsOpCode.Neq,
                "===" => JsOpCode.StrictEq,
                "!==" => JsOpCode.StrictNeq,
                "in" => JsOpCode.In,
                "instanceof" => JsOpCode.InstanceOf,
                _ => JsOpCode.Add,
            });
        }

        private void EmitCompoundBinaryOp(string assignOp)
        {
            Emit(assignOp switch
            {
                "+=" => JsOpCode.Add,
                "-=" => JsOpCode.Sub,
                "*=" => JsOpCode.Mul,
                "/=" => JsOpCode.Div,
                "%=" => JsOpCode.Mod,
                "**=" => JsOpCode.Exp,
                "&=" => JsOpCode.BitAnd,
                "|=" => JsOpCode.BitOr,
                "^=" => JsOpCode.BitXor,
                "<<=" => JsOpCode.Shl,
                ">>=" => JsOpCode.Shr,
                ">>>=" => JsOpCode.Ushr,
                _ => JsOpCode.Add,
            });
        }

        private void EmitAssign(JsAssignExpr assign, LexicalScope scope)
        {
            if (assign.Op == "=")
            {
                if (assign.Left is JsIdentExpr id)
                {
                    var resolved = ResolveVar(scope, id.Name);
                    EmitExpr(assign.Right, scope);
                    if (resolved.Kind == ResolvedKind.Local && resolved.IsConst)
                    {
                        Emit(JsOpCode.Pop);
                        Emit(JsOpCode.ThrowConstError);
                        return;
                    }

                    EmitStoreResolved(resolved, pop: false);
                    return;
                }

                if (assign.Left is JsMemberExpr mem)
                {
                    EmitExpr(mem.Object, scope);
                    if (!mem.Computed && mem.Property is JsLiteralExpr lit)
                    {
                        EmitExpr(assign.Right, scope);
                        Emit(JsOpCode.SetPropIC, AddSetCache(lit.Value.ToJsString()));
                    }
                    else
                    {
                        EmitExpr(mem.Property, scope);
                        EmitExpr(assign.Right, scope);
                        Emit(JsOpCode.SetElem);
                    }

                    return;
                }

                // Destructuring assignment: [a, b] = rhs or ({ x, y } = rhs)
                EmitExpr(assign.Right, scope);
                Emit(JsOpCode.Dup);
                EmitAssignDestructure(assign.Left, scope);
                return;
            }

            // Logical compound assignments: ??=, ||=, &&=
            if (assign.Op is "??=" or "||=" or "&&=")
            {
                var skipJump = assign.Op switch
                {
                    "??=" => JsOpCode.JumpIfNotNullish,
                    "||=" => JsOpCode.JumpIfTrue,
                    "&&=" => JsOpCode.JumpIfFalse,
                    _ => JsOpCode.JumpIfTrue,
                };

                if (assign.Left is JsIdentExpr id)
                {
                    var resolved = ResolveVar(scope, id.Name);
                    var endLabel = DefineLabel();
                    EmitLoadResolved(resolved);
                    Emit(JsOpCode.Dup);
                    EmitJump(skipJump, endLabel);
                    Emit(JsOpCode.Pop);
                    EmitExpr(assign.Right, scope);
                    if (resolved.Kind == ResolvedKind.Local && resolved.IsConst)
                    {
                        Emit(JsOpCode.Pop);
                        Emit(JsOpCode.ThrowConstError);
                    }
                    else
                    {
                        EmitStoreResolved(resolved, pop: false);
                    }

                    MarkLabel(endLabel);
                    return;
                }

                if (assign.Left is JsMemberExpr mem)
                {
                    var objSlot = AllocateTempLocal();
                    EmitExpr(mem.Object, scope);
                    Emit(JsOpCode.StoreLocalPop, objSlot);

                    if (!mem.Computed && mem.Property is JsLiteralExpr lit)
                    {
                        var propName = lit.Value.ToJsString();
                        var endLabel = DefineLabel();
                        Emit(JsOpCode.LoadLocal, objSlot);
                        Emit(JsOpCode.GetPropIC, AddGetCache(propName));
                        Emit(JsOpCode.Dup);
                        EmitJump(skipJump, endLabel);
                        Emit(JsOpCode.Pop);
                        Emit(JsOpCode.LoadLocal, objSlot);
                        EmitExpr(assign.Right, scope);
                        Emit(JsOpCode.SetPropIC, AddSetCache(propName));
                        MarkLabel(endLabel);
                    }
                    else
                    {
                        var keySlot = AllocateTempLocal();
                        EmitExpr(mem.Property, scope);
                        Emit(JsOpCode.StoreLocalPop, keySlot);

                        var endLabel = DefineLabel();
                        Emit(JsOpCode.LoadLocal, objSlot);
                        Emit(JsOpCode.LoadLocal, keySlot);
                        Emit(JsOpCode.GetElem);
                        Emit(JsOpCode.Dup);
                        EmitJump(skipJump, endLabel);
                        Emit(JsOpCode.Pop);
                        Emit(JsOpCode.LoadLocal, objSlot);
                        Emit(JsOpCode.LoadLocal, keySlot);
                        EmitExpr(assign.Right, scope);
                        Emit(JsOpCode.SetElem);
                        MarkLabel(endLabel);
                    }

                    return;
                }
            }

            // Arithmetic / bitwise compound assignments: +=, -=, *=, etc.
            if (assign.Left is JsIdentExpr cid)
            {
                var resolved = ResolveVar(scope, cid.Name);
                EmitLoadResolved(resolved);
                EmitExpr(assign.Right, scope);
                EmitCompoundBinaryOp(assign.Op);
                if (resolved.Kind == ResolvedKind.Local && resolved.IsConst)
                {
                    Emit(JsOpCode.Pop);
                    Emit(JsOpCode.ThrowConstError);
                    return;
                }

                EmitStoreResolved(resolved, pop: false);
                return;
            }

            if (assign.Left is JsMemberExpr cmem)
            {
                if (!cmem.Computed && cmem.Property is JsLiteralExpr lit)
                {
                    var propName = lit.Value.ToJsString();
                    EmitExpr(cmem.Object, scope);
                    Emit(JsOpCode.Dup);
                    Emit(JsOpCode.GetPropIC, AddGetCache(propName));
                    EmitExpr(assign.Right, scope);
                    EmitCompoundBinaryOp(assign.Op);
                    Emit(JsOpCode.SetPropIC, AddSetCache(propName));
                }
                else
                {
                    EmitExpr(cmem.Object, scope);
                    EmitExpr(cmem.Property, scope);
                    Emit(JsOpCode.Dup2);
                    Emit(JsOpCode.GetElem);
                    EmitExpr(assign.Right, scope);
                    EmitCompoundBinaryOp(assign.Op);
                    Emit(JsOpCode.SetElem);
                }

                return;
            }

            Emit(JsOpCode.FallbackAstExpr, AddFallbackAst(assign));
        }

        private void EmitMember(JsMemberExpr mem, LexicalScope scope)
        {
            if (mem.Object is JsSuperExpr)
            {
                if (!mem.Computed && mem.Property is JsLiteralExpr slit)
                {
                    Emit(JsOpCode.GetSuperProp, AddName(slit.Value.ToJsString()));
                }
                else
                {
                    EmitExpr(mem.Property, scope);
                    Emit(JsOpCode.GetSuperProp, -1);
                }

                return;
            }

            if (!mem.Computed && mem.Property is JsLiteralExpr lit)
            {
                if (!mem.Optional && mem.Object is JsIdentExpr objId)
                {
                    var objRes = ResolveVar(scope, objId.Name);
                    if (objRes.Kind == ResolvedKind.Local && !objRes.IsCaptured)
                    {
                        Emit(JsOpCode.LoadLocalPropIC, objRes.Index, AddGetCache(lit.Value.ToJsString()));
                        return;
                    }
                }

                EmitExpr(mem.Object, scope);
                var icIdx = AddGetCache(lit.Value.ToJsString());
                Emit(mem.Optional ? JsOpCode.GetPropOptionalIC : JsOpCode.GetPropIC, icIdx);
            }
            else if (mem.Optional)
            {
                // Short-circuit property expression if receiver is nullish
                var shortLabel = DefineLabel();
                var endLabel = DefineLabel();
                EmitExpr(mem.Object, scope);
                Emit(JsOpCode.Dup);
                EmitJump(JsOpCode.JumpIfNullish, shortLabel);
                EmitExpr(mem.Property, scope);
                Emit(JsOpCode.GetElem);
                EmitJump(JsOpCode.Jump, endLabel);
                MarkLabel(shortLabel);
                Emit(JsOpCode.Pop);
                Emit(JsOpCode.LoadUndefined);
                MarkLabel(endLabel);
            }
            else
            {
                if (mem.Object is JsIdentExpr arrId && mem.Property is JsIdentExpr idxId)
                {
                    var arrRes = ResolveVar(scope, arrId.Name);
                    var idxRes = ResolveVar(scope, idxId.Name);
                    if (arrRes.Kind == ResolvedKind.Local && !arrRes.IsCaptured && arrRes.Index <= 0xFFFF &&
                        idxRes.Kind == ResolvedKind.Local && !idxRes.IsCaptured && idxRes.Index <= 0xFFFF)
                    {
                        Emit(JsOpCode.GetElemLocal, arrRes.Index | (idxRes.Index << 16));
                        return;
                    }
                }

                EmitExpr(mem.Object, scope);
                EmitExpr(mem.Property, scope);
                Emit(JsOpCode.GetElem);
            }
        }

        private void EmitCall(JsCallExpr call, LexicalScope scope)
        {
            var hasSpread = HasSpreadArg(call.Arguments);

            // 1. super(...) inside derived class constructor
            if (call.Callee is JsSuperExpr)
            {
                Emit(JsOpCode.LoadThis);
                Emit(JsOpCode.LoadSuper);
                if (hasSpread)
                {
                    EmitSpreadArgsArray(call.Arguments, scope);
                    Emit(JsOpCode.CallSpread, 1);
                }
                else
                {
                    foreach (var arg in call.Arguments)
                    {
                        EmitExpr(arg, scope);
                    }

                    Emit(JsOpCode.CallWithThisOptional, call.Arguments.Count);
                }

                Emit(JsOpCode.Pop);
                Emit(JsOpCode.LoadThis);
                return;
            }

            // 2. Method calls: obj.method(...) / super.method(...) / obj[k](...)
            if (call.Callee is JsMemberExpr mem)
            {
                if (mem.Object is JsSuperExpr)
                {
                    Emit(JsOpCode.LoadThis);
                    if (!mem.Computed && mem.Property is JsLiteralExpr slit)
                    {
                        Emit(JsOpCode.GetSuperProp, AddName(slit.Value.ToJsString()));
                    }
                    else
                    {
                        EmitExpr(mem.Property, scope);
                        Emit(JsOpCode.GetSuperProp, -1);
                    }

                    if (hasSpread)
                    {
                        EmitSpreadArgsArray(call.Arguments, scope);
                        Emit(JsOpCode.CallSpread, call.Optional ? 1 : 0);
                    }
                    else
                    {
                        foreach (var arg in call.Arguments)
                        {
                            EmitExpr(arg, scope);
                        }

                        Emit(call.Optional ? JsOpCode.CallWithThisOptional : JsOpCode.CallWithThis, call.Arguments.Count);
                    }

                    return;
                }

                // Fast path: static method call obj.foo(a, b) with IC and no spread
                if (!mem.Computed && mem.Property is JsLiteralExpr lit && !hasSpread)
                {
                    var getIc = AddGetCache(lit.Value.ToJsString());
                    if (!mem.Optional && !call.Optional)
                    {
                        EmitExpr(mem.Object, scope);
                        foreach (var arg in call.Arguments)
                        {
                            EmitExpr(arg, scope);
                        }

                        Emit(JsOpCode.CallMethodIC, getIc, call.Arguments.Count);
                        return;
                    }

                    // Optional method call: short-circuit args if receiver is nullish
                    var shortLabel = DefineLabel();
                    var endLabel = DefineLabel();
                    EmitExpr(mem.Object, scope);
                    Emit(JsOpCode.Dup);
                    EmitJump(JsOpCode.JumpIfNullish, shortLabel);
                    foreach (var arg in call.Arguments)
                    {
                        EmitExpr(arg, scope);
                    }

                    Emit(call.Optional ? JsOpCode.CallMethodOptionalIC : JsOpCode.CallMethodIC, getIc, call.Arguments.Count);
                    EmitJump(JsOpCode.Jump, endLabel);
                    MarkLabel(shortLabel);
                    Emit(JsOpCode.Pop);
                    Emit(JsOpCode.LoadUndefined);
                    MarkLabel(endLabel);
                    return;
                }

                // Computed or spread method call: [receiver, callee, ...]
                var recvShortLabel = DefineLabel();
                var calleeShortLabel = DefineLabel();
                var doneLabel = DefineLabel();
                var isOptional = mem.Optional || call.Optional;

                EmitExpr(mem.Object, scope);
                if (isOptional)
                {
                    Emit(JsOpCode.Dup);
                    EmitJump(JsOpCode.JumpIfNullish, recvShortLabel);
                }

                Emit(JsOpCode.Dup);
                if (!mem.Computed && mem.Property is JsLiteralExpr propLit)
                {
                    Emit(JsOpCode.GetPropIC, AddGetCache(propLit.Value.ToJsString()));
                }
                else
                {
                    EmitExpr(mem.Property, scope);
                    Emit(JsOpCode.GetElem);
                }

                if (call.Optional)
                {
                    Emit(JsOpCode.Dup);
                    EmitJump(JsOpCode.JumpIfNullish, calleeShortLabel);
                }

                if (hasSpread)
                {
                    EmitSpreadArgsArray(call.Arguments, scope);
                    Emit(JsOpCode.CallSpread, call.Optional ? 1 : 0);
                }
                else
                {
                    foreach (var arg in call.Arguments)
                    {
                        EmitExpr(arg, scope);
                    }

                    Emit(call.Optional ? JsOpCode.CallWithThisOptional : JsOpCode.CallWithThis, call.Arguments.Count);
                }

                if (isOptional)
                {
                    EmitJump(JsOpCode.Jump, doneLabel);
                    if (call.Optional)
                    {
                        MarkLabel(calleeShortLabel);
                        Emit(JsOpCode.Pop); // pop callee
                    }

                    MarkLabel(recvShortLabel);
                    Emit(JsOpCode.Pop); // pop receiver
                    Emit(JsOpCode.LoadUndefined);
                    MarkLabel(doneLabel);
                }

                return;
            }

            // 3. Direct eval(...) fallback
            if (call.Callee is JsIdentExpr { Name: "eval" })
            {
                Emit(JsOpCode.FallbackAstExpr, AddFallbackAst(call));
                return;
            }

            // 4. Plain function call fn(args...)
            if (hasSpread)
            {
                if (call.Optional)
                {
                    var shortLabel = DefineLabel();
                    var endLabel = DefineLabel();
                    EmitExpr(call.Callee, scope);
                    Emit(JsOpCode.Dup);
                    EmitJump(JsOpCode.JumpIfNullish, shortLabel);
                    Emit(JsOpCode.LoadUndefined);
                    Emit(JsOpCode.Swap); // [Undefined (thisArg), callee]
                    EmitSpreadArgsArray(call.Arguments, scope);
                    Emit(JsOpCode.CallSpread, 1);
                    EmitJump(JsOpCode.Jump, endLabel);
                    MarkLabel(shortLabel);
                    Emit(JsOpCode.Pop);
                    Emit(JsOpCode.LoadUndefined);
                    MarkLabel(endLabel);
                }
                else
                {
                    Emit(JsOpCode.LoadUndefined);
                    EmitExpr(call.Callee, scope);
                    EmitSpreadArgsArray(call.Arguments, scope);
                    Emit(JsOpCode.CallSpread, 0);
                }

                return;
            }

            if (call.Optional)
            {
                var shortLabel = DefineLabel();
                var endLabel = DefineLabel();
                EmitExpr(call.Callee, scope);
                Emit(JsOpCode.Dup);
                EmitJump(JsOpCode.JumpIfNullish, shortLabel);
                foreach (var arg in call.Arguments)
                {
                    EmitExpr(arg, scope);
                }

                Emit(JsOpCode.CallOptional, call.Arguments.Count);
                EmitJump(JsOpCode.Jump, endLabel);
                MarkLabel(shortLabel);
                Emit(JsOpCode.Pop);
                Emit(JsOpCode.LoadUndefined);
                MarkLabel(endLabel);
            }
            else
            {
                EmitExpr(call.Callee, scope);
                foreach (var arg in call.Arguments)
                {
                    EmitExpr(arg, scope);
                }

                Emit(JsOpCode.Call, call.Arguments.Count);
            }
        }

        private void EmitNew(JsNewExpr nw, LexicalScope scope)
        {
            var hasSpread = HasSpreadArg(nw.Arguments);
            EmitExpr(nw.Callee, scope);
            if (hasSpread)
            {
                EmitSpreadArgsArray(nw.Arguments, scope);
                Emit(JsOpCode.ConstructSpread);
            }
            else
            {
                foreach (var arg in nw.Arguments)
                {
                    EmitExpr(arg, scope);
                }

                Emit(JsOpCode.Construct, nw.Arguments.Count);
            }
        }

        private void EmitSpreadArgsArray(IReadOnlyList<JsExpr> args, LexicalScope scope)
        {
            Emit(JsOpCode.NewArray, 0);
            foreach (var arg in args)
            {
                if (arg is JsSpreadExpr sp)
                {
                    EmitExpr(sp.Argument, scope);
                    Emit(JsOpCode.ArraySpread);
                }
                else
                {
                    EmitExpr(arg, scope);
                    Emit(JsOpCode.ArrayPush);
                }
            }
        }

        private static bool HasSpreadArg(IReadOnlyList<JsExpr> args)
        {
            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] is JsSpreadExpr)
                {
                    return true;
                }
            }

            return false;
        }

        // =====================================================================
        // Class Compilation
        // =====================================================================

        private void EmitClass(object astNode, JsExpr? superClass, IReadOnlyList<JsClassMember> members, LexicalScope scope)
        {
            var hasSuper = superClass is not null;
            if (hasSuper)
            {
                EmitExpr(superClass!, scope);
            }

            var ctorIdx = CompileChildFunction(_fn.ChildFunctions[astNode]);
            Emit(JsOpCode.CreateClass, hasSuper ? 1 : 0, ctorIdx); // stack: [ctorFn]

            var memberScope = scope;
            if (_fn.NodeScopes.TryGetValue(astNode, out var classScope))
            {
                memberScope = classScope;
                foreach (var b in classScope.Bindings.Values)
                {
                    Emit(JsOpCode.Dup);
                    if (b.IsCaptured)
                    {
                        Emit(JsOpCode.InitLocalCell, b.LocalSlot, 1);
                    }
                    else
                    {
                        Emit(JsOpCode.InitLocal, b.LocalSlot);
                    }

                    break;
                }
            }

            // Instance methods / getters / setters on ctorFn.prototype
            var hasProtoMembers = false;
            foreach (var m in members)
            {
                if (!m.IsStatic && m.Key != "constructor" && m.Method is not null)
                {
                    hasProtoMembers = true;
                    break;
                }
            }

            if (hasProtoMembers)
            {
                Emit(JsOpCode.Dup); // [ctorFn, ctorFn]
                Emit(JsOpCode.GetPropIC, AddGetCache("prototype")); // [ctorFn, proto]
                foreach (var m in members)
                {
                    if (m.IsStatic || m.Key == "constructor" || m.Method is null)
                    {
                        continue;
                    }

                    int nameIdx;
                    if (m.ComputedKey is not null)
                    {
                        EmitExpr(m.ComputedKey, scope);
                        nameIdx = -1;
                    }
                    else
                    {
                        nameIdx = AddName(m.Key);
                    }

                    var methodIdx = CompileChildFunction(_fn.ChildFunctions[m]);
                    Emit(JsOpCode.CreateClosure, methodIdx);
                    var kind = m.Kind switch
                    {
                        JsPropKind.Get => 1,
                        JsPropKind.Set => 2,
                        _ => 0,
                    };
                    Emit(JsOpCode.DefineClassMethod, nameIdx, kind); // leaves [ctorFn, proto]
                }

                Emit(JsOpCode.Pop); // [ctorFn]
            }

            // Static methods / getters / setters / fields on ctorFn
            foreach (var m in members)
            {
                if (!m.IsStatic)
                {
                    continue;
                }

                if (m.IsStaticBlock && m.StaticBlockBody is not null)
                {
                    Emit(JsOpCode.Dup); // [ctorFn, ctorFn]
                    var sbIdx = CompileChildFunction(_fn.ChildFunctions[m]);
                    Emit(JsOpCode.CreateClosure, sbIdx); // [ctorFn, ctorFn, sbFn]
                    Emit(JsOpCode.CallWithThis, 0); // [ctorFn, res]
                    Emit(JsOpCode.Pop); // [ctorFn]
                }
                else if (m.Method is not null)
                {
                    Emit(JsOpCode.Dup); // [ctorFn, ctorFn]
                    int nameIdx;
                    if (m.ComputedKey is not null)
                    {
                        EmitExpr(m.ComputedKey, scope);
                        nameIdx = -1;
                    }
                    else
                    {
                        nameIdx = AddName(m.Key);
                    }

                    var methodIdx = CompileChildFunction(_fn.ChildFunctions[m]);
                    Emit(JsOpCode.CreateClosure, methodIdx);
                    var kind = m.Kind switch
                    {
                        JsPropKind.Get => 1,
                        JsPropKind.Set => 2,
                        _ => 0,
                    };
                    Emit(JsOpCode.DefineClassMethod, nameIdx, kind); // [ctorFn, ctorFn]
                    Emit(JsOpCode.Pop); // [ctorFn]
                }
                else
                {
                    int nameIdx;
                    if (m.ComputedKey is not null)
                    {
                        EmitExpr(m.ComputedKey, scope);
                        nameIdx = -1;
                    }
                    else
                    {
                        nameIdx = AddName(m.Key);
                    }

                    if (m.FieldInit is not null)
                    {
                        EmitExpr(m.FieldInit, memberScope);
                    }
                    else
                    {
                        Emit(JsOpCode.LoadUndefined);
                    }

                    Emit(JsOpCode.DefineProp, nameIdx); // keeps [ctorFn]
                }
            }
        }

        // =====================================================================
        // Destructuring Binding & Assignment
        // =====================================================================

        private void EmitBindPattern(JsPattern pattern, LexicalScope scope, JsVarKind kind, bool isAssignment)
        {
            switch (pattern)
            {
                case JsIdentPattern id:
                {
                    if (isAssignment)
                    {
                        var resolved = ResolveVar(scope, id.Name);
                        if (resolved.Kind == ResolvedKind.Local && resolved.IsConst)
                        {
                            Emit(JsOpCode.Pop);
                            Emit(JsOpCode.ThrowConstError);
                            return;
                        }

                        EmitStoreResolved(resolved, pop: true);
                        return;
                    }

                    var binding = scope.Resolve(id.Name);
                    if (binding is null || binding.Kind == BindingKind.GlobalVar)
                    {
                        Emit(JsOpCode.DefineGlobalVar, AddName(id.Name), 0);
                    }
                    else if (binding.Kind == BindingKind.GlobalLet)
                    {
                        Emit(JsOpCode.DeclareGlobalLet, AddName(id.Name), kind == JsVarKind.Const ? 1 : 0);
                    }
                    else if (binding.IsCaptured)
                    {
                        if (kind == JsVarKind.Var)
                        {
                            Emit(JsOpCode.StoreLocalCellPop, binding.LocalSlot);
                        }
                        else
                        {
                            Emit(JsOpCode.InitLocalCell, binding.LocalSlot, kind == JsVarKind.Const ? 1 : 0);
                        }
                    }
                    else
                    {
                        Emit(kind == JsVarKind.Var ? JsOpCode.StoreLocalPop : JsOpCode.InitLocal, binding.LocalSlot);
                    }

                    break;
                }

                case JsDefaultPattern dp:
                {
                    var keepLabel = DefineLabel();
                    Emit(JsOpCode.Dup);
                    Emit(JsOpCode.LoadUndefined);
                    Emit(JsOpCode.StrictEq);
                    EmitJump(JsOpCode.JumpIfFalse, keepLabel);
                    Emit(JsOpCode.Pop);
                    EmitExpr(dp.DefaultValue, scope);
                    MarkLabel(keepLabel);
                    EmitBindPattern(dp.Pattern, scope, kind, isAssignment);
                    break;
                }

                case JsArrayPattern ap:
                {
                    var iterSlot = AllocateTempLocal();
                    Emit(JsOpCode.GetIterator);
                    Emit(JsOpCode.StoreLocalPop, iterSlot);

                    foreach (var elPat in ap.Elements)
                    {
                        var doneLabel = DefineLabel();
                        var afterLabel = DefineLabel();
                        EmitIteratorNext(iterSlot, doneLabel);
                        EmitJump(JsOpCode.Jump, afterLabel);
                        MarkLabel(doneLabel);
                        Emit(JsOpCode.LoadUndefined);
                        MarkLabel(afterLabel);

                        if (elPat is null)
                        {
                            Emit(JsOpCode.Pop);
                        }
                        else
                        {
                            EmitBindPattern(elPat, scope, kind, isAssignment);
                        }
                    }

                    if (ap.Rest is not null)
                    {
                        Emit(JsOpCode.IteratorRest, iterSlot);
                        EmitBindPattern(ap.Rest, scope, kind, isAssignment);
                    }

                    break;
                }

                case JsObjectPattern op:
                {
                    var srcSlot = AllocateTempLocal();
                    Emit(JsOpCode.StoreLocalPop, srcSlot);

                    List<(string? StaticKey, int ComputedKeySlot)>? excluded = op.RestName is not null ? [] : null;
                    foreach (var prop in op.Properties)
                    {
                        if (prop.ComputedKey is not null)
                        {
                            EmitExpr(prop.ComputedKey, scope);
                            if (excluded is not null)
                            {
                                var kSlot = AllocateTempLocal();
                                Emit(JsOpCode.Dup);
                                Emit(JsOpCode.StoreLocalPop, kSlot);
                                excluded.Add((null, kSlot));
                            }

                            Emit(JsOpCode.LoadLocal, srcSlot);
                            Emit(JsOpCode.Swap);
                            Emit(JsOpCode.GetElem);
                        }
                        else
                        {
                            excluded?.Add((prop.Key, -1));
                            Emit(JsOpCode.LoadLocal, srcSlot);
                            Emit(JsOpCode.GetPropIC, AddGetCache(prop.Key));
                        }

                        EmitBindPattern(prop.Target, scope, kind, isAssignment);
                    }

                    if (op.RestName is not null)
                    {
                        Emit(JsOpCode.LoadLocal, srcSlot);
                        foreach (var (staticKey, keySlot) in excluded!)
                        {
                            if (staticKey is not null)
                            {
                                EmitConstant(JsValue.FromString(staticKey));
                            }
                            else
                            {
                                Emit(JsOpCode.LoadLocal, keySlot);
                            }
                        }

                        Emit(JsOpCode.ObjectRest, excluded.Count);
                        EmitBindPattern(new JsIdentPattern(op.RestName), scope, kind, isAssignment);
                    }

                    break;
                }
            }
        }

        private void EmitAssignDestructure(JsExpr target, LexicalScope scope)
        {
            switch (target)
            {
                case JsIdentExpr id:
                {
                    var resolved = ResolveVar(scope, id.Name);
                    if (resolved.Kind == ResolvedKind.Local && resolved.IsConst)
                    {
                        Emit(JsOpCode.Pop);
                        Emit(JsOpCode.ThrowConstError);
                        return;
                    }

                    EmitStoreResolved(resolved, pop: true);
                    break;
                }

                case JsMemberExpr mem:
                {
                    var valSlot = AllocateTempLocal();
                    Emit(JsOpCode.StoreLocalPop, valSlot);
                    EmitExpr(mem.Object, scope);
                    if (!mem.Computed && mem.Property is JsLiteralExpr lit)
                    {
                        Emit(JsOpCode.LoadLocal, valSlot);
                        Emit(JsOpCode.SetPropIC, AddSetCache(lit.Value.ToJsString()));
                        Emit(JsOpCode.Pop);
                    }
                    else
                    {
                        EmitExpr(mem.Property, scope);
                        Emit(JsOpCode.LoadLocal, valSlot);
                        Emit(JsOpCode.SetElem);
                        Emit(JsOpCode.Pop);
                    }

                    break;
                }

                case JsAssignExpr { Op: "=", Left: var innerTarget, Right: var defExpr }:
                {
                    var keepLabel = DefineLabel();
                    Emit(JsOpCode.Dup);
                    Emit(JsOpCode.LoadUndefined);
                    Emit(JsOpCode.StrictEq);
                    EmitJump(JsOpCode.JumpIfFalse, keepLabel);
                    Emit(JsOpCode.Pop);
                    EmitExpr(defExpr, scope);
                    MarkLabel(keepLabel);
                    EmitAssignDestructure(innerTarget, scope);
                    break;
                }

                case JsArrayExpr arr:
                {
                    var iterSlot = AllocateTempLocal();
                    Emit(JsOpCode.GetIterator);
                    Emit(JsOpCode.StoreLocalPop, iterSlot);

                    foreach (var el in arr.Elements)
                    {
                        if (el is JsSpreadExpr sp)
                        {
                            Emit(JsOpCode.IteratorRest, iterSlot);
                            EmitAssignDestructure(sp.Argument, scope);
                            break;
                        }

                        var doneLabel = DefineLabel();
                        var afterLabel = DefineLabel();
                        EmitIteratorNext(iterSlot, doneLabel);
                        EmitJump(JsOpCode.Jump, afterLabel);
                        MarkLabel(doneLabel);
                        Emit(JsOpCode.LoadUndefined);
                        MarkLabel(afterLabel);

                        if (el is null)
                        {
                            Emit(JsOpCode.Pop);
                        }
                        else
                        {
                            EmitAssignDestructure(el, scope);
                        }
                    }

                    break;
                }

                case JsObjectExpr obj:
                {
                    var srcSlot = AllocateTempLocal();
                    Emit(JsOpCode.StoreLocalPop, srcSlot);

                    JsObjectProp? restProp = null;
                    foreach (var p in obj.Properties)
                    {
                        if (p.IsSpread)
                        {
                            restProp = p;
                            break;
                        }
                    }

                    List<(string? StaticKey, int ComputedKeySlot)>? excluded = restProp is not null ? [] : null;
                    foreach (var prop in obj.Properties)
                    {
                        if (prop.IsSpread)
                        {
                            continue;
                        }

                        if (prop.ComputedKey is not null)
                        {
                            EmitExpr(prop.ComputedKey, scope);
                            if (excluded is not null)
                            {
                                var kSlot = AllocateTempLocal();
                                Emit(JsOpCode.Dup);
                                Emit(JsOpCode.StoreLocalPop, kSlot);
                                excluded.Add((null, kSlot));
                            }

                            Emit(JsOpCode.LoadLocal, srcSlot);
                            Emit(JsOpCode.Swap);
                            Emit(JsOpCode.GetElem);
                        }
                        else
                        {
                            var key = prop.Key ?? string.Empty;
                            excluded?.Add((key, -1));
                            Emit(JsOpCode.LoadLocal, srcSlot);
                            Emit(JsOpCode.GetPropIC, AddGetCache(key));
                        }

                        EmitAssignDestructure(prop.Value, scope);
                    }

                    if (restProp is not null)
                    {
                        Emit(JsOpCode.LoadLocal, srcSlot);
                        foreach (var (staticKey, keySlot) in excluded!)
                        {
                            if (staticKey is not null)
                            {
                                EmitConstant(JsValue.FromString(staticKey));
                            }
                            else
                            {
                                Emit(JsOpCode.LoadLocal, keySlot);
                            }
                        }

                        Emit(JsOpCode.ObjectRest, excluded.Count);
                        EmitAssignDestructure(restProp.Value, scope);
                    }

                    break;
                }

                default:
                    Emit(JsOpCode.Pop);
                    break;
            }
        }

        // =====================================================================
        // Variable Resolution & Load/Store Helpers
        // =====================================================================

        private enum ResolvedKind
        {
            Local,
            Upvalue,
            Global,
            Arguments,
        }

        private readonly record struct ResolvedVar(ResolvedKind Kind, int Index, bool IsCaptured, bool IsConst);

        private ResolvedVar ResolveVar(LexicalScope scope, string name)
        {
            var binding = scope.Resolve(name, createCalleeSelf: false);
            if (binding is not null)
            {
                if (binding.Kind is BindingKind.GlobalVar or BindingKind.GlobalLet)
                {
                    return new ResolvedVar(ResolvedKind.Global, AddGlobalCache(name), false, binding.IsConst);
                }

                if (ReferenceEquals(binding.OwnerFunction, _fn))
                {
                    return new ResolvedVar(ResolvedKind.Local, binding.LocalSlot, binding.IsCaptured, binding.IsConst);
                }

                var uvIdx = FindUpvalueIndex(binding);
                return new ResolvedVar(ResolvedKind.Upvalue, uvIdx, true, binding.IsConst);
            }

            if (name == "arguments")
            {
                if (!_fn.IsScript && !_fn.IsArrow)
                {
                    if (_fn.CapturedArgumentsBinding is { } capArg)
                    {
                        return new ResolvedVar(ResolvedKind.Local, capArg.LocalSlot, true, false);
                    }

                    return new ResolvedVar(ResolvedKind.Arguments, 0, false, false);
                }

                var enclosing = _fn.FindEnclosingNonArrowFunction();
                if (enclosing?.CapturedArgumentsBinding is { } encArg)
                {
                    return new ResolvedVar(ResolvedKind.Upvalue, FindUpvalueIndex(encArg), true, false);
                }
            }

            return new ResolvedVar(ResolvedKind.Global, AddGlobalCache(name), false, false);
        }

        private int FindUpvalueIndex(Binding target)
        {
            for (var i = 0; i < _fn.Upvalues.Count; i++)
            {
                if (ReferenceEquals(_fn.Upvalues[i].Target, target))
                {
                    return i;
                }
            }

            return _fn.EnsureUpvalue(target);
        }

        private void EmitLoadIdentifier(LexicalScope scope, string name)
        {
            EmitLoadResolved(ResolveVar(scope, name));
        }

        private void EmitLoadResolved(ResolvedVar v)
        {
            switch (v.Kind)
            {
                case ResolvedKind.Local:
                    Emit(v.IsCaptured ? JsOpCode.LoadLocalCell : JsOpCode.LoadLocal, v.Index);
                    break;
                case ResolvedKind.Upvalue:
                    Emit(JsOpCode.LoadUpvalue, v.Index);
                    break;
                case ResolvedKind.Global:
                    Emit(JsOpCode.LoadGlobalIC, v.Index);
                    break;
                case ResolvedKind.Arguments:
                    Emit(JsOpCode.LoadArguments);
                    break;
            }
        }

        private void EmitStoreResolved(ResolvedVar v, bool pop)
        {
            switch (v.Kind)
            {
                case ResolvedKind.Local:
                    if (v.IsCaptured)
                    {
                        Emit(pop ? JsOpCode.StoreLocalCellPop : JsOpCode.StoreLocalCell, v.Index);
                    }
                    else
                    {
                        Emit(pop ? JsOpCode.StoreLocalPop : JsOpCode.StoreLocal, v.Index);
                    }

                    break;
                case ResolvedKind.Upvalue:
                    Emit(pop ? JsOpCode.StoreUpvaluePop : JsOpCode.StoreUpvalue, v.Index);
                    break;
                case ResolvedKind.Global:
                    Emit(pop ? JsOpCode.StoreGlobalICPop : JsOpCode.StoreGlobalIC, v.Index);
                    break;
                case ResolvedKind.Arguments:
                    if (pop)
                    {
                        Emit(JsOpCode.Pop);
                    }

                    break;
            }
        }

        // =====================================================================
        // Constant Folding
        // =====================================================================

        private static bool TryFoldConstant(JsExpr expr, out JsValue value)
        {
            switch (expr)
            {
                case JsLiteralExpr lit:
                    value = lit.Value;
                    return true;

                case JsUnaryExpr { Prefix: true } un when TryFoldConstant(un.Argument, out var arg):
                    switch (un.Op)
                    {
                        case "-":
                            value = JsValue.FromNumber(-arg.ToNumber());
                            return true;
                        case "+":
                            value = JsValue.FromNumber(arg.ToNumber());
                            return true;
                        case "!":
                            value = JsValue.FromBoolean(!arg.ToBoolean());
                            return true;
                        case "~":
                            value = JsValue.FromNumber(~arg.ToInt32());
                            return true;
                        case "void":
                            value = JsValue.Undefined;
                            return true;
                        case "typeof":
                            value = JsValue.FromString(arg.TypeOf());
                            return true;
                    }

                    break;

                case JsBinaryExpr bin when TryFoldConstant(bin.Left, out var l) && TryFoldConstant(bin.Right, out var r):
                    switch (bin.Op)
                    {
                        case "+":
                            value = (l.IsString || r.IsString)
                                ? JsValue.FromString(l.ToJsString() + r.ToJsString())
                                : JsValue.FromNumber(l.ToNumber() + r.ToNumber());
                            return true;
                        case "-":
                            value = JsValue.FromNumber(l.ToNumber() - r.ToNumber());
                            return true;
                        case "*":
                            value = JsValue.FromNumber(l.ToNumber() * r.ToNumber());
                            return true;
                        case "/":
                            value = JsValue.FromNumber(l.ToNumber() / r.ToNumber());
                            return true;
                        case "%":
                            value = JsValue.FromNumber(l.ToNumber() % r.ToNumber());
                            return true;
                        case "**":
                            value = JsValue.FromNumber(Math.Pow(l.ToNumber(), r.ToNumber()));
                            return true;
                        case "&":
                            value = JsValue.FromNumber(l.ToInt32() & r.ToInt32());
                            return true;
                        case "|":
                            value = JsValue.FromNumber(l.ToInt32() | r.ToInt32());
                            return true;
                        case "^":
                            value = JsValue.FromNumber(l.ToInt32() ^ r.ToInt32());
                            return true;
                        case "<<":
                            value = JsValue.FromNumber(l.ToInt32() << (r.ToInt32() & 0x1F));
                            return true;
                        case ">>":
                            value = JsValue.FromNumber(l.ToInt32() >> (r.ToInt32() & 0x1F));
                            return true;
                        case ">>>":
                            value = JsValue.FromNumber(l.ToUInt32() >> (r.ToInt32() & 0x1F));
                            return true;
                        case "===":
                            value = JsValue.FromBoolean(JsValue.StrictEquals(l, r));
                            return true;
                        case "!==":
                            value = JsValue.FromBoolean(!JsValue.StrictEquals(l, r));
                            return true;
                        case "==":
                            value = JsValue.FromBoolean(JsValue.AbstractEquals(l, r));
                            return true;
                        case "!=":
                            value = JsValue.FromBoolean(!JsValue.AbstractEquals(l, r));
                            return true;
                        case "<":
                            value = JsValue.FromBoolean(FoldCompare(l, r, static (a, b) => a < b, static (a, b) => string.CompareOrdinal(a, b) < 0));
                            return true;
                        case "<=":
                            value = JsValue.FromBoolean(FoldCompare(l, r, static (a, b) => a <= b, static (a, b) => string.CompareOrdinal(a, b) <= 0));
                            return true;
                        case ">":
                            value = JsValue.FromBoolean(FoldCompare(l, r, static (a, b) => a > b, static (a, b) => string.CompareOrdinal(a, b) > 0));
                            return true;
                        case ">=":
                            value = JsValue.FromBoolean(FoldCompare(l, r, static (a, b) => a >= b, static (a, b) => string.CompareOrdinal(a, b) >= 0));
                            return true;
                    }

                    break;
            }

            value = JsValue.Undefined;
            return false;
        }

        private static bool FoldCompare(JsValue l, JsValue r, Func<double, double, bool> numCmp, Func<string, string, bool> strCmp)
        {
            if (l.IsString && r.IsString)
            {
                return strCmp(l.StringValue!, r.StringValue!);
            }

            var ln = l.ToNumber();
            var rn = r.ToNumber();
            if (double.IsNaN(ln) || double.IsNaN(rn))
            {
                return false;
            }

            return numCmp(ln, rn);
        }

        // =====================================================================
        // Low-Level Emission & Pool Helpers
        // =====================================================================

        private void Emit(JsOpCode op, int a = 0, int b = 0)
        {
            _code.Add(new JsInstruction(op, a, b));
        }

        private void EmitConstant(JsValue val)
        {
            switch (val.Kind)
            {
                case JsValueKind.Undefined:
                    Emit(JsOpCode.LoadUndefined);
                    return;
                case JsValueKind.Null:
                    Emit(JsOpCode.LoadNull);
                    return;
                case JsValueKind.Boolean:
                    Emit(val.BooleanValue ? JsOpCode.LoadTrue : JsOpCode.LoadFalse);
                    return;
                case JsValueKind.Number:
                {
                    var d = val.NumberValue;
                    if (d >= int.MinValue && d <= int.MaxValue && Math.Truncate(d) == d && !(d == 0.0 && double.IsNegative(d)))
                    {
                        Emit(JsOpCode.LoadInt, (int)d);
                        return;
                    }

                    break;
                }
            }

            Emit(JsOpCode.LoadConst, AddConstant(val));
        }

        private int AddConstant(JsValue val)
        {
            if (val.Kind == JsValueKind.String)
            {
                var str = val.StringValue ?? string.Empty;
                if (_stringConstMap.TryGetValue(str, out var existingStr))
                {
                    return existingStr;
                }

                var strIdx = _constants.Count;
                _constants.Add(val);
                _stringConstMap[str] = strIdx;
                return strIdx;
            }

            if (val.Kind == JsValueKind.Number)
            {
                var bits = BitConverter.DoubleToInt64Bits(val.NumberValue);
                if (_numberConstMap.TryGetValue(bits, out var existingNum))
                {
                    return existingNum;
                }

                var numIdx = _constants.Count;
                _constants.Add(val);
                _numberConstMap[bits] = numIdx;
                return numIdx;
            }

            for (var i = 0; i < _constants.Count; i++)
            {
                if (ConstantEquals(_constants[i], val))
                {
                    return i;
                }
            }

            var idx = _constants.Count;
            _constants.Add(val);
            return idx;
        }

        private static bool ConstantEquals(JsValue a, JsValue b)
        {
            if (a.Kind != b.Kind)
            {
                return false;
            }

            return a.Kind switch
            {
                JsValueKind.Number => BitConverter.DoubleToInt64Bits(a.NumberValue) == BitConverter.DoubleToInt64Bits(b.NumberValue),
                JsValueKind.String => string.Equals(a.StringValue, b.StringValue, StringComparison.Ordinal),
                JsValueKind.Boolean => a.BooleanValue == b.BooleanValue,
                JsValueKind.Undefined or JsValueKind.Null => true,
                _ => ReferenceEquals(a.ObjectValue, b.ObjectValue),
            };
        }

        private int AddName(string name)
        {
            if (_nameMap.TryGetValue(name, out var idx))
            {
                return idx;
            }

            idx = _names.Count;
            _names.Add(name);
            _nameMap[name] = idx;
            return idx;
        }

        private int AddGetCache(string key)
        {
            // Each callsite gets its own polymorphic inline cache for maximum monomorphic hit rate
            var idx = _getCaches.Count;
            _getCaches.Add(new PropertyGetCache(key));
            return idx;
        }

        private int AddSetCache(string key)
        {
            var idx = _setCaches.Count;
            _setCaches.Add(new PropertySetCache(key));
            return idx;
        }

        private int AddGlobalCache(string name)
        {
            if (_globalCacheMap.TryGetValue(name, out var idx))
            {
                return idx;
            }

            idx = _globalCaches.Count;
            _globalCaches.Add(new GlobalVarCache(name));
            _globalCacheMap[name] = idx;
            return idx;
        }

        private int AddFallbackAst(object astNode)
        {
            var idx = _fallbackAst.Count;
            _fallbackAst.Add(astNode);
            return idx;
        }

        private int AllocateTempLocal() => _fn.AddLocal(string.Empty, isConst: false);

        private int CompileChildFunction(FunctionScope childFn)
        {
            var upvalueDescs = childFn.Upvalues.Count > 0
                ? new JsUpvalueDesc[childFn.Upvalues.Count]
                : [];
            for (var i = 0; i < childFn.Upvalues.Count; i++)
            {
                upvalueDescs[i] = new JsUpvalueDesc(childFn.Upvalues[i].IsLocal, childFn.Upvalues[i].ParentIndex);
            }

            var declaredLength = 0;
            foreach (var p in childFn.Parameters)
            {
                if (p.IsRest || p.DefaultValue is not null)
                {
                    break;
                }

                declaredLength++;
            }

            Func<JsBytecodeChunk> compileAction;
            if (childFn.Upvalues.Count == 0 &&
                childFn.SourceSlice is { } slice &&
                childFn.InstanceFields is null &&
                !childFn.HasSuperClass &&
                !childFn.IsNamedFuncExpr)
            {
                // Zero-upvalue function: capture ONLY the 24-byte source slice so AST is GC-eligible immediately!
                var fnName = childFn.Name;
                var isArrow = childFn.IsArrow;
                var isAsync = childFn.IsAsync;
                var isGen = childFn.IsGenerator;
                compileAction = () => CompileStandaloneFromSlice(slice, fnName, isArrow, isAsync, isGen);
            }
            else
            {
                // Closure with upvalues or class ctor: defer emission until first call (released right after compile)
                var capturedScope = childFn;
                compileAction = () => new ChunkEmitter(capturedScope).EmitChunk();
            }

            var chunk = JsBytecodeChunk.CreateLazy(
                name: childFn.Name,
                paramCount: childFn.ParamCount,
                declaredLength: declaredLength,
                upvalueDescs: upvalueDescs,
                hasRestParam: childFn.HasRestParam,
                isAsync: childFn.IsAsync,
                isGenerator: childFn.IsGenerator,
                isArrow: childFn.IsArrow,
                compileAction: compileAction);

            var idx = _nestedChunks.Count;
            _nestedChunks.Add(chunk);
            return idx;
        }

        private static JsBytecodeChunk CompileStandaloneFromSlice(
            JsSourceSlice slice,
            string name,
            bool isArrow,
            bool isAsync,
            bool isGenerator)
        {
            var (parameters, body, exprBody) = JsParser.ParseLazyFunction(slice, isArrow, isAsync, isGenerator);
            var fn = new FunctionScope(
                parent: null,
                enclosingLexical: null,
                name: name,
                isScript: false,
                isArrow: isArrow,
                isAsync: isAsync,
                parameters: parameters,
                body: body,
                expressionBody: exprBody,
                instanceFields: null,
                hasSuperClass: false,
                isNamedFuncExpr: false,
                isGenerator: isGenerator,
                sourceSlice: slice);
            var analyzer = new ScopeAnalyzer();
            analyzer.AnalyzeStandaloneFunction(fn);
            return new ChunkEmitter(fn).EmitChunk();
        }

        private static bool IsPureExpression(JsExpr expr) => expr switch
        {
            JsLiteralExpr or JsIdentExpr or JsThisExpr => true,
            JsUnaryExpr { Op: not ("++" or "--" or "delete") } u => IsPureExpression(u.Argument),
            JsBinaryExpr b => IsPureExpression(b.Left) && IsPureExpression(b.Right),
            JsMemberExpr { Computed: false, Optional: false } m => IsPureExpression(m.Object),
            JsMemberExpr { Computed: true, Optional: false } m => IsPureExpression(m.Object) && IsPureExpression(m.Property),
            _ => false,
        };

        private static int ComputeMaxStackDepth(JsInstruction[] code)
        {
            var cur = 0;
            var max = 0;
            for (var i = 0; i < code.Length; i++)
            {
                var inst = code[i];
                var delta = inst.Op switch
                {
                    JsOpCode.LoadConst or JsOpCode.LoadJsonConst or JsOpCode.LoadUndefined or JsOpCode.LoadNull
                        or JsOpCode.LoadTrue or JsOpCode.LoadFalse or JsOpCode.LoadInt or JsOpCode.LoadThis
                        or JsOpCode.LoadSuper or JsOpCode.LoadCallee or JsOpCode.NewRegex or JsOpCode.Dup
                        or JsOpCode.LoadLocal or JsOpCode.LoadLocalCell or JsOpCode.LoadUpvalue
                        or JsOpCode.LoadGlobalIC or JsOpCode.TypeOfGlobal or JsOpCode.CreateClosure
                        or JsOpCode.NewObject or JsOpCode.IteratorNext or JsOpCode.IteratorRest
                        or JsOpCode.LoadArguments or JsOpCode.LoadRestArgs or JsOpCode.ImportMeta
                        or JsOpCode.FallbackAstExpr or JsOpCode.GetElemLocal or JsOpCode.LoadLocalPropIC => 1,
                    JsOpCode.Dup2 => 2,
                    JsOpCode.GetSuperProp => inst.A >= 0 ? 1 : 0,
                    JsOpCode.CreateClass => inst.A != 0 ? 0 : 1,
                    JsOpCode.FallbackAstStmt => inst.B != 0 ? 1 : 0,
                    JsOpCode.NewArray => 1 - inst.A,
                    JsOpCode.BuildTemplate => 1 - inst.A,
                    JsOpCode.Call or JsOpCode.CallOptional or JsOpCode.Construct => -inst.A,
                    JsOpCode.CallWithThis or JsOpCode.CallWithThisOptional => -(inst.A + 1),
                    JsOpCode.CallMethodIC or JsOpCode.CallMethodOptionalIC => -inst.B,
                    JsOpCode.CallSpread => -2,
                    JsOpCode.ConstructSpread => -1,
                    JsOpCode.ObjectRest => -inst.A,
                    JsOpCode.DefineProp or JsOpCode.DefineGetter or JsOpCode.DefineSetter => inst.A >= 0 ? -1 : -2,
                    JsOpCode.DefineClassMethod => inst.A >= 0 ? -1 : -2,
                    JsOpCode.Pop or JsOpCode.StoreLocalPop or JsOpCode.InitLocal or JsOpCode.InitLocalCell
                        or JsOpCode.StoreLocalCellPop or JsOpCode.StoreUpvaluePop or JsOpCode.StoreGlobalICPop
                        or JsOpCode.DeclareGlobalLet or JsOpCode.JumpIfFalse or JsOpCode.JumpIfTrue
                        or JsOpCode.JumpIfNullish or JsOpCode.JumpIfNotNullish or JsOpCode.Return
                        or JsOpCode.Throw or JsOpCode.SetPropIC or JsOpCode.GetElem or JsOpCode.GetElemOptional
                        or JsOpCode.DeleteElem or JsOpCode.ArrayPush or JsOpCode.ArraySpread
                        or JsOpCode.ObjectSpread or JsOpCode.SetElemLocalPop or JsOpCode.SetLocalPropICPop
                        or JsOpCode.Add or JsOpCode.Sub or JsOpCode.Mul or JsOpCode.Div or JsOpCode.Mod
                        or JsOpCode.Exp or JsOpCode.BitAnd or JsOpCode.BitOr or JsOpCode.BitXor
                        or JsOpCode.Shl or JsOpCode.Shr or JsOpCode.Ushr or JsOpCode.Lt or JsOpCode.Lte
                        or JsOpCode.Gt or JsOpCode.Gte or JsOpCode.Eq or JsOpCode.Neq or JsOpCode.StrictEq
                        or JsOpCode.StrictNeq or JsOpCode.In or JsOpCode.InstanceOf => -1,
                    JsOpCode.DefineGlobalVar => inst.B == 0 ? -1 : 0,
                    JsOpCode.JumpIfLess or JsOpCode.JumpIfLessOrEqual or JsOpCode.JumpIfGreater
                        or JsOpCode.JumpIfGreaterOrEqual or JsOpCode.SetElem => -2,
                    _ => 0,
                };

                cur += delta;
                if (cur > max) max = cur;
                if (cur < 0) cur = 0;
            }

            return Math.Max(64, max + 32);
        }

        private void EmitJumpB(JsOpCode jumpOp, int aOperand, int labelId)
        {
            var target = _labelTargets[labelId];
            if (target >= 0)
            {
                Emit(jumpOp, aOperand, target);
            }
            else
            {
                var instrIdx = _code.Count;
                Emit(jumpOp, aOperand, 0);
                _jumpPatchesB.Add((instrIdx, labelId));
            }
        }

        // =====================================================================
        // Labels & Control-Flow Stack
        // =====================================================================

        private int DefineLabel()
        {
            var id = _labelTargets.Count;
            _labelTargets.Add(-1);
            return id;
        }

        private void MarkLabel(int labelId)
        {
            _labelTargets[labelId] = CurrentIp;
        }

        private void EmitJump(JsOpCode jumpOp, int labelId)
        {
            var target = _labelTargets[labelId];
            if (target >= 0)
            {
                Emit(jumpOp, target);
            }
            else
            {
                var instrIdx = _code.Count;
                Emit(jumpOp, 0);
                _jumpPatches.Add((instrIdx, labelId));
            }
        }

        private void EmitJumpUnwind(int labelId, int tryCount)
        {
            var target = _labelTargets[labelId];
            if (target >= 0)
            {
                Emit(JsOpCode.JumpUnwind, target, tryCount);
            }
            else
            {
                var instrIdx = _code.Count;
                Emit(JsOpCode.JumpUnwind, 0, tryCount);
                _jumpPatches.Add((instrIdx, labelId));
            }
        }

        private void EmitIteratorNext(int iterSlot, int doneLabelId)
        {
            var target = _labelTargets[doneLabelId];
            if (target >= 0)
            {
                Emit(JsOpCode.IteratorNext, iterSlot, target);
            }
            else
            {
                var instrIdx = _code.Count;
                Emit(JsOpCode.IteratorNext, iterSlot, 0);
                _jumpPatchesB.Add((instrIdx, doneLabelId));
            }
        }

        private void PatchLabels()
        {
            foreach (var (instrIdx, labelId) in _jumpPatches)
            {
                var inst = _code[instrIdx];
                _code[instrIdx] = new JsInstruction(inst.Op, _labelTargets[labelId], inst.B);
            }

            foreach (var (instrIdx, labelId) in _jumpPatchesB)
            {
                var inst = _code[instrIdx];
                _code[instrIdx] = new JsInstruction(inst.Op, inst.A, _labelTargets[labelId]);
            }
        }

        private static bool IsLoopOrSwitch(JsStmt stmt) =>
            stmt is JsWhileStmt or JsDoWhileStmt or JsForStmt or JsForInStmt or JsForOfStmt or JsSwitchStmt;

        private void PushLoopTargets(List<string>? labels, int breakLabel, int continueLabel)
        {
            _controlStack.Add(new ControlTarget(null, isLoop: true, breakLabel, continueLabel, _currentTryDepth));
            if (labels is not null)
            {
                foreach (var l in labels)
                {
                    _controlStack.Add(new ControlTarget(l, isLoop: true, breakLabel, continueLabel, _currentTryDepth));
                }
            }
        }

        private void PopLoopTargets(List<string>? labels)
        {
            var count = 1 + (labels?.Count ?? 0);
            _controlStack.RemoveRange(_controlStack.Count - count, count);
        }

        private void PushSwitchTargets(List<string>? labels, int breakLabel)
        {
            _controlStack.Add(new ControlTarget(null, isLoop: false, breakLabel, -1, _currentTryDepth));
            if (labels is not null)
            {
                foreach (var l in labels)
                {
                    _controlStack.Add(new ControlTarget(l, isLoop: false, breakLabel, -1, _currentTryDepth));
                }
            }
        }

        private void PopSwitchTargets(List<string>? labels)
        {
            var count = 1 + (labels?.Count ?? 0);
            _controlStack.RemoveRange(_controlStack.Count - count, count);
        }

        private ControlTarget? FindControlTarget(string? label, bool requireLoop)
        {
            for (var i = _controlStack.Count - 1; i >= 0; i--)
            {
                var t = _controlStack[i];
                if (requireLoop && !t.IsLoop)
                {
                    continue;
                }

                if (label is null)
                {
                    if (t.Label is null)
                    {
                        return t;
                    }
                }
                else if (string.Equals(t.Label, label, StringComparison.Ordinal))
                {
                    return t;
                }
            }

            return null;
        }
    }
}
