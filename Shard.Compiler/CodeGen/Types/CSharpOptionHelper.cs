using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.CodeGen.Types;

internal static class CSharpOptionHelper
{
    public static bool IsTypeParamNullableRef(TypeRef? typeRef, ISymbolTable symbols, bool ignoreErrorType = false) =>
        typeRef is { IsNullable: true, TypeArgs.Count: 0 }
        && (ignoreErrorType || typeRef.ErrorType is null)
        && !symbols.IsKnownType(symbols.ResolveTypeRefName(typeRef));

    public static bool IsTypeParamNullableShard(ShardType? type, ISymbolTable symbols) =>
        type is ShardType.NamedType { IsNullable: true, TypeArgs: null or { Count: 0 } } n && !symbols.IsKnownType(n.Name);

    public static bool IsOptionRepresented(ShardType? type, ISymbolTable symbols) =>
        IsTypeParamNullableShard(type, symbols) || (type?.NullableDepth ?? 0) >= 2;

    public static bool IsValueType(ShardType type) =>
        type is ShardType.NamedType n && CSharpTypeMapper.IsValueTypeName(n.Name);

    public static string WrapToOption(string csExpr, ShardType boundType)
    {
        if (boundType.IsNullableType)
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ToOptionIdentity({csExpr})";

        return IsValueType(boundType)
            ? $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ToOptionVal({csExpr})"
            : $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ToOptionRef({csExpr})";
    }

    public static string UnwrapFromOption(string csExpr, ShardType boundType)
    {
        if (boundType.IsNullableType)
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionIdentity({csExpr})";

        return IsValueType(boundType)
            ? $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionVal({csExpr})"
            : $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionRef({csExpr})";
    }

    public static string FormatUnwrapNotNull(string csExpr, ShardType? operandType, ISymbolTable symbols)
    {
        if (IsOptionRepresented(operandType, symbols))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapNotNullOption({csExpr})";

        if (operandType?.UnwrapOptional() is { } nonNull && IsValueType(nonNull))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapNotNullVal({csExpr})";

        return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapNotNullRef({csExpr})";
    }

    public static string FormatNullableEqCall(
        string leftCs,
        string rightCs,
        string capVar,
        ShardType? leftType,
        ShardType? rightType,
        ShardType operandType,
        ISymbolTable symbols)
    {
        if (IsOptionRepresented(leftType, symbols) || IsOptionRepresented(rightType, symbols))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__EqNullableOption({leftCs}, {rightCs}, {capVar}.eq)";

        return IsValueType(operandType)
            ? $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__EqNullableVal({leftCs}, {rightCs}, {capVar}.eq)"
            : $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__EqNullableRef({leftCs}, {rightCs}, {capVar}.eq)";
    }

    public static string MaybeUnwrapOption(
        string csExpr,
        TypeRef? unsubstitutedType,
        IReadOnlyDictionary<string, ShardType> typeMap,
        ISymbolTable symbols)
    {
        if (unsubstitutedType?.ErrorType is not null)
        {
            if (!TryResolveBoundType(unsubstitutedType, typeMap, symbols, out var errBoundType, ignoreErrorType: true))
                return csExpr;

            if (errBoundType.IsNullableType)
                return csExpr;

            return IsValueType(errBoundType)
                ? $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionResultVal({csExpr})"
                : $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionResultRef({csExpr})";
        }

        if (!TryResolveBoundType(unsubstitutedType, typeMap, symbols, out var boundType))
            return csExpr;

        // When boundType is already nullable (e.g. V = string?), the substituted Shard type
        // has NullableDepth >= 2 and is represented in C# directly as ShardOption<string?>.
        // Preserve it intact so callers can distinguish Some(null) from None.
        if (boundType.IsNullableType)
            return csExpr;

        return UnwrapFromOption(csExpr, boundType);
    }

    public static List<string> ConvertOptionArguments(
        ITypeMapper typeMapper,
        IReadOnlyList<Parameter> parameters,
        IReadOnlyList<Expr?> rawArgs,
        List<string> args,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        ISymbolTable symbols)
    {
        var result = new List<string>(args);
        if (typeMap is null || typeMap.Count == 0)
            return result;

        int count = Math.Min(parameters.Count, Math.Min(rawArgs.Count, result.Count));
        for (int i = 0; i < count; i++)
            result[i] = ConvertOptionValue(typeMapper, parameters[i].Type, rawArgs[i], result[i], typeMap, symbols);
        return result;
    }

    public static string ConvertOptionValue(
        ITypeMapper typeMapper,
        TypeRef targetType,
        Expr? rawArg,
        string csArg,
        IReadOnlyDictionary<string, ShardType> typeMap,
        ISymbolTable symbols)
    {
        if (rawArg is NullLiteralExpr
            && targetType is { TypeArgs.Count: 0 }
            && typeMap.TryGetValue(targetType.Name, out var mappedTarget)
            && IsOptionRepresented(mappedTarget, symbols))
        {
            return $"{typeMapper.MapShardType(mappedTarget, symbols)}.None";
        }

        if (rawArg is NullLiteralExpr
            && IsTypeParamNullableRef(targetType, symbols)
            && typeMap.TryGetValue(targetType.Name, out var innerParam)
            && innerParam is ShardType.NamedType ip && !symbols.IsKnownType(ip.Name))
        {
            return $"ShardOption<{typeMapper.MapShardType(ip.AsNonNullable(), symbols)}>.None";
        }

        if (!TryResolveBoundType(targetType, typeMap, symbols, out var boundType))
            return csArg;

        string boundCs = typeMapper.MapShardType(boundType, symbols);
        if (rawArg is NullLiteralExpr)
            return $"ShardOption<{boundCs}>.None";

        var argShard = rawArg is not null ? symbols.GetExprType(rawArg) : null;
        if (argShard is not null && argShard.NullableDepth > boundType.NullableDepth)
        {
            if (boundType.IsNullableType)
                return csArg;

            return IsValueType(boundType)
                ? $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ToOptionVal({csArg})"
                : $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ToOptionRef({csArg})";
        }

        return $"ShardOption<{boundCs}>.Some({csArg})";
    }

    private static bool TryResolveBoundType(
        TypeRef? typeRef,
        IReadOnlyDictionary<string, ShardType> typeMap,
        ISymbolTable symbols,
        out ShardType boundType,
        bool ignoreErrorType = false)
    {
        boundType = null!;
        if (!IsTypeParamNullableRef(typeRef, symbols, ignoreErrorType))
            return false;

        if (!typeMap.TryGetValue(typeRef!.Name, out var resolved))
            return false;

        if (resolved is ShardType.NamedType bn && !symbols.IsKnownType(bn.Name))
            return false;

        boundType = resolved;
        return true;
    }
}
