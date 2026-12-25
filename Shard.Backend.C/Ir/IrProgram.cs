using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir;

public enum IrAmbientKind
{
    Eq,
    Hash,
    Ord,
    Display,
    Encode,
    Decode,
    Compiler
}

public enum IrCodecKind
{
    None,
    Primitive,
    Nullable,
    Data,
    Enum,
    Union,
    List,
    Set,
    Map,
    Iterable
}

public enum IrCollectionDisplayKind
{
    None,
    List,
    Map,
    Iterable
}

public sealed record IrParam(string Name, IrType Type, bool IsMutable = false)
{
    public string MangledName => IrMangler.EscapeIdentifier(Name);
}

public sealed record IrCapParam(
    string CapabilityKey,
    IrInterfaceType InterfaceType,
    string? Alias,
    string ParamName,
    bool IsMutable = false,
    bool IsInner = false)
{
    public string MangledName => IrMangler.EscapeIdentifier(ParamName);
}

public sealed class IrField
{
    public required string Name { get; init; }
    public required IrType Type { get; set; }
    public required string MangledName { get; init; }
    public bool IsVar { get; init; }
    public bool IsInner { get; init; }
    public Expr? Initializer { get; init; }
    public FieldDecl? SourceDecl { get; init; }
    public VarDeclStmt? SourceVarDecl { get; init; }
    public required IReadOnlyDictionary<string, ShardType> TypeMap { get; init; }
    public bool IsScopedField { get; set; }
    public bool IsInterfaceField { get; init; }
}

public sealed class IrInterfaceFieldSlot
{
    public required string Name { get; init; }
    public required IrType Type { get; init; }
    public bool IsVar { get; init; }
    public required string GetterSlotName { get; init; }
    public string? SetterSlotName { get; init; }
    public required FieldDecl Decl { get; init; }
}

public sealed class IrInterfaceMethodDecl
{
    public required FunctionDecl Decl { get; init; }
    public required string MethodName { get; init; }
    public required string MangledSlotName { get; init; }
    public required IReadOnlyList<IrParam> Parameters { get; init; }
    public required IReadOnlyList<IrCapParam> CapParams { get; init; }
    public required IrType ReturnType { get; init; }
    public bool IsMutable { get; init; }
    public required IReadOnlyDictionary<string, ShardType> InterfaceTypeMap { get; init; }
    public bool UsesCompiler { get; set; }
    public bool MayPanic { get; set; }
}

public sealed class IrGenericSlot
{
    public required string SlotId { get; init; }
    public required string InterfaceCanonicalKey { get; init; }
    public required string MethodName { get; init; }
    public required FunctionDecl MethodDecl { get; init; }
    public required IReadOnlyList<IrType> MethodTypeArgs { get; init; }
    public required IReadOnlyDictionary<string, ShardType> TypeMap { get; init; }
    public required IReadOnlyList<IrParam> Parameters { get; init; }
    public required IReadOnlyList<IrCapParam> CapParams { get; init; }
    public required IrType ReturnType { get; init; }
    public bool IsMutable { get; init; }
    public required string MangledSlotName { get; init; }
    public bool UsesCompiler { get; set; }
    public bool MayPanic { get; set; }
}

public sealed class IrInterfaceDecl
{
    public required string BaseCanonicalKey { get; init; }
    public required IReadOnlyList<IrType> TypeArgs { get; init; }
    public required string CanonicalKey { get; init; }
    public required string MangledName { get; init; }
    public required string DisplayName { get; init; }
    public required InterfaceDecl Decl { get; init; }
    public bool IsLibrary { get; init; }
    public List<IrInterfaceType> BaseInterfaces { get; } = [];
    public List<IrInterfaceFieldSlot> Fields { get; } = [];
    public List<IrInterfaceMethodDecl> Methods { get; } = [];
    public List<IrGenericSlot> GenericSlots { get; } = [];
    public required IReadOnlyDictionary<string, ShardType> TypeMap { get; init; }
    public bool IsCyclic { get; set; }

    public bool UsesCompiler =>
        Methods.Any(m => m.UsesCompiler) || GenericSlots.Any(s => s.UsesCompiler);
}

public sealed class IrDataDecl
{
    public required string BaseCanonicalKey { get; init; }
    public required IReadOnlyList<IrType> TypeArgs { get; init; }
    public required string CanonicalKey { get; init; }
    public required string MangledName { get; init; }
    public required string DisplayName { get; init; }
    public required DataDecl Decl { get; init; }
    public List<IrField> Fields { get; } = [];
    public required IReadOnlyDictionary<string, ShardType> TypeMap { get; init; }
    public bool HasRefFields { get; set; }
    public bool IsCyclic { get; set; }
}

public sealed record IrErrorVariant(
    string Name,
    string MangledName,
    int Tag,
    IReadOnlyList<IrField> Fields,
    bool HasRefFields);

public sealed class IrEnumDecl
{
    public required string CanonicalKey { get; init; }
    public required string MangledName { get; init; }
    public required string DisplayName { get; init; }
    public required EnumDecl Decl { get; init; }
    public required IrEnumType EnumType { get; init; }
    public IrType? ValueType { get; init; }
    public List<(string Name, int Ordinal, Expr? ValueExpr)> Variants { get; } = [];
}

public sealed class IrUnionDecl
{
    public required string BaseCanonicalKey { get; init; }
    public required IReadOnlyList<IrType> TypeArgs { get; init; }
    public required string CanonicalKey { get; init; }
    public required string MangledName { get; init; }
    public required string DisplayName { get; init; }
    public required UnionDecl Decl { get; init; }
    public required IReadOnlyDictionary<string, ShardType> TypeMap { get; init; }
    public List<IrErrorVariant> Variants { get; } = [];
    public bool IsHeap { get; set; }
    public bool HasRefFields { get; set; }
    public bool IsCyclic { get; set; }
}

public sealed class IrErrorDecl
{
    public required string CanonicalKey { get; init; }
    public required string MangledName { get; init; }
    public required string DisplayName { get; init; }
    public required ErrorDecl Decl { get; init; }
    public List<IrErrorVariant> Variants { get; } = [];
    public bool HasRefFields { get; set; }
    public bool IsCyclic { get; set; }
}

public sealed record IrCapturedVar(
    string SourceName,
    string FieldName,
    IrType Type,
    bool IsThisCapture,
    bool IsCapability,
    bool IsMutable,
    bool ByRef);

public sealed record IrDelegateSpec(
    TypeRef? InterfaceTypeRef,
    IrInterfaceType? InterfaceType,
    Expr TargetExpr,
    bool IsDelegateAll);

public sealed class IrImplMethodDecl
{
    public required FunctionDecl Decl { get; init; }
    public FunctionDecl? InterfaceMethodDecl { get; init; }
    public required string MethodName { get; init; }
    public required string MangledName { get; init; }
    public required IReadOnlyList<IrType> MethodTypeArgs { get; init; }
    public required IReadOnlyDictionary<string, ShardType> TypeMap { get; init; }
    public required IReadOnlyList<IrParam> Parameters { get; init; }
    public required IReadOnlyList<IrCapParam> CapParams { get; init; }
    public required IrType ReturnType { get; init; }
    public bool IsMutable { get; init; }
    public bool IsGenericInstance { get; init; }
    public string? GenericSlotId { get; init; }
    public bool IsDelegated { get; init; }
    public string? DelegateFieldName { get; init; }
    public bool UsesCompiler { get; set; }
    public bool MayPanic { get; set; }
}

public sealed class IrImplDecl
{
    public required string MangledName { get; init; }
    public required string ImplKey { get; init; }
    public required IReadOnlyList<IrType> TypeArgs { get; init; }
    public required string CanonicalKey { get; init; }
    public required string DisplayName { get; init; }
    public required string InterfaceKey { get; init; }
    public required IrInterfaceType InterfaceType { get; init; }
    public ImplementationDecl? SourceDecl { get; init; }
    public required IReadOnlyList<MemberDecl> Members { get; init; }
    public bool IsAnonymous { get; init; }
    public bool IsUseStmtImpl { get; init; }
    public AnonImplExpr? SourceAnonExpr { get; init; }
    public UseStmt? SourceUseStmt { get; init; }
    public List<IrParam> CtorParams { get; } = [];
    public List<IrCapParam> UsesCaps { get; } = [];
    public List<IrField> Fields { get; } = [];
    public List<IrCapturedVar> CapturedVars { get; } = [];
    public List<IrImplMethodDecl> Methods { get; } = [];
    public List<IrDelegateSpec> Delegates { get; } = [];
    public required IReadOnlyDictionary<string, ShardType> TypeMap { get; init; }
    public string? EnclosingLibraryKey { get; init; }
    public string? EnclosingImplKey { get; init; }
    public IrType? EnclosingThisType { get; init; }
    public bool IsScoped { get; set; }
    public bool IsCyclic { get; set; }
    public bool CapturesThis { get; set; }
    public bool UsesCompiler { get; set; }
    public bool HasScopedFields { get; set; }
    public bool MayPanic { get; set; }
    public bool MutatesCapturedVar { get; set; }
}

public sealed class IrLambdaDecl
{
    public required LambdaExpr SourceExpr { get; init; }
    public required string MangledName { get; init; }
    public required IrFunctionType FunctionType { get; set; }
    public List<IrCapturedVar> CapturedVars { get; } = [];
    public required IReadOnlyDictionary<string, ShardType> TypeMap { get; init; }
    public string? EnclosingImplKey { get; init; }
    public IrType? EnclosingThisType { get; init; }
    public string? EnclosingFunctionKey { get; init; }
    public bool IsScoped { get; set; } = true;
    public bool IsCyclic { get; set; }
    public bool CapturesThis { get; set; }
    public bool UsesCompiler { get; set; }
    public bool MayPanic { get; set; }
    public bool MutatesCapturedVar { get; set; }
}

public sealed class IrLibraryDecl
{
    public required string CanonicalKey { get; init; }
    public required string MangledName { get; init; }
    public required LibraryDecl Decl { get; init; }
    public string? InterfaceKey { get; init; }
    public bool IsIntrinsicOnly { get; init; }
    public List<IrField> StaticFields { get; } = [];
    public List<IrFunctionDecl> Methods { get; } = [];
    public List<IrDelegateSpec> Delegates { get; } = [];
}

public sealed class IrFunctionDecl
{
    public required string CanonicalKey { get; init; }
    public required string MangledName { get; init; }
    public required FunctionDecl Decl { get; init; }
    public required IReadOnlyList<IrType> TypeArgs { get; init; }
    public required IReadOnlyDictionary<string, ShardType> TypeMap { get; init; }
    public required IReadOnlyList<IrParam> Parameters { get; init; }
    public required IReadOnlyList<IrCapParam> CapParams { get; init; }
    public required IrType ReturnType { get; init; }
    public bool IsMutable { get; init; }
    public bool IsEntryPoint { get; init; }
    public bool IsLibraryMethod { get; init; }
    public string? OwnerLibraryKey { get; init; }
    public bool IsLocalFunction { get; init; }
    public bool IsIntrinsic { get; init; }
    public bool UsesCompiler { get; set; }
    public bool MayPanic { get; set; }
}

public sealed class IrAmbientDecl
{
    public required string CapabilityKey { get; init; }
    public required string MangledName { get; init; }
    public required IrAmbientKind Kind { get; init; }
    public required IrInterfaceType InterfaceType { get; init; }
    public IrType? TargetType { get; init; }
    public IrCodecKind CodecKind { get; init; }
    public IrCollectionDisplayKind CollectionDisplayKind { get; init; }
    public IrType? ElementOrKeyType { get; init; }
    public IrType? ValueType { get; init; }
    public string? DefaultCollectionImplKey { get; init; }
    public List<string> Dependencies { get; } = [];
    public bool UsesCompiler { get; set; }
    public bool MayPanic { get; set; }
}

public sealed class IrTestEntry
{
    public required RegisteredTest Registered { get; init; }
    public required string Name { get; init; }
    public required string Location { get; init; }
    public bool IsLiteralName { get; init; }
    public Expr? NameExpr { get; init; }
    public required Stmt Body { get; init; }
    public bool UsesCompiler { get; set; }
    public bool MayPanic { get; set; }
}

/// <summary>
/// Whole-program monomorphized backend IR consumed by the C11 emitter.
/// </summary>
public sealed class IrProgram
{
    internal readonly Dictionary<string, IrInterfaceDecl> InterfacesByKey = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrInterfaceDecl> InterfacesByMangled = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrDataDecl> DataByKey = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrDataDecl> DataByMangled = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrEnumDecl> EnumsByKey = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrUnionDecl> UnionsByKey = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrUnionDecl> UnionsByMangled = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrErrorDecl> ErrorsByKey = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrErrorDecl> ErrorsByMangled = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrImplDecl> ImplsByKey = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrImplDecl> ImplsByMangled = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, List<IrImplDecl>> ImplsByInterfaceKey = new(StringComparer.Ordinal);
    internal readonly Dictionary<AnonImplExpr, List<IrImplDecl>> AnonImplsByExpr = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<UseStmt, List<IrImplDecl>> UseStmtImplsByStmt = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<LambdaExpr, List<IrLambdaDecl>> LambdasByExpr = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<string, IrLibraryDecl> LibrariesByKey = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrFunctionDecl> FunctionsByMangled = new(StringComparer.Ordinal);
    internal readonly Dictionary<(FunctionDecl Decl, string TypeArgsKey), IrFunctionDecl> FunctionsByDecl = new();
    internal readonly Dictionary<string, IrAmbientDecl> AmbientsByKey = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrRawArrayType> RawArraysByMangled = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrOptionType> OptionsByMangled = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrResultType> ResultsByMangled = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, IrFunctionType> FunctionTypesByMangled = new(StringComparer.Ordinal);
    internal readonly HashSet<string> CyclicTypesSet = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, string> TypeNamesMap = new(StringComparer.Ordinal);
    internal readonly List<Diagnostic> DiagnosticsList = [];

    // Internal call/context metadata collected by the monomorphizer for escape and effect passes.
    internal readonly Dictionary<object, HashSet<object>> DirectCalls = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<object, HashSet<string>> DirectAmbientRefs = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<object, bool> DirectCompilerUsers = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<object, bool> DirectPanicSites = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<object, IReadOnlyDictionary<string, IrScopeLocal>> EnclosingLocals = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<object, IReadOnlySet<string>> EnclosingImplMembers = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<object, IReadOnlyList<IrCapParam>> EnclosingCapabilities = new(ReferenceEqualityComparer.Instance);
    internal readonly HashSet<object> EscapingNodes = new(ReferenceEqualityComparer.Instance);
    internal readonly HashSet<LambdaExpr> RunCatchingPanicLambdas = new(ReferenceEqualityComparer.Instance);
    internal readonly HashSet<LambdaExpr> ExpectActionLambdas = new(ReferenceEqualityComparer.Instance);
    internal readonly HashSet<LambdaExpr> AsyncScopeLambdas = new(ReferenceEqualityComparer.Instance);
    internal readonly HashSet<LambdaExpr> SpawnLambdas = new(ReferenceEqualityComparer.Instance);
    internal readonly HashSet<LambdaExpr> ThreadSpawnLambdas = new(ReferenceEqualityComparer.Instance);
    internal readonly HashSet<string> DeepCopyTypeKeys = new(StringComparer.Ordinal);
    public List<IrType> DeepCopyTypes { get; } = [];

    public bool UsesConcurrency { get; set; }

    public void RegisterDeepCopyType(IrType type)
    {
        if (DeepCopyTypeKeys.Add(type.MangledName))
            DeepCopyTypes.Add(type);
    }

    public CompileMode Mode { get; init; } = CompileMode.Run;
    public bool Release { get; init; }
    public List<IrInterfaceDecl> Interfaces { get; } = [];
    public List<IrDataDecl> DataTypes { get; } = [];
    public List<IrEnumDecl> Enums { get; } = [];
    public List<IrUnionDecl> Unions { get; } = [];
    public List<IrErrorDecl> Errors { get; } = [];
    public List<IrImplDecl> Implementations { get; } = [];
    public List<IrLambdaDecl> Lambdas { get; } = [];
    public List<IrLibraryDecl> Libraries { get; } = [];
    public List<IrFunctionDecl> Functions { get; } = [];
    public List<IrAmbientDecl> Ambients { get; } = [];
    public List<IrTestEntry> Tests { get; } = [];
    public List<IrRawArrayType> RawArrays { get; } = [];
    public List<IrOptionType> Options { get; } = [];
    public List<IrResultType> Results { get; } = [];
    public List<IrFunctionType> FunctionTypes { get; } = [];

    public IEnumerable<IrImplDecl> NamedImplementations => Implementations.Where(i => !i.IsAnonymous);
    public IEnumerable<IrImplDecl> AnonymousImplementations => Implementations.Where(i => i.IsAnonymous);

    public IReadOnlySet<string> CyclicTypes => CyclicTypesSet;
    public IReadOnlyDictionary<string, string> TypeNames => TypeNamesMap;
    public IReadOnlyList<Diagnostic> Diagnostics => DiagnosticsList;

    public bool UsesUnwind { get; set; }
    public bool UsesCompiler { get; set; }
    public bool HasMain { get; set; }
    public bool MainReturnsInt { get; set; }
    public IrFunctionDecl? MainFunction { get; set; }

    public bool IsCyclic(string mangledTypeName) => CyclicTypesSet.Contains(mangledTypeName);
    public bool IsCyclic(IrType type) => CyclicTypesSet.Contains(type.MangledName);

    public bool IsScopedAnonImpl(AnonImplExpr expr) =>
        AnonImplsByExpr.TryGetValue(expr, out var list) && list.All(i => i.IsScoped);

    public bool IsScopedAnonImpl(UseStmt stmt) =>
        UseStmtImplsByStmt.TryGetValue(stmt, out var list) ? list.All(i => i.IsScoped) : true;

    public bool IsScopedLambda(LambdaExpr expr) =>
        LambdasByExpr.TryGetValue(expr, out var list) ? list.All(l => l.IsScoped) : true;

    public IrInterfaceDecl? FindInterface(string canonicalKey) => InterfacesByKey.GetValueOrDefault(canonicalKey);
    public IrInterfaceDecl? FindInterfaceByMangled(string mangledName) => InterfacesByMangled.GetValueOrDefault(mangledName);

    public IrDataDecl? FindData(string canonicalKey) => DataByKey.GetValueOrDefault(canonicalKey);
    public IrDataDecl? FindDataByMangled(string mangledName) => DataByMangled.GetValueOrDefault(mangledName);

    public IrEnumDecl? FindEnum(string canonicalKey) => EnumsByKey.GetValueOrDefault(canonicalKey);
    public IrUnionDecl? FindUnion(string canonicalKey) => UnionsByKey.GetValueOrDefault(canonicalKey);
    public IrUnionDecl? FindUnionByMangled(string mangledName) => UnionsByMangled.GetValueOrDefault(mangledName);

    public IrErrorDecl? FindError(string canonicalKey) => ErrorsByKey.GetValueOrDefault(canonicalKey);
    public IrErrorDecl? FindErrorByMangled(string mangledName) => ErrorsByMangled.GetValueOrDefault(mangledName);

    public IrImplDecl? FindImpl(string canonicalKey) => ImplsByKey.GetValueOrDefault(canonicalKey);
    public IrImplDecl? FindImplByMangled(string mangledName) => ImplsByMangled.GetValueOrDefault(mangledName);

    public IReadOnlyList<IrImplDecl> FindImplsForInterface(string ifaceCanonicalKey) =>
        ImplsByInterfaceKey.TryGetValue(ifaceCanonicalKey, out var list) ? list : [];

    public IReadOnlyList<IrImplDecl> FindAnonImpls(AnonImplExpr expr) =>
        AnonImplsByExpr.TryGetValue(expr, out var list) ? list : [];

    public IReadOnlyList<IrImplDecl> FindUseStmtImpls(UseStmt stmt) =>
        UseStmtImplsByStmt.TryGetValue(stmt, out var list) ? list : [];

    public IReadOnlyList<IrLambdaDecl> FindLambdas(LambdaExpr expr) =>
        LambdasByExpr.TryGetValue(expr, out var list) ? list : [];

    public IrLibraryDecl? FindLibrary(string canonicalKey) => LibrariesByKey.GetValueOrDefault(canonicalKey);

    public IrFunctionDecl? FindFunction(FunctionDecl decl, IReadOnlyList<IrType>? typeArgs = null)
    {
        string key = FormatTypeArgsKey(typeArgs);
        return FunctionsByDecl.GetValueOrDefault((decl, key));
    }

    public IrFunctionDecl? FindFunctionByMangled(string mangledName) => FunctionsByMangled.GetValueOrDefault(mangledName);

    public IrGenericSlot? FindGenericSlot(string ifaceCanonicalKey, FunctionDecl methodDecl, IReadOnlyList<IrType> methodTypeArgs)
    {
        if (!InterfacesByKey.TryGetValue(ifaceCanonicalKey, out var iface))
            return null;
        string argsKey = FormatTypeArgsKey(methodTypeArgs);
        return iface.GenericSlots.FirstOrDefault(s =>
            ReferenceEquals(s.MethodDecl, methodDecl) && FormatTypeArgsKey(s.MethodTypeArgs) == argsKey);
    }

    public IrAmbientDecl? FindAmbient(string capabilityKey) => AmbientsByKey.GetValueOrDefault(capabilityKey);

    public string? GetTypeName(string mangledTypeName) => TypeNamesMap.GetValueOrDefault(mangledTypeName);

    public bool ErrorHasRefFields(string canonicalKey) =>
        ErrorsByKey.TryGetValue(canonicalKey, out var err) && err.HasRefFields;

    internal static string FormatTypeArgsKey(IReadOnlyList<IrType>? typeArgs) =>
        typeArgs is { Count: > 0 } ? string.Join(",", typeArgs.Select(a => a.CanonicalKey)) : "";

    private static void RegisterUnique<T>(Dictionary<string, T> map, List<T> list, T item) where T : IrType
    {
        if (map.TryAdd(item.MangledName, item))
            list.Add(item);
    }

    internal void RegisterRawArray(IrRawArrayType arr) => RegisterUnique(RawArraysByMangled, RawArrays, arr);
    internal void RegisterOption(IrOptionType opt) => RegisterUnique(OptionsByMangled, Options, opt);
    internal void RegisterResult(IrResultType res) => RegisterUnique(ResultsByMangled, Results, res);
    internal void RegisterFunctionType(IrFunctionType fn) => RegisterUnique(FunctionTypesByMangled, FunctionTypes, fn);

    private static void AddToSet<TKey, TVal>(Dictionary<TKey, HashSet<TVal>> map, TKey key, TVal value, IEqualityComparer<TVal> comparer)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var set))
        {
            set = new HashSet<TVal>(comparer);
            map[key] = set;
        }
        set.Add(value);
    }

    internal void RegisterDirectCall(object caller, object callee) =>
        AddToSet(DirectCalls, caller, callee, ReferenceEqualityComparer.Instance);

    internal void RegisterDirectAmbient(object owner, string capKey) =>
        AddToSet(DirectAmbientRefs, owner, capKey, StringComparer.Ordinal);

    internal void MarkDirectCompilerUse(object owner) => DirectCompilerUsers[owner] = true;
    internal void MarkDirectPanic(object owner) => DirectPanicSites[owner] = true;
    internal void MarkEscaping(object node) => EscapingNodes.Add(node);
}

internal sealed record IrScopeLocal(
    string Name,
    IrType Type,
    bool IsVar,
    bool IsMutable,
    bool IsInner,
    bool IsParam);
