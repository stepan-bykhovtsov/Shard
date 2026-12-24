using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen;
using Shard.Compiler.CodeGen.Statements;
using Shard.Compiler.CodeGen.Types;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.CodeGen.Expressions;

internal sealed class CSharpOrElseLowerer(ITypeMapper typeMapper, CSharpExpressionLowerer lowerer)
{
    public LoweredExpr Lower(
        OrElseExpr orElse,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var res = symbols.GetOrElseResolution(orElse)
            ?? throw new InvalidOperationException("Missing OrElseResolution metadata from semantic analyzer.");
        var target = lowerer.Lower(orElse.Target, preamble, scope, symbols, context, indent);
        string resVar = context.NextTempVar("res");
        CSharpExpressionLowerer.AppendLine(preamble, indent, $"var {resVar} = {target.CsExpr};");

        return res.Kind switch
        {
            OrElseResolutionKind.ToNull => EmitToNull(resVar, res, symbols, preamble, context, indent),
            OrElseResolutionKind.Fallback => EmitFallback(orElse, resVar, res, scope, symbols, preamble, context, indent),
            _ => EmitExitingHandler(orElse, resVar, res, scope, symbols, preamble, context, indent)
        };
    }

    private LoweredExpr EmitToNull(
        string resVar,
        OrElseResolution res,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        string nullableType = typeMapper.MapShardType(res.ValueType, symbols);
        string valVar = context.NextTempVar("val");
        CSharpExpressionLowerer.AppendLine(preamble, indent, $"{nullableType} {valVar} = {resVar}.IsOk ? ({nullableType}){resVar}.Value : default;");
        return new LoweredExpr(valVar);
    }

    private LoweredExpr EmitExitingHandler(
        OrElseExpr orElse,
        string resVar,
        OrElseResolution res,
        EmitterScope scope,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        CSharpExpressionLowerer.AppendLine(preamble, indent, $"if (!{resVar}.IsOk)");
        CSharpExpressionLowerer.AppendLine(preamble, indent, "{");
        var handlerScope = CreateHandlerScope(orElse.Handler, resVar, res.SourceErrorTypeName, scope, preamble, context, indent + 1);
        EmitExitingBody(orElse.Handler, res, resVar, handlerScope, symbols, preamble, context, indent + 1);
        CSharpExpressionLowerer.AppendLine(preamble, indent, "}");

        return res.ValueType is ShardType.VoidType
            ? new LoweredExpr("", IsVoidOrNever: true)
            : new LoweredExpr($"{resVar}.Value");
    }

    private void EmitExitingBody(
        Expr handler,
        OrElseResolution res,
        string resVar,
        EmitterScope handlerScope,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        switch (res.Kind)
        {
            case OrElseResolutionKind.EarlyReturn when handler is ReturnExpr ret:
                lowerer.EmitReturn(ret.Value, preamble, handlerScope, symbols, context, indent);
                break;
            case OrElseResolutionKind.Panic when handler is CallExpr panicCall:
                lowerer.EmitPanicStmt(panicCall, preamble, handlerScope, symbols, context, indent);
                break;
            case OrElseResolutionKind.PropagateError when handler is ErrorVarExpr:
                string errCs = handlerScope.LookupLocal("error")?.CsExpression ?? $"{resVar}.Error";
                CSharpExpressionLowerer.AppendLine(preamble, indent, $"return {WrapErrorResult(handlerScope, symbols, errCs)};");
                break;
            default:
                var lowered = lowerer.Lower(handler, preamble, handlerScope, symbols, context, indent);
                CSharpExpressionLowerer.AppendLine(preamble, indent, $"return {WrapErrorResult(handlerScope, symbols, lowered.CsExpr)};");
                break;
        }
    }

    private LoweredExpr EmitFallback(
        OrElseExpr orElse,
        string resVar,
        OrElseResolution res,
        EmitterScope scope,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        bool isVoid = res.ValueType is ShardType.VoidType;
        string? valVar = isVoid ? null : context.NextTempVar("val");
        if (!isVoid)
            CSharpExpressionLowerer.AppendLine(preamble, indent, $"{typeMapper.MapShardType(res.ValueType, symbols)} {valVar};");

        CSharpExpressionLowerer.AppendLine(preamble, indent, $"if (!{resVar}.IsOk)");
        CSharpExpressionLowerer.AppendLine(preamble, indent, "{");
        var handlerScope = CreateHandlerScope(orElse.Handler, resVar, res.SourceErrorTypeName, scope, preamble, context, indent + 1);
        EmitFallbackBranch(orElse.Handler, valVar, res.ValueType, handlerScope, symbols, preamble, context, indent + 1);
        CSharpExpressionLowerer.AppendLine(preamble, indent, "}");
        if (!isVoid)
        {
            CSharpExpressionLowerer.AppendLine(preamble, indent, "else");
            CSharpExpressionLowerer.AppendLine(preamble, indent, "{");
            CSharpExpressionLowerer.AppendLine(preamble, indent + 1, $"{valVar} = {resVar}.Value;");
            CSharpExpressionLowerer.AppendLine(preamble, indent, "}");
        }

        return isVoid ? new LoweredExpr("", IsVoidOrNever: true) : new LoweredExpr(valVar!);
    }

    private void EmitFallbackBranch(
        Expr handler,
        string? valVar,
        ShardType targetType,
        EmitterScope handlerScope,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        if (handler is BlockExpr blockExpr)
        {
            lowerer.EmitBlockExprContent(blockExpr, valVar, handlerScope, symbols, preamble, context, indent, targetType);
            return;
        }

        lowerer.EmitResultExpr(handler, valVar, handlerScope, symbols, preamble, context, indent, targetType);
    }

    private static EmitterScope CreateHandlerScope(
        Expr handler,
        string resVar,
        string errorTypeName,
        EmitterScope parentScope,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        var handlerScope = new EmitterScope(parentScope);
        if (!ErrorVarUsageAnalyzer.UsesErrorVar(handler))
            return handlerScope;

        string csErrVar = parentScope.LookupLocal("error") is null ? "error" : context.NextTempVar("err");
        CSharpExpressionLowerer.AppendLine(preamble, indent, $"var {csErrVar} = {resVar}.Error;");
        handlerScope.Locals["error"] = new LocalBinding(errorTypeName, csErrVar);
        return handlerScope;
    }

    private string WrapErrorResult(EmitterScope scope, ISymbolTable symbols, string errorExprCs)
    {
        var retType = scope.CurrentReturnType
            ?? throw new InvalidOperationException("Cannot propagate or wrap error outside a function.");
        return $"{typeMapper.MapType(retType, symbols)}.Err({errorExprCs})";
    }
}
