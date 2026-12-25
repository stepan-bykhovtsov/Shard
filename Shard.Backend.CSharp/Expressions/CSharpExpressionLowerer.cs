using System.Text;
using Shard.Compiler.Ast;
using Shard.Backend.CSharp;
using Shard.Backend.CSharp.Statements;
using Shard.Backend.CSharp.Types;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.CSharp.Expressions;

internal sealed record LoweredExpr(string CsExpr, bool IsVoidOrNever = false);

internal sealed class CSharpExpressionLowerer
{
    private readonly ITypeMapper _typeMapper;
    private readonly CSharpExpressionEmitter _exprEmitter;
    private readonly CSharpStatementEmitter _stmtEmitter;
    private readonly CSharpOrElseLowerer _orElseLowerer;

    public CSharpExpressionLowerer(
        ITypeMapper typeMapper,
        CSharpExpressionEmitter exprEmitter,
        CSharpStatementEmitter stmtEmitter)
    {
        _typeMapper = typeMapper;
        _exprEmitter = exprEmitter;
        _stmtEmitter = stmtEmitter;
        _orElseLowerer = new CSharpOrElseLowerer(typeMapper, this);
    }

    public LoweredExpr Lower(
        Expr expr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent) => expr switch
    {
        OrElseExpr orElse => _orElseLowerer.Lower(orElse, preamble, scope, symbols, context, indent),
        BlockExpr blockExpr => LowerBlockExpr(blockExpr, preamble, scope, symbols, context, indent),
        IfExpr ifExpr => LowerIfExpr(ifExpr, preamble, scope, symbols, context, indent),
        BinaryExpr bin => LowerBinaryExpr(bin, preamble, scope, symbols, context, indent),
        ReturnExpr retExpr => LowerReturnExpr(retExpr, preamble, scope, symbols, context, indent),
        CallExpr call => LowerCallExpr(call, preamble, scope, symbols, context, indent),
        LambdaExpr lambda => new LoweredExpr(_exprEmitter.EmitLambda(lambda, scope, symbols, context)),
        AnonImplExpr anon => new LoweredExpr(_exprEmitter.EmitAnonImpl(anon, scope, symbols, context)),
        _ => LowerCompoundOrLeaf(expr, preamble, scope, symbols, context, indent)
    };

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
        if (value is NullLiteralExpr && retType is not null)
        {
            if (retType.ErrorType is not null && CSharpOptionHelper.IsTypeParamNullableRef(retType, symbols, ignoreErrorType: true))
            {
                string resultCs = _typeMapper.MapType(retType, symbols);
                string optionCs = _typeMapper.MapValueType(retType, symbols);
                AppendLine(output, indent, $"return {resultCs}.Ok({optionCs}.None);");
                return;
            }

            if (CSharpOptionHelper.IsTypeParamNullableRef(retType, symbols))
            {
                AppendLine(output, indent, $"return {_typeMapper.MapType(retType, symbols)}.None;");
                return;
            }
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

    internal void EmitBlockExprContent(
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
        _stmtEmitter.EmitStatementsList(preamble, blockExpr.Statements, blockScope, symbols, context, indent);
        if (blockExpr.ResultExpr is not null)
            EmitResultExpr(blockExpr.ResultExpr, valVar, blockScope, symbols, preamble, context, indent, targetType);
    }

    internal void EmitResultExpr(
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

        if (resultExpr is NullLiteralExpr
            && valVar is not null
            && targetType is not null
            && CSharpOptionHelper.IsOptionRepresented(targetType, symbols))
        {
            AppendLine(preamble, indent, $"{valVar} = {_typeMapper.MapShardType(targetType, symbols)}.None;");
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

    internal static void AppendLine(StringBuilder sb, int indent, string line)
    {
        sb.Append(' ', indent * 4);
        sb.AppendLine(line);
    }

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
        _ => new LoweredExpr(_exprEmitter.Emit(expr, scope, symbols))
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
        return new LoweredExpr(_exprEmitter.EmitArrayLiteralWithArgs(arr, elemExprs, symbols));
    }

    private string FormatBareReturn(TypeRef? retType, ISymbolTable symbols) =>
        retType?.ErrorType is not null
            ? $"return {_typeMapper.MapType(retType, symbols)}.Ok(ShardUnit.Value);"
            : "return;";

    private string? FormatValueReturn(Expr value, LoweredExpr lowered, TypeRef? retType, ISymbolTable symbols)
    {
        var exprType = symbols.GetExprType(value);
        if (retType?.ErrorType is null)
            return FormatNonErrorReturn(lowered, retType, exprType);

        string resultCs = _typeMapper.MapType(retType, symbols);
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
            AppendLine(preamble, indent, $"{_typeMapper.MapShardType(resultType!, symbols)} {valVar};");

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
            AppendLine(preamble, indent, $"{_typeMapper.MapShardType(resultType, symbols)} {valVar};");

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
        if (branch is NullLiteralExpr && valVar is not null && CSharpOptionHelper.IsOptionRepresented(targetType, symbols))
        {
            AppendLine(preamble, indent, $"{valVar} = {_typeMapper.MapShardType(targetType, symbols)}.None;");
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
        return new LoweredExpr(_exprEmitter.EmitBinaryWithArgs(bin, left.CsExpr, right.CsExpr, scope, symbols));
    }

    private LoweredExpr LowerElvisControlFlow(
        BinaryExpr bin,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var (elvisVar, leftType, nullCheck) = EmitElvisVarAndCheck(bin.Left, preamble, scope, symbols, context, indent);
        AppendLine(preamble, indent, $"if ({nullCheck})");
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
        bool isOption = CSharpOptionHelper.IsOptionRepresented(leftType, symbols);
        var rightPreamble = new StringBuilder();
        var right = Lower(bin.Right, rightPreamble, scope, symbols, context, indent + 1);
        if (rightPreamble.Length == 0 && !isOption)
            return new LoweredExpr($"({left.CsExpr} ?? {right.CsExpr})");

        var resultType = symbols.GetExprType(bin) ?? ShardType.Unknown;
        string elvisVar = context.NextTempVar("elvis");
        string valVar = context.NextTempVar("val");
        string declType = leftType is ShardType.NullType ? "object?" : "var";
        AppendLine(preamble, indent, $"{declType} {elvisVar} = {left.CsExpr};");
        AppendLine(preamble, indent, $"{_typeMapper.MapShardType(resultType, symbols)} {valVar};");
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

    private (string ElvisVar, ShardType? LeftType, string NullCheck) EmitElvisVarAndCheck(
        Expr leftExpr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var left = Lower(leftExpr, preamble, scope, symbols, context, indent);
        var leftType = symbols.GetExprType(leftExpr);
        bool isOption = CSharpOptionHelper.IsOptionRepresented(leftType, symbols);
        string elvisVar = context.NextTempVar("elvis");
        string declType = leftType is ShardType.NullType ? "object?" : "var";
        AppendLine(preamble, indent, $"{declType} {elvisVar} = {left.CsExpr};");
        string nullCheck = isOption ? $"!{elvisVar}.HasValue" : $"{elvisVar} == null";
        return (elvisVar, leftType, nullCheck);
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

        return new LoweredExpr(_exprEmitter.EmitCallWithArgs(call, loweredTarget, args, scope, symbols));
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
            return new LoweredExpr(_exprEmitter.Emit(ma, scope, symbols));

        var target = Lower(ma.Target, preamble, scope, symbols, context, indent);
        string memberCs = ma.Target is ThisExpr
            ? scope.LookupMemberField(ma.MemberName)?.CsExpression ?? _typeMapper.EscapeIdentifier(ma.MemberName)
            : _typeMapper.EscapeIdentifier(ma.MemberName);
        return new LoweredExpr(CSharpExpressionEmitter.WrapMemberOptionAccess(ma, $"{target.CsExpr}.{memberCs}", symbols));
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
            return LowerPostfixIndex(post, idx, preamble, scope, symbols, context, indent, suppressResult);

        var operand = post.Operand is IdentifierExpr
            ? new LoweredExpr(_exprEmitter.EmitUnnarrowed(post.Operand, scope, symbols))
            : Lower(post.Operand, preamble, scope, symbols, context, indent);
        return new LoweredExpr(_exprEmitter.EmitPostfixWithArgs(post, operand.CsExpr, symbols));
    }

    private LoweredExpr LowerPostfixIndex(
        PostfixUnaryExpr post,
        IndexExpr idx,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent,
        bool suppressResult)
    {
        var target = Lower(idx.Target, preamble, scope, symbols, context, indent);
        var index = Lower(idx.Index, preamble, scope, symbols, context, indent);
        if (_exprEmitter.IsRawArrayTarget(idx.Target, scope, symbols))
            return new LoweredExpr($"({target.CsExpr})[{index.CsExpr}]{post.Operator}");

        string targetVar = context.NextTempVar("idxTarget");
        string keyVar = context.NextTempVar("idxKey");
        string oldVar = context.NextTempVar("idxOld");
        AppendLine(preamble, indent, $"var {targetVar} = {target.CsExpr};");
        AppendLine(preamble, indent, $"var {keyVar} = {index.CsExpr};");
        AppendLine(preamble, indent, $"var {oldVar} = {_exprEmitter.EmitIndexUnwrappedGet(idx, targetVar, keyVar, scope, symbols)};");
        string stepOp = post.Operator == "++" ? "+" : "-";
        string nextExpr = CSharpNumericEmitter.WrapSubIntExpr($"{oldVar} {stepOp} 1", symbols.GetExprType(idx));
        string setCall = _exprEmitter.EmitIndexSetCall(idx, targetVar, keyVar, nextExpr, null, scope, symbols);
        AppendLine(preamble, indent, $"{setCall};");
        return new LoweredExpr(oldVar, IsVoidOrNever: suppressResult);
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
        return new LoweredExpr(_exprEmitter.EmitIndexWithArgs(idx, target.CsExpr, index.CsExpr, scope, symbols));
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
            TextPart t => _typeMapper.EscapeStringLiteral(t.Text).Replace("{", "{{").Replace("}", "}}"),
            ExprPart e => CSharpExpressionEmitter.FormatInterpolatedExpr(
                Lower(e.Expression, preamble, scope, symbols, context, indent).CsExpr,
                symbols.GetExprType(e.Expression)),
            _ => ""
        });
        return new LoweredExpr(CSharpExpressionEmitter.WrapInterpolatedString($"$\"{string.Concat(parts)}\"", interp, symbols));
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
        return new LoweredExpr(CSharpNumericEmitter.FormatUnary(un.Operator, operand.CsExpr, symbols.GetExprType(un)));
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
        return new LoweredExpr(_exprEmitter.EmitAsWithArg(asExpr, target.CsExpr, scope, symbols));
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
            ? _exprEmitter.EmitIsTarget(isExpr.Target, scope, symbols)
            : Lower(isExpr.Target, preamble, scope, symbols, context, indent).CsExpr;
        if (isExpr.TypeOrNull is NullLiteralExpr && CSharpOptionHelper.IsOptionRepresented(symbols.GetExprType(isExpr.Target), symbols))
            return new LoweredExpr($"{(isExpr.IsNegated ? "" : "!")}({targetCs}).HasValue");

        string op = isExpr.IsNegated ? "is not" : "is";
        return new LoweredExpr($"{targetCs} {op} {_exprEmitter.EmitIsTypePattern(isExpr.TypeOrNull, symbols)}");
    }

    private static string FormatUnwrappedNullable(string varName, ShardType? nullableType, ISymbolTable symbols) =>
        CSharpOptionHelper.IsOptionRepresented(nullableType, symbols)
        || (nullableType is ShardType.NamedType n && CSharpTypeMapper.IsValueTypeName(n.Name))
            ? $"({varName}).Value"
            : $"{varName}!";
}
