using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Semantics.Types;

/// <summary>
/// Pure type-compatibility, return-compatibility, and <see cref="TypeRef"/> validation rules.
/// </summary>
internal static class TypeCompatibility
{
    public static bool IsAssignable(ShardType source, ShardType target, ISymbolTable symbols)
    {
        if (source is ShardType.UnknownType || target is ShardType.UnknownType || source is ShardType.NeverType)
            return true;

        if (source == target)
            return true;

        if (source is ShardType.NullType)
            return target.IsNullableType;

        return IsStructuredAssignable(source, target, symbols);
    }

    private static bool IsStructuredAssignable(ShardType source, ShardType target, ISymbolTable symbols) =>
        (source, target) switch
        {
            (ShardType.NamedType s, ShardType.NamedType t) => IsNamedAssignable(s, t, symbols),
            (ShardType.UnionVariantType s, ShardType.NamedType t) => IsNamedAssignable(new ShardType.NamedType(s.UnionName, IsMutable: s.IsMutable, TypeArgs: s.TypeArgs), t, symbols),
            (ShardType.ImplType s, ShardType.NamedType t) => IsImplToNamedAssignable(s, t, symbols),
            (ShardType.ImplType s, ShardType.ImplType t) => s.ImplName == t.ImplName && s.InterfaceName == t.InterfaceName && s.Depth <= t.Depth && (s.IsMutable || !t.IsMutable),
            (ShardType.ErrorVariantType s, ShardType.ErrorFamilyType t) => s.ErrorName == t.Name,
            (ShardType.ErrorUnionType s, ShardType.ErrorUnionType t) => s.ErrorTypeName == t.ErrorTypeName && IsAssignable(s.ValueType, t.ValueType, symbols),
            (ShardType.FunctionType s, ShardType.FunctionType t) => IsFunctionAssignable(s, t, symbols),
            _ => false
        };

    public static bool IsReturnCompatible(ShardType valueType, ShardType expectedReturn, ISymbolTable symbols)
    {
        if (valueType is ShardType.UnknownType or ShardType.NeverType)
            return true;

        if (expectedReturn is ShardType.ErrorUnionType union)
            return IsErrorUnionReturnCompatible(valueType, union, symbols);

        return IsAssignable(valueType, expectedReturn, symbols);
    }

    public static void ValidateTypeRef(TypeRef? typeRef, ISymbolTable symbols, IDiagnosticSink diagnostics, SemanticScope? scope = null)
    {
        if (typeRef is null)
            return;

        if (typeRef.IsMutable && typeRef.Namespace is null && NumericTypes.IsPrimitive(typeRef.Name))
            diagnostics.Error($"Primitive type '{typeRef.Name}' cannot be 'mut'; use 'var {typeRef.Name}' for a mutable variable.");

        if (typeRef.IsMutable && symbols.Enums.ContainsKey(symbols.ResolveTypeRefName(typeRef)))
            diagnostics.Error($"Enum type '{typeRef.Name}' is immutable and cannot be 'mut'; use 'var {typeRef.Name}'.");

        if (typeRef.IsNullable && typeRef.Name == "void")
            diagnostics.Error("Type 'void' cannot be nullable.");

        if (typeRef.IsFunctionType)
        {
            foreach (var p in typeRef.FunctionParamTypes!)
                ValidateTypeRef(p, symbols, diagnostics, scope);
            ValidateTypeRef(typeRef.FunctionReturnType, symbols, diagnostics, scope);
        }
        else if (scope?.UnitScope is { } unitScope)
        {
            if (typeRef.Namespace is not null || (!NumericTypes.IsPrimitive(typeRef.Name) && typeRef.Name is not ("RawArray" or "StringCursor") && scope.LookupTypeParam(typeRef.Name) is null))
            {
                var resolved = unitScope.ResolveTypeRefName(typeRef, scope, null, diagnostics);
                if (resolved is not null)
                    (symbols as SymbolTable)?.RecordResolvedTypeRef(typeRef, resolved);
                else if (typeRef.Namespace is null)
                    diagnostics.Error($"Unknown type '{typeRef.Name}'.");
            }
        }

        foreach (var arg in typeRef.TypeArgs.OfType<TypeRefArg>())
            ValidateTypeRef(arg.Type, symbols, diagnostics, scope);

        if (typeRef.ErrorType is not { } errRef)
            return;

        if (errRef.ErrorType is not null)
            diagnostics.Error($"Chained 'or' error types are not allowed in '{typeRef.Name} or {errRef.Name}'.");

        if (errRef.IsNullable)
            diagnostics.Error($"Error type '{errRef.Name}?' in 'or' cannot be nullable.");

        string errName = symbols.ResolveTypeRefName(errRef);
        if (scope?.UnitScope is { } errUnitScope)
        {
            var resolvedErr = errUnitScope.ResolveTypeRefName(errRef, scope, null, diagnostics);
            if (resolvedErr is not null)
            {
                (symbols as SymbolTable)?.RecordResolvedTypeRef(errRef, resolvedErr);
                errName = resolvedErr;
            }
        }

        if (!symbols.Errors.ContainsKey(errName))
            diagnostics.Error($"Unknown error type '{errRef.Name}' in '{typeRef.Name} or {errRef.Name}'.");
    }

    public static void ValidateTypeParameters(
        IReadOnlyList<TypeParameter>? typeParams,
        ISymbolTable symbols,
        IDiagnosticSink diagnostics,
        SemanticScope scope)
    {
        if (typeParams is null)
            return;

        foreach (var tp in typeParams)
        {
            if (tp.Constraint is not { } constraint)
                continue;

            ValidateTypeRef(constraint, symbols, diagnostics, scope);
            if (!symbols.Interfaces.ContainsKey(symbols.ResolveTypeRefName(constraint)))
                diagnostics.Error($"Constraint '{constraint.Name}' on type parameter '{tp.Name}' must be a known interface.");
        }
    }

    public static bool TryUnifyTypes(
        ShardType a,
        ShardType b,
        ISymbolTable symbols,
        out ShardType unified)
    {
        if (a is ShardType.UnknownType || b is ShardType.UnknownType)
        {
            unified = ShardType.Unknown;
            return true;
        }

        if (a is ShardType.NeverType) { unified = b; return true; }
        if (b is ShardType.NeverType) { unified = a; return true; }
        if (a is ShardType.NullType && b is ShardType.NullType) { unified = ShardType.Null; return true; }
        if (a is ShardType.NullType) { unified = b.AsNullable(); return true; }
        if (b is ShardType.NullType) { unified = a.AsNullable(); return true; }

        if (a is ShardType.ErrorVariantType ev1 && b is ShardType.ErrorVariantType ev2 && ev1.ErrorName == ev2.ErrorName)
        {
            unified = ShardType.ErrorType(ev1.ErrorName);
            return true;
        }

        if (a is ShardType.UnionVariantType uv1 && b is ShardType.UnionVariantType uv2 && uv1.UnionName == uv2.UnionName)
        {
            unified = ShardType.Named(uv1.UnionName, isMutable: uv1.IsMutable && uv2.IsMutable, typeArgs: uv1.TypeArgs ?? uv2.TypeArgs);
            return true;
        }

        if (IsAssignable(a, b, symbols) && IsAssignable(b, a, symbols))
        {
            bool bothMut = a.IsMutableType && b.IsMutableType;
            int maxDepth = Math.Max(a.NullableDepth, b.NullableDepth);
            var result = bothMut ? a : a.AsReadOnly();
            unified = maxDepth > 0 ? result.WithNullableDepth(maxDepth) : result;
            return true;
        }

        if (IsAssignable(a, b, symbols)) { unified = b; return true; }
        if (IsAssignable(b, a, symbols)) { unified = a; return true; }

        if (a is ShardType.ImplType implA && b is ShardType.ImplType implB && implA.InterfaceName == implB.InterfaceName)
        {
            bool bothMut = implA.IsMutable && implB.IsMutable;
            int maxDepth = Math.Max(implA.Depth, implB.Depth);
            unified = ShardType.Named(implA.InterfaceName, isNullable: maxDepth > 0, isMutable: bothMut).WithNullableDepth(maxDepth);
            return true;
        }

        unified = ShardType.Unknown;
        return false;
    }

    public static ShardType ResolveElvisType(
        ShardType leftType,
        ShardType rightType,
        ISymbolTable symbols,
        IDiagnosticSink diagnostics)
    {
        if (leftType is ShardType.ErrorUnionType)
        {
            diagnostics.Error($"Cannot use '?:' directly on error union '{leftType.DisplayName}'; handle the error with 'or' first.");
            return leftType;
        }

        if (leftType is ShardType.UnknownType || rightType is ShardType.UnknownType)
            return ShardType.Unknown;

        if (rightType is ShardType.NeverType)
            return leftType.UnwrapOptional();

        if (rightType is ShardType.NullType)
            return leftType.AsNullable();

        if (leftType is ShardType.NullType)
            return rightType;

        var baseLeft = leftType.UnwrapOptional();
        if (IsAssignable(rightType, baseLeft, symbols))
            return baseLeft;

        if (IsAssignable(rightType.UnwrapOptional(), baseLeft, symbols))
            return baseLeft.WrapOptional();

        if (IsAssignable(baseLeft, rightType.UnwrapOptional(), symbols))
            return rightType;

        diagnostics.Error($"Incompatible types in '?:' operator: '{leftType.DisplayName}' and '{rightType.DisplayName}'.");
        return baseLeft;
    }

    private static bool IsNamedAssignable(ShardType.NamedType source, ShardType.NamedType target, ISymbolTable symbols)
    {
        if (!source.IsMutable && target.IsMutable)
            return false;

        if (source.Depth > target.Depth)
            return false;

        if (!(source.Name == target.Name || symbols.CanCastUp(source.Name, target.Name)))
            return false;

        if (source.TypeArgs is { Count: > 0 } sArgs && target.TypeArgs is { Count: > 0 } tArgs)
            return AreTypeArgsAssignable(sArgs, tArgs, target.IsMutable, symbols);

        return true;
    }

    private static bool AreTypeArgsAssignable(
        IReadOnlyList<ShardType> sourceArgs,
        IReadOnlyList<ShardType> targetArgs,
        bool targetIsMutable,
        ISymbolTable symbols)
    {
        if (sourceArgs.Count != targetArgs.Count)
            return false;

        for (int i = 0; i < sourceArgs.Count; i++)
        {
            var sArg = sourceArgs[i];
            var tArg = targetArgs[i];
            if (targetIsMutable && sArg.IsMutableType != tArg.IsMutableType)
                return false;
            if (!IsAssignable(sArg, tArg, symbols))
                return false;
        }

        return true;
    }

    private static bool IsFunctionAssignable(ShardType.FunctionType source, ShardType.FunctionType target, ISymbolTable symbols)
    {
        if (source.Depth > target.Depth)
            return false;
        if (source.ParamTypes.Count != target.ParamTypes.Count)
            return false;
        for (int i = 0; i < source.ParamTypes.Count; i++)
        {
            if (!IsAssignable(target.ParamTypes[i], source.ParamTypes[i], symbols))
                return false;
        }
        return IsAssignable(source.ReturnType, target.ReturnType, symbols);
    }

    private static bool IsImplToNamedAssignable(ShardType.ImplType source, ShardType.NamedType target, ISymbolTable symbols)
    {
        if (!source.IsMutable && target.IsMutable)
            return false;

        if (source.Depth > target.Depth)
            return false;

        if (!symbols.CanCastUp(SymbolTable.ImplKey(source.ImplName, source.InterfaceName), target.Name))
            return false;

        if (target.TypeArgs is { Count: > 0 } targetArgs)
        {
            var resolvedSourceArgs = ResolveImplArgsForTargetInterface(source, target.Name, symbols);
            if (resolvedSourceArgs is not null)
                return AreTypeArgsAssignable(resolvedSourceArgs, targetArgs, target.IsMutable, symbols);
        }

        return true;
    }

    private static IReadOnlyList<ShardType>? ResolveImplArgsForTargetInterface(
        ShardType.ImplType source,
        string targetInterfaceName,
        ISymbolTable symbols) =>
        GenericTypeSubstitution.FindInterfaceInstantiations(source, targetInterfaceName, symbols)
            .FirstOrDefault()?.TypeArgs;

    private static bool IsErrorUnionReturnCompatible(
        ShardType valueType,
        ShardType.ErrorUnionType union,
        ISymbolTable symbols)
    {
        if (IsAssignable(valueType, union.ValueType, symbols))
            return true;

        return valueType switch
        {
            ShardType.ErrorFamilyType err => err.Name == union.ErrorTypeName,
            ShardType.ErrorVariantType variant => variant.ErrorName == union.ErrorTypeName,
            ShardType.ErrorUnionType returnedUnion => returnedUnion.ErrorTypeName == union.ErrorTypeName
                && IsAssignable(returnedUnion.ValueType, union.ValueType, symbols),
            _ => false
        };
    }
}
