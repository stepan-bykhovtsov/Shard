using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Semantics.Types;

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
    public sealed record FunctionType(
        IReadOnlyList<ShardType> ParamTypes,
        ShardType ReturnType,
        bool IsNullable = false) : ShardType
    {
        public bool Equals(FunctionType? other) =>
            other is not null
            && IsNullable == other.IsNullable
            && ReturnType.Equals(other.ReturnType)
            && ParamTypes.SequenceEqual(other.ParamTypes);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(IsNullable);
            hash.Add(ReturnType);
            foreach (var p in ParamTypes)
                hash.Add(p);
            return hash.ToHashCode();
        }
    }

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
        FunctionType f => f.IsNullable,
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
        FunctionType f => f with { IsNullable = true },
        _ => this
    };

    public ShardType AsNonNullable() => this switch
    {
        NamedType n => n with { IsNullable = false },
        ImplType i => i with { IsNullable = false },
        FunctionType f => f with { IsNullable = false },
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

    public static ShardType FromTypeRef(TypeRef? typeRef, ISymbolTable? symbols) =>
        FromTypeRefCore(typeRef, symbols, ignoreErrorType: false, stripOuterModifiers: false);

    private static ShardType FromTypeRefCore(
        TypeRef? typeRef,
        ISymbolTable? symbols,
        bool ignoreErrorType,
        bool stripOuterModifiers)
    {
        if (typeRef is null)
            return Void;

        if (!ignoreErrorType && typeRef.ErrorType is { } errRef)
        {
            var valueType = FromTypeRefCore(typeRef, symbols, ignoreErrorType: true, stripOuterModifiers: false);
            string errName = symbols?.ResolveTypeRefName(errRef) ?? errRef.Name;
            return ErrorUnion(valueType, errName);
        }

        bool isNullable = !stripOuterModifiers && typeRef.IsNullable;
        bool isMutable = !stripOuterModifiers && typeRef.IsMutable;

        if (typeRef.IsFunctionType)
        {
            var paramTypes = typeRef.FunctionParamTypes!.Select(p => FromTypeRef(p, symbols)).ToList();
            var retType = FromTypeRef(typeRef.FunctionReturnType, symbols);
            return new FunctionType(paramTypes, retType, isNullable);
        }

        string resolvedName = symbols?.ResolveTypeRefName(typeRef) ?? typeRef.Name;

        if (SymbolTable.TryParseImplKey(resolvedName, out var key))
            return Impl(key.ImplName, key.IfaceName, isNullable, isMutable);

        if (symbols is not null && !isNullable && symbols.Errors.ContainsKey(resolvedName))
            return ErrorType(resolvedName);

        var typeArgs = typeRef.TypeArgs.OfType<TypeRefArg>().Select(a => FromTypeRef(a.Type, symbols)).ToList();
        return Named(resolvedName, isNullable, isMutable, typeArgs.Count > 0 ? typeArgs : null);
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
        FunctionType f => FormatFunctionDisplay(f),
        _ => "<unknown>"
    };

    private static string FormatFunctionDisplay(FunctionType f)
    {
        string core = $"({string.Join(", ", f.ParamTypes.Select(p => p.DisplayName))}) -> {f.ReturnType.DisplayName}";
        return f.IsNullable ? $"({core})?" : core;
    }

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

    public string ToCapabilityKey() => ToCapabilityKey(includeOuterModifiers: false);

    internal string ToCapabilityKeyWithNullability() => ToCapabilityKey(includeOuterModifiers: true);

    private string ToCapabilityKey(bool includeOuterModifiers) => this switch
    {
        VoidType => "void",
        NullType => "null",
        NeverType => "never",
        NamedType n => FormatNamedCapabilityKey(n, includeOuterModifiers),
        ImplType i => i.TypeArgs is { Count: > 0 }
            ? $"{SymbolTable.ImplKey(i.ImplName, i.InterfaceName)}<{string.Join(", ", i.TypeArgs.Select(a => a.ToCapabilityKey(includeOuterModifiers: true)))}>"
            : SymbolTable.ImplKey(i.ImplName, i.InterfaceName),
        ErrorFamilyType e => e.Name,
        ErrorVariantType v => $"{v.ErrorName}.{v.VariantName}",
        ErrorUnionType u => $"{u.ValueType.ToCapabilityKey(includeOuterModifiers: true)} or {u.ErrorTypeName}",
        FunctionType f => FormatFunctionCapabilityKey(f, includeOuterModifiers),
        _ => "<unknown>"
    };

    private static string FormatNamedCapabilityKey(NamedType n, bool includeOuterModifiers)
    {
        string args = n.TypeArgs is { Count: > 0 }
            ? $"<{string.Join(", ", n.TypeArgs.Select(a => a.ToCapabilityKey(includeOuterModifiers: true)))}>"
            : "";
        string nullable = includeOuterModifiers && n.IsNullable ? "?" : "";
        return $"{n.Name}{args}{nullable}";
    }

    private static string FormatFunctionCapabilityKey(FunctionType f, bool includeOuterModifiers)
    {
        string core = $"({string.Join(", ", f.ParamTypes.Select(p => p.ToCapabilityKey(includeOuterModifiers: true)))}) -> {f.ReturnType.ToCapabilityKey(includeOuterModifiers: true)}";
        return includeOuterModifiers && f.IsNullable ? $"({core})?" : core;
    }

    public static string CapabilityKey(TypeRef typeRef, ISymbolTable? symbols = null) =>
        FromTypeRefCore(typeRef, symbols, ignoreErrorType: false, stripOuterModifiers: true).ToCapabilityKey();

    private static string FormatImplKey(string implName, string interfaceName, bool isNullable)
    {
        string key = SymbolTable.ImplKey(implName, interfaceName);
        return isNullable ? $"{key}?" : key;
    }
}
