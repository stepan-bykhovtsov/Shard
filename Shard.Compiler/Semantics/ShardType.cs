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
    public sealed record NamedType(
        string Name,
        bool IsNullable = false,
        bool IsMutable = false,
        IReadOnlyList<ShardType>? TypeArgs = null) : ShardType
    {
        public bool Equals(NamedType? other) =>
            other is not null
            && Name == other.Name
            && IsNullable == other.IsNullable
            && IsMutable == other.IsMutable
            && TypeArgsEqual(TypeArgs, other.TypeArgs);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Name);
            hash.Add(IsNullable);
            hash.Add(IsMutable);
            if (TypeArgs is not null)
            {
                foreach (var arg in TypeArgs)
                    hash.Add(arg);
            }
            return hash.ToHashCode();
        }

        private static bool TypeArgsEqual(IReadOnlyList<ShardType>? a, IReadOnlyList<ShardType>? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null) return (a?.Count ?? 0) == 0 && (b?.Count ?? 0) == 0;
            return a.SequenceEqual(b);
        }
    }

    public sealed record ImplType(
        string ImplName,
        string InterfaceName,
        bool IsNullable = false,
        bool IsMutable = false,
        IReadOnlyList<ShardType>? TypeArgs = null) : ShardType;
    public sealed record ErrorUnionType(ShardType ValueType, string ErrorTypeName) : ShardType;
    public sealed record ErrorFamilyType(string Name) : ShardType;
    public sealed record ErrorVariantType(string ErrorName, string VariantName) : ShardType;

    public static readonly ShardType Unknown = new UnknownType();
    public static readonly ShardType Null = new NullType();
    public static readonly ShardType Void = new VoidType();
    public static readonly ShardType Never = new NeverType();

    public static ShardType Named(
        string name,
        bool isNullable = false,
        bool isMutable = false,
        IReadOnlyList<ShardType>? typeArgs = null) =>
        name == "void" && !isNullable ? Void : new NamedType(name, isNullable, isMutable, typeArgs);

    public static ShardType Impl(
        string implName,
        string interfaceName,
        bool isNullable = false,
        bool isMutable = false,
        IReadOnlyList<ShardType>? typeArgs = null) =>
        new ImplType(implName, interfaceName, isNullable, isMutable, typeArgs);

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

    public bool IsMutableType => this switch
    {
        NamedType n => n.IsMutable,
        ImplType i => i.IsMutable,
        _ => false
    };

    public ShardType AsNullable() => this switch
    {
        NamedType n => n with { IsNullable = true },
        ImplType i => i with { IsNullable = true },
        _ => this
    };

    public ShardType AsNonNullable() => this switch
    {
        NamedType n => n with { IsNullable = false },
        ImplType i => i with { IsNullable = false },
        _ => this
    };

    public ShardType AsMutable(bool isMutable = true) => this switch
    {
        NamedType n => n with { IsMutable = isMutable },
        ImplType i => i with { IsMutable = isMutable },
        _ => this
    };

    public ShardType AsReadOnly() => AsMutable(false);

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
            return Impl(key.ImplName, key.IfaceName, typeRef.IsNullable, typeRef.IsMutable);

        if (symbols is not null && !typeRef.IsNullable && symbols.Errors.ContainsKey(typeRef.Name))
            return ErrorType(typeRef.Name);

        var typeArgs = typeRef.TypeArgs.OfType<TypeRefArg>().Select(a => FromTypeRef(a.Type, symbols)).ToList();
        return Named(typeRef.Name, typeRef.IsNullable, typeRef.IsMutable, typeArgs.Count > 0 ? typeArgs : null);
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

        bool isMutable = false;
        if (name.StartsWith("mut ", StringComparison.Ordinal))
        {
            isMutable = true;
            name = name[4..];
        }

        bool isNullable = name.EndsWith('?');
        string core = isNullable ? name[..^1] : name;
        return SymbolTable.TryParseImplKey(core, out var key)
            ? Impl(key.ImplName, key.IfaceName, isNullable, isMutable)
            : Named(core, isNullable, isMutable);
    }

    public string DisplayName => this switch
    {
        UnknownType => "<unknown>",
        NullType => "null",
        VoidType => "void",
        NeverType => "never",
        NamedType n => FormatNamedDisplay(n),
        ImplType i => $"{(i.IsMutable ? "mut " : "")}{FormatImplKey(i.ImplName, i.InterfaceName, i.IsNullable)}",
        ErrorUnionType u => $"{u.ValueType.DisplayName} or {u.ErrorTypeName}",
        ErrorFamilyType e => e.Name,
        ErrorVariantType v => $"{v.ErrorName}.{v.VariantName}",
        _ => "<unknown>"
    };

    private static string FormatNamedDisplay(NamedType n)
    {
        string mut = n.IsMutable ? "mut " : "";
        string args = n.TypeArgs is { Count: > 0 }
            ? $"<{string.Join(", ", n.TypeArgs.Select(t => t.DisplayName))}>"
            : "";
        string nullable = n.IsNullable ? "?" : "";
        return $"{mut}{n.Name}{args}{nullable}";
    }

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
