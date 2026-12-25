using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Expressions;
using Shard.Compiler.Semantics.Statements;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Calls;

/// <summary>
/// Analyzes member method calls, error variant constructor calls, and static library calls.
/// </summary>
internal sealed class MemberAndStaticCallAnalyzer(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions,
    ExpressionAccessAnalyzer access,
    StaticAndObjectInitAnalyzer staticAndObjectInit,
    CallExpressionAnalyzer calls)
{
    public ShardType AnalyzeMemberCall(
        CallExpr call,
        MemberAccessExpr ma,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (access.TryResolveErrorQualifier(ma.Target, scope, out var errDecl, out var errTarget, out var errCanonicalKey))
            return AnalyzeErrorVariantCall(ma, errTarget!, errCanonicalKey!, errDecl!, arguments, argTypes, diagnostics);

        if (scope.LookupLocalShardType((ma.Target as IdentifierExpr)?.Name ?? "") is null
            && expressions.MatchAndPatterns.TryAnalyzeUnionVariantCall(call, ma, arguments, argTypes, null, scope, diagnostics, out var unionVariantRes))
        {
            return unionVariantRes;
        }

        var targetType = expressions.AnalyzeExpr(ma.Target, scope, diagnostics);
        if (ExpressionAccessAnalyzer.TryResolveTargetTypeName(targetType, "have method", ma.MemberName, diagnostics) is not string typeName)
            return ShardType.Unknown;

        var (effectiveTypeName, effectiveTarget) = ExpressionTypeAnalyzer.ResolveEffectiveTarget(targetType, typeName, scope, symbols);
        var methods = symbols.GetMethodOverloads(effectiveTypeName, ma.MemberName);
        if (methods.Count == 0)
            return AnalyzeFieldFunctionCall(effectiveTypeName, effectiveTarget, ma.MemberName, arguments, argTypes, diagnostics);

        if (methods.Count == 1)
            return InvokeSingleMemberMethod(call, ma, targetType, effectiveTarget, methods[0], arguments, argTypes, scope, diagnostics);

        return InvokeOverloadedMemberMethod(call, ma, targetType, effectiveTypeName, effectiveTarget, methods, arguments, argTypes, scope, diagnostics);
    }

    public ShardType AnalyzeStaticCall(
        CallExpr call,
        StaticAccessExpr sa,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (expressions.MatchAndPatterns.TryAnalyzeEnumOrUnionStaticCall(call, sa, arguments, argTypes, null, scope, diagnostics, out var adtResult))
            return adtResult;

        if (staticAndObjectInit.TryResolveStaticLibraryTarget(sa.Target, scope, diagnostics, out var lib, out var libIface, out string displayName))
        {
            IReadOnlyList<FunctionDecl> methods = [];
            if (lib is not null)
            {
                methods = symbols.GetLibraryMethodOverloads(lib, sa.MemberName);
            }
            else if (libIface is not null)
            {
                string ifaceKey = symbols.GetCanonicalKey(libIface);
                if (!symbols.IsRawArraysName(ifaceKey))
                {
                    diagnostics.Error($"Cannot call method '{sa.MemberName}' directly on library interface '{libIface.Name}'; call a concrete '<Lib>:{libIface.Name}' or use 'uselib <Lib>:{libIface.Name}'.");
                    return ShardType.Unknown;
                }
                methods = symbols.GetMethodOverloads(ifaceKey, sa.MemberName);
            }

            if (methods.Count > 0)
            {
                var result = ValidateAndResolveStaticMethods(call, sa, displayName, methods, arguments, argTypes, scope, diagnostics);
                return ValidateAndNormalizeConcurrencyStaticCall(sa, lib, displayName, result, argTypes, diagnostics);
            }

            diagnostics.Error($"Library '{displayName}' does not have method '{sa.MemberName}'.");
            return ShardType.Unknown;
        }

        if (sa.Target is ImplRefExpr or IdentifierExpr || (sa.Target is QualifiedRefExpr && scope.UnitScope is null))
        {
            diagnostics.Error($"Unknown library '{displayName}'.");
            return ShardType.Unknown;
        }

        if (sa.Target is not QualifiedRefExpr)
        {
            expressions.AnalyzeExpr(sa.Target, scope, diagnostics);
            diagnostics.Error($"'{displayName}' is not a library.");
        }
        return ShardType.Unknown;
    }

    private ShardType AnalyzeFieldFunctionCall(
        string effectiveTypeName,
        ShardType effectiveTarget,
        string memberName,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        IDiagnosticSink diagnostics)
    {
        var typeMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, symbols, memberName);
        if (symbols.FindField(effectiveTypeName, memberName) is { } field)
        {
            var fieldType = ShardType.FromTypeRef(field.Type, symbols);
            if (typeMap is not null)
                fieldType = GenericTypeSubstitution.Substitute(fieldType, typeMap);
            if (fieldType is ShardType.FunctionType fnFieldType)
            {
                if (fnFieldType.IsNullable)
                {
                    diagnostics.Error($"Cannot call nullable function field '{memberName}' directly.");
                    return ShardType.Unknown;
                }
                calls.ValidateFunctionTypeCall($"field '{memberName}'", fnFieldType, arguments, argTypes, diagnostics);
                return fnFieldType.ReturnType;
            }
        }
        diagnostics.Error($"Type '{effectiveTypeName}' does not have method '{memberName}'.");
        return ShardType.Unknown;
    }

    private ShardType InvokeSingleMemberMethod(
        CallExpr call,
        MemberAccessExpr ma,
        ShardType targetType,
        ShardType effectiveTarget,
        FunctionDecl method,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var typeMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, symbols, ma.MemberName, method);
        (symbols as SymbolTable)?.RecordResolvedCallTarget(call, method);

        IReadOnlyList<ShardType>? explicitArgs = ma.TypeArgs is { Count: > 0 } rawExplicit
            ? TypeArgumentHelper.ResolveTypeArgs(rawExplicit, symbols, scope, diagnostics)
            : null;
        Dictionary<string, ShardType>? methodTypeMap;
        if (explicitArgs is not null)
        {
            if (method.TypeParams is { Count: > 0 } tp)
            {
                methodTypeMap = TypeArgumentHelper.ValidateAndBuildTypeMap(
                    tp,
                    explicitArgs,
                    symbols,
                    scope,
                    diagnostics,
                    $"Method '{ma.MemberName}'",
                    $"method '{ma.MemberName}'",
                    buildMapOnCountMismatch: true);
                (symbols as SymbolTable)?.RecordCallTypeArgs(call, explicitArgs);
            }
            else
            {
                diagnostics.Error($"Method '{ma.MemberName}' is not generic and cannot accept type arguments.");
                methodTypeMap = null;
            }
        }
        else
        {
            methodTypeMap = calls.InferSingleCallableTypeArgs(
                method,
                argTypes,
                $"method '{ma.MemberName}'",
                $"Could not infer type arguments for method '{ma.MemberName}'.",
                scope,
                diagnostics,
                inferred => (symbols as SymbolTable)?.RecordCallTypeArgs(call, inferred));
        }

        if (methodTypeMap is not null)
        {
            typeMap = typeMap is not null ? new Dictionary<string, ShardType>(typeMap) : new Dictionary<string, ShardType>();
            foreach (var (k, v) in methodTypeMap)
                typeMap[k] = v;
        }

        if (method.IsMutable && !targetType.IsMutableType)
            diagnostics.Error($"Cannot call 'mut fun {ma.MemberName}' on read-only '{targetType.DisplayName}'.");

        return calls.CompleteInvocation(
            $"Method '{ma.MemberName}'",
            $"method '{ma.MemberName}'",
            method,
            typeMap,
            arguments,
            argTypes,
            scope,
            diagnostics);
    }

    private ShardType InvokeOverloadedMemberMethod(
        CallExpr call,
        MemberAccessExpr ma,
        ShardType targetType,
        string effectiveTypeName,
        ShardType effectiveTarget,
        IReadOnlyList<FunctionDecl> methods,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        IReadOnlyList<ShardType>? explicitArgs = ma.TypeArgs is { Count: > 0 } rawExplicit
            ? TypeArgumentHelper.ResolveTypeArgs(rawExplicit, symbols, scope, diagnostics)
            : null;
        OverloadMatch? matchedMember = null;
        foreach (var candidate in methods)
        {
            var baseMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, symbols, ma.MemberName, candidate);
            if (OverloadResolver.TryMatchCandidate(candidate, explicitArgs, arguments.Count, argTypes, scope, symbols, baseMap) is { } m)
            {
                matchedMember = m;
                break;
            }
        }

        if (matchedMember is null)
        {
            string argsDisplay = string.Join(", ", argTypes.Select(t => t.DisplayName));
            diagnostics.Error($"No matching overload for method '{ma.MemberName}' on '{effectiveTypeName}' with arguments ({argsDisplay}).");
            return ShardType.Unknown;
        }

        (symbols as SymbolTable)?.RecordResolvedCallTarget(call, matchedMember.Target);
        if (matchedMember.InferredTypeArgs is { Count: > 0 } inferredMemberArgs)
            (symbols as SymbolTable)?.RecordCallTypeArgs(call, inferredMemberArgs);

        if (matchedMember.Target.IsMutable && !targetType.IsMutableType)
            diagnostics.Error($"Cannot call 'mut fun {ma.MemberName}' on read-only '{targetType.DisplayName}'.");

        return calls.CompleteInvocation(
            $"Method '{ma.MemberName}'",
            $"method '{ma.MemberName}'",
            matchedMember.Target,
            matchedMember.TypeMap,
            arguments,
            argTypes,
            scope,
            diagnostics);
    }

    private ShardType AnalyzeErrorVariantCall(
        MemberAccessExpr ma,
        Expr errTarget,
        string errCanonicalKey,
        ErrorDecl errDecl,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        IDiagnosticSink diagnostics)
    {
        (symbols as SymbolTable)?.RecordExprType(errTarget, ShardType.ErrorType(errCanonicalKey));
        (symbols as SymbolTable)?.RecordResolvedExprSymbol(errTarget, errCanonicalKey);
        var variant = errDecl.Variants.FirstOrDefault(v => v.Name == ma.MemberName);
        if (variant is null)
        {
            diagnostics.Error($"Error type '{errDecl.Name}' does not contain variant '{ma.MemberName}'.");
            return ShardType.Unknown;
        }

        if (variant.Fields.Count == 0)
            diagnostics.Error($"Error variant '{errDecl.Name}.{ma.MemberName}' takes no fields and cannot be called.");
        else
            ReturnValidator.ValidateArguments($"error variant '{errDecl.Name}.{ma.MemberName}'", variant.Fields, arguments, argTypes, symbols, diagnostics);

        var result = ShardType.ErrorVariant(errCanonicalKey, ma.MemberName);
        (symbols as SymbolTable)?.RecordExprType(ma, result);
        return result;
    }

    private ShardType ValidateAndResolveStaticMethods(
        CallExpr call,
        StaticAccessExpr sa,
        string libName,
        IReadOnlyList<FunctionDecl> methods,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        IReadOnlyList<ShardType>? explicitArgsList = sa.TypeArgs is { Count: > 0 } explicitArgs
            ? TypeArgumentHelper.ResolveTypeArgs(explicitArgs, symbols, scope, diagnostics)
            : null;

        if (methods.Count == 1)
        {
            var single = methods[0];
            (symbols as SymbolTable)?.RecordResolvedCallTarget(call, single);
            return ValidateAndResolveSingleStaticMethod(sa, libName, single, explicitArgsList, arguments, argTypes, scope, diagnostics);
        }

        var match = OverloadResolver.SelectFirstMatchingOverload(methods, explicitArgsList, arguments.Count, argTypes, scope, symbols);
        if (match is null)
        {
            CallExpressionAnalyzer.ReportNoMatchingOverload($"{libName}::{sa.MemberName}", explicitArgsList, argTypes, diagnostics);
            return ShardType.Unknown;
        }

        (symbols as SymbolTable)?.RecordResolvedCallTarget(call, match.Target);
        if (match.InferredTypeArgs is { Count: > 0 } inferredList)
            (symbols as SymbolTable)?.RecordStaticCallTypeArgs(sa, inferredList);

        return calls.CompleteInvocation(
            $"Method '{libName}::{sa.MemberName}'",
            $"method '{libName}::{sa.MemberName}'",
            match.Target,
            match.TypeMap,
            arguments,
            argTypes,
            scope,
            diagnostics);
    }

    private ShardType ValidateAndResolveSingleStaticMethod(
        StaticAccessExpr sa,
        string libName,
        FunctionDecl method,
        IReadOnlyList<ShardType>? explicitArgsList,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        Dictionary<string, ShardType>? typeMap = null;
        if (method.TypeParams is { Count: > 0 } typeParams)
        {
            if (explicitArgsList is not null)
            {
                typeMap = TypeArgumentHelper.ValidateAndBuildTypeMap(
                    typeParams,
                    explicitArgsList,
                    symbols,
                    scope,
                    diagnostics,
                    $"Method '{libName}::{sa.MemberName}'",
                    $"method '{libName}::{sa.MemberName}'",
                    buildMapOnCountMismatch: true);
                (symbols as SymbolTable)?.RecordStaticCallTypeArgs(sa, explicitArgsList);
            }
            else
            {
                typeMap = calls.InferSingleCallableTypeArgs(
                    method,
                    argTypes,
                    $"method '{libName}::{sa.MemberName}'",
                    $"Could not infer type arguments for '{libName}::{sa.MemberName}'; specify them explicitly.",
                    scope,
                    diagnostics,
                    inferred => (symbols as SymbolTable)?.RecordStaticCallTypeArgs(sa, inferred));
            }
        }
        else if (explicitArgsList is not null)
        {
            diagnostics.Error($"Method '{libName}::{sa.MemberName}' is not generic and cannot accept type arguments.");
        }

        return calls.CompleteInvocation(
            $"Method '{libName}::{sa.MemberName}'",
            $"method '{libName}::{sa.MemberName}'",
            method,
            typeMap,
            arguments,
            argTypes,
            scope,
            diagnostics);
    }

    private ShardType ValidateAndNormalizeConcurrencyStaticCall(
        StaticAccessExpr sa,
        LibraryDecl? lib,
        string displayName,
        ShardType result,
        IReadOnlyList<ShardType> argTypes,
        IDiagnosticSink diagnostics)
    {
        string libKey = lib is not null ? symbols.GetCanonicalKey(lib) : displayName;
        if (ConcurrencyValidator.IsConcurrencyBuiltin(libKey, "Shared") && sa.MemberName == "of" && argTypes.Count == 1)
        {
            IReadOnlyList<ShardType>? explicitArgs = sa.TypeArgs is { Count: > 0 } raw
                ? TypeArgumentHelper.ResolveTypeArgs(raw, symbols)
                : null;
            ConcurrencyValidator.ValidateSharedOf(argTypes[0], explicitArgs, symbols, diagnostics);
            if (result is ShardType.NamedType { TypeArgs: [var inner] } named)
                return named with { TypeArgs = [inner.AsReadOnly()] };
        }
        else if (ConcurrencyValidator.IsConcurrencyBuiltin(libKey, "Channel")
            && sa.MemberName is "bounded" or "unbounded"
            && result is ShardType.NamedType { TypeArgs: [var elem] })
        {
            ConcurrencyValidator.ValidateChannelElementType(elem, symbols, diagnostics);
        }
        return result;
    }
}
