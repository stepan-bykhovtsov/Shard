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

    internal static int HashNamedTypeArgs(Type recordType, string key, IReadOnlyList<IrType> typeArgs)
    {
        var hash = new HashCode();
        hash.Add(recordType);
        hash.Add(key);
        hash.Add(HashTypeList(typeArgs));
        return hash.ToHashCode();
    }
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

    public override int GetHashCode() => HashNamedTypeArgs(typeof(IrUnionType), BaseCanonicalKey, TypeArgs);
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

    public override int GetHashCode() => HashNamedTypeArgs(typeof(IrDataType), BaseCanonicalKey, TypeArgs);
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

    public override int GetHashCode() => HashNamedTypeArgs(typeof(IrInterfaceType), BaseCanonicalKey, TypeArgs);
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

    public override int GetHashCode() => HashNamedTypeArgs(typeof(IrImplType), ImplKey, TypeArgs);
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
