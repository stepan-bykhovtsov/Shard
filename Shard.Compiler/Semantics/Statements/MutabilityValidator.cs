using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Expressions;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Statements;

/// <summary>
/// Shared validation helpers for variable/field mutability and variable binding type resolution.
/// </summary>
internal static class MutabilityValidator
{
    public static void ValidateTargetMutation(
        Expr target,
        ISymbolTable symbols,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (target is IdentifierExpr id && scope.LookupDeclaredShardType(id.Name) is not null)
        {
            var boundary = scope.GetOuterImmutBoundary(id.Name);
            if (boundary == ImmutBoundaryKind.Test)
                diagnostics.Error($"Cannot modify outer variable '{id.Name}' inside 'test'.");
            else if (boundary == ImmutBoundaryKind.Spawn)
                diagnostics.Error($"Cannot modify outer variable '{id.Name}' inside 'spawn'.");
            else if (boundary == ImmutBoundaryKind.ThreadSpawn)
                diagnostics.Error($"Cannot modify outer variable '{id.Name}' inside 'Threads.spawn'.");
            else if (!scope.IsVarBinding(id.Name))
                diagnostics.Error($"Cannot reassign immutable 'val' binding '{id.Name}'.");
            else if (scope.IsInsideImpl && !scope.IsInsideMutableMethod && scope.IsMemberField(id.Name) && !scope.IsInnerBinding(id.Name))
                diagnostics.Error($"Cannot modify field '{id.Name}' inside non-mut method; mark the method 'mut fun' or the field 'inner'.");
            return;
        }

        if (target is ThisExpr)
        {
            diagnostics.Error("Cannot reassign 'this'.");
            return;
        }

        if (target is MemberAccessExpr ma
            && symbols.GetExprType(ma.Target) is { } objType
            && objType is not ShardType.UnknownType)
        {
            var field = objType.AsNonNullable().ToSymbolName() is string typeName
                ? symbols.FindField(typeName, ma.MemberName)
                : null;
            if (field is not null)
            {
                if (!field.IsVar)
                    diagnostics.Error($"Cannot assign to immutable 'val' field '{ma.MemberName}' on '{objType.AsNonNullable().ToSymbolName()}'.");
                if (!objType.IsMutableType && !(ma.Target is ThisExpr && field.IsInner && !scope.IsInsideSpawnBoundary))
                    diagnostics.Error($"Cannot modify field '{ma.MemberName}' on read-only '{objType.DisplayName}'.");
            }
            else if (ma.Target is ThisExpr && scope.IsMemberField(ma.MemberName))
            {
                if (!scope.IsVarBinding(ma.MemberName))
                    diagnostics.Error($"Cannot assign to immutable 'val' field '{ma.MemberName}'.");
                if (!objType.IsMutableType && !(scope.IsInnerBinding(ma.MemberName) && !scope.IsInsideSpawnBoundary))
                    diagnostics.Error($"Cannot modify field '{ma.MemberName}' on read-only '{objType.DisplayName}'.");
            }
            else if (!objType.IsMutableType)
            {
                diagnostics.Error($"Cannot modify field '{ma.MemberName}' on read-only '{objType.DisplayName}'.");
            }
        }
    }

    public static ShardType ResolveVarDeclType(
        VarDeclStmt varDecl,
        string bindingKind,
        IExpressionTypeAnalyzer expressions,
        ISymbolTable symbols,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        TypeCompatibility.ValidateTypeRef(varDecl.ExplicitType, symbols, diagnostics, scope);

        if (varDecl.ExplicitType is null)
        {
            var initType = varDecl.Initializer is not null
                ? expressions.AnalyzeShardType(varDecl.Initializer, scope, diagnostics)
                : ShardType.Unknown;

            if (!varDecl.IsMutable)
                return initType.AsReadOnly();

            if (varDecl.Initializer is not null && initType is not ShardType.UnknownType && !initType.IsMutableType)
                diagnostics.Error($"Cannot initialize 'mut' {bindingKind} '{varDecl.Name}' with read-only value of type '{initType.DisplayName}'.");
            return initType.AsMutable();
        }

        var explicitType = ShardType.FromTypeRef(varDecl.ExplicitType, symbols);
        if (varDecl.Initializer is not null)
        {
            var explicitInitType = expressions.AnalyzeShardTypeWithExpected(varDecl.Initializer, explicitType, scope, diagnostics);
            if (!TypeCompatibility.IsAssignable(explicitInitType, explicitType, symbols))
                diagnostics.Error($"Cannot assign value of type '{explicitInitType.DisplayName}' to {bindingKind} '{varDecl.Name}' of type '{explicitType.DisplayName}'.");
        }

        return explicitType;
    }
}
