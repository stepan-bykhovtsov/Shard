using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;

namespace Shard.Compiler.CodeGen;

internal sealed record LoweredExpr(string CsExpr, bool IsVoidOrNever = false);

internal sealed class CSharpExpressionLowerer(
    ITypeMapper typeMapper,
    CSharpExpressionEmitter exprEmitter,
    CSharpStatementEmitter stmtEmitter)
{
    public LoweredExpr Lower(
        Expr expr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent) => expr switch
    {
        OrElseExpr orElse => LowerOrElse(orElse, preamble, scope, symbols, context, indent),
        BlockExpr blockExpr => LowerBlockExpr(blockExpr, preamble, scope, symbols, context, indent),
        IfExpr ifExpr => LowerIfExpr(ifExpr, preamble, scope, symbols, context, indent),
        BinaryExpr bin => LowerBinaryExpr(bin, preamble, scope, symbols, context, indent),
        ReturnExpr retExpr => LowerReturnExpr(retExpr, preamble, scope, symbols, context, indent),
        CallExpr call => LowerCallExpr(call, preamble, scope, symbols, context, indent),
        LambdaExpr lambda => new LoweredExpr(exprEmitter.EmitLambda(lambda, scope, symbols, context)),
        AnonImplExpr anon => new LoweredExpr(exprEmitter.EmitAnonImpl(anon, scope, symbols, context)),
        _ => LowerCompoundOrLeaf(expr, preamble, scope, symbols, context, indent)
    };

    private LoweredExpr LowerCompoundOrLeaf(
        Expr expr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent) => expr switch
    {
        MemberAccessExpr ma => LowerMemberAccess(ma, preamble, scope, symbols, context, indent),
        IndexExpr idx => LowerIndexExpr(idx, preamble, scope, symbols, context, indent),
        InterpolatedStringExpr interp => LowerInterpolatedString(interp, preamble, scope, symbols, context, indent),
        UnaryExpr un => LowerUnary(un, preamble, scope, symbols, context, indent),
        PostfixUnaryExpr post => LowerPostfixUnary(post, preamble, scope, symbols, context, indent),
        AsExpr asExpr => LowerAsExpr(asExpr, preamble, scope, symbols, context, indent),
        IsExpr isExpr => LowerIsExpr(isExpr, preamble, scope, symbols, context, indent),
        ArrayLiteralExpr arr => LowerArrayLiteral(arr, preamble, scope, symbols, context, indent),
        _ => new LoweredExpr(exprEmitter.Emit(expr, scope, symbols))
    };

    private LoweredExpr LowerArrayLiteral(
        ArrayLiteralExpr arr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var elemExprs = arr.Elements.Select(e => Lower(e, preamble, scope, symbols, context, indent).CsExpr).ToList();
        return new LoweredExpr(exprEmitter.EmitArrayLiteralWithArgs(arr, elemExprs, symbols));
    }

    public void EmitReturn(
        Expr? value,
        StringBuilder output,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var retType = scope.CurrentReturnType;
        if (value is null)
        {
            AppendLine(output, indent, FormatBareReturn(retType, symbols));
            return;
        }

        if (CSharpExpressionEmitter.IsBuiltinPanicCall(value, scope, symbols))
        {
            EmitPanicStmt((CallExpr)value, output, scope, symbols, context, indent);
            return;
        }

        var lowered = Lower(value, output, scope, symbols, context, indent);
        if (CSharpExpressionEmitter.IsTypeParamNullableRef(retType, symbols) && value is NullLiteralExpr)
        {
            AppendLine(output, indent, $"return {typeMapper.MapType(retType, symbols)}.None;");
            return;
        }
        var line = FormatValueReturn(value, lowered, retType, symbols);
        if (line is not null)
            AppendLine(output, indent, line);
    }

    public void EmitPanicStmt(
        CallExpr panicCall,
        StringBuilder output,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        string argCs = panicCall.Arguments.Count > 0
            ? Lower(panicCall.Arguments[0], output, scope, symbols, context, indent).CsExpr
            : "null";
        AppendLine(output, indent, $"throw {CSharpExpressionEmitter.EmitPanicException(argCs)};");
    }

    private string FormatBareReturn(TypeRef? retType, ISymbolTable symbols) =>
        retType?.ErrorType is not null
            ? $"return {typeMapper.MapType(retType, symbols)}.Ok(ShardUnit.Value);"
            : "return;";

    private string? FormatValueReturn(Expr value, LoweredExpr lowered, TypeRef? retType, ISymbolTable symbols)
    {
        var exprType = symbols.GetExprType(value);
        if (retType?.ErrorType is null)
            return FormatNonErrorReturn(lowered, retType, exprType);

        string resultCs = typeMapper.MapType(retType, symbols);
        if (exprType is ShardType.VoidType)
            return $"return {resultCs}.Ok(ShardUnit.Value);";
        if (lowered.IsVoidOrNever || exprType is ShardType.NeverType)
            return null;
        if (exprType is ShardType.ErrorUnionType)
            return $"return {lowered.CsExpr};";
        if (exprType is ShardType.ErrorFamilyType or ShardType.ErrorVariantType)
            return $"return {resultCs}.Err({lowered.CsExpr});";

        return $"return {resultCs}.Ok({lowered.CsExpr});";
    }

    private static string? FormatNonErrorReturn(LoweredExpr lowered, TypeRef? retType, ShardType? exprType)
    {
        if (lowered.IsVoidOrNever || exprType is ShardType.NeverType)
            return null;
        if (retType is null || retType.Name == "void")
            return string.IsNullOrEmpty(lowered.CsExpr) ? "return;" : $"{lowered.CsExpr}; return;";
        return $"return {lowered.CsExpr};";
    }

    private LoweredExpr LowerOrElse(
        OrElseExpr orElse,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var res = symbols.GetOrElseResolution(orElse)
            ?? throw new InvalidOperationException("Missing OrElseResolution metadata from semantic analyzer.");
        var target = Lower(orElse.Target, preamble, scope, symbols, context, indent);
        string resVar = context.NextTempVar("res");
        AppendLine(preamble, indent, $"var {resVar} = {target.CsExpr};");

        if (res.Kind == OrElseResolutionKind.ToNull)
            return EmitOrElseToNull(resVar, res, symbols, preamble, context, indent);
        if (res.Kind == OrElseResolutionKind.Fallback)
            return EmitOrElseFallback(orElse, resVar, res, scope, symbols, preamble, context, indent);

        return EmitOrElseExitingHandler(orElse, resVar, res, scope, symbols, preamble, context, indent);
    }

    private LoweredExpr EmitOrElseToNull(
        string resVar,
        OrElseResolution res,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        string nullableType = typeMapper.MapShardType(res.ValueType, symbols);
        string valVar = context.NextTempVar("val");
        AppendLine(preamble, indent, $"{nullableType} {valVar} = {resVar}.IsOk ? ({nullableType}){resVar}.Value : default;");
        return new LoweredExpr(valVar);
    }

    private LoweredExpr EmitOrElseExitingHandler(
        OrElseExpr orElse,
        string resVar,
        OrElseResolution res,
        EmitterScope scope,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        AppendLine(preamble, indent, $"if (!{resVar}.IsOk)");
        AppendLine(preamble, indent, "{");
        var handlerScope = CreateOrElseHandlerScope(orElse.Handler, resVar, res.SourceErrorTypeName, scope, preamble, context, indent + 1);
        EmitExitingOrElseBody(orElse.Handler, res, resVar, handlerScope, symbols, preamble, context, indent + 1);
        AppendLine(preamble, indent, "}");

        return res.ValueType is ShardType.VoidType
            ? new LoweredExpr("", IsVoidOrNever: true)
            : new LoweredExpr($"{resVar}.Value");
    }

    private void EmitExitingOrElseBody(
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
                EmitReturn(ret.Value, preamble, handlerScope, symbols, context, indent);
                break;
            case OrElseResolutionKind.Panic when handler is CallExpr panicCall:
                EmitPanicStmt(panicCall, preamble, handlerScope, symbols, context, indent);
                break;
            case OrElseResolutionKind.PropagateError when handler is ErrorVarExpr:
                string errCs = handlerScope.LookupLocal("error")?.CsExpression ?? $"{resVar}.Error";
                AppendLine(preamble, indent, $"return {WrapErrorResult(handlerScope, symbols, errCs)};");
                break;
            default:
                var lowered = Lower(handler, preamble, handlerScope, symbols, context, indent);
                AppendLine(preamble, indent, $"return {WrapErrorResult(handlerScope, symbols, lowered.CsExpr)};");
                break;
        }
    }

    private LoweredExpr EmitOrElseFallback(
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
            AppendLine(preamble, indent, $"{typeMapper.MapShardType(res.ValueType, symbols)} {valVar};");

        AppendLine(preamble, indent, $"if (!{resVar}.IsOk)");
        AppendLine(preamble, indent, "{");
        var handlerScope = CreateOrElseHandlerScope(orElse.Handler, resVar, res.SourceErrorTypeName, scope, preamble, context, indent + 1);
        EmitFallbackTrueBranch(orElse.Handler, valVar, handlerScope, symbols, preamble, context, indent + 1);
        AppendLine(preamble, indent, "}");
        if (!isVoid)
        {
            AppendLine(preamble, indent, "else");
            AppendLine(preamble, indent, "{");
            AppendLine(preamble, indent + 1, $"{valVar} = {resVar}.Value;");
            AppendLine(preamble, indent, "}");
        }

        return isVoid ? new LoweredExpr("", IsVoidOrNever: true) : new LoweredExpr(valVar!);
    }

    private void EmitFallbackTrueBranch(
        Expr handler,
        string? valVar,
        EmitterScope handlerScope,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        if (handler is BlockExpr blockExpr)
        {
            EmitBlockExprContent(blockExpr, valVar, handlerScope, symbols, preamble, context, indent);
            return;
        }

        EmitResultExpr(handler, valVar, handlerScope, symbols, preamble, context, indent);
    }

    private void EmitBlockExprContent(
        BlockExpr blockExpr,
        string? valVar,
        EmitterScope parentScope,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent,
        ShardType? targetType = null)
    {
        var blockScope = new EmitterScope(parentScope);
        stmtEmitter.EmitStatementsList(preamble, blockExpr.Statements, blockScope, symbols, context, indent);
        if (blockExpr.ResultExpr is not null)
            EmitResultExpr(blockExpr.ResultExpr, valVar, blockScope, symbols, preamble, context, indent, targetType);
    }

    private void EmitResultExpr(
        Expr resultExpr,
        string? valVar,
        EmitterScope scope,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent,
        ShardType? targetType = null)
    {
        if (CSharpExpressionEmitter.IsBuiltinPanicCall(resultExpr, scope, symbols))
        {
            EmitPanicStmt((CallExpr)resultExpr, preamble, scope, symbols, context, indent);
            return;
        }

        if (resultExpr is NullLiteralExpr && valVar is not null && targetType is not null && CSharpExpressionEmitter.IsTypeParamNullableShard(targetType, symbols))
        {
            AppendLine(preamble, indent, $"{valVar} = {typeMapper.MapShardType(targetType, symbols)}.None;");
            return;
        }

        var lowered = Lower(resultExpr, preamble, scope, symbols, context, indent);
        if (lowered.IsVoidOrNever || symbols.GetExprType(resultExpr) is ShardType.NeverType)
            return;

        if (valVar is not null)
            AppendLine(preamble, indent, $"{valVar} = {lowered.CsExpr};");
        else if (symbols.GetExprType(resultExpr) is ShardType.VoidType || resultExpr is CallExpr or PostfixUnaryExpr)
            AppendLine(preamble, indent, $"{lowered.CsExpr};");
    }

    private static EmitterScope CreateOrElseHandlerScope(
        Expr handler,
        string resVar,
        string errorTypeName,
        EmitterScope parentScope,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        var handlerScope = new EmitterScope(parentScope);
        if (!UsesErrorVar(handler))
            return handlerScope;

        string csErrVar = parentScope.LookupLocal("error") is null ? "error" : context.NextTempVar("err");
        AppendLine(preamble, indent, $"var {csErrVar} = {resVar}.Error;");
        handlerScope.Locals["error"] = new LocalBinding(errorTypeName, csErrVar);
        return handlerScope;
    }

    private string WrapErrorResult(EmitterScope scope, ISymbolTable symbols, string errorExprCs)
    {
        var retType = scope.CurrentReturnType
            ?? throw new InvalidOperationException("Cannot propagate or wrap error outside a function.");
        return $"{typeMapper.MapType(retType, symbols)}.Err({errorExprCs})";
    }

    private LoweredExpr LowerBlockExpr(
        BlockExpr blockExpr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var resultType = blockExpr.ResultExpr is not null ? symbols.GetExprType(blockExpr.ResultExpr) : null;
        bool hasValue = blockExpr.ResultExpr is not null && resultType is not ShardType.VoidType and not ShardType.NeverType;
        string? valVar = hasValue ? context.NextTempVar("blk") : null;
        if (valVar is not null)
            AppendLine(preamble, indent, $"{typeMapper.MapShardType(resultType!, symbols)} {valVar};");

        AppendLine(preamble, indent, "{");
        EmitBlockExprContent(blockExpr, valVar, scope, symbols, preamble, context, indent + 1);
        AppendLine(preamble, indent, "}");

        return valVar is not null ? new LoweredExpr(valVar) : new LoweredExpr("", IsVoidOrNever: true);
    }

    private LoweredExpr LowerIfExpr(
        IfExpr ifExpr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var cond = Lower(ifExpr.Condition, preamble, scope, symbols, context, indent);
        var resultType = symbols.GetExprType(ifExpr) ?? ShardType.Unknown;
        bool hasValue = resultType is not ShardType.VoidType and not ShardType.NeverType and not ShardType.UnknownType;
        string? valVar = hasValue ? context.NextTempVar("if") : null;
        if (valVar is not null)
            AppendLine(preamble, indent, $"{typeMapper.MapShardType(resultType, symbols)} {valVar};");

        AppendLine(preamble, indent, $"if ({cond.CsExpr})");
        AppendLine(preamble, indent, "{");
        EmitIfBranch(ifExpr.ThenBranch, valVar, resultType, scope, symbols, preamble, context, indent + 1);
        AppendLine(preamble, indent, "}");
        AppendLine(preamble, indent, "else");
        AppendLine(preamble, indent, "{");
        EmitIfBranch(ifExpr.ElseBranch, valVar, resultType, scope, symbols, preamble, context, indent + 1);
        AppendLine(preamble, indent, "}");

        return valVar is not null ? new LoweredExpr(valVar) : new LoweredExpr("", IsVoidOrNever: true);
    }

    private void EmitIfBranch(
        Expr branch,
        string? valVar,
        ShardType targetType,
        EmitterScope scope,
        ISymbolTable symbols,
        StringBuilder preamble,
        EmissionContext context,
        int indent)
    {
        if (branch is NullLiteralExpr && valVar is not null && CSharpExpressionEmitter.IsTypeParamNullableShard(targetType, symbols))
        {
            AppendLine(preamble, indent, $"{valVar} = {typeMapper.MapShardType(targetType, symbols)}.None;");
            return;
        }

        if (branch is BlockExpr blockExpr)
        {
            EmitBlockExprContent(blockExpr, valVar, scope, symbols, preamble, context, indent, targetType);
            return;
        }

        EmitResultExpr(branch, valVar, scope, symbols, preamble, context, indent, targetType);
    }

    private LoweredExpr LowerBinaryExpr(
        BinaryExpr bin,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        if (bin.Operator == "?:" && (bin.Right is ReturnExpr || CSharpExpressionEmitter.IsBuiltinPanicCall(bin.Right, scope, symbols)))
            return LowerElvisControlFlow(bin, preamble, scope, symbols, context, indent);

        if (bin.Operator is "&&" or "||")
            return LowerLogicalShortCircuit(bin, preamble, scope, symbols, context, indent);

        if (bin.Operator == "?:")
            return LowerElvisFallback(bin, preamble, scope, symbols, context, indent);

        var left = Lower(bin.Left, preamble, scope, symbols, context, indent);
        var right = Lower(bin.Right, preamble, scope, symbols, context, indent);
        return new LoweredExpr(exprEmitter.EmitBinaryWithArgs(bin, left.CsExpr, right.CsExpr, scope, symbols));
    }

    private LoweredExpr LowerElvisControlFlow(
        BinaryExpr bin,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var left = Lower(bin.Left, preamble, scope, symbols, context, indent);
        var leftType = symbols.GetExprType(bin.Left);
        bool isOption = CSharpExpressionEmitter.IsTypeParamNullableShard(leftType, symbols);
        string elvisVar = context.NextTempVar("elvis");
        string declType = leftType is ShardType.NullType ? "object?" : "var";
        AppendLine(preamble, indent, $"{declType} {elvisVar} = {left.CsExpr};");
        AppendLine(preamble, indent, isOption ? $"if (!{elvisVar}.HasValue)" : $"if ({elvisVar} == null)");
        AppendLine(preamble, indent, "{");
        if (bin.Right is ReturnExpr ret)
            EmitReturn(ret.Value, preamble, scope, symbols, context, indent + 1);
        else
            EmitPanicStmt((CallExpr)bin.Right, preamble, scope, symbols, context, indent + 1);
        AppendLine(preamble, indent, "}");

        return new LoweredExpr(FormatUnwrappedNullable(elvisVar, leftType, symbols));
    }

    private LoweredExpr LowerElvisFallback(
        BinaryExpr bin,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var left = Lower(bin.Left, preamble, scope, symbols, context, indent);
        var leftType = symbols.GetExprType(bin.Left);
        bool isOption = CSharpExpressionEmitter.IsTypeParamNullableShard(leftType, symbols);
        var rightPreamble = new StringBuilder();
        var right = Lower(bin.Right, rightPreamble, scope, symbols, context, indent + 1);
        if (rightPreamble.Length == 0 && !isOption)
            return new LoweredExpr($"({left.CsExpr} ?? {right.CsExpr})");

        var resultType = symbols.GetExprType(bin) ?? ShardType.Unknown;
        string elvisVar = context.NextTempVar("elvis");
        string valVar = context.NextTempVar("val");
        string declType = leftType is ShardType.NullType ? "object?" : "var";
        AppendLine(preamble, indent, $"{declType} {elvisVar} = {left.CsExpr};");
        AppendLine(preamble, indent, $"{typeMapper.MapShardType(resultType, symbols)} {valVar};");
        AppendLine(preamble, indent, isOption ? $"if (!{elvisVar}.HasValue)" : $"if ({elvisVar} == null)");
        AppendLine(preamble, indent, "{");
        preamble.Append(rightPreamble);
        AppendLine(preamble, indent + 1, $"{valVar} = {right.CsExpr};");
        AppendLine(preamble, indent, "}");
        AppendLine(preamble, indent, "else");
        AppendLine(preamble, indent, "{");
        AppendLine(preamble, indent + 1, $"{valVar} = {FormatUnwrappedNullable(elvisVar, leftType, symbols)};");
        AppendLine(preamble, indent, "}");
        return new LoweredExpr(valVar);
    }

    private LoweredExpr LowerLogicalShortCircuit(
        BinaryExpr bin,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var left = Lower(bin.Left, preamble, scope, symbols, context, indent);
        var rightPreamble = new StringBuilder();
        var right = Lower(bin.Right, rightPreamble, scope, symbols, context, indent + 1);
        if (rightPreamble.Length == 0)
            return new LoweredExpr($"({left.CsExpr} {bin.Operator} {right.CsExpr})");

        string scVar = context.NextTempVar("sc");
        string guard = bin.Operator == "&&" ? scVar : $"!{scVar}";
        AppendLine(preamble, indent, $"bool {scVar} = {left.CsExpr};");
        AppendLine(preamble, indent, $"if ({guard})");
        AppendLine(preamble, indent, "{");
        preamble.Append(rightPreamble);
        AppendLine(preamble, indent + 1, $"{scVar} = {right.CsExpr};");
        AppendLine(preamble, indent, "}");
        return new LoweredExpr(scVar);
    }

    private LoweredExpr LowerReturnExpr(
        ReturnExpr retExpr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        EmitReturn(retExpr.Value, preamble, scope, symbols, context, indent);
        return new LoweredExpr("", IsVoidOrNever: true);
    }

    private LoweredExpr LowerCallExpr(
        CallExpr call,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        string? loweredTarget = call.Callee is MemberAccessExpr ma
            && !CSharpExpressionEmitter.IsErrorVariantMemberAccess(ma, scope, symbols)
            ? Lower(ma.Target, preamble, scope, symbols, context, indent).CsExpr
            : null;

        var args = call.Arguments
            .Select(a => Lower(a, preamble, scope, symbols, context, indent).CsExpr)
            .ToList();

        return new LoweredExpr(exprEmitter.EmitCallWithArgs(call, loweredTarget, args, scope, symbols));
    }

    private LoweredExpr LowerMemberAccess(
        MemberAccessExpr ma,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        if (CSharpExpressionEmitter.IsErrorVariantMemberAccess(ma, scope, symbols))
            return new LoweredExpr(exprEmitter.Emit(ma, scope, symbols));

        var target = Lower(ma.Target, preamble, scope, symbols, context, indent);
        return new LoweredExpr($"{target.CsExpr}.{typeMapper.EscapeIdentifier(ma.MemberName)}");
    }

    internal void EmitPostfixIndexStmt(
        PostfixUnaryExpr post,
        StringBuilder output,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        LowerPostfixUnary(post, output, scope, symbols, context, indent, suppressResult: true);
    }

    private LoweredExpr LowerPostfixUnary(
        PostfixUnaryExpr post,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent,
        bool suppressResult = false)
    {
        if (post.Operator is "++" or "--" && post.Operand is IndexExpr idx)
        {
            var target = Lower(idx.Target, preamble, scope, symbols, context, indent);
            var index = Lower(idx.Index, preamble, scope, symbols, context, indent);
            if (exprEmitter.IsRawArrayTarget(idx.Target, scope, symbols))
                return new LoweredExpr($"({target.CsExpr})[{index.CsExpr}]{post.Operator}");

            string targetVar = context.NextTempVar("idxTarget");
            string keyVar = context.NextTempVar("idxKey");
            string oldVar = context.NextTempVar("idxOld");
            AppendLine(preamble, indent, $"var {targetVar} = {target.CsExpr};");
            AppendLine(preamble, indent, $"var {keyVar} = {index.CsExpr};");
            AppendLine(preamble, indent, $"var {oldVar} = {exprEmitter.EmitIndexUnwrappedGet(idx, targetVar, keyVar, scope, symbols)};");
            string stepOp = post.Operator == "++" ? "+" : "-";
            string setCall = exprEmitter.EmitIndexSetCall(idx, targetVar, keyVar, $"({oldVar} {stepOp} 1)", null, scope, symbols);
            AppendLine(preamble, indent, $"{setCall};");
            return new LoweredExpr(oldVar, IsVoidOrNever: suppressResult);
        }

        var operand = post.Operand is IdentifierExpr
            ? new LoweredExpr(exprEmitter.EmitUnnarrowed(post.Operand, scope, symbols))
            : Lower(post.Operand, preamble, scope, symbols, context, indent);
        return new LoweredExpr(exprEmitter.EmitPostfixWithArgs(post, operand.CsExpr, symbols));
    }

    private LoweredExpr LowerIndexExpr(
        IndexExpr idx,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var target = Lower(idx.Target, preamble, scope, symbols, context, indent);
        var index = Lower(idx.Index, preamble, scope, symbols, context, indent);
        return new LoweredExpr(exprEmitter.EmitIndexWithArgs(idx, target.CsExpr, index.CsExpr, scope, symbols));
    }

    private LoweredExpr LowerInterpolatedString(
        InterpolatedStringExpr interp,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var parts = interp.Parts.Select(p => p switch
        {
            TextPart t => typeMapper.EscapeStringLiteral(t.Text).Replace("{", "{{").Replace("}", "}}"),
            ExprPart e => CSharpExpressionEmitter.FormatInterpolatedExpr(
                Lower(e.Expression, preamble, scope, symbols, context, indent).CsExpr),
            _ => ""
        });
        return new LoweredExpr($"$\"{string.Concat(parts)}\"");
    }

    private LoweredExpr LowerUnary(
        UnaryExpr un,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var operand = Lower(un.Operand, preamble, scope, symbols, context, indent);
        return new LoweredExpr($"{un.Operator}{operand.CsExpr}");
    }

    private LoweredExpr LowerAsExpr(
        AsExpr asExpr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var target = Lower(asExpr.Target, preamble, scope, symbols, context, indent);
        return new LoweredExpr($"(({typeMapper.MapType(asExpr.TargetType, symbols)})({target.CsExpr}))");
    }

    private LoweredExpr LowerIsExpr(
        IsExpr isExpr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        string targetCs = isExpr.Target is IdentifierExpr
            ? exprEmitter.EmitUnnarrowed(isExpr.Target, scope, symbols)
            : Lower(isExpr.Target, preamble, scope, symbols, context, indent).CsExpr;
        if (isExpr.TypeOrNull is NullLiteralExpr && CSharpExpressionEmitter.IsTypeParamNullableShard(symbols.GetExprType(isExpr.Target), symbols))
            return new LoweredExpr($"{(isExpr.IsNegated ? "" : "!")}({targetCs}).HasValue");

        string op = isExpr.IsNegated ? "is not" : "is";
        return new LoweredExpr($"{targetCs} {op} {exprEmitter.EmitIsTypePattern(isExpr.TypeOrNull, symbols)}");
    }

    private static string FormatUnwrappedNullable(string varName, ShardType? nullableType, ISymbolTable symbols) =>
        nullableType is ShardType.NamedType n && (CSharpTypeMapper.IsValueTypeName(n.Name) || !symbols.IsKnownType(n.Name))
            ? $"({varName}).Value"
            : $"{varName}!";

    private static bool UsesErrorVar(Expr? expr) => expr switch
    {
        null => false,
        ErrorVarExpr => true,
        OrElseExpr oe => UsesErrorVar(oe.Target),
        BlockExpr be => be.Statements.Any(StmtUsesErrorVar) || UsesErrorVar(be.ResultExpr),
        CallExpr c => UsesErrorVar(c.Callee) || c.Arguments.Any(UsesErrorVar),
        BinaryExpr bin => UsesErrorVar(bin.Left) || UsesErrorVar(bin.Right),
        _ => UsesErrorVarCompound(expr)
    };

    private static bool UsesErrorVarCompound(Expr expr) => expr switch
    {
        MemberAccessExpr ma => UsesErrorVar(ma.Target),
        StaticAccessExpr sa => UsesErrorVar(sa.Target),
        IndexExpr idx => UsesErrorVar(idx.Target) || UsesErrorVar(idx.Index),
        UnaryExpr un => UsesErrorVar(un.Operand),
        PostfixUnaryExpr post => UsesErrorVar(post.Operand),
        IsExpr isE => UsesErrorVar(isE.Target),
        AsExpr asE => UsesErrorVar(asE.Target),
        ReturnExpr retE => UsesErrorVar(retE.Value),
        _ => UsesErrorVarAggregate(expr)
    };

    private static bool UsesErrorVarAggregate(Expr expr) => expr switch
    {
        InterpolatedStringExpr interp => interp.Parts.OfType<ExprPart>().Any(p => UsesErrorVar(p.Expression)),
        ArrayLiteralExpr arr => arr.Elements.Any(UsesErrorVar),
        TypedObjectInitExpr init => init.Fields.Any(f => UsesErrorVar(f.Value)),
        IfExpr ifE => UsesErrorVar(ifE.Condition) || UsesErrorVar(ifE.ThenBranch) || UsesErrorVar(ifE.ElseBranch),
        _ => false
    };

    private static bool StmtUsesErrorVar(Stmt stmt) => stmt switch
    {
        VarDeclStmt v => UsesErrorVar(v.Initializer),
        AssignStmt a => UsesErrorVar(a.Target) || UsesErrorVar(a.Value),
        ExprStmt e => UsesErrorVar(e.Expression),
        ReturnStmt r => UsesErrorVar(r.Value),
        BlockStmt b => b.Statements.Any(StmtUsesErrorVar),
        UseStmt u => UsesErrorVar(u.Target),
        _ => StmtUsesErrorVarControl(stmt)
    };

    private static bool StmtUsesErrorVarControl(Stmt stmt) => stmt switch
    {
        IfStmt i => UsesErrorVar(i.Condition) || StmtUsesErrorVar(i.ThenBranch) || (i.ElseBranch is not null && StmtUsesErrorVar(i.ElseBranch)),
        WhileStmt w => UsesErrorVar(w.Condition) || StmtUsesErrorVar(w.Body),
        ForStmt f => UsesErrorVar(f.Range) || StmtUsesErrorVar(f.Body),
        ForInStmt fi => UsesErrorVar(fi.Collection) || StmtUsesErrorVar(fi.Body),
        ForLoopStmt fl => (fl.Init is not null && StmtUsesErrorVar(fl.Init))
            || UsesErrorVar(fl.Condition)
            || (fl.Step is not null && StmtUsesErrorVar(fl.Step))
            || StmtUsesErrorVar(fl.Body),
        _ => false
    };

    private static void AppendLine(StringBuilder sb, int indent, string line)
    {
        sb.Append(' ', indent * 4);
        sb.AppendLine(line);
    }
}
