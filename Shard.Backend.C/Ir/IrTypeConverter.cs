using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir;

/// <summary>
/// Converts semantic <see cref="ShardType"/> / AST <see cref="TypeRef"/> nodes into concrete
/// monomorphized <see cref="IrType"/> instances.
/// </summary>
public static class IrTypeConverter
{
    public static IrOptionType MakeOption(IrType innerType, bool forceStruct = false)
    {
        bool canBeBare = !forceStruct
            && !innerType.IsNullable
            && innerType is not IrOptionType
            && innerType is IrStringType or IrDataType or IrInterfaceType or IrImplType or IrRawArrayType
            or IrFunctionType;
        string prefix = canBeBare ? "nopt" : "opt";
        string mangled = IrMangler.MangleTypeName(prefix, innerType.CanonicalKey);
        return new IrOptionType(innerType, mangled, canBeBare);
    }

    public static IrResultType MakeResult(IrType valueType, IrType errorType)
    {
        var normalizedValue = valueType is IrVoidType ? IrType.Unit : valueType;
        string key = $"{normalizedValue.CanonicalKey} or {errorType.CanonicalKey}";
        return new IrResultType(normalizedValue, errorType, IrMangler.MangleTypeName("res", key));
    }

    public static IrRawArrayType MakeRawArray(IrType elementType) =>
        new(elementType, IrMangler.MangleTypeName("arr", elementType.CanonicalKey));

    public static IrFunctionType MakeFunction(IReadOnlyList<IrType> paramTypes, IrType returnType, bool isScoped)
    {
        string prefix = isScoped ? "fnp" : "clo";
        string key = $"({string.Join(", ", paramTypes.Select(p => p.CanonicalKey))}) -> {returnType.CanonicalKey}";
        return new IrFunctionType(paramTypes, returnType, isScoped, IrMangler.MangleTypeName(prefix, key));
    }

    public static IrDataType MakeData(string canonicalKey, IReadOnlyList<IrType> typeArgs) =>
        new(canonicalKey, typeArgs, IrMangler.MangleTypeName("data", canonicalKey, typeArgs));

    public static IrErrorFamilyType MakeError(string canonicalKey, ISymbolTable symbols) =>
        new(canonicalKey, IrMangler.MangleTypeName("err", canonicalKey), ErrorDeclHasRefFields(canonicalKey, symbols, new HashSet<string>(StringComparer.Ordinal)));

    public static IrEnumType MakeEnum(string canonicalKey, ISymbolTable symbols)
    {
        if (symbols.Enums.TryGetValue(canonicalKey, out var en))
        {
            bool isString = en.ValueType is { Name: "string" };
            IrType backing;
            if (en.ValueType is null || isString)
                backing = en.Variants.Count > 256 ? IrType.UInt16 : IrType.UInt8;
            else
                backing = FromTypeRef(en.ValueType, null, symbols, defaultFunctionScoped: false);
            return new IrEnumType(canonicalKey, IrMangler.MangleTypeName("enum", canonicalKey), backing, isString);
        }
        return new IrEnumType(canonicalKey, IrMangler.MangleTypeName("enum", canonicalKey), IrType.UInt8, false);
    }

    public static IrUnionType MakeUnion(string canonicalKey, IReadOnlyList<IrType> typeArgs, ISymbolTable symbols)
    {
        bool isHeap = IsUnionDirectlyRecursive(canonicalKey, symbols);
        bool hasRef = isHeap || typeArgs.Any(a => a.ContainsRef) || UnionDeclHasRefFields(canonicalKey, symbols, new HashSet<string>(StringComparer.Ordinal));
        return new IrUnionType(canonicalKey, typeArgs, IrMangler.MangleTypeName("union", canonicalKey, typeArgs), isHeap, hasRef);
    }

    /// <summary>
    /// Reconstructs a concrete <see cref="IrType"/> from its canonical key as recorded in <c>.smeta</c> link requests.
    /// </summary>
    public static IrType? FromCanonicalKey(string canonicalKey, ISymbolTable symbols)
    {
        if (string.IsNullOrWhiteSpace(canonicalKey))
            return null;

        string key = canonicalKey.Trim();
        int orIdx = FindTopLevelOrSeparator(key);
        if (orIdx > 0)
        {
            var valT = FromCanonicalKey(key[..orIdx], symbols);
            var errT = FromCanonicalKey(key[(orIdx + 4)..], symbols);
            return valT is not null && errT is not null ? MakeResult(valT, errT) : null;
        }
        if (key.EndsWith('?'))
        {
            var inner = FromCanonicalKey(key[..^1], symbols);
            return inner is not null ? MakeOption(inner) : null;
        }

        switch (key)
        {
            case "int8": return IrType.Int8;
            case "int16": return IrType.Int16;
            case "int32": return IrType.Int32;
            case "int" or "int64": return IrType.Int64;
            case "uint8" or "byte": return IrType.UInt8;
            case "uint16": return IrType.UInt16;
            case "uint32": return IrType.UInt32;
            case "uint64": return IrType.UInt64;
            case "double": return IrType.Double;
            case "bool": return IrType.Bool;
            case "char": return IrType.Char;
            case "string": return IrType.String;
            case "void": return IrType.Void;
            case "unit": return IrType.Unit;
        }

        var (baseName, argStrs) = SymbolTable.ParseGenericKey(key);
        var args = new List<IrType>(argStrs.Count);
        foreach (var argStr in argStrs)
        {
            var parsed = FromCanonicalKey(argStr, symbols);
            if (parsed is null)
                return null;
            args.Add(parsed);
        }

        if (symbols.IsRawArrayName(baseName) && args.Count == 1)
            return MakeRawArray(args[0]);
        if (symbols.DataTypes.ContainsKey(baseName))
            return MakeData(baseName, args);
        if (symbols.Interfaces.ContainsKey(baseName))
            return MakeInterface(baseName, args);
        if (symbols.Unions.ContainsKey(baseName))
            return MakeUnion(baseName, args, symbols);
        if (symbols.Enums.ContainsKey(baseName))
            return MakeEnum(baseName, symbols);
        if (symbols.Errors.ContainsKey(baseName))
            return MakeError(baseName, symbols);
        if (symbols.Implementations.ContainsKey(baseName))
            return new IrImplType(baseName, args, IrMangler.MangleTypeName("impl", baseName, args));
        return null;
    }

    private static int FindTopLevelOrSeparator(string key)
    {
        int depth = 0;
        for (int i = 0; i <= key.Length - 4; i++)
        {
            char c = key[i];
            if (c is '<' or '(') depth++;
            else if (c is '>' or ')') depth--;
            else if (depth == 0 && key.AsSpan(i, 4).SequenceEqual(" or "))
                return i;
        }
        return -1;
    }

    public static bool IsUnionDirectlyRecursive(string unionKey, ISymbolTable symbols)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        return CanUnionReach(unionKey, unionKey, symbols, visited);
    }

    private static bool CanUnionReach(string cur, string target, ISymbolTable symbols, HashSet<string> visited)
    {
        if (!symbols.Unions.TryGetValue(cur, out var u))
            return false;
        foreach (var v in u.Variants)
        {
            foreach (var f in v.Fields)
            {
                var ft = ShardType.FromTypeRef(f.Type, symbols);
                if (ft is ShardType.NamedType n && symbols.Unions.ContainsKey(n.Name))
                {
                    if (n.Name == target || (visited.Add(n.Name) && CanUnionReach(n.Name, target, symbols, visited)))
                        return true;
                }
            }
        }
        return false;
    }

    public static IrInterfaceType MakeInterface(string canonicalKey, IReadOnlyList<IrType> typeArgs) =>
        new(canonicalKey, typeArgs, IrMangler.MangleTypeName("iface", canonicalKey, typeArgs));

    public static IrImplType MakeImpl(string implKey, IReadOnlyList<IrType> typeArgs) =>
        new(implKey, typeArgs, IrMangler.MangleTypeName("impl", implKey, typeArgs));

    public static IrType FromTypeRef(
        TypeRef? typeRef,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        ISymbolTable symbols,
        bool defaultFunctionScoped = true)
    {
        if (typeRef is null)
            return IrType.Void;
        return FromShardType(ShardType.FromTypeRef(typeRef, symbols), typeMap, symbols, defaultFunctionScoped);
    }

    public static IrType FromShardType(
        ShardType type,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        ISymbolTable symbols,
        bool defaultFunctionScoped = true)
    {
        var substituted = typeMap is { Count: > 0 }
            ? GenericTypeSubstitution.Substitute(type, typeMap)
            : type;
        bool effectiveScoped = defaultFunctionScoped && type is ShardType.FunctionType;
        return ConvertConcrete(substituted, symbols, effectiveScoped);
    }

    public static bool ContainsUnboundTypeParam(ShardType type, ISymbolTable symbols) => type switch
    {
        ShardType.NamedType n =>
            (!symbols.IsKnownType(n.Name) && !SymbolTable.TryParseImplKey(n.Name, out _))
            || (n.TypeArgs is { Count: > 0 } args && args.Any(a => ContainsUnboundTypeParam(a, symbols))),
        ShardType.ImplType i => i.TypeArgs is { Count: > 0 } args && args.Any(a => ContainsUnboundTypeParam(a, symbols)),
        ShardType.ErrorUnionType u => ContainsUnboundTypeParam(u.ValueType, symbols),
        ShardType.FunctionType f => f.ParamTypes.Any(p => ContainsUnboundTypeParam(p, symbols))
            || ContainsUnboundTypeParam(f.ReturnType, symbols),
        _ => false
    };

    private static IrType ConvertConcrete(ShardType type, ISymbolTable symbols, bool defaultFunctionScoped) => type switch
    {
        ShardType.VoidType or ShardType.NeverType or ShardType.UnknownType => IrType.Void,
        ShardType.NullType => IrType.Null,
        ShardType.ErrorFamilyType err => MakeError(err.Name, symbols),
        ShardType.ErrorVariantType variant => MakeError(variant.ErrorName, symbols),
        ShardType.ErrorUnionType union => MakeResult(
            ConvertConcrete(union.ValueType, symbols, defaultFunctionScoped),
            MakeError(union.ErrorTypeName, symbols)),
        ShardType.FunctionType fn => WrapNullableDepth(
            MakeFunction(
                fn.ParamTypes.Select(p => ConvertConcrete(p, symbols, defaultFunctionScoped: true)).ToList(),
                ConvertConcrete(fn.ReturnType, symbols, defaultFunctionScoped: false),
                defaultFunctionScoped),
            fn.Depth),
        ShardType.ImplType impl => WrapNullableDepth(
            MakeImpl(
                SymbolTable.ImplKey(impl.ImplName, impl.InterfaceName),
                ConvertTypeArgs(impl.TypeArgs, symbols)),
            impl.Depth),
        ShardType.NamedType named => ConvertNamed(named, symbols, defaultFunctionScoped),
        ShardType.UnionVariantType uv => MakeUnion(uv.UnionName, ConvertTypeArgs(uv.TypeArgs, symbols), symbols),
        _ => IrType.Void
    };

    private static List<IrType> ConvertTypeArgs(IReadOnlyList<ShardType>? typeArgs, ISymbolTable symbols) =>
        typeArgs is { Count: > 0 }
            ? typeArgs.Select(a => ConvertConcrete(a, symbols, defaultFunctionScoped: false)).ToList()
            : [];

    private static IrType ConvertNamed(ShardType.NamedType named, ISymbolTable symbols, bool defaultFunctionScoped)
    {
        if (named.Name == "void" && named.Depth == 0)
            return IrType.Void;

        IrType core;
        if (named.TypeArgs is null or { Count: 0 })
        {
            core = ConvertSimpleNamed(named.Name, symbols);
        }
        else if (symbols.IsRawArrayName(named.Name) && named.TypeArgs is [var elemArg])
        {
            core = MakeRawArray(ConvertConcrete(elemArg, symbols, defaultFunctionScoped: false));
        }
        else
        {
            var args = named.TypeArgs.Select(a => ConvertConcrete(a, symbols, defaultFunctionScoped: false)).ToList();
            core = ConvertGenericNamed(named.Name, args, symbols);
        }
        return WrapNullableDepth(core, named.Depth);
    }

    private static IrType ConvertSimpleNamed(string name, ISymbolTable symbols) => name switch
    {
        "int8" => IrType.Int8,
        "int16" => IrType.Int16,
        "int32" => IrType.Int32,
        "int" or "int64" => IrType.Int64,
        "uint8" or "byte" => IrType.UInt8,
        "uint16" => IrType.UInt16,
        "uint32" => IrType.UInt32,
        "uint64" => IrType.UInt64,
        "double" => IrType.Double,
        "bool" => IrType.Bool,
        "char" => IrType.Char,
        "string" => IrType.String,
        "StringCursor" or "std/string#StringCursor" => IrType.StringCursor,
        "void" => IrType.Unit,
        _ when symbols.Enums.ContainsKey(name) => MakeEnum(name, symbols),
        _ => ConvertGenericNamed(name, [], symbols)
    };

    private static IrType ConvertGenericNamed(string name, IReadOnlyList<IrType> args, ISymbolTable symbols)
    {
        if (symbols.Unions.ContainsKey(name)) return MakeUnion(name, args, symbols);
        if (symbols.Errors.ContainsKey(name) && args.Count == 0) return MakeError(name, symbols);
        if (symbols.DataTypes.ContainsKey(name)) return MakeData(name, args);
        if (symbols.Interfaces.ContainsKey(name)) return MakeInterface(name, args);
        if (symbols.Implementations.ContainsKey(name)) return MakeImpl(name, args);
        return MakeData(name, args);
    }

    private static IrType WrapNullableDepth(IrType core, int depth)
    {
        IrType current = core;
        for (int i = 0; i < depth; i++)
            current = MakeOption(current);
        return current;
    }

    internal static bool ErrorDeclHasRefFields(string errorKey, ISymbolTable symbols, HashSet<string> visiting) =>
        symbols.Errors.TryGetValue(errorKey, out var errDecl)
        && VariantsHaveRefFields(errorKey, errDecl.Variants, symbols, visiting);

    internal static bool UnionDeclHasRefFields(string unionKey, ISymbolTable symbols, HashSet<string> visiting) =>
        symbols.Unions.TryGetValue(unionKey, out var uDecl)
        && VariantsHaveRefFields(unionKey, uDecl.Variants, symbols, visiting);

    private static bool VariantsHaveRefFields(
        string key,
        IReadOnlyList<ErrorVariantDecl> variants,
        ISymbolTable symbols,
        HashSet<string> visiting)
    {
        if (!visiting.Add(key))
            return false;
        try
        {
            return variants.Any(v => v.Fields.Any(f =>
                ShardTypeContainsRef(ShardType.FromTypeRef(f.Type, symbols), symbols, visiting)));
        }
        finally
        {
            visiting.Remove(key);
        }
    }

    private static bool ShardTypeContainsRef(ShardType type, ISymbolTable symbols, HashSet<string> visiting) => type switch
    {
        ShardType.NamedType n => NamedShardTypeContainsRef(n, symbols, visiting),
        ShardType.ImplType or ShardType.FunctionType => true,
        ShardType.ErrorFamilyType e => ErrorDeclHasRefFields(e.Name, symbols, visiting),
        ShardType.ErrorVariantType v => ErrorDeclHasRefFields(v.ErrorName, symbols, visiting),
        ShardType.ErrorUnionType u => ShardTypeContainsRef(u.ValueType, symbols, visiting)
            || ErrorDeclHasRefFields(u.ErrorTypeName, symbols, visiting),
        _ => false
    };

    private static bool NamedShardTypeContainsRef(ShardType.NamedType n, ISymbolTable symbols, HashSet<string> visiting)
    {
        bool noArgs = n.TypeArgs is null or { Count: 0 };
        if (noArgs && (NumericTypes.IsValuePrimitive(n.Name) || n.Name is "void" or "StringCursor" or "std/string#StringCursor"))
            return false;
        if (n.Name == "string")
            return true;
        if (symbols.Enums.ContainsKey(n.Name))
            return false;
        if (symbols.Unions.ContainsKey(n.Name))
            return UnionDeclHasRefFields(n.Name, symbols, visiting);
        if (symbols.Errors.ContainsKey(n.Name))
            return ErrorDeclHasRefFields(n.Name, symbols, visiting);
        return true;
    }

    public static string FormatTypeNameForDisplay(IrType type) => type.DisplayName;
}
