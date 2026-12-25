using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir.EscapeAnalysis;

/// <summary>
/// Walks all reachable IR bodies and marks lambdas and anonymous implementations whose
/// references escape their defining lexical scope (heap capturing vs stack scoped).
/// </summary>
internal static class EscapeMarker
{
    private static readonly HashSet<string> CollectionMutators = new(StringComparer.Ordinal)
    {
        "add", "set", "put", "insertBefore", "push", "enqueue"
    };

    public static void MarkEscapingExpressions(IrProgram program, ISymbolTable symbols)
    {
        foreach (var lib in program.Libraries)
            MarkFieldsEscaping(lib.StaticFields, program, symbols);

        foreach (var data in program.DataTypes)
            MarkFieldsEscaping(data.Fields, program, symbols);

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

        foreach (var fn in program.Functions)
        {
            if (fn.IsIntrinsic || fn.Decl.Body is null)
                continue;
            bool skipReturnEscape = fn.IsLibraryMethod && IsExpectFactoryMethod(fn.Decl.Name, fn.OwnerLibraryKey);
            WalkBodyForEscapes(fn.Decl.Body, program, symbols, skipReturnEscape);
        }

        foreach (var test in program.Tests)
            WalkStmtForEscapes(test.Body, new(), program, symbols, skipReturnEscape: false);
    }

    private static void MarkFieldsEscaping(IEnumerable<IrField> fields, IrProgram program, ISymbolTable symbols)
    {
        foreach (var f in fields)
        {
            if (f.Initializer is not null)
                MarkSubExprEscaping(f.Initializer, new(), program, symbols, escaping: true);
        }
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
                WalkVarDeclForEscapes(vd, origins, program, symbols);
                break;
            case AssignStmt a:
                WalkAssignForEscapes(a, origins, program, symbols);
                break;
            case ExprStmt e:
                MarkSubExprEscaping(e.Expression, origins, program, symbols, escaping: false);
                break;
            case ReturnStmt r when r.Value is not null:
                MarkSubExprEscaping(r.Value, origins, program, symbols, escaping: !skipReturnEscape);
                break;
            case UseStmt u:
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
                WalkForLoopForEscapes(fl, origins, program, symbols, skipReturnEscape);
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

    private static void WalkVarDeclForEscapes(
        VarDeclStmt vd,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols)
    {
        if (vd.Initializer is null)
            return;
        bool explicitNonScopedFn = vd.ExplicitType is { IsFunctionType: true };
        MarkSubExprEscaping(vd.Initializer, origins, program, symbols, escaping: explicitNonScopedFn);
        var rhsOrigins = CollectExprOrigins(vd.Initializer, origins);
        if (rhsOrigins.Count > 0)
            origins[vd.Name] = rhsOrigins;
    }

    private static void WalkAssignForEscapes(
        AssignStmt a,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols)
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
    }

    private static void WalkForLoopForEscapes(
        ForLoopStmt fl,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols,
        bool skipReturnEscape)
    {
        if (fl.Init is not null)
            WalkStmtForEscapes(fl.Init, origins, program, symbols, skipReturnEscape);
        if (fl.Condition is not null)
            MarkSubExprEscaping(fl.Condition, origins, program, symbols, escaping: false);
        if (fl.Step is not null)
            WalkStmtForEscapes(fl.Step, origins, program, symbols, skipReturnEscape);
        WalkStmtForEscapes(fl.Body, origins, program, symbols, skipReturnEscape);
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
                MarkAllEscaping(arr.Elements, origins, program, symbols);
                break;
            case TypedObjectInitExpr init:
                foreach (var (_, val) in init.Fields)
                    MarkSubExprEscaping(val, origins, program, symbols, escaping: true);
                break;
            case ReturnExpr ret when ret.Value is not null:
                MarkSubExprEscaping(ret.Value, origins, program, symbols, escaping: true);
                break;
            case BlockExpr be:
                MarkBlockExprEscaping(be, origins, program, symbols, escaping);
                break;
            case IfExpr ie:
                MarkSubExprEscaping(ie.Condition, origins, program, symbols, escaping: false);
                MarkSubExprEscaping(ie.ThenBranch, origins, program, symbols, escaping);
                MarkSubExprEscaping(ie.ElseBranch, origins, program, symbols, escaping);
                break;
            case CallExpr call:
                MarkCallEscaping(call, origins, program, symbols);
                break;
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
                MarkElvisEscaping(elvis, origins, program, symbols, escaping);
                break;
            case BinaryExpr bin:
                MarkSubExprEscaping(bin.Left, origins, program, symbols, escaping: false);
                MarkSubExprEscaping(bin.Right, origins, program, symbols, escaping: false);
                break;
            case IsExpr isExpr:
                MarkSubExprEscaping(isExpr.Target, origins, program, symbols, escaping: false);
                break;
            case MatchExpr matchExpr:
                MarkMatchEscaping(matchExpr, origins, program, symbols, escaping);
                break;
            case SelectExpr selectExpr:
                MarkSelectEscaping(selectExpr, origins, program, symbols, escaping);
                break;
            case ContextualVariantExpr cv when cv.PositionalArgs is not null:
                MarkAllEscaping(cv.PositionalArgs, origins, program, symbols);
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

    private static void MarkAllEscaping(
        IEnumerable<Expr> exprs,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols)
    {
        foreach (var expr in exprs)
            MarkSubExprEscaping(expr, origins, program, symbols, escaping: true);
    }

    private static void MarkBlockExprEscaping(
        BlockExpr be,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols,
        bool escaping)
    {
        var blockOrigins = new Dictionary<string, List<Expr>>(origins, StringComparer.Ordinal);
        foreach (var s in be.Statements)
            WalkStmtForEscapes(s, blockOrigins, program, symbols, skipReturnEscape: false);
        if (be.ResultExpr is not null)
            MarkSubExprEscaping(be.ResultExpr, blockOrigins, program, symbols, escaping);
    }

    private static void MarkElvisEscaping(
        BinaryExpr elvis,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols,
        bool escaping)
    {
        bool elvisFallbackEscapes = escaping
            || symbols.GetExprType(elvis.Left) is ShardType.FunctionType
            || symbols.GetExprType(elvis) is ShardType.FunctionType;
        MarkSubExprEscaping(elvis.Left, origins, program, symbols, escaping);
        MarkSubExprEscaping(elvis.Right, origins, program, symbols, elvisFallbackEscapes);
    }

    private static void MarkMatchEscaping(
        MatchExpr matchExpr,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols,
        bool escaping)
    {
        foreach (var scr in matchExpr.Scrutinees)
            MarkSubExprEscaping(scr, origins, program, symbols, escaping: false);
        foreach (var arm in matchExpr.Arms)
        {
            if (arm.Guard is not null)
                MarkSubExprEscaping(arm.Guard, origins, program, symbols, escaping: false);
            MarkSubExprEscaping(arm.Body, origins, program, symbols, escaping);
        }
    }

    private static void MarkSelectEscaping(
        SelectExpr selectExpr,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols,
        bool escaping)
    {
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
    }

    private static void MarkCallEscaping(
        CallExpr call,
        Dictionary<string, List<Expr>> origins,
        IrProgram program,
        ISymbolTable symbols)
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
            bool paramIsCapturingSlot = IsCapturingParamSlot(resolvedCallee, i, symbols);
            MarkSubExprEscaping(call.Arguments[i], origins, program, symbols, escaping: argsEscape || paramIsCapturingSlot);
        }
    }

    private static bool IsCapturingParamSlot(FunctionDecl? resolvedCallee, int index, ISymbolTable symbols)
    {
        if (resolvedCallee is null || index >= resolvedCallee.Parameters.Count)
            return false;
        var paramType = resolvedCallee.Parameters[index].Type;
        if (paramType is { IsFunctionType: true, IsNullable: true })
            return true;
        return paramType is { Namespace: null, IsFunctionType: false, TypeArgs.Count: 0 }
            && (!symbols.IsKnownType(paramType.Name)
                || (resolvedCallee.TypeParams is { Count: > 0 } tps && tps.Any(tp => tp.Name == paramType.Name)));
    }

    private static List<Expr> CollectExprOrigins(Expr expr, Dictionary<string, List<Expr>> origins) => expr switch
    {
        LambdaExpr or AnonImplExpr => [expr],
        IdentifierExpr id when origins.TryGetValue(id.Name, out var list) => list,
        AsExpr a => CollectExprOrigins(a.Target, origins),
        BinaryExpr { Operator: "?:" } elvis => MergeOrigins(elvis.Left, elvis.Right, origins),
        OrElseExpr oe => MergeOrigins(oe.Target, oe.Handler, origins),
        IfExpr ie => MergeOrigins(ie.ThenBranch, ie.ElseBranch, origins),
        BlockExpr be when be.ResultExpr is not null => CollectExprOrigins(be.ResultExpr, origins),
        _ => []
    };

    private static List<Expr> MergeOrigins(Expr first, Expr second, Dictionary<string, List<Expr>> origins)
    {
        var res = CollectExprOrigins(first, origins);
        res.AddRange(CollectExprOrigins(second, origins));
        return res;
    }
}
