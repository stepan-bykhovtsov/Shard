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
        IReadOnlyList<ShardType>? TypeArgs = null,
        int? ExplicitNullableDepth = null) : ShardType
    {
        public int Depth => ExplicitNullableDepth ?? (IsNullable ? 1 : 0);

        public bool Equals(NamedType? other) =>
            other is not null
            && Name == other.Name
            && Depth == other.Depth
            && IsMutable == other.IsMutable
            && TypeArgsEqual(TypeArgs, other.TypeArgs);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Name);
            hash.Add(Depth);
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
        IReadOnlyList<ShardType>? TypeArgs = null,
        int? ExplicitNullableDepth = null) : ShardType
    {
        public int Depth => ExplicitNullableDepth ?? (IsNullable ? 1 : 0);

        public bool Equals(ImplType? other) =>
            other is not null
            && ImplName == other.ImplName
            && InterfaceName == other.InterfaceName
            && Depth == other.Depth
            && IsMutable == other.IsMutable
            && ((TypeArgs is null && other.TypeArgs is null)
                || (TypeArgs is not null && other.TypeArgs is not null && TypeArgs.SequenceEqual(other.TypeArgs))
                || ((TypeArgs?.Count ?? 0) == 0 && (other.TypeArgs?.Count ?? 0) == 0));

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(ImplName);
            hash.Add(InterfaceName);
            hash.Add(Depth);
            hash.Add(IsMutable);
            if (TypeArgs is not null)
            {
                foreach (var arg in TypeArgs)
                    hash.Add(arg);
            }
            return hash.ToHashCode();
        }
    }
    public sealed record ErrorUnionType(ShardType ValueType, string ErrorTypeName) : ShardType;
    public sealed record ErrorFamilyType(string Name) : ShardType;
    public sealed record ErrorVariantType(string ErrorName, string VariantName) : ShardType;
    public sealed record UnionVariantType(
        string UnionName,
        string VariantName,
        bool IsMutable = false,
        IReadOnlyList<ShardType>? TypeArgs = null) : ShardType;
    public sealed record FunctionType(
        IReadOnlyList<ShardType> ParamTypes,
        ShardType ReturnType,
        bool IsNullable = false,
        int? ExplicitNullableDepth = null) : ShardType
    {
        public int Depth => ExplicitNullableDepth ?? (IsNullable ? 1 : 0);

        public bool Equals(FunctionType? other) =>
            other is not null
            && Depth == other.Depth
            && ReturnType.Equals(other.ReturnType)
            && ParamTypes.SequenceEqual(other.ParamTypes);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Depth);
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

    public static ShardType UnionVariant(string unionName, string variantName, bool isMutable = false, IReadOnlyList<ShardType>? typeArgs = null) =>
        new UnionVariantType(unionName, variantName, isMutable, typeArgs);

    public int NullableDepth => this switch
    {
        NullType => 1,
        NamedType n => n.Depth,
        ImplType i => i.Depth,
        FunctionType f => f.Depth,
        _ => 0
    };

    public bool IsNullableType => NullableDepth > 0;

    public bool IsMutableType => this switch
    {
        NamedType n => n.IsMutable,
        ImplType i => i.IsMutable,
        UnionVariantType u => u.IsMutable,
        _ => false
    };

    public ShardType AsNullable() => WithNullableDepth(Math.Max(1, NullableDepth));

    public ShardType WrapOptional() => WithNullableDepth(NullableDepth + 1);

    public ShardType UnwrapOptional() => WithNullableDepth(Math.Max(0, NullableDepth - 1));

    public ShardType AsNonNullable() => WithNullableDepth(0);

    public ShardType WithNullableDepth(int depth)
    {
        int clamped = Math.Max(0, depth);
        bool isNullable = clamped > 0;
        int? explicitDepth = clamped > 1 ? clamped : null;
        return this switch
        {
            NamedType n => n with { IsNullable = isNullable, ExplicitNullableDepth = explicitDepth },
            ImplType i => i with { IsNullable = isNullable, ExplicitNullableDepth = explicitDepth },
            FunctionType f => f with { IsNullable = isNullable, ExplicitNullableDepth = explicitDepth },
            _ => this
        };
    }

    public ShardType AsMutable(bool isMutable = true) => this switch
    {
        NamedType n => n with { IsMutable = isMutable },
        ImplType i => i with { IsMutable = isMutable },
        UnionVariantType u => u with { IsMutable = isMutable },
        _ => this
    };

    public ShardType AsReadOnly() => AsMutable(false);

    public static ShardType FromTypeRef(TypeRef? typeRef) =>
        FromTypeRef(typeRef, null);

    public static ShardType FromTypeRef(TypeRef? typeRef, ISymbolTable? symbols) =>
        FromTypeRefCore(typeRef, symbols, ignoreErrorType: false, stripOuterModifiers: false, activeAliases: null);

    private static ShardType FromTypeRefCore(
        TypeRef? typeRef,
        ISymbolTable? symbols,
        bool ignoreErrorType,
        bool stripOuterModifiers,
        HashSet<string>? activeAliases = null)
    {
        if (typeRef is null)
            return Void;

        if (!ignoreErrorType && typeRef.ErrorType is { } errRef)
        {
            var valueType = FromTypeRefCore(typeRef, symbols, ignoreErrorType: true, stripOuterModifiers: false, activeAliases);
            string errName = symbols?.ResolveTypeRefName(errRef) ?? errRef.Name;
            return ErrorUnion(valueType, errName);
        }

        bool isNullable = !stripOuterModifiers && typeRef.IsNullable;
        bool isMutable = !stripOuterModifiers && typeRef.IsMutable;

        if (typeRef.IsFunctionType)
        {
            var paramTypes = typeRef.FunctionParamTypes!.Select(p => FromTypeRefCore(p, symbols, false, false, activeAliases)).ToList();
            var retType = FromTypeRefCore(typeRef.FunctionReturnType, symbols, false, false, activeAliases);
            return new FunctionType(paramTypes, retType, isNullable);
        }

        string resolvedName = symbols?.ResolveTypeRefName(typeRef)
            ?? (typeRef.Namespace is null ? NumericTypes.Canonicalize(typeRef.Name) : typeRef.Name);
        if (typeRef.Namespace is null)
            resolvedName = NumericTypes.Canonicalize(resolvedName);

        if (symbols is not null && symbols.TypeAliases.TryGetValue(resolvedName, out var aliasDecl))
        {
            activeAliases ??= new HashSet<string>(StringComparer.Ordinal);
            if (!activeAliases.Add(resolvedName))
                return Unknown;
            try
            {
                var expanded = FromTypeRefCore(aliasDecl.TargetType, symbols, false, false, activeAliases);
                var aliasArgs = typeRef.TypeArgs.OfType<TypeRefArg>()
                    .Select(a => FromTypeRefCore(a.Type, symbols, false, false, activeAliases)).ToList();
                if (aliasDecl.TypeParams is { Count: > 0 } tps && aliasArgs.Count > 0)
                    expanded = GenericTypeSubstitution.Substitute(expanded, GenericTypeSubstitution.BuildTypeMap(tps, aliasArgs));
                if (isMutable)
                    expanded = expanded.AsMutable(true);
                if (isNullable)
                    expanded = expanded.WithNullableDepth(Math.Max(1, expanded.NullableDepth));
                return expanded;
            }
            finally
            {
                activeAliases.Remove(resolvedName);
            }
        }

        if (SymbolTable.TryParseImplKey(resolvedName, out var key))
            return Impl(key.ImplName, key.IfaceName, isNullable, isMutable);

        if (symbols is not null && !isNullable && symbols.Errors.ContainsKey(resolvedName))
            return ErrorType(resolvedName);

        var typeArgs = typeRef.TypeArgs.OfType<TypeRefArg>().Select(a => FromTypeRefCore(a.Type, symbols, false, false, activeAliases)).ToList();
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

        int nullDepth = 0;
        while (name.EndsWith('?'))
        {
            nullDepth++;
            name = name[..^1];
        }
        name = NumericTypes.Canonicalize(name);
        var baseType = SymbolTable.TryParseImplKey(name, out var key)
            ? Impl(key.ImplName, key.IfaceName, nullDepth > 0, isMutable)
            : Named(name, nullDepth > 0, isMutable);
        return nullDepth > 1 ? baseType.WithNullableDepth(nullDepth) : baseType;
    }

    public string DisplayName => this switch
    {
        UnknownType => "<unknown>",
        NullType => "null",
        VoidType => "void",
        NeverType => "never",
        NamedType n => FormatNamedDisplay(n),
        ImplType i => $"{(i.IsMutable ? "mut " : "")}{FormatImplKey(i.ImplName, i.InterfaceName, i.Depth)}",
        ErrorUnionType u => $"{u.ValueType.DisplayName} or {u.ErrorTypeName}",
        ErrorFamilyType e => e.Name,
        ErrorVariantType v => $"{v.ErrorName}.{v.VariantName}",
        UnionVariantType u => $"{(u.IsMutable ? "mut " : "")}{u.UnionName}.{u.VariantName}",
        FunctionType f => FormatFunctionDisplay(f),
        _ => "<unknown>"
    };

    private static string FormatFunctionDisplay(FunctionType f)
    {
        string core = $"({string.Join(", ", f.ParamTypes.Select(p => p.DisplayName))}) -> {f.ReturnType.DisplayName}";
        return f.Depth > 0 ? $"({core}){new string('?', f.Depth)}" : core;
    }

    private static string FormatNamedDisplay(NamedType n)
    {
        string mut = n.IsMutable ? "mut " : "";
        string args = n.TypeArgs is { Count: > 0 }
            ? $"<{string.Join(", ", n.TypeArgs.Select(t => t.DisplayName))}>"
            : "";
        string nullable = n.Depth > 0 ? new string('?', n.Depth) : "";
        return $"{mut}{n.Name}{args}{nullable}";
    }

    public string? ToSymbolName() => this switch
    {
        VoidType => "void",
        NeverType => "never",
        NamedType n => n.Depth > 0 ? $"{n.Name}{new string('?', n.Depth)}" : n.Name,
        ImplType i => FormatImplKey(i.ImplName, i.InterfaceName, i.Depth),
        ErrorFamilyType e => e.Name,
        ErrorVariantType v => $"{v.ErrorName}.{v.VariantName}",
        UnionVariantType u => $"{u.UnionName}.{u.VariantName}",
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
        UnionVariantType u => u.UnionName,
        ErrorUnionType u => $"{u.ValueType.ToCapabilityKey(includeOuterModifiers: true)} or {u.ErrorTypeName}",
        FunctionType f => FormatFunctionCapabilityKey(f, includeOuterModifiers),
        _ => "<unknown>"
    };

    private static string FormatNamedCapabilityKey(NamedType n, bool includeOuterModifiers)
    {
        string args = n.TypeArgs is { Count: > 0 }
            ? $"<{string.Join(", ", n.TypeArgs.Select(a => a.ToCapabilityKey(includeOuterModifiers: true)))}>"
            : "";
        string nullable = includeOuterModifiers && n.Depth > 0 ? new string('?', n.Depth) : "";
        return $"{n.Name}{args}{nullable}";
    }

    private static string FormatFunctionCapabilityKey(FunctionType f, bool includeOuterModifiers)
    {
        string core = $"({string.Join(", ", f.ParamTypes.Select(p => p.ToCapabilityKey(includeOuterModifiers: true)))}) -> {f.ReturnType.ToCapabilityKey(includeOuterModifiers: true)}";
        return includeOuterModifiers && f.Depth > 0 ? $"({core}){new string('?', f.Depth)}" : core;
    }

    public static string CapabilityKey(TypeRef typeRef, ISymbolTable? symbols = null) =>
        FromTypeRefCore(typeRef, symbols, ignoreErrorType: false, stripOuterModifiers: true).ToCapabilityKey();

    private static string FormatImplKey(string implName, string interfaceName, int nullDepth)
    {
        string key = SymbolTable.ImplKey(implName, interfaceName);
        return nullDepth > 0 ? $"{key}{new string('?', nullDepth)}" : key;
    }
}
