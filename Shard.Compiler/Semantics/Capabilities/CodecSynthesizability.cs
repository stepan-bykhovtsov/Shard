using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Capabilities;

internal enum CodecTargetKind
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

internal sealed record CodecTargetInfo(
    CodecTargetKind Kind,
    ShardType TargetType,
    ShardType? InnerOrKeyType = null,
    ShardType? ValueType = null,
    DataDecl? DataDecl = null,
    IReadOnlyDictionary<string, ShardType>? DataTypeMap = null,
    EnumDecl? EnumDecl = null,
    UnionDecl? UnionDecl = null);

/// <summary>
/// Resolves whether structural <c>Encode&lt;T&gt;</c> / <c>Decode&lt;T&gt;</c> capabilities
/// can be synthesized by the compiler without runtime reflection.
/// </summary>
internal static class CodecSynthesizability
{
    public static bool IsCodecCapabilityName(string capName) =>
        ModulePathHelper.ShortName(capName) is "Encode" or "Decode";

    public static bool TryResolveSynthesizableCodecKey(string capabilityKey, ISymbolTable symbols)
    {
        var (capName, capArgs) = SymbolTable.ParseGenericKey(capabilityKey);
        string shortCap = ModulePathHelper.ShortName(capName);
        if (shortCap is not ("Encode" or "Decode") || capArgs.Count != 1 || !symbols.Interfaces.ContainsKey(capName))
            return false;

        if (!TryResolveCodecInterfaces(isDecode: shortCap == "Decode", symbols))
            return false;

        var targetType = AmbientCapabilities.ParseSimpleTypeKey(capArgs[0], symbols);
        if (targetType is null)
            return false;

        return CanSynthesizeType(targetType, isDecode: shortCap == "Decode", symbols, new HashSet<string>(StringComparer.Ordinal));
    }

    public static bool CanSynthesizeForData(string canonicalDataKey, bool isDecode, ISymbolTable symbols) =>
        CanSynthesizeNonGeneric(
            canonicalDataKey,
            isDecode,
            symbols,
            symbols.DataTypes.TryGetValue(canonicalDataKey, out var d) && d.TypeParams is not { Count: > 0 });

    public static bool CanSynthesizeForUnion(string canonicalUnionKey, bool isDecode, ISymbolTable symbols) =>
        CanSynthesizeNonGeneric(
            canonicalUnionKey,
            isDecode,
            symbols,
            symbols.Unions.TryGetValue(canonicalUnionKey, out var u) && u.TypeParams is not { Count: > 0 });

    private static bool CanSynthesizeNonGeneric(string key, bool isDecode, ISymbolTable symbols, bool existsAndNonGeneric) =>
        existsAndNonGeneric
        && TryResolveCodecInterfaces(isDecode, symbols)
        && CanSynthesizeType(ShardType.Named(key), isDecode, symbols, new HashSet<string>(StringComparer.Ordinal));

    public static CodecTargetInfo? ResolveTarget(ShardType targetType, bool isDecode, ISymbolTable symbols)
    {
        if (targetType is not ShardType.NamedType named)
            return null;

        if (named.IsNullable)
            return new CodecTargetInfo(CodecTargetKind.Nullable, named, InnerOrKeyType: named.AsNonNullable());

        if (named.TypeArgs is null or { Count: 0 } && AmbientCapabilities.PrimitiveTypes.Contains(named.Name))
            return new CodecTargetInfo(CodecTargetKind.Primitive, named);

        if (symbols.Enums.TryGetValue(named.Name, out var enumDecl))
            return new CodecTargetInfo(CodecTargetKind.Enum, named, EnumDecl: enumDecl);

        if (symbols.Unions.TryGetValue(named.Name, out var unionDecl))
        {
            int expectedArity = unionDecl.TypeParams?.Count ?? 0;
            var actualArgs = named.TypeArgs ?? [];
            if (actualArgs.Count != expectedArity)
                return null;
            IReadOnlyDictionary<string, ShardType>? typeMap = expectedArity > 0
                ? GenericTypeSubstitution.BuildTypeMap(unionDecl.TypeParams!, actualArgs)
                : null;
            return new CodecTargetInfo(CodecTargetKind.Union, named, UnionDecl: unionDecl, DataTypeMap: typeMap);
        }

        if (symbols.DataTypes.TryGetValue(named.Name, out var dataDecl))
        {
            int expectedArity = dataDecl.TypeParams?.Count ?? 0;
            var actualArgs = named.TypeArgs ?? [];
            if (actualArgs.Count != expectedArity)
                return null;

            IReadOnlyDictionary<string, ShardType>? typeMap = expectedArity > 0
                ? GenericTypeSubstitution.BuildTypeMap(dataDecl.TypeParams!, actualArgs)
                : null;
            return new CodecTargetInfo(CodecTargetKind.Data, named, DataDecl: dataDecl, DataTypeMap: typeMap);
        }

        return ResolveCollectionTarget(named, isDecode, symbols);
    }

    public static ImplementationDecl? FindDefaultCollectionImpl(string ifaceKey, ISymbolTable symbols)
    {
        string shortIface = ModulePathHelper.ShortName(ifaceKey);
        string preferredImplShort = shortIface switch
        {
            "List" => "Array",
            "Set" => "Hash",
            "Map" => "HashMap",
            _ => ""
        };

        ImplementationDecl? fallback = null;
        foreach (var (key, impl) in symbols.Implementations)
        {
            if (!SymbolTable.TryParseImplKey(key, out var parsed))
                continue;
            if (parsed.IfaceName != ifaceKey || impl.ConstructorParams.Count != 0)
                continue;

            if (ModulePathHelper.ShortName(parsed.ImplName) == preferredImplShort)
                return impl;
            fallback ??= impl;
        }
        return fallback;
    }

    private static CodecTargetInfo? ResolveCollectionTarget(ShardType.NamedType named, bool isDecode, ISymbolTable symbols)
    {
        string? listKey = symbols.FindBuiltinInterfaceKey("List");
        string? setKey = symbols.FindBuiltinInterfaceKey("Set");
        string? mapKey = symbols.FindBuiltinInterfaceKey("Map");

        if (isDecode)
        {
            if (listKey is not null && named.Name == listKey && named.TypeArgs is [var listElem]
                && FindDefaultCollectionImpl(listKey, symbols) is not null)
            {
                return new CodecTargetInfo(CodecTargetKind.List, named, InnerOrKeyType: listElem);
            }

            if (setKey is not null && named.Name == setKey && named.TypeArgs is [var setElem]
                && FindDefaultCollectionImpl(setKey, symbols) is not null)
            {
                return new CodecTargetInfo(CodecTargetKind.Set, named, InnerOrKeyType: setElem);
            }

            if (mapKey is not null && named.Name == mapKey && named.TypeArgs is [var mapK, var mapV]
                && FindDefaultCollectionImpl(mapKey, symbols) is not null)
            {
                return new CodecTargetInfo(CodecTargetKind.Map, named, InnerOrKeyType: mapK, ValueType: mapV);
            }

            return null;
        }

        if (listKey is not null)
        {
            var matches = GenericTypeSubstitution.FindInterfaceInstantiations(named, listKey, symbols);
            if (matches.Count == 1 && matches[0].TypeArgs is [var listElem])
                return new CodecTargetInfo(CodecTargetKind.List, named, InnerOrKeyType: listElem);
        }

        if (mapKey is not null)
        {
            var matches = GenericTypeSubstitution.FindInterfaceInstantiations(named, mapKey, symbols);
            if (matches.Count == 1 && matches[0].TypeArgs is [var mapK, var mapV])
                return new CodecTargetInfo(CodecTargetKind.Map, named, InnerOrKeyType: mapK, ValueType: mapV);
        }

        if (setKey is not null)
        {
            var matches = GenericTypeSubstitution.FindInterfaceInstantiations(named, setKey, symbols);
            if (matches.Count == 1 && matches[0].TypeArgs is [var setElem])
                return new CodecTargetInfo(CodecTargetKind.Set, named, InnerOrKeyType: setElem);
        }

        if (symbols.FindBuiltinInterfaceKey("Iterable") is { } iterKey)
        {
            var matches = GenericTypeSubstitution.FindInterfaceInstantiations(named, iterKey, symbols);
            if (matches.Count == 1 && matches[0].TypeArgs is [var iterElem])
                return new CodecTargetInfo(CodecTargetKind.Iterable, named, InnerOrKeyType: iterElem);
        }

        return null;
    }

    private static bool CanSynthesizeType(ShardType type, bool isDecode, ISymbolTable symbols, HashSet<string> visiting)
    {
        if (type is not ShardType.NamedType named)
            return false;

        if (!named.IsNullable && !symbols.IsKnownType(named.Name))
            return false;

        var info = ResolveTarget(named, isDecode, symbols);
        if (info is null)
            return false;

        return info.Kind switch
        {
            CodecTargetKind.Primitive => true,
            CodecTargetKind.Enum => true,
            CodecTargetKind.Nullable => info.InnerOrKeyType is not null
                && !info.InnerOrKeyType.IsNullableType
                && CanSynthesizeType(info.InnerOrKeyType, isDecode, symbols, visiting),
            CodecTargetKind.Data => CanSynthesizeData(named, info, isDecode, symbols, visiting),
            CodecTargetKind.Union => CanSynthesizeUnion(named, info, isDecode, symbols, visiting),
            CodecTargetKind.List or CodecTargetKind.Iterable => info.InnerOrKeyType is not null
                && CanSynthesizeType(info.InnerOrKeyType, isDecode, symbols, visiting),
            CodecTargetKind.Set => info.InnerOrKeyType is not null
                && CanSynthesizeType(info.InnerOrKeyType, isDecode, symbols, visiting)
                && (!isDecode || HasAmbientEqAndHash(info.InnerOrKeyType, symbols)),
            CodecTargetKind.Map => info.InnerOrKeyType is not null && info.ValueType is not null
                && CanSynthesizeType(info.InnerOrKeyType, isDecode, symbols, visiting)
                && CanSynthesizeType(info.ValueType, isDecode, symbols, visiting)
                && (!isDecode || HasAmbientEqAndHash(info.InnerOrKeyType, symbols)),
            _ => false
        };
    }

    private static bool CanSynthesizeData(
        ShardType.NamedType named,
        CodecTargetInfo info,
        bool isDecode,
        ISymbolTable symbols,
        HashSet<string> visiting) =>
        info.DataDecl is { } dataDecl
        && CanSynthesizeFields(named, dataDecl.Fields.Select(f => f.Type), info.DataTypeMap, isDecode, symbols, visiting);

    private static bool CanSynthesizeUnion(
        ShardType.NamedType named,
        CodecTargetInfo info,
        bool isDecode,
        ISymbolTable symbols,
        HashSet<string> visiting) =>
        info.UnionDecl is { } unionDecl
        && CanSynthesizeFields(named, unionDecl.Variants.SelectMany(v => v.Fields).Select(f => f.Type), info.DataTypeMap, isDecode, symbols, visiting);

    private static bool CanSynthesizeFields(
        ShardType.NamedType named,
        IEnumerable<TypeRef> fieldTypes,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        bool isDecode,
        ISymbolTable symbols,
        HashSet<string> visiting)
    {
        string key = named.AsReadOnly().ToCapabilityKey();
        if (!visiting.Add(key))
            return true;

        try
        {
            foreach (var rawType in fieldTypes)
            {
                var fieldType = ShardType.FromTypeRef(rawType, symbols).AsReadOnly();
                if (typeMap is { Count: > 0 })
                    fieldType = GenericTypeSubstitution.Substitute(fieldType, typeMap);
                if (!CanSynthesizeType(fieldType, isDecode, symbols, visiting))
                    return false;
            }
            return true;
        }
        finally
        {
            visiting.Remove(key);
        }
    }

    private static bool HasAmbientEqAndHash(ShardType keyType, ISymbolTable symbols)
    {
        var nonNull = keyType.AsNonNullable().AsReadOnly();
        if (nonNull is not ShardType.NamedType named)
            return false;

        if (named.TypeArgs is null or { Count: 0 } && AmbientCapabilities.PrimitiveTypes.Contains(named.Name))
            return symbols.FindBuiltinInterfaceKey("Eq") is not null && symbols.FindBuiltinInterfaceKey("Hash") is not null;

        if (symbols.Enums.ContainsKey(named.Name))
            return symbols.FindBuiltinInterfaceKey("Eq") is not null && symbols.FindBuiltinInterfaceKey("Hash") is not null;

        if (symbols.Unions.TryGetValue(named.Name, out var unionDecl))
        {
            int expectedArity = unionDecl.TypeParams?.Count ?? 0;
            if ((named.TypeArgs?.Count ?? 0) != expectedArity)
                return false;
            return symbols.FindBuiltinInterfaceKey("Eq") is not null && symbols.FindBuiltinInterfaceKey("Hash") is not null;
        }

        if (symbols.DataTypes.TryGetValue(named.Name, out var dataDecl))
        {
            int expectedArity = dataDecl.TypeParams?.Count ?? 0;
            if ((named.TypeArgs?.Count ?? 0) != expectedArity)
                return false;
            return symbols.FindBuiltinInterfaceKey("Eq") is not null && symbols.FindBuiltinInterfaceKey("Hash") is not null;
        }

        return symbols.Errors.ContainsKey(named.Name)
            && symbols.FindBuiltinInterfaceKey("Eq") is not null
            && symbols.FindBuiltinInterfaceKey("Hash") is not null;
    }

    public static string? FindBuiltinErrorKey(ISymbolTable symbols, string shortName) =>
        symbols.Errors.ContainsKey(shortName)
            ? shortName
            : symbols.Errors.Keys.FirstOrDefault(k => ModulePathHelper.ShortName(k) == shortName);

    private static bool TryResolveCodecInterfaces(bool isDecode, ISymbolTable symbols) =>
        isDecode
            ? symbols.FindBuiltinInterfaceKey("Decoder") is not null
                && symbols.FindBuiltinInterfaceKey("StructDecoder") is not null
                && symbols.FindBuiltinInterfaceKey("SeqDecoder") is not null
                && symbols.FindBuiltinInterfaceKey("MapDecoder") is not null
                && FindBuiltinErrorKey(symbols, "DecodeError") is not null
            : symbols.FindBuiltinInterfaceKey("Encoder") is not null
                && symbols.FindBuiltinInterfaceKey("StructEncoder") is not null
                && symbols.FindBuiltinInterfaceKey("SeqEncoder") is not null
                && symbols.FindBuiltinInterfaceKey("MapEncoder") is not null;
}
