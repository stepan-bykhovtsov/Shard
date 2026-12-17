using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

/// <summary>
/// Discriminated representation of a resolved Shard type during semantic analysis
/// and code generation metadata lookup.
/// </summary>
public abstract record ShardType
{
    public sealed record UnknownType : ShardType;
    public sealed record NullType : ShardType;
    public sealed record VoidType : ShardType;
    public sealed record NeverType : ShardType;
    public sealed record NamedType(string Name, bool IsNullable = false) : ShardType;
    public sealed record ImplType(string ImplName, string InterfaceName, bool IsNullable = false) : ShardType;
    public sealed record ErrorUnionType(ShardType ValueType, string ErrorTypeName) : ShardType;
    public sealed record ErrorFamilyType(string Name) : ShardType;
    public sealed record ErrorVariantType(string ErrorName, string VariantName) : ShardType;

    public static readonly ShardType Unknown = new UnknownType();
    public static readonly ShardType Null = new NullType();
    public static readonly ShardType Void = new VoidType();
    public static readonly ShardType Never = new NeverType();

    public static ShardType Named(string name, bool isNullable = false) =>
        name == "void" && !isNullable ? Void : new NamedType(name, isNullable);

    public static ShardType Impl(string implName, string interfaceName, bool isNullable = false) =>
        new ImplType(implName, interfaceName, isNullable);

    public static ShardType ErrorUnion(ShardType valueType, string errorTypeName) =>
        new ErrorUnionType(valueType, errorTypeName);

    public static ShardType ErrorType(string name) =>
        new ErrorFamilyType(name);

    public static ShardType ErrorVariant(string errorName, string variantName) =>
        new ErrorVariantType(errorName, variantName);

    public bool IsNullableType => this switch
    {
        NullType => true,
        NamedType n => n.IsNullable,
        ImplType i => i.IsNullable,
        _ => false
    };

    public ShardType AsNullable() => this switch
    {
        NamedType n => new NamedType(n.Name, true),
        ImplType i => new ImplType(i.ImplName, i.InterfaceName, true),
        _ => this
    };

    public ShardType AsNonNullable() => this switch
    {
        NamedType n => new NamedType(n.Name, false),
        ImplType i => new ImplType(i.ImplName, i.InterfaceName, false),
        _ => this
    };

    public static ShardType FromTypeRef(TypeRef? typeRef) =>
        FromTypeRef(typeRef, null);

    public static ShardType FromTypeRef(TypeRef? typeRef, ISymbolTable? symbols)
    {
        if (typeRef is null)
            return Void;

        if (typeRef.ErrorType is { } errRef)
        {
            var valueType = FromTypeRef(typeRef with { ErrorType = null }, symbols);
            return ErrorUnion(valueType, errRef.Name);
        }

        if (SymbolTable.TryParseImplKey(typeRef.Name, out var key))
            return Impl(key.ImplName, key.IfaceName, typeRef.IsNullable);

        if (symbols is not null && !typeRef.IsNullable && symbols.Errors.ContainsKey(typeRef.Name))
            return ErrorType(typeRef.Name);

        return Named(typeRef.Name, typeRef.IsNullable);
    }

    public static ShardType FromExternalName(string? name)
    {
        if (name is null or "" or "unknown") return Unknown;
        if (name == "null") return Null;
        if (name == "void") return Void;
        if (name == "never") return Never;

        int orIdx = name.IndexOf(" or ", StringComparison.Ordinal);
        if (orIdx > 0)
        {
            var valuePart = name[..orIdx];
            var errorPart = name[(orIdx + 4)..];
            return ErrorUnion(FromExternalName(valuePart), errorPart);
        }

        bool isNullable = name.EndsWith('?');
        string core = isNullable ? name[..^1] : name;
        return SymbolTable.TryParseImplKey(core, out var key)
            ? Impl(key.ImplName, key.IfaceName, isNullable)
            : Named(core, isNullable);
    }

    public string DisplayName => this switch
    {
        UnknownType => "<unknown>",
        NullType => "null",
        VoidType => "void",
        NeverType => "never",
        NamedType n => n.IsNullable ? $"{n.Name}?" : n.Name,
        ImplType i => FormatImplKey(i.ImplName, i.InterfaceName, i.IsNullable),
        ErrorUnionType u => $"{u.ValueType.DisplayName} or {u.ErrorTypeName}",
        ErrorFamilyType e => e.Name,
        ErrorVariantType v => $"{v.ErrorName}.{v.VariantName}",
        _ => "<unknown>"
    };

    public string? ToSymbolName() => this switch
    {
        VoidType => "void",
        NeverType => "never",
        NamedType n => n.IsNullable ? $"{n.Name}?" : n.Name,
        ImplType i => FormatImplKey(i.ImplName, i.InterfaceName, i.IsNullable),
        ErrorFamilyType e => e.Name,
        ErrorVariantType v => $"{v.ErrorName}.{v.VariantName}",
        ErrorUnionType u => u.ValueType.ToSymbolName() is { } vName ? $"{vName} or {u.ErrorTypeName}" : null,
        _ => null
    };

    private static string FormatImplKey(string implName, string interfaceName, bool isNullable)
    {
        string key = SymbolTable.ImplKey(implName, interfaceName);
        return isNullable ? $"{key}?" : key;
    }
}
