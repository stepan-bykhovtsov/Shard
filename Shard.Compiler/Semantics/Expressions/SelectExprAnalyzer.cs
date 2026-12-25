using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions;

/// <summary>
/// Semantic analyzer for <c>select { ... }</c> expressions and statements.
/// </summary>
internal sealed class SelectExprAnalyzer(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions,
    CapabilityCheckHelper capabilities)
{
    public ShardType AnalyzeSelect(
        SelectExpr selectExpr,
        ShardType? expectedType,
        bool isStatement,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        bool seenElse = false;
        bool seenCancelled = false;
        bool allArmsExit = selectExpr.Arms.Count > 0;
        ShardType? unifiedType = null;

        foreach (var arm in selectExpr.Arms)
        {
            int prevLine = diagnostics.CurrentLine;
            int line = AstSourceMap.GetLine(arm);
            if (line > 0)
                diagnostics.CurrentLine = line;
            try
            {
                var armScope = scope.CreateChild();
                switch (arm)
                {
                    case SelectRecvArm recv:
                        AnalyzeRecvArm(recv, scope, armScope, diagnostics);
                        break;
                    case SelectSendArm send:
                        AnalyzeSendArm(send, scope, diagnostics);
                        break;
                    case SelectAfterArm after:
                        AnalyzeAfterArm(after, scope, diagnostics);
                        break;
                    case SelectCancelledArm:
                        if (seenCancelled)
                            diagnostics.Error("Duplicate 'cancelled' arm in 'select'.");
                        seenCancelled = true;
                        RequireCancellationCapability(scope, diagnostics);
                        break;
                    case SelectElseArm:
                        if (seenElse)
                            diagnostics.Error("Duplicate 'else' arm in 'select'.");
                        seenElse = true;
                        break;
                }

                ShardType bodyType;
                if (arm.BodyStmt is not null)
                {
                    expressions.Statements?.AnalyzeStatement(arm.BodyStmt, armScope, diagnostics);
                    bodyType = FlowNarrowing.AlwaysExits(arm.BodyStmt, symbols) ? ShardType.Never : ShardType.Void;
                }
                else if (arm.BodyExpr is not null)
                {
                    bodyType = isStatement
                        ? expressions.AnalyzeExpr(arm.BodyExpr, armScope, diagnostics)
                        : expressions.AnalyzeExprWithExpected(arm.BodyExpr, expectedType, armScope, diagnostics);
                }
                else
                {
                    bodyType = ShardType.Void;
                }

                if (bodyType is not ShardType.NeverType)
                    allArmsExit = false;

                if (!isStatement)
                {
                    if (unifiedType is null)
                    {
                        unifiedType = bodyType;
                    }
                    else if (TypeCompatibility.TryUnifyTypes(unifiedType, bodyType, symbols, out var nextUnified))
                    {
                        unifiedType = nextUnified;
                    }
                    else
                    {
                        diagnostics.Error($"Incompatible arm types in 'select': '{unifiedType.DisplayName}' and '{bodyType.DisplayName}'.");
                    }
                }
            }
            finally
            {
                diagnostics.CurrentLine = prevLine;
            }
        }

        if (isStatement)
            return allArmsExit && seenElse ? ShardType.Never : ShardType.Void;

        return unifiedType ?? ShardType.Void;
    }

    private void AnalyzeRecvArm(SelectRecvArm recv, SemanticScope outerScope, SemanticScope armScope, IDiagnosticSink diagnostics)
    {
        var chanType = expressions.AnalyzeExpr(recv.ChannelExpr, outerScope, diagnostics);
        var elemType = ExtractChannelElementType(chanType, diagnostics);
        if (recv.BindingName is null)
            return;

        if (recv.ExplicitType is not null)
        {
            TypeCompatibility.ValidateTypeRef(recv.ExplicitType, symbols, diagnostics, outerScope);
            var explicitShard = ShardType.FromTypeRef(recv.ExplicitType, symbols);
            if (elemType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(elemType, explicitShard, symbols))
                diagnostics.Error($"Cannot assign received value of type '{elemType.DisplayName}' to '{recv.BindingName}' of type '{explicitShard.DisplayName}'.");
            armScope.SetLocal(recv.BindingName, explicitShard, isVar: false);
        }
        else
        {
            var boundType = recv.IsMutable ? elemType.AsMutable() : elemType.AsReadOnly();
            armScope.SetLocal(recv.BindingName, boundType, isVar: false);
        }
    }

    private void AnalyzeSendArm(SelectSendArm send, SemanticScope outerScope, IDiagnosticSink diagnostics)
    {
        var chanType = expressions.AnalyzeExpr(send.ChannelExpr, outerScope, diagnostics);
        var elemType = ExtractChannelElementType(chanType, diagnostics);
        var valType = elemType is not ShardType.UnknownType
            ? expressions.AnalyzeExprWithExpected(send.ValueExpr, elemType, outerScope, diagnostics)
            : expressions.AnalyzeExpr(send.ValueExpr, outerScope, diagnostics);
        if (elemType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(valType, elemType, symbols))
            diagnostics.Error($"Cannot send value of type '{valType.DisplayName}' on '{chanType.DisplayName}'.");
    }

    private void AnalyzeAfterArm(SelectAfterArm after, SemanticScope outerScope, IDiagnosticSink diagnostics)
    {
        var durType = expressions.AnalyzeExpr(after.DurationExpr, outerScope, diagnostics);
        if (durType is ShardType.UnknownType)
            return;
        string? sym = durType.AsNonNullable().ToSymbolName();
        if (durType.IsNullableType || durType is ShardType.ErrorUnionType || sym is null || ModulePathHelper.ShortName(sym) != "Duration")
            diagnostics.Error($"'after(...)' in 'select' expects 'Duration', got '{durType.DisplayName}'.");
    }

    private static ShardType ExtractChannelElementType(ShardType chanType, IDiagnosticSink diagnostics)
    {
        if (chanType is ShardType.UnknownType)
            return ShardType.Unknown;
        ExpressionTypeAnalyzer.RejectErrorUnionOrNullable(chanType, "'select' channel operation", diagnostics);
        if (chanType is ShardType.NamedType { TypeArgs: [var elem] } named
            && ConcurrencyValidator.IsConcurrencyBuiltin(named.Name, "Channel"))
        {
            return elem;
        }
        diagnostics.Error($"'select' channel arm expects 'Channel<T>', got '{chanType.DisplayName}'.");
        return ShardType.Unknown;
    }

    private void RequireCancellationCapability(SemanticScope scope, IDiagnosticSink diagnostics)
    {
        string cancelKey = symbols.FindBuiltinInterfaceKey("Cancellation") ?? "Cancellation";
        var (ns, sn) = ModulePathHelper.SplitCanonicalName(cancelKey);
        if (scope.Capabilities.FindProvider(cancelKey) is null && scope.Capabilities.FindProvider(sn) is null)
        {
            var req = new CapabilityRequirement(new TypeRef(sn, [], Namespace: string.IsNullOrEmpty(ns) ? null : ns), null, false);
            capabilities.CheckRequiredCapabilities([req], scope, "'cancelled' arm in 'select'", diagnostics);
        }
    }
}
