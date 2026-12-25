using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir.Monomorphization;

internal sealed record DepthNode(string BaseKey, int Count, DepthNode? Parent)
{
    public bool TryEnter(string baseKey, out DepthNode next)
    {
        int count = 1;
        for (var cur = this; cur is not null; cur = cur.Parent)
        {
            if (cur.BaseKey == baseKey)
            {
                count = cur.Count + 1;
                break;
            }
        }
        next = new DepthNode(baseKey, count, this);
        return count <= IrMonomorphizer.MaxMonomorphizationDepth;
    }
}

internal sealed record BodyContext(
    object Owner,
    IReadOnlyDictionary<string, ShardType> TypeMap,
    DepthNode Depth,
    string? EnclosingImplKey,
    IrType? EnclosingThisType,
    string? EnclosingLibraryKey,
    string? EnclosingFunctionKey,
    Dictionary<string, IrScopeLocal> Locals,
    IReadOnlySet<string> ImplMembers,
    List<IrCapParam> Capabilities,
    Dictionary<string, FunctionDecl> LocalFunctions);

/// <summary>
/// Shared mutable state, depth tracking, worklist, and type-mapping utilities across
/// monomorphization collaborators.
/// </summary>
internal sealed class MonomorphizerState(ISymbolTable symbols, CompileOptions options)
{
    public static readonly DepthNode RootDepth = new("<root>", 0, null);

    public ISymbolTable Symbols { get; } = symbols;
    public CompileOptions Options { get; } = options;
    public IrProgram Program { get; } = new() { Mode = options.Mode, Release = options.Release };
    public Queue<Action> Worklist { get; } = new();
    public HashSet<string> EnqueuedImplMethods { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<IrGenericSlot>> SlotsByInterfaceKey { get; } = new(StringComparer.Ordinal);
    private readonly HashSet<string> _depthDiagnosticsReported = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _interfaceClosureCache = new(StringComparer.Ordinal);
    private int _anonImplCounter;
    private int _lambdaCounter;

    public string ModulePrefix { get; init; } = string.Empty;

    public TypeDeclMonomorphizer Types { get; set; } = null!;
    public ImplAndSlotMonomorphizer Impls { get; set; } = null!;
    public AmbientMonomorphizer Ambients { get; set; } = null!;
    public BodyWalker Body { get; set; } = null!;
    public CallWalker Calls { get; set; } = null!;

    public string NextAnonImplRawId() => $"{ModulePrefix}anon_{++_anonImplCounter}";
    public string NextLambdaRawId() => $"{ModulePrefix}lam_{++_lambdaCounter}";

    public bool CheckDepth(string baseKey, DepthNode parentDepth, out DepthNode nextDepth)
    {
        if (parentDepth.TryEnter(baseKey, out nextDepth))
            return true;

        if (_depthDiagnosticsReported.Add(baseKey))
        {
            Program.DiagnosticsList.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                $"[monomorphizer] Polymorphic recursion depth limit ({IrMonomorphizer.MaxMonomorphizationDepth}) exceeded while instantiating '{ModulePathHelper.ShortName(baseKey)}'.",
                RawMessage: $"Polymorphic recursion depth limit ({IrMonomorphizer.MaxMonomorphizationDepth}) exceeded while instantiating '{ModulePathHelper.ShortName(baseKey)}'."));
        }
        return false;
    }

    public void RecordType(IrType type, DepthNode depth)
    {
        switch (type)
        {
            case IrDataType data:
                Program.TypeNamesMap[data.MangledName] = data.DisplayName;
                Types.EnqueueData(data.BaseCanonicalKey, data.TypeArgs, depth);
                break;
            case IrEnumType en:
                Program.TypeNamesMap[en.MangledName] = en.DisplayName;
                Types.EnqueueEnum(en.BaseCanonicalKey, depth);
                break;
            case IrUnionType u:
                Program.TypeNamesMap[u.MangledName] = u.DisplayName;
                Types.EnqueueUnion(u.BaseCanonicalKey, u.TypeArgs, depth);
                break;
            case IrErrorFamilyType err:
                Program.TypeNamesMap[err.MangledName] = err.DisplayName;
                Types.EnqueueError(err.BaseCanonicalKey, depth);
                break;
            case IrInterfaceType iface:
                Program.TypeNamesMap[iface.MangledName] = iface.DisplayName;
                if (!Symbols.IsRawArrayName(iface.BaseCanonicalKey) && !Symbols.IsRawArraysName(iface.BaseCanonicalKey))
                    Types.EnqueueInterface(iface.BaseCanonicalKey, iface.TypeArgs, depth);
                break;
            case IrImplType impl:
                Program.TypeNamesMap[impl.MangledName] = impl.DisplayName;
                Impls.EnqueueNamedImpl(impl.ImplKey, impl.TypeArgs, depth);
                break;
            case IrRawArrayType arr:
                Program.TypeNamesMap[arr.MangledName] = arr.DisplayName;
                Program.RegisterRawArray(arr);
                RecordType(arr.ElementType, depth);
                break;
            case IrOptionType opt:
                Program.TypeNamesMap[opt.MangledName] = opt.DisplayName;
                Program.RegisterOption(opt);
                RecordType(opt.InnerType, depth);
                break;
            case IrResultType res:
                Program.TypeNamesMap[res.MangledName] = res.DisplayName;
                Program.RegisterResult(res);
                RecordType(res.ValueType, depth);
                RecordType(res.ErrorType, depth);
                break;
            case IrFunctionType fn:
                Program.TypeNamesMap[fn.MangledName] = fn.DisplayName;
                Program.RegisterFunctionType(fn);
                foreach (var p in fn.ParamTypes)
                    RecordType(p, depth);
                RecordType(fn.ReturnType, depth);
                break;
        }
    }

    public void SeedBuiltinIfPresent(string shortName)
    {
        if (Symbols.FindBuiltinInterfaceKey(shortName) is { } key)
            Types.EnqueueInterface(key, [], RootDepth);
    }

    public void EnqueueMapEmptyFor(IrType keyType, IrType valType, DepthNode depth)
    {
        string? mapKey = Symbols.FindBuiltinInterfaceKey("Map");
        if (mapKey is null)
            return;

        Types.EnqueueInterface(mapKey, [keyType, valType], depth);

        if (Symbols.FindBuiltinInterfaceKey("Hash") is { } hashKey)
            Ambients.EnqueueAmbient($"{hashKey}<{keyType.CanonicalKey}>", depth);
        if (Symbols.FindBuiltinInterfaceKey("Eq") is { } eqKey)
            Ambients.EnqueueAmbient($"{eqKey}<{keyType.CanonicalKey}>", depth);

        string? libKey = Symbols.Libraries.Keys.FirstOrDefault(k =>
            Symbols.Libraries[k].InterfaceType is { } it
            && ModulePathHelper.ShortName(Symbols.ResolveTypeRefName(it)) == "Map");
        if (libKey is not null && Symbols.Libraries.TryGetValue(libKey, out var mapLibDecl)
            && Symbols.FindLibraryMethod(mapLibDecl, "empty") is { } emptyFnDecl)
        {
            Types.EnqueueLibraryMethod(libKey, emptyFnDecl, [keyType, valType], new Dictionary<string, ShardType>(), depth);
            return;
        }

        string? hashMapKey = Symbols.Implementations.Keys.FirstOrDefault(k =>
            Symbols.Implementations[k].InterfaceType is { } it
            && ModulePathHelper.ShortName(Symbols.ResolveTypeRefName(it)) == "Map"
            && (Symbols.Implementations[k].TypeParams?.Count ?? 0) == 2);
        if (hashMapKey is not null)
            Impls.EnqueueNamedImpl(hashMapKey, [keyType, valType], depth);
    }

    public void EnqueueEnumValuesList(string enumKey, DepthNode depth)
    {
        var irEnum = Types.EnqueueEnum(enumKey, depth);
        if (irEnum is null || Symbols.FindBuiltinInterfaceKey("List") is not { } listKey)
            return;
        Types.EnqueueInterface(listKey, [irEnum.EnumType], depth);
        if (CodecSynthesizability.FindDefaultCollectionImpl(listKey, Symbols) is { } arrayImpl)
            Impls.EnqueueNamedImpl(Symbols.GetCanonicalKey(arrayImpl), [irEnum.EnumType], depth);
    }

    public void EnqueueConcurrencyError(string shortName, DepthNode depth)
    {
        string? key = Symbols.Errors.Keys.FirstOrDefault(k => IrMonomorphizer.IsStdConcurrencyKey(k) && ModulePathHelper.ShortName(k) == shortName);
        if (key is not null)
            Types.EnqueueError(key, depth);
    }

    public void EnqueueConcurrencyErrorResult(IrType valueType, string errorShortName, DepthNode depth)
    {
        string? errKey = Symbols.Errors.Keys.FirstOrDefault(k => IrMonomorphizer.IsStdConcurrencyKey(k) && ModulePathHelper.ShortName(k) == errorShortName);
        if (errKey is null)
            return;
        Types.EnqueueError(errKey, depth);
        var valIr = valueType is IrVoidType ? IrType.Unit : valueType;
        RecordType(IrTypeConverter.MakeResult(valIr, IrTypeConverter.MakeError(errKey, Symbols)), depth);
    }

    public void RegisterChannelSupport(IrType elemType, DepthNode depth)
    {
        EnqueueConcurrencyError("ChannelError", depth);
        RecordType(elemType, depth);
        Program.RegisterDeepCopyType(elemType);
        RecordType(IrTypeConverter.MakeOption(elemType), depth);
        EnqueueConcurrencyErrorResult(elemType, "ChannelError", depth);
    }

    public void RegisterThreadHandleSupport(IrType elemType, DepthNode depth)
    {
        EnqueueConcurrencyError("ThreadError", depth);
        RecordType(elemType, depth);
        Program.RegisterDeepCopyType(elemType);
        EnqueueConcurrencyErrorResult(elemType, "ThreadError", depth);
    }

    public List<IrParam> BuildParams(
        IReadOnlyList<Parameter> parameters,
        IReadOnlyDictionary<string, ShardType> typeMap,
        DepthNode depth,
        bool defaultFunctionScoped)
    {
        var result = new List<IrParam>(parameters.Count);
        for (int i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            string pName = p.Name ?? $"arg{i}";
            var pType = IrTypeConverter.FromTypeRef(p.Type, typeMap, Symbols, defaultFunctionScoped);
            RecordType(pType, depth);
            result.Add(new IrParam(pName, pType, p.Type.IsMutable));
        }
        return result;
    }

    public List<IrCapParam> BuildCapParams(
        IReadOnlyList<CapabilityRequirement> reqs,
        IReadOnlyDictionary<string, ShardType> typeMap,
        DepthNode depth)
    {
        var result = new List<IrCapParam>(reqs.Count);
        foreach (var req in reqs)
        {
            if (IrTypeConverter.FromTypeRef(req.Type, typeMap, Symbols) is IrInterfaceType ifaceType)
            {
                RecordType(ifaceType, depth);
                string shortCap = ModulePathHelper.ShortName(ifaceType.BaseCanonicalKey);
                if (shortCap is "Eq" or "Hash" or "Ord" or "Display" or "Compiler")
                    Ambients.EnqueueAmbient(ifaceType.CanonicalKey, depth);
                string pName = req.Alias ?? $"with_{IrMangler.MangleSegment(ifaceType.CanonicalKey)}";
                result.Add(new IrCapParam(ifaceType.CanonicalKey, ifaceType, req.Alias, pName, req.Type.IsMutable, req.IsInner));
            }
        }
        return result;
    }

    public IReadOnlyList<IrType> ResolveCallTypeArgs(
        CallExpr call,
        IReadOnlyList<TypeArg>? explicitArgs,
        IReadOnlyDictionary<string, ShardType> typeMap)
    {
        if (explicitArgs is { Count: > 0 })
            return ResolveTypeArgs(explicitArgs, typeMap);

        if (Symbols.GetCallTypeArgs(call) is { Count: > 0 } inferred)
            return inferred.Select(t => IrTypeConverter.FromShardType(t, typeMap, Symbols, defaultFunctionScoped: false)).ToList();

        if (call.Callee is StaticAccessExpr sa && Symbols.GetStaticCallTypeArgs(sa) is { Count: > 0 } staticInferred)
            return staticInferred.Select(t => IrTypeConverter.FromShardType(t, typeMap, Symbols, defaultFunctionScoped: false)).ToList();

        return [];
    }

    public IReadOnlyList<IrType> ResolveTypeArgs(IReadOnlyList<TypeArg>? typeArgs, IReadOnlyDictionary<string, ShardType> typeMap) =>
        typeArgs is null or { Count: 0 }
            ? []
            : typeArgs.OfType<TypeRefArg>()
                .Select(a => IrTypeConverter.FromTypeRef(a.Type, typeMap, Symbols, defaultFunctionScoped: false))
                .ToList();

    public IrType InferVarDeclType(VarDeclStmt vd, BodyContext ctx)
    {
        if (vd.ExplicitType is not null)
            return IrTypeConverter.FromTypeRef(vd.ExplicitType, ctx.TypeMap, Symbols, defaultFunctionScoped: vd.Initializer is LambdaExpr);
        if (vd.Initializer is not null)
            return IrTypeConverter.FromShardType(ResolveExprShardType(vd.Initializer, ctx), null, Symbols, defaultFunctionScoped: vd.Initializer is LambdaExpr);
        return IrType.Void;
    }

    public ShardType ResolveExprShardType(Expr expr, BodyContext ctx)
    {
        if (expr is IdentifierExpr id && ctx.Locals.TryGetValue(id.Name, out var local))
            return IrTypeToShardType(local.Type);
        if (Symbols.GetExprType(expr) is { } shardType)
            return Substitute(shardType, ctx.TypeMap);
        return ShardType.Unknown;
    }

    public HashSet<string> GetInterfaceInstantiationClosure(IrInterfaceType ifaceType)
    {
        string key = ifaceType.CanonicalKey;
        if (_interfaceClosureCache.TryGetValue(key, out var cached))
            return cached;

        var result = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<IrInterfaceType>();
        queue.Enqueue(ifaceType);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!result.Add(cur.CanonicalKey) || !Symbols.Interfaces.TryGetValue(cur.BaseCanonicalKey, out var decl))
                continue;
            var curMap = BuildIrTypeMap(decl.TypeParams, cur.TypeArgs);
            foreach (var baseRef in decl.BaseInterfaces)
            {
                if (IrTypeConverter.FromTypeRef(baseRef, curMap, Symbols) is IrInterfaceType baseIr)
                    queue.Enqueue(baseIr);
            }
        }
        _interfaceClosureCache[key] = result;
        return result;
    }

    public Dictionary<string, ShardType>? BuildInterfaceOwnerTypeMap(
        ShardType.NamedType startNamed,
        FieldDecl? fieldDecl = null,
        FunctionDecl? methodDecl = null)
    {
        var queue = new Queue<ShardType.NamedType>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        queue.Enqueue(startNamed);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!visited.Add(cur.Name) || !Symbols.Interfaces.TryGetValue(cur.Name, out var decl))
                continue;

            var localMap = decl.TypeParams is { Count: > 0 } tp && cur.TypeArgs is { Count: > 0 } ca
                ? GenericTypeSubstitution.BuildTypeMap(tp, ca)
                : new Dictionary<string, ShardType>(StringComparer.Ordinal);

            bool ownsField = fieldDecl is not null && decl.Members.OfType<MemberFieldDecl>().Any(m => ReferenceEquals(m.Field, fieldDecl));
            bool ownsMethod = methodDecl is not null && decl.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, methodDecl));
            if (ownsField || ownsMethod)
                return localMap;

            foreach (var baseRef in decl.BaseInterfaces)
            {
                if (ShardType.FromTypeRef(baseRef, Symbols) is ShardType.NamedType baseNamed)
                {
                    if (localMap.Count > 0)
                        baseNamed = (ShardType.NamedType)GenericTypeSubstitution.Substitute(baseNamed, localMap);
                    queue.Enqueue(baseNamed);
                }
            }
        }
        return null;
    }

    public string FindMapEntryKey() =>
        Symbols.DataTypes.Keys.FirstOrDefault(k => ModulePathHelper.ShortName(k) == "MapEntry") ?? "std/collections#MapEntry";

    public string BuildMethodSlotId(FunctionDecl method, IReadOnlyList<IrType> typeArgs)
    {
        string args = typeArgs.Count > 0 ? $"<{string.Join(", ", typeArgs.Select(a => a.CanonicalKey))}>" : "";
        var mangle = Symbols.GetFunctionMangleInfo(method);
        string ov = mangle is not null ? $"_ov{mangle.OverloadIndex}" : "";
        return $"{method.Name}{ov}{args}({method.Parameters.Count})";
    }

    public bool IsCompilerTypeRef(TypeRef typeRef) => IsCompilerInterface(Symbols.ResolveTypeRefName(typeRef));

    public bool IsCompilerTarget(Expr target) => target switch
    {
        IdentifierExpr id => IsCompilerInterface(Symbols.GetResolvedExprSymbol(id) ?? id.Name),
        QualifiedRefExpr qr => IsCompilerInterface(Symbols.GetResolvedExprSymbol(qr) ?? qr.Name),
        _ => false
    };

    public static BodyContext CreateMinimalContext(object owner, IReadOnlyDictionary<string, ShardType> typeMap, DepthNode depth) =>
        new(owner, typeMap, depth, null, null, null, null,
            new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            [],
            new Dictionary<string, FunctionDecl>(StringComparer.Ordinal));

    public static ShardType Substitute(ShardType type, IReadOnlyDictionary<string, ShardType> typeMap) =>
        typeMap.Count > 0 ? GenericTypeSubstitution.Substitute(type, typeMap) : type;

    public static Dictionary<string, ShardType> BuildIrTypeMap(IReadOnlyList<TypeParameter>? typeParams, IReadOnlyList<IrType> typeArgs)
    {
        var map = new Dictionary<string, ShardType>(StringComparer.Ordinal);
        if (typeParams is null)
            return map;
        int count = Math.Min(typeParams.Count, typeArgs.Count);
        for (int i = 0; i < count; i++)
            map[typeParams[i].Name] = IrTypeToShardType(typeArgs[i]);
        return map;
    }

    public static Dictionary<string, ShardType> ExtendTypeMap(
        IReadOnlyDictionary<string, ShardType> baseMap,
        IReadOnlyList<TypeParameter>? typeParams,
        IReadOnlyList<IrType> typeArgs)
    {
        var map = new Dictionary<string, ShardType>(baseMap, StringComparer.Ordinal);
        if (typeParams is { Count: > 0 } && typeArgs.Count == typeParams.Count)
        {
            var shardArgs = IrTypesToShardTypes(typeArgs);
            for (int i = 0; i < typeParams.Count; i++)
                map[typeParams[i].Name] = shardArgs[i];
        }
        return map;
    }

    public static List<ShardType> IrTypesToShardTypes(IReadOnlyList<IrType> types) =>
        types.Select(IrTypeToShardType).ToList();

    public static ShardType IrTypeToShardType(IrType type) => type switch
    {
        IrVoidType or IrUnitType => ShardType.Void,
        IrNullType => ShardType.Null,
        IrPrimitiveType p => ShardType.Named(p.CanonicalKey),
        IrStringType => ShardType.Named("string"),
        IrStringCursorType => ShardType.Named("StringCursor"),
        IrEnumType en => ShardType.Named(en.BaseCanonicalKey),
        IrUnionType u => ShardType.Named(u.BaseCanonicalKey, typeArgs: OptionalShardArgs(u.TypeArgs)),
        IrDataType d => ShardType.Named(d.BaseCanonicalKey, typeArgs: OptionalShardArgs(d.TypeArgs)),
        IrErrorFamilyType e => ShardType.ErrorType(e.BaseCanonicalKey),
        IrInterfaceType i => ShardType.Named(i.BaseCanonicalKey, typeArgs: OptionalShardArgs(i.TypeArgs)),
        IrImplType im => SymbolTable.TryParseImplKey(im.ImplKey, out var k)
            ? ShardType.Impl(k.ImplName, k.IfaceName, typeArgs: OptionalShardArgs(im.TypeArgs))
            : ShardType.Named(im.ImplKey),
        IrRawArrayType a => ShardType.Named("std/collections#RawArray", typeArgs: [IrTypeToShardType(a.ElementType)]),
        IrOptionType o => IrTypeToShardType(o.InnerType).WrapOptional(),
        IrResultType r => ShardType.ErrorUnion(IrTypeToShardType(r.ValueType), r.ErrorType.CanonicalKey),
        IrFunctionType f => new ShardType.FunctionType(IrTypesToShardTypes(f.ParamTypes), IrTypeToShardType(f.ReturnType)),
        _ => ShardType.Unknown
    };

    private static List<ShardType>? OptionalShardArgs(IReadOnlyList<IrType> args) =>
        args.Count > 0 ? IrTypesToShardTypes(args) : null;

    public static string GetDeclKey(FunctionDecl decl) =>
        System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(decl).ToString();

    public static bool IsIntrinsicMethod(FunctionDecl method) =>
        method.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } }
        || method.Body is ExpressionBody
        {
            Expression: CallExpr
            {
                Callee: IdentifierExpr { Name: "panic" },
                Arguments: [StringLiteralExpr { Value: "DONE BY COMPILER" }]
            }
        };

    public static bool IsCompilerInterface(string key) => ModulePathHelper.ShortName(key) == "Compiler";
    public static bool IsCompilerIdentifier(string name) => name == "Compiler";
}
