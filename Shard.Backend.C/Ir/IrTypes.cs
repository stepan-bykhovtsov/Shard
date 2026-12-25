using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir;

/// <summary>
/// Primitive scalar kinds in the C11 backend IR.
/// </summary>
public enum IrPrimitiveKind
{
    Int8,
    Int16,
    Int32,
    Int64,
    UInt8,
    UInt16,
    UInt32,
    UInt64,
    Double,
    Bool,
    Char,
    Void
}

/// <summary>
/// Concrete monomorphized type model for the Shard C11 backend.
/// Every generic parameter is substituted before an <see cref="IrType"/> is constructed.
/// </summary>
public abstract record IrType(string MangledName)
{
    public static readonly IrVoidType Void = IrVoidType.Instance;
    public static readonly IrUnitType Unit = IrUnitType.Instance;
    public static readonly IrNullType Null = IrNullType.Instance;
    public static readonly IrPrimitiveType Int8 = new(IrPrimitiveKind.Int8);
    public static readonly IrPrimitiveType Int16 = new(IrPrimitiveKind.Int16);
    public static readonly IrPrimitiveType Int32 = new(IrPrimitiveKind.Int32);
    public static readonly IrPrimitiveType Int64 = new(IrPrimitiveKind.Int64);
    public static readonly IrPrimitiveType UInt8 = new(IrPrimitiveKind.UInt8);
    public static readonly IrPrimitiveType UInt16 = new(IrPrimitiveKind.UInt16);
    public static readonly IrPrimitiveType UInt32 = new(IrPrimitiveKind.UInt32);
    public static readonly IrPrimitiveType UInt64 = new(IrPrimitiveKind.UInt64);
    public static readonly IrPrimitiveType Double = new(IrPrimitiveKind.Double);
    public static readonly IrPrimitiveType Bool = new(IrPrimitiveKind.Bool);
    public static readonly IrPrimitiveType Char = new(IrPrimitiveKind.Char);
    public static readonly IrStringType String = IrStringType.Instance;
    public static readonly IrStringCursorType StringCursor = IrStringCursorType.Instance;

    public abstract string CanonicalKey { get; }
    public virtual string DisplayName => CanonicalKey;

    /// <summary>
    /// True when values of this type are heap pointers governed by <c>ShardRcHeader</c>
    /// (atomic RC for <see cref="IrStringType"/>, non-atomic RC + CC for cyclic objects).
    /// </summary>
    public abstract bool IsRefCounted { get; }

    public virtual bool IsString => false;
    public abstract bool IsValueType { get; }

    /// <summary>
    /// True for a single heap pointer (RC object pointer) rather than a struct or fat pointer.
    /// </summary>
    public virtual bool IsPointerType => false;

    /// <summary>
    /// True for a two-word fat pointer (<see cref="IrInterfaceType"/> or scoped <see cref="IrFunctionType"/>).
    /// </summary>
    public virtual bool IsFatPointer => false;

    /// <summary>
    /// True when an <see cref="IrOptionType"/> represents a flat single-nullable reference or fat pointer
    /// using <c>NULL</c> (or <c>data == NULL</c> / <c>fn == NULL</c>) as <c>None</c>.
    /// False for value types and nested <c>T??</c> / <c>Option&lt;Option&lt;U&gt;&gt;</c>, which use an explicit
    /// <c>{ bool has_value; T value; }</c> struct to preserve <c>Some(null) != None</c>.
    /// </summary>
    public virtual bool IsBareNullableRef { get; init; }

    /// <summary>
    /// True when copying or dropping a value of this type requires retaining/releasing at least one RC reference.
    /// </summary>
    public abstract bool ContainsRef { get; }

    public virtual bool IsNullable => false;

    internal static bool TypeListEquals(IReadOnlyList<IrType> a, IReadOnlyList<IrType> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!a[i].Equals(b[i]))
                return false;
        }
        return true;
    }

    internal static int HashTypeList(IReadOnlyList<IrType> list)
    {
        var hash = new HashCode();
        hash.Add(list.Count);
        foreach (var item in list)
            hash.Add(item);
        return hash.ToHashCode();
    }

    internal static string FormatArgsKey(IReadOnlyList<IrType> args) =>
        args.Count == 0 ? "" : $"<{string.Join(", ", args.Select(a => a.CanonicalKey))}>";

    internal static string FormatArgsDisplay(IReadOnlyList<IrType> args) =>
        args.Count == 0 ? "" : $"<{string.Join(", ", args.Select(a => a.DisplayName))}>";
}

public sealed record IrVoidType : IrType
{
    public static readonly IrVoidType Instance = new();
    private IrVoidType() : base("void") { }

    public override string CanonicalKey => "void";
    public override bool IsRefCounted => false;
    public override bool IsValueType => true;
    public override bool ContainsRef => false;
}

public sealed record IrUnitType : IrType
{
    public static readonly IrUnitType Instance = new();
    private IrUnitType() : base("sh_unit") { }

    public override string CanonicalKey => "unit";
    public override string DisplayName => "void";
    public override bool IsRefCounted => false;
    public override bool IsValueType => true;
    public override bool ContainsRef => false;
}

public sealed record IrNullType : IrType
{
    public static readonly IrNullType Instance = new();
    private IrNullType() : base("sh_null") { }

    public override string CanonicalKey => "null";
    public override bool IsRefCounted => false;
    public override bool IsValueType => true;
    public override bool IsNullable => true;
    public override bool IsBareNullableRef { get; init; } = true;
    public override bool ContainsRef => false;
}

public sealed record IrPrimitiveType(IrPrimitiveKind Kind) : IrType(Kind switch
{
    IrPrimitiveKind.Int8 => "int8_t",
    IrPrimitiveKind.Int16 => "int16_t",
    IrPrimitiveKind.Int32 => "int32_t",
    IrPrimitiveKind.Int64 => "int64_t",
    IrPrimitiveKind.UInt8 => "uint8_t",
    IrPrimitiveKind.UInt16 => "uint16_t",
    IrPrimitiveKind.UInt32 => "uint32_t",
    IrPrimitiveKind.UInt64 => "uint64_t",
    IrPrimitiveKind.Double => "double",
    IrPrimitiveKind.Bool => "bool",
    IrPrimitiveKind.Char => "uint32_t",
    IrPrimitiveKind.Void => "void",
    _ => "void"
})
{
    public override string CanonicalKey => Kind switch
    {
        IrPrimitiveKind.Int8 => "int8",
        IrPrimitiveKind.Int16 => "int16",
        IrPrimitiveKind.Int32 => "int32",
        IrPrimitiveKind.Int64 => "int",
        IrPrimitiveKind.UInt8 => "uint8",
        IrPrimitiveKind.UInt16 => "uint16",
        IrPrimitiveKind.UInt32 => "uint32",
        IrPrimitiveKind.UInt64 => "uint64",
        IrPrimitiveKind.Double => "double",
        IrPrimitiveKind.Bool => "bool",
        IrPrimitiveKind.Char => "char",
        IrPrimitiveKind.Void => "void",
        _ => "void"
    };

    public override bool IsRefCounted => false;
    public override bool IsValueType => true;
    public override bool ContainsRef => false;
}

public sealed record IrStringType : IrType
{
    public static readonly IrStringType Instance = new();
    private IrStringType() : base("sh_string") { }

    public override string CanonicalKey => "string";
    public override bool IsRefCounted => true;
    public override bool IsString => true;
    public override bool IsValueType => false;
    public override bool IsPointerType => true;
    public override bool ContainsRef => true;
}

public sealed record IrStringCursorType : IrType
{
    public static readonly IrStringCursorType Instance = new();
    private IrStringCursorType() : base("ShardStrCursor") { }

    public override string CanonicalKey => "StringCursor";
    public override bool IsRefCounted => false;
    public override bool IsValueType => true;
    public override bool ContainsRef => false;
}

public sealed record IrEnumType(
    string BaseCanonicalKey,
    string MangledName,
    IrType BackingType,
    bool IsStringEnum) : IrType(MangledName)
{
    public override string CanonicalKey => BaseCanonicalKey;
    public override string DisplayName => ModulePathHelper.ShortName(BaseCanonicalKey);
    public override bool IsRefCounted => false;
    public override bool IsValueType => true;
    public override bool ContainsRef => false;

    public bool Equals(IrEnumType? other) =>
        other is not null && BaseCanonicalKey == other.BaseCanonicalKey;

    public override int GetHashCode() => HashCode.Combine(typeof(IrEnumType), BaseCanonicalKey);
}

public sealed record IrUnionType(
    string BaseCanonicalKey,
    IReadOnlyList<IrType> TypeArgs,
    string MangledName,
    bool IsHeap,
    bool HasRefFields) : IrType(MangledName)
{
    public override string CanonicalKey => $"{BaseCanonicalKey}{FormatArgsKey(TypeArgs)}";
    public override string DisplayName => $"{ModulePathHelper.ShortName(BaseCanonicalKey)}{FormatArgsDisplay(TypeArgs)}";
    public override bool IsRefCounted => IsHeap;
    public override bool IsValueType => !IsHeap;
    public override bool IsPointerType => IsHeap;
    public override bool ContainsRef => IsHeap || HasRefFields;

    public bool Equals(IrUnionType? other) =>
        other is not null
        && BaseCanonicalKey == other.BaseCanonicalKey
        && TypeListEquals(TypeArgs, other.TypeArgs);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(typeof(IrUnionType));
        hash.Add(BaseCanonicalKey);
        hash.Add(HashTypeList(TypeArgs));
        return hash.ToHashCode();
    }
}

public sealed record IrDataType(
    string BaseCanonicalKey,
    IReadOnlyList<IrType> TypeArgs,
    string MangledName) : IrType(MangledName)
{
    public override string CanonicalKey => $"{BaseCanonicalKey}{FormatArgsKey(TypeArgs)}";
    public override string DisplayName => $"{ModulePathHelper.ShortName(BaseCanonicalKey)}{FormatArgsDisplay(TypeArgs)}";
    public override bool IsRefCounted => true;
    public override bool IsValueType => false;
    public override bool IsPointerType => true;
    public override bool ContainsRef => true;

    public bool Equals(IrDataType? other) =>
        other is not null
        && BaseCanonicalKey == other.BaseCanonicalKey
        && TypeListEquals(TypeArgs, other.TypeArgs);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(typeof(IrDataType));
        hash.Add(BaseCanonicalKey);
        hash.Add(HashTypeList(TypeArgs));
        return hash.ToHashCode();
    }
}

public sealed record IrErrorFamilyType(
    string BaseCanonicalKey,
    string MangledName,
    bool HasRefFields = false) : IrType(MangledName)
{
    public override string CanonicalKey => BaseCanonicalKey;
    public override string DisplayName => ModulePathHelper.ShortName(BaseCanonicalKey);
    public override bool IsRefCounted => false;
    public override bool IsValueType => true;
    public override bool ContainsRef => HasRefFields;

    public bool Equals(IrErrorFamilyType? other) =>
        other is not null && BaseCanonicalKey == other.BaseCanonicalKey;

    public override int GetHashCode() => HashCode.Combine(typeof(IrErrorFamilyType), BaseCanonicalKey);
}

public sealed record IrInterfaceType(
    string BaseCanonicalKey,
    IReadOnlyList<IrType> TypeArgs,
    string MangledName) : IrType(MangledName)
{
    public override string CanonicalKey => $"{BaseCanonicalKey}{FormatArgsKey(TypeArgs)}";
    public override string DisplayName => $"{ModulePathHelper.ShortName(BaseCanonicalKey)}{FormatArgsDisplay(TypeArgs)}";
    public override bool IsRefCounted => true;
    public override bool IsValueType => false;
    public override bool IsFatPointer => true;
    public override bool ContainsRef => true;

    public bool Equals(IrInterfaceType? other) =>
        other is not null
        && BaseCanonicalKey == other.BaseCanonicalKey
        && TypeListEquals(TypeArgs, other.TypeArgs);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(typeof(IrInterfaceType));
        hash.Add(BaseCanonicalKey);
        hash.Add(HashTypeList(TypeArgs));
        return hash.ToHashCode();
    }
}

public sealed record IrImplType(
    string ImplKey,
    IReadOnlyList<IrType> TypeArgs,
    string MangledName) : IrType(MangledName)
{
    public override string CanonicalKey => $"{ImplKey}{FormatArgsKey(TypeArgs)}";

    public override string DisplayName
    {
        get
        {
            string args = FormatArgsDisplay(TypeArgs);
            if (SymbolTable.TryParseImplKey(ImplKey, out var k))
                return $"{ModulePathHelper.ShortName(k.ImplName)}:{ModulePathHelper.ShortName(k.IfaceName)}{args}";
            return $"{ModulePathHelper.ShortName(ImplKey)}{args}";
        }
    }

    public override bool IsRefCounted => true;
    public override bool IsValueType => false;
    public override bool IsPointerType => true;
    public override bool ContainsRef => true;

    public bool Equals(IrImplType? other) =>
        other is not null
        && ImplKey == other.ImplKey
        && TypeListEquals(TypeArgs, other.TypeArgs);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(typeof(IrImplType));
        hash.Add(ImplKey);
        hash.Add(HashTypeList(TypeArgs));
        return hash.ToHashCode();
    }
}

public sealed record IrRawArrayType(
    IrType ElementType,
    string MangledName) : IrType(MangledName)
{
    public override string CanonicalKey => $"RawArray<{ElementType.CanonicalKey}>";
    public override string DisplayName => $"RawArray<{ElementType.DisplayName}>";
    public override bool IsRefCounted => true;
    public override bool IsValueType => false;
    public override bool IsPointerType => true;
    public override bool ContainsRef => true;
}

public sealed record IrOptionType(
    IrType InnerType,
    string MangledName,
    bool IsBareNullableRef) : IrType(MangledName)
{
    public override bool IsBareNullableRef { get; init; } = IsBareNullableRef;
    public override string CanonicalKey => $"{InnerType.CanonicalKey}?";
    public override string DisplayName => $"{InnerType.DisplayName}?";
    public override bool IsRefCounted => false;
    public override bool IsValueType => !IsBareNullableRef;
    public override bool IsPointerType => IsBareNullableRef && InnerType.IsPointerType;
    public override bool IsFatPointer => IsBareNullableRef && InnerType.IsFatPointer;
    public override bool IsNullable => true;
    public override bool ContainsRef => InnerType.ContainsRef;
}

public sealed record IrResultType(
    IrType ValueType,
    IrType ErrorType,
    string MangledName) : IrType(MangledName)
{
    public override string CanonicalKey => $"{ValueType.CanonicalKey} or {ErrorType.CanonicalKey}";
    public override string DisplayName => $"{ValueType.DisplayName} or {ErrorType.DisplayName}";
    public override bool IsRefCounted => false;
    public override bool IsValueType => true;
    public override bool ContainsRef => ValueType.ContainsRef || ErrorType.ContainsRef;
}

public sealed record IrFunctionType(
    IReadOnlyList<IrType> ParamTypes,
    IrType ReturnType,
    bool IsScoped,
    string MangledName) : IrType(MangledName)
{
    public override string CanonicalKey =>
        $"{(IsScoped ? "scoped " : "")}({string.Join(", ", ParamTypes.Select(p => p.CanonicalKey))}) -> {ReturnType.CanonicalKey}";

    public override string DisplayName =>
        $"({string.Join(", ", ParamTypes.Select(p => p.DisplayName))}) -> {ReturnType.DisplayName}";

    public override bool IsRefCounted => !IsScoped;
    public override bool IsValueType => IsScoped;
    public override bool IsPointerType => !IsScoped;
    public override bool IsFatPointer => IsScoped;
    public override bool ContainsRef => !IsScoped;

    public bool Equals(IrFunctionType? other) =>
        other is not null
        && IsScoped == other.IsScoped
        && ReturnType.Equals(other.ReturnType)
        && TypeListEquals(ParamTypes, other.ParamTypes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(typeof(IrFunctionType));
        hash.Add(IsScoped);
        hash.Add(ReturnType);
        hash.Add(HashTypeList(ParamTypes));
        return hash.ToHashCode();
    }
}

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

    public static bool IsUnionDirectlyRecursive(string unionKey, ISymbolTable symbols)
    {
        // DFS detecting if `unionKey` reaches itself purely through by-value union containment.
        var visited = new HashSet<string>(StringComparer.Ordinal);
        bool CanReach(string cur, string target)
        {
            if (!symbols.Unions.TryGetValue(cur, out var u))
                return false;
            foreach (var v in u.Variants)
            {
                foreach (var f in v.Fields)
                {
                    var ft = ShardType.FromTypeRef(f.Type, symbols);
                    foreach (var next in DirectUnionTargets(ft, symbols))
                    {
                        if (next == target)
                            return true;
                        if (visited.Add(next) && CanReach(next, target))
                            return true;
                    }
                }
            }
            return false;
        }
        return CanReach(unionKey, unionKey);
    }

    private static IEnumerable<string> DirectUnionTargets(ShardType type, ISymbolTable symbols)
    {
        // List/Map/Set/RawArray/interface/data/function/error are pointer/heap indirections, NOT by-value union size cycles.
        if (type is ShardType.NamedType n && symbols.Unions.ContainsKey(n.Name))
            yield return n.Name;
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

        var shardType = ShardType.FromTypeRef(typeRef, symbols);
        return FromShardType(shardType, typeMap, symbols, defaultFunctionScoped);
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
        // Only a directly written function-type parameter defaults to scoped; type parameters
        // and generic arguments substituted with a function type must stay capturing.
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

    private static IrType ConvertConcrete(ShardType type, ISymbolTable symbols, bool defaultFunctionScoped)
    {
        switch (type)
        {
            case ShardType.VoidType:
                return IrType.Void;
            case ShardType.NeverType:
                return IrType.Void;
            case ShardType.UnknownType:
                return IrType.Void;
            case ShardType.NullType:
                return IrType.Null;

            case ShardType.ErrorFamilyType err:
                return MakeError(err.Name, symbols);

            case ShardType.ErrorVariantType variant:
                return MakeError(variant.ErrorName, symbols);

            case ShardType.ErrorUnionType union:
            {
                var valueIr = ConvertConcrete(union.ValueType, symbols, defaultFunctionScoped);
                var errIr = MakeError(union.ErrorTypeName, symbols);
                return MakeResult(valueIr, errIr);
            }

            case ShardType.FunctionType fn:
            {
                var paramIrs = fn.ParamTypes.Select(p => ConvertConcrete(p, symbols, defaultFunctionScoped: true)).ToList();
                var retIr = ConvertConcrete(fn.ReturnType, symbols, defaultFunctionScoped: false);
                IrType result = MakeFunction(paramIrs, retIr, defaultFunctionScoped);
                return WrapNullableDepth(result, fn.Depth);
            }

            case ShardType.ImplType impl:
            {
                string implKey = SymbolTable.ImplKey(impl.ImplName, impl.InterfaceName);
                var args = impl.TypeArgs is { Count: > 0 }
                    ? impl.TypeArgs.Select(a => ConvertConcrete(a, symbols, defaultFunctionScoped: false)).ToList()
                    : [];
                IrType result = MakeImpl(implKey, args);
                return WrapNullableDepth(result, impl.Depth);
            }

            case ShardType.NamedType named:
                return ConvertNamed(named, symbols, defaultFunctionScoped);

            case ShardType.UnionVariantType uv:
            {
                var args = uv.TypeArgs is { Count: > 0 }
                    ? uv.TypeArgs.Select(a => ConvertConcrete(a, symbols, defaultFunctionScoped: false)).ToList()
                    : [];
                return MakeUnion(uv.UnionName, args, symbols);
            }

            default:
                return IrType.Void;
        }
    }

    private static IrType ConvertNamed(ShardType.NamedType named, ISymbolTable symbols, bool defaultFunctionScoped)
    {
        if (named.Name == "void" && named.Depth == 0)
            return IrType.Void;

        IrType core;
        if (named.TypeArgs is null or { Count: 0 })
        {
            core = named.Name switch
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
                _ when symbols.Enums.ContainsKey(named.Name) => MakeEnum(named.Name, symbols),
                _ when symbols.Unions.ContainsKey(named.Name) => MakeUnion(named.Name, [], symbols),
                _ when symbols.Errors.ContainsKey(named.Name) => MakeError(named.Name, symbols),
                _ when symbols.DataTypes.ContainsKey(named.Name) => MakeData(named.Name, []),
                _ when symbols.Interfaces.ContainsKey(named.Name) => MakeInterface(named.Name, []),
                _ when symbols.Implementations.ContainsKey(named.Name) => MakeImpl(named.Name, []),
                _ => MakeData(named.Name, [])
            };
        }
        else if (symbols.IsRawArrayName(named.Name) && named.TypeArgs is [var elemArg])
        {
            core = MakeRawArray(ConvertConcrete(elemArg, symbols, defaultFunctionScoped: false));
        }
        else
        {
            var args = named.TypeArgs.Select(a => ConvertConcrete(a, symbols, defaultFunctionScoped: false)).ToList();
            if (symbols.Unions.ContainsKey(named.Name))
                core = MakeUnion(named.Name, args, symbols);
            else if (symbols.DataTypes.ContainsKey(named.Name))
                core = MakeData(named.Name, args);
            else if (symbols.Interfaces.ContainsKey(named.Name))
                core = MakeInterface(named.Name, args);
            else if (symbols.Implementations.ContainsKey(named.Name))
                core = MakeImpl(named.Name, args);
            else
                core = MakeData(named.Name, args);
        }

        // Preserve explicit generic T? wrappers as OptionType even when T itself is nullable.
        // Wrap depth > 1 from inner to outer so string?? becomes Option<nopt<string>> (has_value struct).
        return WrapNullableDepth(core, named.Depth);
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
            foreach (var variant in variants)
            {
                foreach (var field in variant.Fields)
                {
                    if (ShardTypeContainsRef(ShardType.FromTypeRef(field.Type, symbols), symbols, visiting))
                        return true;
                }
            }
            return false;
        }
        finally
        {
            visiting.Remove(key);
        }
    }

    private static bool ShardTypeContainsRef(ShardType type, ISymbolTable symbols, HashSet<string> visiting) => type switch
    {
        ShardType.NamedType { TypeArgs: null or { Count: 0 } } n when NumericTypes.IsValuePrimitive(n.Name) || n.Name is "void" or "StringCursor" or "std/string#StringCursor" => false,
        ShardType.NamedType { Name: "string" } => true,
        ShardType.NamedType n when symbols.Enums.ContainsKey(n.Name) => false,
        ShardType.NamedType n when symbols.Unions.ContainsKey(n.Name) => UnionDeclHasRefFields(n.Name, symbols, visiting),
        ShardType.NamedType n when symbols.Errors.ContainsKey(n.Name) => ErrorDeclHasRefFields(n.Name, symbols, visiting),
        ShardType.NamedType => true,
        ShardType.ImplType => true,
        ShardType.FunctionType => true,
        ShardType.ErrorFamilyType e => ErrorDeclHasRefFields(e.Name, symbols, visiting),
        ShardType.ErrorVariantType v => ErrorDeclHasRefFields(v.ErrorName, symbols, visiting),
        ShardType.ErrorUnionType u => ShardTypeContainsRef(u.ValueType, symbols, visiting)
            || ErrorDeclHasRefFields(u.ErrorTypeName, symbols, visiting),
        _ => false
    };

    public static string FormatTypeNameForDisplay(IrType type) => type.DisplayName;
}
