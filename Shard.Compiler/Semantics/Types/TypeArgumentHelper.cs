using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Semantics.Types;

/// <summary>
/// Shared resolution and constraint validation helpers for explicit generic type arguments.
/// </summary>
internal static class TypeArgumentHelper
{
    public static List<ShardType> ResolveTypeArgs(
        IReadOnlyList<TypeArg> rawArgs,
        ISymbolTable symbols,
        SemanticScope? scope = null,
        IDiagnosticSink? diagnostics = null)
    {
        var result = new List<ShardType>(rawArgs.Count);
        foreach (var arg in rawArgs.OfType<TypeRefArg>())
        {
            if (diagnostics is not null)
                TypeCompatibility.ValidateTypeRef(arg.Type, symbols, diagnostics, scope);
            result.Add(ShardType.FromTypeRef(arg.Type, symbols));
        }
        return result;
    }

    public static Dictionary<string, ShardType>? ValidateAndBuildTypeMap(
        IReadOnlyList<TypeParameter>? typeParams,
        IReadOnlyList<ShardType> resolvedArgs,
        ISymbolTable symbols,
        SemanticScope? scope,
        IDiagnosticSink diagnostics,
        string ownerCapitalized,
        string ownerConstraintDisplay,
        bool buildMapOnCountMismatch = false)
    {
        if (typeParams is not { Count: > 0 })
            return null;

        if (resolvedArgs.Count != typeParams.Count)
        {
            diagnostics.Error($"{ownerCapitalized} expects {typeParams.Count} type argument(s), got {resolvedArgs.Count}.");
            return buildMapOnCountMismatch
                ? GenericTypeSubstitution.BuildTypeMap(typeParams, resolvedArgs)
                : null;
        }

        GenericTypeSubstitution.ValidateConstraints(typeParams, resolvedArgs, symbols, diagnostics, ownerConstraintDisplay, scope);
        return GenericTypeSubstitution.BuildTypeMap(typeParams, resolvedArgs);
    }
}
