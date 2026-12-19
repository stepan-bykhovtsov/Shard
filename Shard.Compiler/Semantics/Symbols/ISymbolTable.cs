using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Symbols;

public enum OrElseResolutionKind
{
    PropagateError,
    WrapVariant,
    EarlyReturn,
    Fallback,
    ToNull,
    Panic
}

public sealed record OrElseResolution(
    OrElseResolutionKind Kind,
    ShardType ValueType,
    string SourceErrorTypeName,
    string? TargetErrorTypeName = null,
    string? VariantName = null);

public sealed record RegisteredTest(CompilationUnit Unit, TestDecl Decl);
public sealed record FunctionMangleInfo(int OverloadIndex, string? DisambiguatingOwner = null);

/// <summary>
/// Global symbol registry and type-hierarchy query contract across all compilation units.
/// </summary>
public interface ISymbolTable
{
    private static readonly IReadOnlyDictionary<string, ErrorDecl> EmptyErrors = new Dictionary<string, ErrorDecl>();
    private static readonly IReadOnlyDictionary<Expr, ShardType> EmptyExprTypes = new Dictionary<Expr, ShardType>();
    private static readonly IReadOnlyDictionary<OrElseExpr, OrElseResolution> EmptyOrElseResolutions = new Dictionary<OrElseExpr, OrElseResolution>();
    private static readonly IReadOnlyDictionary<IdentifierExpr, ShardType> EmptyNarrowedIdentifiers = new Dictionary<IdentifierExpr, ShardType>();
    private static readonly IReadOnlyDictionary<StaticAccessExpr, IReadOnlyList<ShardType>> EmptyStaticCallTypeArgs = new Dictionary<StaticAccessExpr, IReadOnlyList<ShardType>>();
    private static readonly IReadOnlyDictionary<CallExpr, IReadOnlyList<ShardType>> EmptyCallTypeArgs = new Dictionary<CallExpr, IReadOnlyList<ShardType>>();
    private static readonly IReadOnlyDictionary<BinaryExpr, EqualityResolution> EmptyEqualityResolutions = new Dictionary<BinaryExpr, EqualityResolution>();
    private static readonly IReadOnlySet<string> EmptyUsedAmbientKeys = new HashSet<string>();
    private static readonly IReadOnlyList<RegisteredTest> EmptyTests = [];
    private static readonly IReadOnlyDictionary<LocalFunctionStmt, string> EmptyLocalFunctionNames = new Dictionary<LocalFunctionStmt, string>();
    private static readonly IReadOnlyDictionary<Expr, string> EmptyResolvedUsedLibraryKeys = new Dictionary<Expr, string>();
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<FunctionDecl>> EmptyFunctionOverloads = new Dictionary<string, IReadOnlyList<FunctionDecl>>();
    private static readonly IReadOnlyDictionary<CallExpr, FunctionDecl> EmptyResolvedCallTargets = new Dictionary<CallExpr, FunctionDecl>();

    IReadOnlyDictionary<string, InterfaceDecl> Interfaces { get; }
    IReadOnlyDictionary<string, LibraryDecl> Libraries { get; }
    IReadOnlyDictionary<string, DataDecl> DataTypes { get; }
    IReadOnlyDictionary<string, FunctionDecl> Functions { get; }
    IReadOnlyDictionary<string, IReadOnlyList<FunctionDecl>> FunctionOverloads => EmptyFunctionOverloads;
    IReadOnlyDictionary<string, ImplementationDecl> Implementations { get; }
    IReadOnlyDictionary<string, ErrorDecl> Errors => EmptyErrors;
    IReadOnlyDictionary<Expr, ShardType> ExprTypes => EmptyExprTypes;
    IReadOnlyDictionary<OrElseExpr, OrElseResolution> OrElseResolutions => EmptyOrElseResolutions;
    IReadOnlyDictionary<IdentifierExpr, ShardType> NarrowedIdentifiers => EmptyNarrowedIdentifiers;
    IReadOnlyDictionary<StaticAccessExpr, IReadOnlyList<ShardType>> StaticCallTypeArgs => EmptyStaticCallTypeArgs;
    IReadOnlyDictionary<CallExpr, IReadOnlyList<ShardType>> CallTypeArgs => EmptyCallTypeArgs;
    IReadOnlyDictionary<BinaryExpr, EqualityResolution> EqualityResolutions => EmptyEqualityResolutions;
    IReadOnlySet<string> UsedAmbientKeys => EmptyUsedAmbientKeys;
    IReadOnlyList<RegisteredTest> Tests => EmptyTests;
    IReadOnlyDictionary<LocalFunctionStmt, string> LocalFunctionNames => EmptyLocalFunctionNames;
    IReadOnlyDictionary<CallExpr, FunctionDecl> ResolvedCallTargets => EmptyResolvedCallTargets;

    /// <summary>
    /// Registers all top-level declarations from <paramref name="unit"/> into the symbol table.
    /// Implementations are keyed by <c>ImplName:InterfaceName</c>.
    /// </summary>
    void Register(CompilationUnit unit);

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="typeName"/> names a primitive, interface, data type, error type, or implementation key.
    /// </summary>
    bool IsKnownType(string typeName);

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="name"/> refers to a <c>library</c> or <c>library interface</c>.
    /// </summary>
    bool IsLibrary(string name);

    /// <summary>
    /// If <paramref name="typeName"/> is a concrete implementation key (<c>Impl:Interface</c>),
    /// returns the implemented interface name; otherwise <see langword="null"/>.
    /// </summary>
    string? GetImplementationInterface(string typeName);

    /// <summary>
    /// Enumerates <paramref name="interfaceName"/> and all its transitive base interfaces in breadth-first order without duplicates.
    /// </summary>
    IEnumerable<string> GetInterfaceClosure(string interfaceName);

    /// <summary>
    /// Enumerates leaf interfaces in the closure of <paramref name="interfaceName"/> that have no base interfaces of their own.
    /// </summary>
    IEnumerable<string> GetAtomicParts(string interfaceName);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="sourceType"/> can be safely upcast to <paramref name="targetType"/>:
    /// identity cast, concrete implementation to its interface or base interface, or interface to its base interface.
    /// Interface downcasts and unrelated casts return <see langword="false"/>.
    /// </summary>
    bool CanCastUp(string sourceType, string targetType);

    /// <summary>
    /// Enumerates all methods declared on <paramref name="interfaceName"/> and its base interfaces, deduplicated by name.
    /// </summary>
    IEnumerable<FunctionDecl> GetAllInterfaceMethods(string interfaceName);

    /// <summary>
    /// Enumerates all fields declared on <paramref name="interfaceName"/> and its base interfaces, deduplicated by name.
    /// </summary>
    IEnumerable<FieldDecl> GetAllInterfaceFields(string interfaceName);

    /// <summary>
    /// Resolves a field named <paramref name="fieldName"/> on implementation, interface hierarchy, or data type <paramref name="typeName"/>.
    /// </summary>
    FieldDecl? FindField(string typeName, string fieldName);

    /// <summary>
    /// Resolves a method named <paramref name="methodName"/> on implementation or interface hierarchy <paramref name="typeName"/>.
    /// </summary>
    FunctionDecl? FindMethod(string typeName, string methodName);

    IReadOnlyList<FunctionDecl> GetFunctionOverloads(string canonicalKey) =>
        FunctionOverloads.TryGetValue(canonicalKey, out var overloads)
            ? overloads
            : Functions.TryGetValue(canonicalKey, out var single)
                ? [single]
                : [];

    IReadOnlyList<FunctionDecl> GetMethodOverloads(string typeName, string methodName) =>
        FindMethod(typeName, methodName) is { } single ? [single] : [];

    IReadOnlyList<FunctionDecl> GetLibraryMethodOverloads(LibraryDecl lib, string methodName) =>
        FindLibraryMethod(lib, methodName) is { } single ? [single] : [];

    FunctionDecl? GetResolvedCallTarget(CallExpr call) => ResolvedCallTargets.GetValueOrDefault(call);

    FunctionMangleInfo? GetFunctionMangleInfo(FunctionDecl fn) => null;
    string? GetLocalFunctionCsName(FunctionDecl fn) => null;

    LibraryDecl? FindLibrary(string name, string? interfaceName = null) =>
        interfaceName is not null
            ? Libraries.GetValueOrDefault(SymbolTable.ImplKey(name, interfaceName))
            : Libraries.GetValueOrDefault(name);

    LibraryDecl? ResolveStaticLibrary(Expr target, Func<string, string?>? lookupSelected = null)
    {
        if (GetResolvedExprSymbol(target) is { } resolvedKey)
        {
            if (lookupSelected?.Invoke(resolvedKey) is string selectedFromResolved
                && Libraries.TryGetValue(selectedFromResolved, out var selLib))
            {
                return selLib;
            }

            if (Libraries.TryGetValue(resolvedKey, out var directLib))
                return directLib;
        }

        return target switch
        {
            ImplRefExpr implRef => FindLibrary(implRef.ImplName, ResolveTypeRefName(implRef.InterfaceType)),
            IdentifierExpr id when lookupSelected?.Invoke(id.Name) is string selectedKey => Libraries.GetValueOrDefault(selectedKey),
            IdentifierExpr id => FindLibrary(id.Name),
            _ => null
        };
    }

    FunctionDecl? FindLibraryMethod(LibraryDecl lib, string methodName, HashSet<string>? visited = null)
    {
        visited ??= [];
        if (!visited.Add(GetCanonicalKey(lib)))
            return null;

        if (lib.Members.OfType<MemberMethodDecl>().Select(m => m.Method).FirstOrDefault(m => m.Name == methodName) is { } ownMethod)
            return ownMethod;

        if (lib.InterfaceType is not null && lib.Members.OfType<DelegateAllDecl>().FirstOrDefault() is { } del)
        {
            if (GetResolvedExprSymbol(del.Target) is { } delKey && Libraries.TryGetValue(delKey, out var resolvedDelLib))
            {
                if (FindLibraryMethod(resolvedDelLib, methodName, visited) is { } resolvedDelMethod)
                    return resolvedDelMethod;
            }
            else if (del.Target is ImplRefExpr targetRef
                && FindLibrary(targetRef.ImplName, ResolveTypeRefName(targetRef.InterfaceType)) is { } targetLib)
            {
                if (FindLibraryMethod(targetLib, methodName, visited) is { } delMethod)
                    return delMethod;
            }
            return FindMethod(ResolveTypeRefName(lib.InterfaceType), methodName);
        }

        return null;
    }

    string ResolveTypeRefName(TypeRef typeRef) => typeRef.Name;
    string GetCanonicalKey(TopLevelDecl decl) => decl switch
    {
        InterfaceDecl i => i.Name,
        LibraryDecl l => SymbolTable.LibraryKey(l),
        DataDecl d => d.Name,
        ErrorDecl e => e.Name,
        FunctionDecl f => f.Name,
        ImplementationDecl impl => SymbolTable.ImplKey(impl.Name, impl.InterfaceType.Name),
        _ => ""
    };
    string? GetResolvedExprSymbol(Expr expr) => null;
    string? GetResolvedUsedLibraryKey(Expr expr) => null;
    bool IsRawArrayName(string name) => name is "RawArray" or "stl/collections#RawArray";
    bool IsRawArraysName(string name) => name is "RawArrays" or "stl/collections#RawArrays";
    bool IsStringLibraryName(string name) => name is "String" or "stl/string#String";
    string? FindBuiltinInterfaceKey(string shortName)
    {
        string collKey = $"stl/collections#{shortName}";
        if (Interfaces.ContainsKey(collKey))
            return collKey;
        string sysKey = $"stl/system#{shortName}";
        if (Interfaces.ContainsKey(sysKey))
            return sysKey;
        string reflectionKey = $"stl/reflection#{shortName}";
        if (Interfaces.ContainsKey(reflectionKey))
            return reflectionKey;
        string testKey = $"stl/testing#{shortName}";
        if (Interfaces.ContainsKey(testKey))
            return testKey;
        return Interfaces.ContainsKey(shortName) ? shortName : null;
    }

    (FieldDecl? Field, VarDeclStmt? VarDecl) FindLibraryField(LibraryDecl lib, string fieldName)
    {
        foreach (var member in lib.Members)
        {
            if (member is MemberFieldDecl mf && mf.Field.Name == fieldName)
                return (mf.Field, null);
            if (member is MemberVarDecl mv && mv.VarDecl.Name == fieldName)
                return (null, mv.VarDecl);
        }
        return default;
    }

    /// <summary>
    /// Resolves the Shard type name of member <paramref name="memberName"/> (field type or method return type, defaulting to <c>"void"</c>)
    /// on <paramref name="typeName"/>, or <see langword="null"/> if not found.
    /// </summary>
    string? ResolveMemberType(string typeName, string memberName);

    ShardType? GetExprType(Expr expr) => ExprTypes.GetValueOrDefault(expr);
    OrElseResolution? GetOrElseResolution(OrElseExpr expr) => OrElseResolutions.GetValueOrDefault(expr);
    ShardType? GetNarrowedType(IdentifierExpr id) => NarrowedIdentifiers.GetValueOrDefault(id);
    IReadOnlyList<ShardType>? GetStaticCallTypeArgs(StaticAccessExpr sa) => StaticCallTypeArgs.GetValueOrDefault(sa);
    IReadOnlyList<ShardType>? GetCallTypeArgs(CallExpr call) => CallTypeArgs.GetValueOrDefault(call);
    EqualityResolution? GetEqualityResolution(BinaryExpr bin) => EqualityResolutions.GetValueOrDefault(bin);

    Parameter? FindErrorVariantField(string errorName, string variantName, string fieldName) =>
        Errors.TryGetValue(errorName, out var err)
            ? err.Variants.FirstOrDefault(v => v.Name == variantName)?.Fields.FirstOrDefault(f => f.Name == fieldName)
            : null;
}
