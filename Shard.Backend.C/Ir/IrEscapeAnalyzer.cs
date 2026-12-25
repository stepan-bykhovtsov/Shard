using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir;

/// <summary>
/// Classifies <see cref="LambdaExpr"/>, <see cref="AnonImplExpr"/>, and <see cref="UseStmt"/> anonymous
/// implementations as <c>scoped</c> (stack fat pointer, zero RC) vs <c>capturing</c> (RC heap object).
/// Also collects whole-<c>this</c> and local captures, supports <c>Default:ActionExpectation</c> with a
/// scoped <c>action</c> field (design Open Question #1), and reports diagnostics when a capturing closure
/// attempts to mutate an outer local <c>var</c>.
/// </summary>
internal static class IrEscapeAnalyzer
{
    private static readonly HashSet<string> CollectionMutators = new(StringComparer.Ordinal)
    {
        "add", "set", "put", "insertBefore", "push", "enqueue"
    };

    public static void Run(IrProgram program, ISymbolTable symbols)
    {
        MarkEscapingExpressions(program, symbols);
        ClassifyScopedness(program);
        CollectCapturesAndValidateMutations(program, symbols);
    }

    private static void MarkEscapingExpressions(IrProgram program, ISymbolTable symbols)
    {
        // Library static field initializers always escape (live for process lifetime).
        foreach (var lib in program.Libraries)
        {
            foreach (var f in lib.StaticFields)
            {
                if (f.Initializer is not null)
                    MarkSubExprEscaping(f.Initializer, new(), program, symbols, escaping: true);
            }
        }

        // Data field initializers always escape into heap data objects.
        foreach (var data in program.DataTypes)
        {
            foreach (var f in data.Fields)
            {
                if (f.Initializer is not null)
                    MarkSubExprEscaping(f.Initializer, new(), program, symbols, escaping: true);
            }
        }

        // Named & anonymous impl field initializers and method bodies.
        foreach (var impl in program.Implementations)
        {
            bool isActionExpectation = IrMonomorphizer.IsDefaultActionExpectation(impl);
            foreach (var f in impl.Fields)
            {
                if (f.Initializer is not null && !(isActionExpectation && f.Name == "action"))
                    MarkSubExprEscaping(f.Initializer, new(), program, symbols, escaping: true);
            }
            foreach (var del in impl.Delegates)
                MarkSubExprEscaping(del.TargetExpr, new(), program, symbols, escaping: !impl.IsUseStmtImpl);
            foreach (var method in impl.Methods)
            {
                if (!method.IsDelegated && method.Decl.Body is not null)
                {
                    bool skipReturnEscape = IsExpectFactoryMethod(method.MethodName, impl.ImplKey);
                    WalkBodyForEscapes(method.Decl.Body, program, symbols, skipReturnEscape);
                }
            }
        }

        // Top-level, local, and library functions.
        foreach (var fn in program.Functions)
        {
            if (fn.IsIntrinsic || fn.Decl.Body is null)
                continue;
            bool skipReturnEscape = fn.IsLibraryMethod && IsExpectFactoryMethod(fn.Decl.Name, fn.OwnerLibraryKey);
            WalkBodyForEscapes(fn.Decl.Body, program, symbols, skipReturnEscape);
        }

        // Test bodies.
        foreach (var test in program.Tests)
            WalkStmtForEscapes(test.Body, new(), program, symbols, skipReturnEscape: false);
    }

    private static bool IsExpectFactoryMethod(string methodName, string? ownerKey) =>
        methodName == "expect" && ownerKey is not null && ModulePathHelper.ShortName(ownerKey) == "Expect";

    private static void WalkBodyForEscapes(FunctionBody body, IrProgram program, ISymbolTable symbols, bool skipReturnEscape)
    {
        var origins = new Dictionary<string, List<Expr>>(StringComparer.Ordinal);
        switch (body)
        {
            case BlockBody bb:
                WalkBlockForEscapes(bb.Block, origins, program, symbols, skipReturnEscape);
                break;
            case ExpressionBody eb:
                MarkSubExprEscaping(eb.Expression, origins, program, symbols, escaping: !skipReturnEscape);
                break;
            case DelegatedBody db:
                MarkSubExprEscaping(db.Target, origins, program, symbols, escaping: true);
                break;
        }
    }

    private static void WalkBlockForEscapes(
        BlockStmt block,
        Dictionary<string, List<Expr>> outerOrigins,
        IrProgram program,
        ISymbolTable symbols,
        bool skipReturnEscape)
    {
        var origins = new Dictionary<string, List<Expr>>(outerOrigins, StringComparer.Ordinal);
        foreach (var stmt in block.Statements)
            WalkStmtForEscapes(stmt, origins, program, symbols, skipReturnEscape);
    }

    private static void WalkStmtForEscapes(
        Stmt stmt,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols,
        bool skipReturnEscape)
    {
        switch (stmt)
        {
            case BlockStmt b:
                WalkBlockForEscapes(b, origins, program, symbols, skipReturnEscape);
                break;
            case VarDeclStmt vd:
                if (vd.Initializer is not null)
                {
                    bool explicitNonScopedFn = vd.ExplicitType is { IsFunctionType: true };
                    MarkSubExprEscaping(vd.Initializer, origins, program, symbols, escaping: explicitNonScopedFn);
                    var rhsOrigins = CollectExprOrigins(vd.Initializer, origins);
                    if (rhsOrigins.Count > 0)
                        origins[vd.Name] = rhsOrigins;
                }
                break;
            case AssignStmt a:
            {
                bool targetIsLocalVar = a.Target is IdentifierExpr id && origins.ContainsKey(id.Name);
                bool targetIsFieldOrIndex = a.Target is MemberAccessExpr or IndexExpr;
                bool valueEscapes = targetIsFieldOrIndex || (!targetIsLocalVar && a.Target is IdentifierExpr);
                MarkSubExprEscaping(a.Target, origins, program, symbols, escaping: false);
                MarkSubExprEscaping(a.Value, origins, program, symbols, escaping: valueEscapes);
                if (a.Target is IdentifierExpr localId && !valueEscapes)
                {
                    var rhs = CollectExprOrigins(a.Value, origins);
                    if (rhs.Count > 0)
                        origins[localId.Name] = rhs;
                }
                break;
            }
            case ExprStmt e:
                MarkSubExprEscaping(e.Expression, origins, program, symbols, escaping: false);
                break;
            case ReturnStmt r when r.Value is not null:
                MarkSubExprEscaping(r.Value, origins, program, symbols, escaping: !skipReturnEscape);
                break;
            case UseStmt u:
                // UseStmt anonymous impls are ALWAYS scoped!
                MarkSubExprEscaping(u.Target, origins, program, symbols, escaping: false);
                break;
            case IfStmt i:
                MarkSubExprEscaping(i.Condition, origins, program, symbols, escaping: false);
                WalkStmtForEscapes(i.ThenBranch, origins, program, symbols, skipReturnEscape);
                if (i.ElseBranch is not null)
                    WalkStmtForEscapes(i.ElseBranch, origins, program, symbols, skipReturnEscape);
                break;
            case WhileStmt w:
                MarkSubExprEscaping(w.Condition, origins, program, symbols, escaping: false);
                WalkStmtForEscapes(w.Body, origins, program, symbols, skipReturnEscape);
                break;
            case ForStmt f:
                MarkSubExprEscaping(f.Range, origins, program, symbols, escaping: false);
                WalkStmtForEscapes(f.Body, origins, program, symbols, skipReturnEscape);
                break;
            case ForInStmt fi:
                MarkSubExprEscaping(fi.Collection, origins, program, symbols, escaping: false);
                WalkStmtForEscapes(fi.Body, origins, program, symbols, skipReturnEscape);
                break;
            case ForLoopStmt fl:
                if (fl.Init is not null)
                    WalkStmtForEscapes(fl.Init, origins, program, symbols, skipReturnEscape);
                if (fl.Condition is not null)
                    MarkSubExprEscaping(fl.Condition, origins, program, symbols, escaping: false);
                if (fl.Step is not null)
                    WalkStmtForEscapes(fl.Step, origins, program, symbols, skipReturnEscape);
                WalkStmtForEscapes(fl.Body, origins, program, symbols, skipReturnEscape);
                break;
            case LocalFunctionStmt lf when lf.Function.Body is not null:
                WalkBodyForEscapes(lf.Function.Body, program, symbols, skipReturnEscape: false);
                break;
            case TestStmt ts:
                if (ts.Test.Name is LiteralTestName lit)
                    MarkSubExprEscaping(lit.NameExpr, origins, program, symbols, escaping: false);
                WalkStmtForEscapes(ts.Test.Body, origins, program, symbols, skipReturnEscape: false);
                break;
        }
    }

    private static void MarkSubExprEscaping(
        Expr expr,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols,
        bool escaping)
    {
        if (escaping)
        {
            foreach (var origin in CollectExprOrigins(expr, origins))
                program.MarkEscaping(origin);
        }

        switch (expr)
        {
            case LambdaExpr lambda:
                if (escaping
                    && !program.RunCatchingPanicLambdas.Contains(lambda)
                    && !program.ExpectActionLambdas.Contains(lambda)
                    && !program.AsyncScopeLambdas.Contains(lambda))
                {
                    program.MarkEscaping(lambda);
                }
                break;

            case AnonImplExpr anon:
                if (escaping)
                    program.MarkEscaping(anon);
                break;

            case ArrayLiteralExpr arr:
                foreach (var el in arr.Elements)
                    MarkSubExprEscaping(el, origins, program, symbols, escaping: true);
                break;

            case TypedObjectInitExpr init:
                foreach (var (_, val) in init.Fields)
                    MarkSubExprEscaping(val, origins, program, symbols, escaping: true);
                break;

            case ReturnExpr ret when ret.Value is not null:
                MarkSubExprEscaping(ret.Value, origins, program, symbols, escaping: true);
                break;

            case BlockExpr be:
            {
                var blockOrigins = new Dictionary<string, List<Expr>>(origins, StringComparer.Ordinal);
                foreach (var s in be.Statements)
                    WalkStmtForEscapes(s, blockOrigins, program, symbols, skipReturnEscape: false);
                if (be.ResultExpr is not null)
                    MarkSubExprEscaping(be.ResultExpr, blockOrigins, program, symbols, escaping);
                break;
            }

            case IfExpr ie:
                MarkSubExprEscaping(ie.Condition, origins, program, symbols, escaping: false);
                MarkSubExprEscaping(ie.ThenBranch, origins, program, symbols, escaping);
                MarkSubExprEscaping(ie.ElseBranch, origins, program, symbols, escaping);
                break;

            case CallExpr call:
            {
                bool isExpectCall = call.Callee is StaticAccessExpr { MemberName: "expect" } expectSa
                    && expectSa.Target is IdentifierExpr expectId
                    && ModulePathHelper.ShortName(symbols.GetResolvedExprSymbol(expectId) ?? expectId.Name) == "Expect";
                bool isRunCatching = call.Callee is MemberAccessExpr { MemberName: "runCatchingPanic" };
                bool isActionExpectationCtor = call.Callee is ImplRefExpr implRef
                    && ModulePathHelper.ShortName(implRef.ImplName) == "Default"
                    && ModulePathHelper.ShortName(symbols.ResolveTypeRefName(implRef.InterfaceType)) == "ActionExpectation";
                bool isOtherImplCtor = call.Callee is ImplRefExpr && !isActionExpectationCtor;
                bool isCollectionMutator = call.Callee is MemberAccessExpr ma && CollectionMutators.Contains(ma.MemberName);

                MarkSubExprEscaping(call.Callee, origins, program, symbols, escaping: false);
                bool argsEscape = !isExpectCall && !isRunCatching && !isActionExpectationCtor
                    && (isOtherImplCtor || isCollectionMutator);

                var resolvedCallee = symbols.GetResolvedCallTarget(call);
                for (int i = 0; i < call.Arguments.Count; i++)
                {
                    bool paramIsCapturingSlot = resolvedCallee is not null
                        && i < resolvedCallee.Parameters.Count
                        && resolvedCallee.Parameters[i].Type is { } paramType
                        && (paramType is { IsFunctionType: true, IsNullable: true }
                            || (paramType is { Namespace: null, IsFunctionType: false, TypeArgs.Count: 0 }
                                && (!symbols.IsKnownType(paramType.Name)
                                    || (resolvedCallee.TypeParams is { Count: > 0 } tps && tps.Any(tp => tp.Name == paramType.Name)))));
                    MarkSubExprEscaping(call.Arguments[i], origins, program, symbols, escaping: argsEscape || paramIsCapturingSlot);
                }
                break;
            }

            case MemberAccessExpr ma:
                MarkSubExprEscaping(ma.Target, origins, program, symbols, escaping: false);
                break;
            case StaticAccessExpr sa:
                MarkSubExprEscaping(sa.Target, origins, program, symbols, escaping: false);
                break;
            case IndexExpr idx:
                MarkSubExprEscaping(idx.Target, origins, program, symbols, escaping: false);
                MarkSubExprEscaping(idx.Index, origins, program, symbols, escaping: false);
                break;
            case UnaryExpr un:
                MarkSubExprEscaping(un.Operand, origins, program, symbols, escaping: false);
                break;
            case PostfixUnaryExpr post:
                MarkSubExprEscaping(post.Operand, origins, program, symbols, escaping: false);
                break;
            case BinaryExpr { Operator: "?:" } elvis:
            {
                bool elvisFallbackEscapes = escaping
                    || symbols.GetExprType(elvis.Left) is ShardType.FunctionType
                    || symbols.GetExprType(elvis) is ShardType.FunctionType;
                MarkSubExprEscaping(elvis.Left, origins, program, symbols, escaping);
                MarkSubExprEscaping(elvis.Right, origins, program, symbols, elvisFallbackEscapes);
                break;
            }
            case BinaryExpr bin:
                MarkSubExprEscaping(bin.Left, origins, program, symbols, escaping: false);
                MarkSubExprEscaping(bin.Right, origins, program, symbols, escaping: false);
                break;
            case IsExpr isExpr:
                MarkSubExprEscaping(isExpr.Target, origins, program, symbols, escaping: false);
                break;
            case MatchExpr matchExpr:
                foreach (var scr in matchExpr.Scrutinees)
                    MarkSubExprEscaping(scr, origins, program, symbols, escaping: false);
                foreach (var arm in matchExpr.Arms)
                {
                    if (arm.Guard is not null)
                        MarkSubExprEscaping(arm.Guard, origins, program, symbols, escaping: false);
                    MarkSubExprEscaping(arm.Body, origins, program, symbols, escaping);
                }
                break;
            case SelectExpr selectExpr:
                foreach (var arm in selectExpr.Arms)
                {
                    switch (arm)
                    {
                        case SelectRecvArm r:
                            MarkSubExprEscaping(r.ChannelExpr, origins, program, symbols, escaping: false);
                            break;
                        case SelectSendArm s:
                            MarkSubExprEscaping(s.ChannelExpr, origins, program, symbols, escaping: false);
                            MarkSubExprEscaping(s.ValueExpr, origins, program, symbols, escaping: true);
                            break;
                        case SelectAfterArm a:
                            MarkSubExprEscaping(a.DurationExpr, origins, program, symbols, escaping: false);
                            break;
                    }
                    if (arm.BodyExpr is not null)
                        MarkSubExprEscaping(arm.BodyExpr, origins, program, symbols, escaping);
                    if (arm.BodyStmt is not null)
                        WalkStmtForEscapes(arm.BodyStmt, origins, program, symbols, skipReturnEscape: false);
                }
                break;
            case ContextualVariantExpr cv:
                if (cv.PositionalArgs is not null)
                    foreach (var a in cv.PositionalArgs) MarkSubExprEscaping(a, origins, program, symbols, escaping: true);
                break;
            case AsExpr asExpr:
                MarkSubExprEscaping(asExpr.Target, origins, program, symbols, escaping);
                break;
            case OrElseExpr oe:
                MarkSubExprEscaping(oe.Target, origins, program, symbols, escaping);
                MarkSubExprEscaping(oe.Handler, origins, program, symbols, escaping);
                break;
            case InterpolatedStringExpr interp:
                foreach (var part in interp.Parts.OfType<ExprPart>())
                    MarkSubExprEscaping(part.Expression, origins, program, symbols, escaping: false);
                break;
        }
    }

    private static List<Expr> CollectExprOrigins(Expr expr, Dictionary<string, List<Expr>> origins)
    {
        switch (expr)
        {
            case LambdaExpr or AnonImplExpr:
                return [expr];
            case IdentifierExpr id when origins.TryGetValue(id.Name, out var list):
                return list;
            case AsExpr a:
                return CollectExprOrigins(a.Target, origins);
            case BinaryExpr { Operator: "?:" } elvis:
            {
                var res = CollectExprOrigins(elvis.Left, origins);
                res.AddRange(CollectExprOrigins(elvis.Right, origins));
                return res;
            }
            case OrElseExpr oe:
            {
                var res = CollectExprOrigins(oe.Target, origins);
                res.AddRange(CollectExprOrigins(oe.Handler, origins));
                return res;
            }
            case IfExpr ie:
            {
                var res = CollectExprOrigins(ie.ThenBranch, origins);
                res.AddRange(CollectExprOrigins(ie.ElseBranch, origins));
                return res;
            }
            case BlockExpr be when be.ResultExpr is not null:
                return CollectExprOrigins(be.ResultExpr, origins);
            default:
                return [];
        }
    }

    private static void ClassifyScopedness(IrProgram program)
    {
        foreach (var impl in program.Implementations)
        {
            if (impl.IsUseStmtImpl)
            {
                impl.IsScoped = true;
                continue;
            }

            // Open Question #1: Default:ActionExpectation holds a scoped `action` closure without heap escape.
            if (IrMonomorphizer.IsDefaultActionExpectation(impl))
            {
                impl.IsScoped = true;
                impl.HasScopedFields = true;
                for (int i = 0; i < impl.CtorParams.Count; i++)
                {
                    if (impl.CtorParams[i].Name == "action" && impl.CtorParams[i].Type is IrFunctionType ft && !ft.IsScoped)
                    {
                        var scopedFt = IrTypeConverter.MakeFunction(ft.ParamTypes, ft.ReturnType, isScoped: true);
                        impl.CtorParams[i] = impl.CtorParams[i] with { Type = scopedFt };
                        program.RegisterFunctionType(scopedFt);
                    }
                }
                foreach (var f in impl.Fields)
                {
                    if (f.Name == "action")
                    {
                        f.IsScopedField = true;
                        if (f.Type is IrFunctionType ft && !ft.IsScoped)
                        {
                            var scopedFt = IrTypeConverter.MakeFunction(ft.ParamTypes, ft.ReturnType, isScoped: true);
                            f.Type = scopedFt;
                            program.RegisterFunctionType(scopedFt);
                        }
                    }
                }
                continue;
            }

            if (impl.IsAnonymous)
            {
                bool escapes = impl.SourceAnonExpr is not null && program.EscapingNodes.Contains(impl.SourceAnonExpr);
                impl.IsScoped = !escapes;
            }
        }

        foreach (var lambda in program.Lambdas)
        {
            bool forcedScoped = program.RunCatchingPanicLambdas.Contains(lambda.SourceExpr)
                || program.ExpectActionLambdas.Contains(lambda.SourceExpr)
                || program.AsyncScopeLambdas.Contains(lambda.SourceExpr);
            bool forcedCapturing = program.SpawnLambdas.Contains(lambda.SourceExpr)
                || program.ThreadSpawnLambdas.Contains(lambda.SourceExpr);
            bool escapes = !forcedScoped && (forcedCapturing || program.EscapingNodes.Contains(lambda.SourceExpr));
            lambda.IsScoped = !escapes;

            if (lambda.FunctionType.IsScoped != lambda.IsScoped)
            {
                var updated = IrTypeConverter.MakeFunction(lambda.FunctionType.ParamTypes, lambda.FunctionType.ReturnType, lambda.IsScoped);
                lambda.FunctionType = updated;
                program.RegisterFunctionType(updated);
            }
        }
    }

    private static void CollectCapturesAndValidateMutations(IrProgram program, ISymbolTable symbols)
    {
        foreach (var impl in program.Implementations.Where(i => i.IsAnonymous))
        {
            var outerLocals = program.EnclosingLocals.GetValueOrDefault(impl) ?? new Dictionary<string, IrScopeLocal>();
            var outerMembers = program.EnclosingImplMembers.GetValueOrDefault(impl) ?? new HashSet<string>();
            var outerCaps = program.EnclosingCapabilities.GetValueOrDefault(impl) ?? [];

            var ownMembers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in impl.Members)
            {
                string? name = m switch
                {
                    MemberFieldDecl mf => mf.Field.Name,
                    MemberVarDecl mv => mv.VarDecl.Name,
                    MemberMethodDecl mm => mm.Method.Name,
                    _ => null
                };
                if (name is not null)
                    ownMembers.Add(name);
            }

            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            var usedCaps = new HashSet<string>(StringComparer.Ordinal);
            var mutatedIds = new HashSet<string>(StringComparer.Ordinal);
            bool usesThis = false;
            var scanner = new IdUsageScanner(symbols, usedIds, usedCaps, mutatedIds, () => usesThis = true);
            foreach (var m in impl.Members)
                scanner.ScanMember(m, ownMembers);

            PopulateCaptures(
                impl.CapturedVars,
                usedIds,
                usedCaps,
                mutatedIds,
                usesThis,
                ownMembers,
                outerLocals,
                outerMembers,
                outerCaps,
                impl.EnclosingThisType,
                impl.IsScoped,
                out bool capturesThis,
                out bool mutatesOuterVar,
                program,
                symbols,
                impl.DisplayName);

            impl.CapturesThis = capturesThis;
            impl.MutatesCapturedVar = mutatesOuterVar;
        }

        foreach (var lambda in program.Lambdas)
        {
            var outerLocals = program.EnclosingLocals.GetValueOrDefault(lambda) ?? new Dictionary<string, IrScopeLocal>();
            var outerMembers = program.EnclosingImplMembers.GetValueOrDefault(lambda) ?? new HashSet<string>();
            var outerCaps = program.EnclosingCapabilities.GetValueOrDefault(lambda) ?? [];

            var excluded = new HashSet<string>(lambda.SourceExpr.Parameters, StringComparer.Ordinal);
            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            var usedCaps = new HashSet<string>(StringComparer.Ordinal);
            var mutatedIds = new HashSet<string>(StringComparer.Ordinal);
            bool usesThis = false;
            var scanner = new IdUsageScanner(symbols, usedIds, usedCaps, mutatedIds, () => usesThis = true);
            foreach (var s in lambda.SourceExpr.Body)
                scanner.ScanStmt(s, excluded);

            PopulateCaptures(
                lambda.CapturedVars,
                usedIds,
                usedCaps,
                mutatedIds,
                usesThis,
                excluded,
                outerLocals,
                outerMembers,
                outerCaps,
                lambda.EnclosingThisType,
                lambda.IsScoped,
                out bool capturesThis,
                out bool mutatesOuterVar,
                program,
                symbols,
                lambda.MangledName);

            lambda.CapturesThis = capturesThis;
            lambda.MutatesCapturedVar = mutatesOuterVar;
        }
    }

    private static void PopulateCaptures(
        List<IrCapturedVar> target,
        HashSet<string> usedIds,
        HashSet<string> usedCaps,
        HashSet<string> mutatedIds,
        bool usesThis,
        HashSet<string> excluded,
        IReadOnlyDictionary<string, IrScopeLocal> outerLocals,
        IReadOnlySet<string> outerMembers,
        IReadOnlyList<IrCapParam> outerCaps,
        IrType? enclosingThisType,
        bool isScoped,
        out bool capturesThis,
        out bool mutatesOuterVar,
        IrProgram program,
        ISymbolTable symbols,
        string ownerDisplay)
    {
        capturesThis = false;
        mutatesOuterVar = false;
        var addedLocals = new HashSet<string>(StringComparer.Ordinal);
        var addedCaps = new HashSet<string>(StringComparer.Ordinal);

        // If any enclosing Impl field/method or `this` is referenced, capture `this` whole (retain)
        // instead of snapshotting individual fields (fixing the C# backend snapshot limitation).
        foreach (var id in usedIds)
        {
            if (excluded.Contains(id))
                continue;

            if (outerMembers.Contains(id) && enclosingThisType is not null)
            {
                usesThis = true;
                continue;
            }

            if (outerLocals.TryGetValue(id, out var local) && addedLocals.Add(id))
            {
                bool isMutated = mutatedIds.Contains(id);
                if (isMutated && !isScoped && local.IsVar)
                {
                    mutatesOuterVar = true;
                    program.DiagnosticsList.Add(new Diagnostic(
                        DiagnosticSeverity.Error,
                        $"[escape-analysis] Capturing closure '{ownerDisplay}' cannot mutate outer local variable '{id}'.",
                        RawMessage: $"Capturing closure '{ownerDisplay}' cannot mutate outer local variable '{id}'."));
                }

                target.Add(new IrCapturedVar(
                    SourceName: id,
                    FieldName: IrMangler.MangleFieldName(id),
                    Type: local.Type,
                    IsThisCapture: false,
                    IsCapability: false,
                    IsMutable: local.IsMutable || local.IsVar,
                    ByRef: isScoped && (local.IsVar || local.Type is IrStringCursorType)));
            }
            else if (FindMatchingCapability(outerCaps, id, symbols) is { } cap
                && addedCaps.Add(cap.CapabilityKey))
            {
                target.Add(new IrCapturedVar(
                    SourceName: cap.CapabilityKey,
                    FieldName: $"cap_{IrMangler.MangleSegment(cap.CapabilityKey)}",
                    Type: cap.InterfaceType,
                    IsThisCapture: false,
                    IsCapability: true,
                    IsMutable: cap.IsMutable,
                    ByRef: false));
            }
        }

        foreach (var capId in usedCaps)
        {
            if (FindMatchingCapability(outerCaps, capId, symbols) is { } cap
                && addedCaps.Add(cap.CapabilityKey))
            {
                target.Add(new IrCapturedVar(
                    SourceName: cap.CapabilityKey,
                    FieldName: $"cap_{IrMangler.MangleSegment(cap.CapabilityKey)}",
                    Type: cap.InterfaceType,
                    IsThisCapture: false,
                    IsCapability: true,
                    IsMutable: cap.IsMutable,
                    ByRef: false));
            }
        }

        if (usesThis && enclosingThisType is not null)
        {
            capturesThis = true;
            target.Insert(0, new IrCapturedVar(
                SourceName: "this",
                FieldName: "sh_this",
                Type: enclosingThisType,
                IsThisCapture: true,
                IsCapability: false,
                IsMutable: true,
                ByRef: false));
        }
    }

    private static IrCapParam? FindMatchingCapability(
        IReadOnlyList<IrCapParam> outerCaps,
        string id,
        ISymbolTable symbols)
    {
        for (int i = outerCaps.Count - 1; i >= 0; i--)
        {
            var c = outerCaps[i];
            if (c.Alias == id || c.CapabilityKey == id || c.InterfaceType.BaseCanonicalKey == id)
                return c;
            if (ModulePathHelper.ShortName(c.InterfaceType.BaseCanonicalKey) == id)
                return c;
        }
        // Check transitive base interfaces (e.g. `Console` satisfies `ConsoleOutput` / `ConsoleInput`)
        string idShort = ModulePathHelper.ShortName(id);
        for (int i = outerCaps.Count - 1; i >= 0; i--)
        {
            var c = outerCaps[i];
            var queue = new Queue<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            queue.Enqueue(c.InterfaceType.BaseCanonicalKey);
            while (queue.Count > 0)
            {
                string cur = queue.Dequeue();
                if (!visited.Add(cur) || !symbols.Interfaces.TryGetValue(cur, out var ifaceDecl))
                    continue;
                foreach (var baseRef in ifaceDecl.BaseInterfaces)
                {
                    string baseKey = symbols.ResolveTypeRefName(baseRef);
                    if (baseKey == id || ModulePathHelper.ShortName(baseKey) == idShort)
                        return c;
                    queue.Enqueue(baseKey);
                }
            }
        }
        return null;
    }

    private sealed class IdUsageScanner(
        ISymbolTable symbols,
        HashSet<string> usedIds,
        HashSet<string> usedCaps,
        HashSet<string> mutatedIds,
        Action onThis)
    {
        private void AddCapabilityReqs(IReadOnlyList<CapabilityRequirement> reqs)
        {
            foreach (var req in reqs)
                usedCaps.Add(symbols.ResolveTypeRefName(req.Type));
        }

        private void AddMemberCallCapabilities(string recvKey, string methodName, int argCount)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            queue.Enqueue(recvKey);
            while (queue.Count > 0)
            {
                string key = queue.Dequeue();
                if (!visited.Add(key))
                    continue;
                if (symbols.Interfaces.TryGetValue(key, out var ifaceDecl))
                {
                    foreach (var m in ifaceDecl.Members.OfType<MemberMethodDecl>())
                    {
                        if (m.Method.Name == methodName && m.Method.Parameters.Count == argCount)
                            AddCapabilityReqs(m.Method.WithCapabilities);
                    }
                    foreach (var baseRef in ifaceDecl.BaseInterfaces)
                        queue.Enqueue(symbols.ResolveTypeRefName(baseRef));
                }
                else if (symbols.Implementations.TryGetValue(key, out var implDecl))
                {
                    foreach (var m in implDecl.Members.OfType<MemberMethodDecl>())
                    {
                        if (m.Method.Name == methodName && m.Method.Parameters.Count == argCount)
                            AddCapabilityReqs(m.Method.WithCapabilities);
                    }
                }
            }
        }

        private void AddImplCtorCapabilities(ImplRefExpr implRef)
        {
            string implName = symbols.GetResolvedExprSymbol(implRef) ?? implRef.ImplName;
            string ifaceName = symbols.ResolveTypeRefName(implRef.InterfaceType);
            string implKey = symbols.Implementations.ContainsKey(implName) || implName.Contains(':')
                ? implName
                : SymbolTable.ImplKey(implName, ifaceName);
            if (!symbols.Implementations.TryGetValue(implKey, out var implDecl))
            {
                implDecl = symbols.Implementations.FirstOrDefault(kv =>
                    SymbolTable.TryParseImplKey(kv.Key, out var p)
                    && ModulePathHelper.ShortName(p.ImplName) == ModulePathHelper.ShortName(implName)
                    && ModulePathHelper.ShortName(p.IfaceName) == ModulePathHelper.ShortName(ifaceName)).Value;
            }
            if (implDecl is not null)
                AddCapabilityReqs(implDecl.UsesDependencies);
        }
        public void ScanMember(MemberDecl member, HashSet<string> excluded)
        {
            switch (member)
            {
                case MemberFieldDecl mf when mf.Field.Initializer is not null:
                    ScanExpr(mf.Field.Initializer, excluded);
                    break;
                case MemberVarDecl mv when mv.VarDecl.Initializer is not null:
                    ScanExpr(mv.VarDecl.Initializer, excluded);
                    break;
                case MemberAssignDecl ma:
                    ScanExpr(ma.Value, excluded);
                    break;
                case DelegateAllDecl da:
                    ScanExpr(da.Target, excluded);
                    break;
                case DelegateMemberDecl dm:
                    ScanExpr(dm.Target, excluded);
                    break;
                case MemberMethodDecl mm:
                {
                    var inner = new HashSet<string>(excluded, StringComparer.Ordinal);
                    foreach (var p in mm.Method.Parameters)
                    {
                        if (p.Name is not null)
                            inner.Add(p.Name);
                    }
                    switch (mm.Method.Body)
                    {
                        case BlockBody bb:
                            ScanBlock(bb.Block, inner);
                            break;
                        case ExpressionBody eb:
                            ScanExpr(eb.Expression, inner);
                            break;
                        case DelegatedBody db:
                            ScanExpr(db.Target, inner);
                            break;
                    }
                    break;
                }
            }
        }

        private void ScanBlock(BlockStmt block, HashSet<string> outerExcluded)
        {
            var inner = new HashSet<string>(outerExcluded, StringComparer.Ordinal);
            foreach (var stmt in block.Statements)
                ScanStmt(stmt, inner);
        }

        public void ScanStmt(Stmt stmt, HashSet<string> excluded)
        {
            switch (stmt)
            {
                case BlockStmt b:
                    ScanBlock(b, excluded);
                    break;
                case VarDeclStmt vd:
                    if (vd.Initializer is not null)
                        ScanExpr(vd.Initializer, excluded);
                    excluded.Add(vd.Name);
                    break;
                case AssignStmt a:
                    if (a.Target is IdentifierExpr id && !excluded.Contains(id.Name))
                    {
                        usedIds.Add(id.Name);
                        mutatedIds.Add(id.Name);
                    }
                    else
                    {
                        ScanExpr(a.Target, excluded);
                    }
                    ScanExpr(a.Value, excluded);
                    break;
                case ExprStmt e:
                    ScanExpr(e.Expression, excluded);
                    break;
                case ReturnStmt r when r.Value is not null:
                    ScanExpr(r.Value, excluded);
                    break;
                case UseStmt u:
                    ScanExpr(u.Target, excluded);
                    if (u.AnonymousImplMembers is not null)
                    {
                        foreach (var m in u.AnonymousImplMembers)
                            ScanMember(m, excluded);
                    }
                    break;
                case IfStmt i:
                    ScanExpr(i.Condition, excluded);
                    ScanStmt(i.ThenBranch, new HashSet<string>(excluded, StringComparer.Ordinal));
                    if (i.ElseBranch is not null)
                        ScanStmt(i.ElseBranch, new HashSet<string>(excluded, StringComparer.Ordinal));
                    break;
                case WhileStmt w:
                    ScanExpr(w.Condition, excluded);
                    ScanStmt(w.Body, new HashSet<string>(excluded, StringComparer.Ordinal));
                    break;
                case ForStmt f:
                    ScanExpr(f.Range, excluded);
                    ScanStmt(f.Body, new HashSet<string>(excluded, StringComparer.Ordinal) { f.VarName });
                    break;
                case ForInStmt fi:
                    ScanExpr(fi.Collection, excluded);
                    ScanStmt(fi.Body, new HashSet<string>(excluded, StringComparer.Ordinal) { fi.VarName });
                    break;
                case ForLoopStmt fl:
                {
                    var loopEx = new HashSet<string>(excluded, StringComparer.Ordinal);
                    if (fl.Init is not null) ScanStmt(fl.Init, loopEx);
                    if (fl.Condition is not null) ScanExpr(fl.Condition, loopEx);
                    if (fl.Step is not null) ScanStmt(fl.Step, loopEx);
                    ScanStmt(fl.Body, loopEx);
                    break;
                }
                case LocalFunctionStmt lf:
                {
                    excluded.Add(lf.Function.Name);
                    var fnEx = new HashSet<string>(excluded, StringComparer.Ordinal);
                    foreach (var p in lf.Function.Parameters)
                    {
                        if (p.Name is not null) fnEx.Add(p.Name);
                    }
                    if (lf.Function.Body is BlockBody bb) ScanBlock(bb.Block, fnEx);
                    else if (lf.Function.Body is ExpressionBody eb) ScanExpr(eb.Expression, fnEx);
                    break;
                }
                case TestStmt ts:
                    if (ts.Test.Name is LiteralTestName lit)
                        ScanExpr(lit.NameExpr, excluded);
                    ScanStmt(ts.Test.Body, new HashSet<string>(excluded, StringComparer.Ordinal));
                    break;
            }
        }

        private void ScanExpr(Expr expr, HashSet<string> excluded)
        {
            switch (expr)
            {
                case IdentifierExpr id:
                    if (!excluded.Contains(id.Name))
                    {
                        usedIds.Add(id.Name);
                        if (symbols.GetResolvedExprSymbol(id) is { } res && symbols.Interfaces.ContainsKey(res))
                            usedIds.Add(res);
                    }
                    break;
                case ThisExpr:
                    onThis();
                    break;
                case MemberAccessExpr ma:
                    ScanExpr(ma.Target, excluded);
                    break;
                case StaticAccessExpr sa:
                    if (sa.Target is not IdentifierExpr and not QualifiedRefExpr and not ImplRefExpr)
                        ScanExpr(sa.Target, excluded);
                    break;
                case IndexExpr idx:
                    ScanExpr(idx.Target, excluded);
                    ScanExpr(idx.Index, excluded);
                    break;
                case UnaryExpr un:
                    ScanExpr(un.Operand, excluded);
                    break;
                case PostfixUnaryExpr post:
                    if (post.Operator is "++" or "--" && post.Operand is IdentifierExpr postId && !excluded.Contains(postId.Name))
                    {
                        usedIds.Add(postId.Name);
                        mutatedIds.Add(postId.Name);
                    }
                    else
                    {
                        ScanExpr(post.Operand, excluded);
                    }
                    break;
                case BinaryExpr bin:
                    if (symbols.GetEqualityResolution(bin) is { } eqRes)
                        usedIds.Add(eqRes.CapabilityKey);
                    ScanExpr(bin.Left, excluded);
                    ScanExpr(bin.Right, excluded);
                    break;
                case IsExpr isExpr:
                    ScanExpr(isExpr.Target, excluded);
                    break;
                case AsExpr asExpr:
                    ScanExpr(asExpr.Target, excluded);
                    break;
                case ReturnExpr ret when ret.Value is not null:
                    ScanExpr(ret.Value, excluded);
                    break;
                case OrElseExpr oe:
                    ScanExpr(oe.Target, excluded);
                    ScanExpr(oe.Handler, new HashSet<string>(excluded, StringComparer.Ordinal) { "error" });
                    break;
                case BlockExpr be:
                {
                    var beEx = new HashSet<string>(excluded, StringComparer.Ordinal);
                    foreach (var s in be.Statements)
                        ScanStmt(s, beEx);
                    if (be.ResultExpr is not null)
                        ScanExpr(be.ResultExpr, beEx);
                    break;
                }
                case IfExpr ie:
                    ScanExpr(ie.Condition, excluded);
                    ScanExpr(ie.ThenBranch, excluded);
                    ScanExpr(ie.ElseBranch, excluded);
                    break;
                case CallExpr call:
                    if (symbols.GetResolvedCallTarget(call) is { } resolvedFn)
                        AddCapabilityReqs(resolvedFn.WithCapabilities);
                    else if (call.Callee is MemberAccessExpr ma
                        && symbols.GetExprType(ma.Target)?.AsNonNullable().ToSymbolName() is { } recvKey)
                        AddMemberCallCapabilities(recvKey, ma.MemberName, call.Arguments.Count);
                    if (call.Callee is ImplRefExpr implRef)
                        AddImplCtorCapabilities(implRef);
                    if (call.Callee is StaticAccessExpr staticSa)
                    {
                        string targetName = symbols.GetResolvedExprSymbol(staticSa.Target)
                            ?? (staticSa.Target as IdentifierExpr)?.Name
                            ?? "";
                        if (ModulePathHelper.ShortName(targetName) == "Cancellation"
                            && staticSa.MemberName is "create" or "withTimeout")
                        {
                            usedCaps.Add(symbols.FindBuiltinInterfaceKey("Cancellation") ?? "Cancellation");
                        }
                    }
                    ScanExpr(call.Callee, excluded);
                    foreach (var arg in call.Arguments)
                        ScanExpr(arg, excluded);
                    break;
                case InterpolatedStringExpr interp:
                    foreach (var part in interp.Parts.OfType<ExprPart>())
                        ScanExpr(part.Expression, excluded);
                    break;
                case ArrayLiteralExpr arr:
                    foreach (var el in arr.Elements)
                        ScanExpr(el, excluded);
                    break;
                case TypedObjectInitExpr init:
                    ScanExpr(init.TypeTarget, excluded);
                    foreach (var (_, val) in init.Fields)
                        ScanExpr(val, excluded);
                    break;
                case LambdaExpr lam:
                {
                    var lamEx = new HashSet<string>(excluded, StringComparer.Ordinal);
                    foreach (var p in lam.Parameters)
                        lamEx.Add(p);
                    foreach (var s in lam.Body)
                        ScanStmt(s, lamEx);
                    break;
                }
                case AnonImplExpr anon:
                    foreach (var m in anon.Members)
                        ScanMember(m, excluded);
                    break;
                case MatchExpr me:
                    foreach (var scr in me.Scrutinees)
                        ScanExpr(scr, excluded);
                    foreach (var arm in me.Arms)
                    {
                        if (arm.Guard is not null)
                            ScanExpr(arm.Guard, excluded);
                        ScanExpr(arm.Body, excluded);
                    }
                    break;
                case SelectExpr sel:
                    if (sel.Arms.Any(a => a is SelectCancelledArm or SelectRecvArm or SelectSendArm))
                        usedCaps.Add(symbols.FindBuiltinInterfaceKey("Cancellation") ?? "Cancellation");
                    foreach (var arm in sel.Arms)
                    {
                        var armEx = new HashSet<string>(excluded, StringComparer.Ordinal);
                        switch (arm)
                        {
                            case SelectRecvArm r:
                                ScanExpr(r.ChannelExpr, excluded);
                                if (r.BindingName is not null) armEx.Add(r.BindingName);
                                break;
                            case SelectSendArm s:
                                ScanExpr(s.ChannelExpr, excluded);
                                ScanExpr(s.ValueExpr, excluded);
                                break;
                            case SelectAfterArm a:
                                ScanExpr(a.DurationExpr, excluded);
                                break;
                        }
                        if (arm.BodyExpr is not null)
                            ScanExpr(arm.BodyExpr, armEx);
                        if (arm.BodyStmt is not null)
                            ScanStmt(arm.BodyStmt, armEx);
                    }
                    break;
            }
        }
    }
}
