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
        var scan = FreeIdScanner.ScanLambdaBody(lambda);

        foreach (var id in scan.UsedIds)
            ValidateCapturedIdentifier(id, outerScope, symbols, diagnostics);

        if (scan.UsesThis && outerScope.ThisType is { } thisType)
            ValidateCapturedValue("this", thisType, isVar: false, symbols, diagnostics);
    }

    private static void ValidateCapturedIdentifier(string id, SemanticScope outerScope, ISymbolTable symbols, IDiagnosticSink diagnostics)
    {
        if (outerScope.LookupDeclaredShardType(id) is { } outerType)
        {
            ValidateCapturedValue($"'{id}'", outerType, outerScope.IsVarBinding(id), symbols, diagnostics);
            return;
        }

        if (outerScope.Capabilities.FindProvider(id) is { } cap
            && !ThreadSafeHostInterfaces.Contains(ModulePathHelper.ShortName(id))
            && cap.IsMutable)
        {
            diagnostics.Error($"Cannot capture mutable capability '{id}' in 'Threads.spawn'.");
        }
    }

    private static void ValidateCapturedValue(string label, ShardType type, bool isVar, ISymbolTable symbols, IDiagnosticSink diagnostics)
    {
        if (isVar)
            diagnostics.Error($"Cannot capture mutable 'var' variable {label} in 'Threads.spawn'.");
        else if (type.IsMutableType)
            diagnostics.Error($"Cannot capture mutable {(label == "this" ? "'this'" : $"variable {label} of type '{type.DisplayName}'")} in 'Threads.spawn'.");
        else if (ContainsInnerImpl(type, symbols, new HashSet<string>(StringComparer.Ordinal)))
            diagnostics.Error($"Cannot capture {(label == "this" ? "'this'" : label)} of type '{type.DisplayName}' containing 'inner' state in 'Threads.spawn'.");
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
        return nonNull switch
        {
            ShardType.ErrorUnionType eu => ContainsInnerImpl(eu.ValueType, symbols, visited)
                || ContainsInnerImpl(ShardType.ErrorType(eu.ErrorTypeName), symbols, visited),
            ShardType.ErrorFamilyType err => CheckErrorDecl(err.Name, symbols, visited),
            ShardType.ImplType impl => CheckImplDecl(SymbolTable.ImplKey(impl.ImplName, impl.InterfaceName), impl.TypeArgs, symbols, visited),
            ShardType.NamedType named => ContainsInnerNamed(named, nonNull.DisplayName, symbols, visited),
            _ => false
        };
    }

    private static bool ContainsInnerNamed(ShardType.NamedType named, string displayName, ISymbolTable symbols, HashSet<string> visited)
    {
        string key = named.Name;
        string shortName = ModulePathHelper.ShortName(key);
        if (NumericTypes.IsNumeric(key) || key is "string" or "bool" or "char" or "void")
            return false;
        if (shortName is "Channel" or "Shared" or "Task" or "ThreadHandle")
            return named.TypeArgs is [var inner] && ContainsInnerImpl(inner, symbols, visited);
        if (ThreadSafeHostInterfaces.Contains(shortName))
            return false;
        if (shortName is "RawArray" or "List" or "Set" or "Map" or "Iterable" or "Collection" or "Indexed")
            return AnyArgContainsInner(named.TypeArgs, symbols, visited);
        if (symbols.Enums.ContainsKey(key) || !visited.Add(displayName))
            return false;

        if (symbols.DataTypes.TryGetValue(key, out var dataDecl))
            return CheckFieldRefs(dataDecl.TypeParams, named.TypeArgs, dataDecl.Fields.Select(f => f.Type), symbols, visited);
        if (symbols.Unions.TryGetValue(key, out var unionDecl))
            return CheckFieldRefs(unionDecl.TypeParams, named.TypeArgs, unionDecl.Variants.SelectMany(v => v.Fields).Select(f => f.Type), symbols, visited);
        if (symbols.Errors.ContainsKey(key))
            return CheckErrorDecl(key, symbols, visited);
        if (symbols.Implementations.ContainsKey(key))
            return CheckImplDecl(key, named.TypeArgs, symbols, visited);
        if (symbols.Interfaces.ContainsKey(key))
            return CheckInterfaceForInner(key, named.TypeArgs, symbols, visited);
        return false;
    }

    private static bool AnyArgContainsInner(IReadOnlyList<ShardType>? typeArgs, ISymbolTable symbols, HashSet<string> visited) =>
        typeArgs?.Any(a => ContainsInnerImpl(a, symbols, visited)) ?? false;

    private static bool CheckFieldRefs(
        IReadOnlyList<TypeParameter>? typeParams,
        IReadOnlyList<ShardType>? typeArgs,
        IEnumerable<TypeRef> fieldTypes,
        ISymbolTable symbols,
        HashSet<string> visited)
    {
        var map = BuildTypeMap(typeParams, typeArgs);
        return fieldTypes.Any(ft => ContainsInnerImpl(SubstituteRef(ft, map, symbols), symbols, visited));
    }

    private static bool CheckInterfaceForInner(string key, IReadOnlyList<ShardType>? typeArgs, ISymbolTable symbols, HashSet<string> visited)
    {
        if (AnyArgContainsInner(typeArgs, symbols, visited))
            return true;
        // Conservative check: reject user interfaces if any known concrete impl of that interface has `inner`.
        foreach (var (implKey, implDecl) in symbols.Implementations)
        {
            if (symbols.ResolveTypeRefName(implDecl.InterfaceType) == key && CheckImplDecl(implKey, null, symbols, visited))
                return true;
        }
        return false;
    }

    private static bool CheckErrorDecl(string errKey, ISymbolTable symbols, HashSet<string> visited)
    {
        if (!visited.Add("err:" + errKey) || !symbols.Errors.TryGetValue(errKey, out var errDecl))
            return false;
        return errDecl.Variants.Any(v => v.Fields.Any(f => ContainsInnerImpl(ShardType.FromTypeRef(f.Type, symbols), symbols, visited)));
    }

    private static bool CheckImplDecl(string implKey, IReadOnlyList<ShardType>? typeArgs, ISymbolTable symbols, HashSet<string> visited)
    {
        if (!visited.Add("impl:" + implKey) || !symbols.Implementations.TryGetValue(implKey, out var implDecl))
            return false;
        if (implDecl.UsesDependencies.Any(u => u.IsInner))
            return true;
        var map = BuildTypeMap(implDecl.TypeParams, typeArgs);
        return implDecl.Members.Any(m => ImplMemberContainsInner(m, map, symbols, visited));
    }

    private static bool ImplMemberContainsInner(MemberDecl member, Dictionary<string, ShardType>? map, ISymbolTable symbols, HashSet<string> visited) =>
        member switch
        {
            MemberFieldDecl mf => mf.Field.IsInner || ContainsInnerImpl(SubstituteRef(mf.Field.Type, map, symbols), symbols, visited),
            MemberVarDecl mv => mv.VarDecl.IsInner || (mv.VarDecl.ExplicitType is { } et && ContainsInnerImpl(SubstituteRef(et, map, symbols), symbols, visited)),
            _ => false
        };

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
}
