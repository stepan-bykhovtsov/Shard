using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Statements;

/// <summary>
/// Resolves <c>for (x in collection)</c> iteration plans across arrays, strings,
/// <c>iterator()</c> methods, and direct <c>hasNext()</c>/<c>next()</c> iterators.
/// </summary>
internal static class ForInPlanResolver
{
    public static StatementAnalyzer.ForInPlan Resolve(
        ShardType? collType,
        Func<string, TypeParameter?> lookupTypeParam,
        ISymbolTable symbols)
    {
        if (collType is null or ShardType.UnknownType)
            return new(StatementAnalyzer.ForInKind.Invalid, ShardType.Unknown);

        if (collType is ShardType.ErrorUnionType)
            return Invalid($"Cannot iterate over error union '{collType.DisplayName}'; handle the error with 'or' first.");

        if (collType.IsNullableType)
            return Invalid($"Cannot iterate over nullable value '{collType.DisplayName}'.");

        if (collType is ShardType.NamedType { Name: var rawCollName, TypeArgs: [var innerType] }
            && symbols.IsRawArrayName(rawCollName))
        {
            return new(StatementAnalyzer.ForInKind.CSharpForeach, innerType);
        }

        if (collType is ShardType.NamedType { Name: "string" })
            return new(StatementAnalyzer.ForInKind.CSharpForeach, ShardType.Named("char"));

        if (collType.ToSymbolName() is not string rawTypeName)
            return Invalid($"Type '{collType.DisplayName}' is not iterable.");

        var (effectiveTypeName, effectiveTarget) = ResolveTargetWithTypeParams(collType, rawTypeName, lookupTypeParam, symbols);
        if (symbols.FindMethod(effectiveTypeName, "iterator") is { Parameters.Count: 0 } iteratorMethod)
            return ResolveFromIteratorMethod(collType, effectiveTarget, iteratorMethod, lookupTypeParam, symbols);

        if (symbols.FindMethod(effectiveTypeName, "hasNext") is { Parameters.Count: 0 }
            && symbols.FindMethod(effectiveTypeName, "next") is { Parameters.Count: 0 })
        {
            return ResolveIteratorMethods(
                StatementAnalyzer.ForInKind.DirectIterator,
                collType,
                collType,
                null,
                null,
                lookupTypeParam,
                symbols);
        }

        return Invalid($"Type '{collType.DisplayName}' is not iterable.");
    }

    private static StatementAnalyzer.ForInPlan ResolveFromIteratorMethod(
        ShardType collType,
        ShardType effectiveTarget,
        FunctionDecl iteratorMethod,
        Func<string, TypeParameter?> lookupTypeParam,
        ISymbolTable symbols)
    {
        if (iteratorMethod.IsMutable && !collType.IsMutableType)
            return Invalid($"Cannot iterate over read-only '{collType.DisplayName}' because 'iterator()' is 'mut'.");

        var iterMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, symbols, "iterator");
        var iterType = ShardType.FromTypeRef(iteratorMethod.ReturnType, symbols);
        if (iterMap is not null)
            iterType = GenericTypeSubstitution.Substitute(iterType, iterMap);

        return ResolveIteratorMethods(
            StatementAnalyzer.ForInKind.IteratorCall,
            collType,
            iterType,
            iteratorMethod,
            iterMap,
            lookupTypeParam,
            symbols);
    }

    private static StatementAnalyzer.ForInPlan ResolveIteratorMethods(
        StatementAnalyzer.ForInKind kind,
        ShardType collType,
        ShardType iterType,
        FunctionDecl? iteratorMethod,
        IReadOnlyDictionary<string, ShardType>? iterMap,
        Func<string, TypeParameter?> lookupTypeParam,
        ISymbolTable symbols)
    {
        if (iterType is ShardType.ErrorUnionType)
            return Invalid($"Iterator returned for '{collType.DisplayName}' cannot be an error union ('{iterType.DisplayName}').");

        if (iterType.IsNullableType)
            return Invalid($"Iterator returned for '{collType.DisplayName}' cannot be nullable ('{iterType.DisplayName}').");

        if (iterType.ToSymbolName() is not string rawIterName)
            return Invalid($"Type '{iterType.DisplayName}' is not a valid iterator.");

        var (iterTypeName, iterTarget) = ResolveTargetWithTypeParams(iterType, rawIterName, lookupTypeParam, symbols);
        var hasNextMethod = symbols.FindMethod(iterTypeName, "hasNext");
        var nextMethod = symbols.FindMethod(iterTypeName, "next");
        if (hasNextMethod is null || hasNextMethod.Parameters.Count != 0 || nextMethod is null || nextMethod.Parameters.Count != 0)
            return Invalid($"Iterator type '{iterType.DisplayName}' must declare parameterless 'hasNext()' and 'next()' methods.");

        if ((hasNextMethod.IsMutable || nextMethod.IsMutable) && !iterType.IsMutableType)
        {
            string reason = kind == StatementAnalyzer.ForInKind.DirectIterator
                ? $"Cannot iterate over read-only '{collType.DisplayName}' because 'next()' is 'mut'; mark it 'mut'."
                : $"Iterator '{iterType.DisplayName}' returned by '{collType.DisplayName}.iterator()' must be 'mut' because 'next()' is 'mut'.";
            return Invalid(reason);
        }

        var hasNextMap = GenericTypeSubstitution.BuildMemberTypeMap(iterTarget, symbols, "hasNext");
        var hasNextRet = SubstituteReturnType(hasNextMethod, hasNextMap, symbols);
        if (hasNextRet is not ShardType.NamedType { Name: "bool", IsNullable: false })
            return Invalid($"Method 'hasNext()' on '{iterType.DisplayName}' must return 'bool', got '{hasNextRet.DisplayName}'.");

        var nextMap = GenericTypeSubstitution.BuildMemberTypeMap(iterTarget, symbols, "next");
        var elemType = SubstituteReturnType(nextMethod, nextMap, symbols);
        if (elemType is ShardType.VoidType)
            return Invalid($"Method 'next()' on '{iterType.DisplayName}' cannot return 'void'.");

        return new(kind, elemType, iterType, iteratorMethod, iterMap, hasNextMethod, nextMethod, nextMap);
    }

    private static ShardType SubstituteReturnType(
        FunctionDecl method,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        ISymbolTable symbols)
    {
        var ret = ShardType.FromTypeRef(method.ReturnType, symbols);
        return typeMap is not null ? GenericTypeSubstitution.Substitute(ret, typeMap) : ret;
    }

    private static (string TypeName, ShardType EffectiveTarget) ResolveTargetWithTypeParams(
        ShardType targetType,
        string rawTypeName,
        Func<string, TypeParameter?> lookupTypeParam,
        ISymbolTable symbols)
    {
        if (lookupTypeParam(rawTypeName) is { Constraint: { } constraintRef })
            return (symbols.ResolveTypeRefName(constraintRef), ShardType.FromTypeRef(constraintRef, symbols));
        return (rawTypeName, targetType);
    }

    private static StatementAnalyzer.ForInPlan Invalid(string message) =>
        new(StatementAnalyzer.ForInKind.Invalid, ShardType.Unknown, ErrorMessage: message);
}
