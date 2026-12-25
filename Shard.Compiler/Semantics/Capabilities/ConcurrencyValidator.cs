using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Capabilities;

/// <summary>
/// Semantic validation helpers for <c>std/concurrency</c>: detects <c>TaskScope.spawn</c> /
/// <c>Threads.spawn</c> immut boundaries, rejects unsafe captures across OS thread boundaries,
/// and rejects types transitively containing <c>inner</c> state in <c>Shared&lt;T&gt;</c>,
/// <c>Channel&lt;T&gt;</c>, and <c>Threads.spawn</c>.
/// </summary>
internal static class ConcurrencyValidator
{
    private static readonly HashSet<string> ThreadSafeHostInterfaces = new(StringComparer.Ordinal)
    {
        "Console", "ConsoleInput", "ConsoleOutput", "Clock",
        "Async", "Threads", "Cancellation", "CancellationSource",
        "Shared", "Task", "ThreadHandle", "TaskScope",
        "Eq", "Hash", "Ord", "Display", "Encode", "Decode", "Compiler"
    };

    public static bool IsConcurrencyBuiltin(string canonicalKey, string shortName)
    {
        var (ns, sn) = ModulePathHelper.SplitCanonicalName(canonicalKey);
        if (sn != shortName)
            return false;
        return ns is "std/concurrency" or "";
    }

    public static ImmutBoundaryKind DetectSpawnBoundary(CallExpr call, ShardType? memberTargetType)
    {
        if (call.Callee is not MemberAccessExpr { MemberName: "spawn" } || memberTargetType is null)
            return ImmutBoundaryKind.None;

        string? sym = memberTargetType.AsNonNullable().ToSymbolName();
        if (sym is null)
            return ImmutBoundaryKind.None;

        if (IsConcurrencyBuiltin(sym, "TaskScope"))
            return ImmutBoundaryKind.Spawn;
        if (IsConcurrencyBuiltin(sym, "Threads"))
            return ImmutBoundaryKind.ThreadSpawn;
        return ImmutBoundaryKind.None;
    }

    public static void ValidateThreadSpawnLambda(
        LambdaExpr lambda,
        SemanticScope outerScope,
        ISymbolTable symbols,
        IDiagnosticSink diagnostics)
    {
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        bool usesThis = false;
        var excluded = new HashSet<string>(lambda.Parameters, StringComparer.Ordinal);
        foreach (var stmt in lambda.Body)
            ScanStmtForFreeIds(stmt, excluded, usedIds, ref usesThis);

        foreach (var id in usedIds)
        {
            if (outerScope.LookupDeclaredShardType(id) is { } outerType)
            {
                if (outerScope.IsVarBinding(id))
                {
                    diagnostics.Error($"Cannot capture mutable 'var' variable '{id}' in 'Threads.spawn'.");
                }
                else if (outerType.IsMutableType)
                {
                    diagnostics.Error($"Cannot capture mutable variable '{id}' of type '{outerType.DisplayName}' in 'Threads.spawn'.");
                }
                else if (ContainsInnerImpl(outerType, symbols, new HashSet<string>(StringComparer.Ordinal)))
                {
                    diagnostics.Error($"Cannot capture '{id}' of type '{outerType.DisplayName}' containing 'inner' state in 'Threads.spawn'.");
                }
                continue;
            }

            if (outerScope.Capabilities.FindProvider(id) is { } cap)
            {
                string capShort = ModulePathHelper.ShortName(id);
                if (ThreadSafeHostInterfaces.Contains(capShort))
                    continue;
                if (cap.IsMutable)
                    diagnostics.Error($"Cannot capture mutable capability '{id}' in 'Threads.spawn'.");
            }
        }

        if (usesThis && outerScope.ThisType is { } thisType)
        {
            if (thisType.IsMutableType)
                diagnostics.Error("Cannot capture mutable 'this' in 'Threads.spawn'.");
            else if (ContainsInnerImpl(thisType, symbols, new HashSet<string>(StringComparer.Ordinal)))
                diagnostics.Error($"Cannot capture 'this' of type '{thisType.DisplayName}' containing 'inner' state in 'Threads.spawn'.");
        }
    }

    public static void ValidateSharedOf(
        ShardType argType,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        ISymbolTable symbols,
        IDiagnosticSink diagnostics)
    {
        if (explicitTypeArgs is [var expArg] && expArg.IsMutableType)
            diagnostics.Error($"'Shared<T>' requires a read-only type argument, got '{expArg.DisplayName}'.");

        if (ContainsInnerImpl(argType, symbols, new HashSet<string>(StringComparer.Ordinal)))
            diagnostics.Error($"Cannot wrap type '{argType.DisplayName}' containing 'inner' state in 'Shared<T>'.");
    }

    public static void ValidateChannelElementType(
        ShardType elemType,
        ISymbolTable symbols,
        IDiagnosticSink diagnostics)
    {
        if (ContainsInnerImpl(elemType, symbols, new HashSet<string>(StringComparer.Ordinal)))
            diagnostics.Error($"Cannot create 'Channel<{elemType.DisplayName}>' for type containing 'inner' state.");
    }

    public static bool ContainsInnerImpl(ShardType type, ISymbolTable symbols, HashSet<string> visited)
    {
        var nonNull = type.AsNonNullable();
        switch (nonNull)
        {
            case ShardType.VoidType or ShardType.NullType or ShardType.NeverType or ShardType.UnknownType:
                return false;

            case ShardType.ErrorUnionType eu:
                return ContainsInnerImpl(eu.ValueType, symbols, visited)
                    || ContainsInnerImpl(ShardType.ErrorType(eu.ErrorTypeName), symbols, visited);

            case ShardType.ErrorFamilyType err:
                return CheckErrorDecl(err.Name, symbols, visited);

            case ShardType.ImplType impl:
                return CheckImplDecl(SymbolTable.ImplKey(impl.ImplName, impl.InterfaceName), impl.TypeArgs, symbols, visited);

            case ShardType.NamedType named:
            {
                string key = named.Name;
                string shortName = ModulePathHelper.ShortName(key);
                if (NumericTypes.IsNumeric(key) || key is "string" or "bool" or "char" or "void")
                    return false;
                if (shortName == "Channel" || shortName == "Shared" || shortName == "Task" || shortName == "ThreadHandle")
                    return named.TypeArgs is [var inner] && ContainsInnerImpl(inner, symbols, visited);
                if (ThreadSafeHostInterfaces.Contains(shortName))
                    return false;
                if (shortName is "RawArray" or "List" or "Set" or "Map" or "Iterable" or "Collection" or "Indexed")
                    return named.TypeArgs?.Any(a => ContainsInnerImpl(a, symbols, visited)) ?? false;
                if (symbols.Enums.ContainsKey(key))
                    return false;
                if (!visited.Add(nonNull.DisplayName))
                    return false;
                if (symbols.DataTypes.TryGetValue(key, out var dataDecl))
                {
                    var map = BuildTypeMap(dataDecl.TypeParams, named.TypeArgs);
                    return dataDecl.Fields.Any(f => ContainsInnerImpl(SubstituteRef(f.Type, map, symbols), symbols, visited));
                }
                if (symbols.Unions.TryGetValue(key, out var unionDecl))
                {
                    var map = BuildTypeMap(unionDecl.TypeParams, named.TypeArgs);
                    return unionDecl.Variants.Any(v => v.Fields.Any(f => ContainsInnerImpl(SubstituteRef(f.Type, map, symbols), symbols, visited)));
                }
                if (symbols.Errors.ContainsKey(key))
                    return CheckErrorDecl(key, symbols, visited);
                if (symbols.Implementations.ContainsKey(key))
                    return CheckImplDecl(key, named.TypeArgs, symbols, visited);
                if (symbols.Interfaces.ContainsKey(key))
                {
                    if (named.TypeArgs?.Any(a => ContainsInnerImpl(a, symbols, visited)) == true)
                        return true;
                    // Conservative check: reject user interfaces if any known concrete impl of that interface has `inner`.
                    foreach (var (implKey, implDecl) in symbols.Implementations)
                    {
                        string ifaceName = symbols.ResolveTypeRefName(implDecl.InterfaceType);
                        if (ifaceName == key && CheckImplDecl(implKey, null, symbols, visited))
                            return true;
                    }
                }
                return false;
            }

            default:
                return false;
        }
    }

    private static bool CheckErrorDecl(string errKey, ISymbolTable symbols, HashSet<string> visited)
    {
        if (!visited.Add("err:" + errKey) || !symbols.Errors.TryGetValue(errKey, out var errDecl))
            return false;
        return errDecl.Variants.Any(v => v.Fields.Any(f => ContainsInnerImpl(ShardType.FromTypeRef(f.Type, symbols), symbols, visited)));
    }

    private static bool CheckImplDecl(string implKey, IReadOnlyList<ShardType>? typeArgs, ISymbolTable symbols, HashSet<string> visited)
    {
        if (!visited.Add("impl:" + implKey))
            return false;
        if (!symbols.Implementations.TryGetValue(implKey, out var implDecl))
            return false;
        if (implDecl.UsesDependencies.Any(u => u.IsInner))
            return true;
        var map = BuildTypeMap(implDecl.TypeParams, typeArgs);
        foreach (var member in implDecl.Members)
        {
            if (member is MemberFieldDecl mf)
            {
                if (mf.Field.IsInner) return true;
                if (ContainsInnerImpl(SubstituteRef(mf.Field.Type, map, symbols), symbols, visited)) return true;
            }
            else if (member is MemberVarDecl mv)
            {
                if (mv.VarDecl.IsInner) return true;
                if (mv.VarDecl.ExplicitType is { } et && ContainsInnerImpl(SubstituteRef(et, map, symbols), symbols, visited)) return true;
            }
        }
        return false;
    }

    private static Dictionary<string, ShardType>? BuildTypeMap(IReadOnlyList<TypeParameter>? tps, IReadOnlyList<ShardType>? args)
    {
        if (tps is not { Count: > 0 } || args is not { Count: > 0 })
            return null;
        return GenericTypeSubstitution.BuildTypeMap(tps, args);
    }

    private static ShardType SubstituteRef(TypeRef typeRef, Dictionary<string, ShardType>? map, ISymbolTable symbols)
    {
        var t = ShardType.FromTypeRef(typeRef, symbols);
        return map is { Count: > 0 } ? GenericTypeSubstitution.Substitute(t, map) : t;
    }

    private static void ScanStmtForFreeIds(Stmt stmt, HashSet<string> excluded, HashSet<string> usedIds, ref bool usesThis)
    {
        switch (stmt)
        {
            case BlockStmt b:
            {
                var inner = new HashSet<string>(excluded, StringComparer.Ordinal);
                foreach (var s in b.Statements) ScanStmtForFreeIds(s, inner, usedIds, ref usesThis);
                break;
            }
            case VarDeclStmt vd:
                if (vd.Initializer is not null) ScanExprForFreeIds(vd.Initializer, excluded, usedIds, ref usesThis);
                excluded.Add(vd.Name);
                break;
            case AssignStmt a:
                ScanExprForFreeIds(a.Target, excluded, usedIds, ref usesThis);
                ScanExprForFreeIds(a.Value, excluded, usedIds, ref usesThis);
                break;
            case ExprStmt e:
                ScanExprForFreeIds(e.Expression, excluded, usedIds, ref usesThis);
                break;
            case ReturnStmt r when r.Value is not null:
                ScanExprForFreeIds(r.Value, excluded, usedIds, ref usesThis);
                break;
            case UseStmt u:
                ScanExprForFreeIds(u.Target, excluded, usedIds, ref usesThis);
                if (u.AnonymousImplMembers is not null)
                {
                    foreach (var m in u.AnonymousImplMembers) ScanMemberForFreeIds(m, excluded, usedIds, ref usesThis);
                }
                break;
            case IfStmt i:
                ScanExprForFreeIds(i.Condition, excluded, usedIds, ref usesThis);
                ScanStmtForFreeIds(i.ThenBranch, new HashSet<string>(excluded, StringComparer.Ordinal), usedIds, ref usesThis);
                if (i.ElseBranch is not null)
                    ScanStmtForFreeIds(i.ElseBranch, new HashSet<string>(excluded, StringComparer.Ordinal), usedIds, ref usesThis);
                break;
            case WhileStmt w:
                ScanExprForFreeIds(w.Condition, excluded, usedIds, ref usesThis);
                ScanStmtForFreeIds(w.Body, new HashSet<string>(excluded, StringComparer.Ordinal), usedIds, ref usesThis);
                break;
            case ForStmt f:
                ScanExprForFreeIds(f.Range, excluded, usedIds, ref usesThis);
                ScanStmtForFreeIds(f.Body, new HashSet<string>(excluded, StringComparer.Ordinal) { f.VarName }, usedIds, ref usesThis);
                break;
            case ForInStmt fi:
                ScanExprForFreeIds(fi.Collection, excluded, usedIds, ref usesThis);
                ScanStmtForFreeIds(fi.Body, new HashSet<string>(excluded, StringComparer.Ordinal) { fi.VarName }, usedIds, ref usesThis);
                break;
            case ForLoopStmt fl:
            {
                var loopEx = new HashSet<string>(excluded, StringComparer.Ordinal);
                if (fl.Init is not null) ScanStmtForFreeIds(fl.Init, loopEx, usedIds, ref usesThis);
                if (fl.Condition is not null) ScanExprForFreeIds(fl.Condition, loopEx, usedIds, ref usesThis);
                if (fl.Step is not null) ScanStmtForFreeIds(fl.Step, loopEx, usedIds, ref usesThis);
                ScanStmtForFreeIds(fl.Body, loopEx, usedIds, ref usesThis);
                break;
            }
            case LocalFunctionStmt lf:
            {
                excluded.Add(lf.Function.Name);
                var fnEx = new HashSet<string>(excluded, StringComparer.Ordinal);
                foreach (var p in lf.Function.Parameters)
                    if (p.Name is not null) fnEx.Add(p.Name);
                if (lf.Function.Body is BlockBody bb) ScanStmtForFreeIds(bb.Block, fnEx, usedIds, ref usesThis);
                else if (lf.Function.Body is ExpressionBody eb) ScanExprForFreeIds(eb.Expression, fnEx, usedIds, ref usesThis);
                break;
            }
        }
    }

    private static void ScanMemberForFreeIds(MemberDecl member, HashSet<string> excluded, HashSet<string> usedIds, ref bool usesThis)
    {
        switch (member)
        {
            case MemberFieldDecl mf when mf.Field.Initializer is not null:
                ScanExprForFreeIds(mf.Field.Initializer, excluded, usedIds, ref usesThis);
                break;
            case MemberVarDecl mv when mv.VarDecl.Initializer is not null:
                ScanExprForFreeIds(mv.VarDecl.Initializer, excluded, usedIds, ref usesThis);
                break;
            case MemberAssignDecl ma:
                ScanExprForFreeIds(ma.Value, excluded, usedIds, ref usesThis);
                break;
            case MemberMethodDecl mm:
            {
                var inner = new HashSet<string>(excluded, StringComparer.Ordinal);
                foreach (var p in mm.Method.Parameters)
                    if (p.Name is not null) inner.Add(p.Name);
                if (mm.Method.Body is BlockBody bb) ScanStmtForFreeIds(bb.Block, inner, usedIds, ref usesThis);
                else if (mm.Method.Body is ExpressionBody eb) ScanExprForFreeIds(eb.Expression, inner, usedIds, ref usesThis);
                break;
            }
        }
    }

    private static void ScanExprForFreeIds(Expr expr, HashSet<string> excluded, HashSet<string> usedIds, ref bool usesThis)
    {
        switch (expr)
        {
            case IdentifierExpr id when !excluded.Contains(id.Name):
                usedIds.Add(id.Name);
                break;
            case ThisExpr:
                usesThis = true;
                break;
            case MemberAccessExpr ma:
                ScanExprForFreeIds(ma.Target, excluded, usedIds, ref usesThis);
                break;
            case StaticAccessExpr sa:
                ScanExprForFreeIds(sa.Target, excluded, usedIds, ref usesThis);
                break;
            case IndexExpr idx:
                ScanExprForFreeIds(idx.Target, excluded, usedIds, ref usesThis);
                ScanExprForFreeIds(idx.Index, excluded, usedIds, ref usesThis);
                break;
            case CallExpr call:
                ScanExprForFreeIds(call.Callee, excluded, usedIds, ref usesThis);
                foreach (var a in call.Arguments) ScanExprForFreeIds(a, excluded, usedIds, ref usesThis);
                break;
            case UnaryExpr un:
                ScanExprForFreeIds(un.Operand, excluded, usedIds, ref usesThis);
                break;
            case PostfixUnaryExpr post:
                ScanExprForFreeIds(post.Operand, excluded, usedIds, ref usesThis);
                break;
            case BinaryExpr bin:
                ScanExprForFreeIds(bin.Left, excluded, usedIds, ref usesThis);
                ScanExprForFreeIds(bin.Right, excluded, usedIds, ref usesThis);
                break;
            case IsExpr isE:
                ScanExprForFreeIds(isE.Target, excluded, usedIds, ref usesThis);
                break;
            case AsExpr asE:
                ScanExprForFreeIds(asE.Target, excluded, usedIds, ref usesThis);
                break;
            case ReturnExpr ret when ret.Value is not null:
                ScanExprForFreeIds(ret.Value, excluded, usedIds, ref usesThis);
                break;
            case OrElseExpr oe:
                ScanExprForFreeIds(oe.Target, excluded, usedIds, ref usesThis);
                ScanExprForFreeIds(oe.Handler, excluded, usedIds, ref usesThis);
                break;
            case ArrayLiteralExpr arr:
                foreach (var el in arr.Elements) ScanExprForFreeIds(el, excluded, usedIds, ref usesThis);
                break;
            case TypedObjectInitExpr init:
                foreach (var (_, v) in init.Fields) ScanExprForFreeIds(v, excluded, usedIds, ref usesThis);
                break;
            case InterpolatedStringExpr interp:
                foreach (var p in interp.Parts.OfType<ExprPart>()) ScanExprForFreeIds(p.Expression, excluded, usedIds, ref usesThis);
                break;
            case BlockExpr be:
            {
                var inner = new HashSet<string>(excluded, StringComparer.Ordinal);
                foreach (var s in be.Statements) ScanStmtForFreeIds(s, inner, usedIds, ref usesThis);
                if (be.ResultExpr is not null) ScanExprForFreeIds(be.ResultExpr, inner, usedIds, ref usesThis);
                break;
            }
            case IfExpr ie:
                ScanExprForFreeIds(ie.Condition, excluded, usedIds, ref usesThis);
                ScanExprForFreeIds(ie.ThenBranch, excluded, usedIds, ref usesThis);
                ScanExprForFreeIds(ie.ElseBranch, excluded, usedIds, ref usesThis);
                break;
            case LambdaExpr lam:
            {
                var inner = new HashSet<string>(excluded, StringComparer.Ordinal);
                foreach (var p in lam.Parameters) inner.Add(p);
                foreach (var s in lam.Body) ScanStmtForFreeIds(s, inner, usedIds, ref usesThis);
                break;
            }
            case AnonImplExpr anon:
                foreach (var m in anon.Members) ScanMemberForFreeIds(m, excluded, usedIds, ref usesThis);
                break;
            case MatchExpr me:
                foreach (var scr in me.Scrutinees) ScanExprForFreeIds(scr, excluded, usedIds, ref usesThis);
                foreach (var arm in me.Arms)
                {
                    if (arm.Guard is not null) ScanExprForFreeIds(arm.Guard, excluded, usedIds, ref usesThis);
                    ScanExprForFreeIds(arm.Body, excluded, usedIds, ref usesThis);
                }
                break;
            case SelectExpr sel:
                foreach (var arm in sel.Arms)
                {
                    var inner = new HashSet<string>(excluded, StringComparer.Ordinal);
                    switch (arm)
                    {
                        case SelectRecvArm r:
                            ScanExprForFreeIds(r.ChannelExpr, excluded, usedIds, ref usesThis);
                            if (r.BindingName is not null) inner.Add(r.BindingName);
                            break;
                        case SelectSendArm s:
                            ScanExprForFreeIds(s.ChannelExpr, excluded, usedIds, ref usesThis);
                            ScanExprForFreeIds(s.ValueExpr, excluded, usedIds, ref usesThis);
                            break;
                        case SelectAfterArm a:
                            ScanExprForFreeIds(a.DurationExpr, excluded, usedIds, ref usesThis);
                            break;
                    }
                    if (arm.BodyExpr is not null) ScanExprForFreeIds(arm.BodyExpr, inner, usedIds, ref usesThis);
                    if (arm.BodyStmt is not null) ScanStmtForFreeIds(arm.BodyStmt, inner, usedIds, ref usesThis);
                }
                break;
        }
    }
}
