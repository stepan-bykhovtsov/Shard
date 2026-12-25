using System.Text;
using Shard.Compiler.Ast;
using Shard.Backend.CSharp;
using Shard.Backend.CSharp.Expressions;
using Shard.Backend.CSharp.Types;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Statements;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.CSharp.Statements;

public sealed class CSharpStatementEmitter : IStatementEmitter
{
    private readonly ITypeMapper _typeMapper;
    private readonly IExpressionEmitter _exprEmitter;
    private readonly CSharpExpressionEmitter _concreteExprEmitter;
    private readonly CSharpExpressionLowerer _lowerer;
    private readonly CSharpControlFlowEmitter _controlFlowEmitter;

    public CSharpStatementEmitter(ITypeMapper typeMapper, IExpressionEmitter exprEmitter)
    {
        _typeMapper = typeMapper;
        _exprEmitter = exprEmitter;
        _concreteExprEmitter = exprEmitter as CSharpExpressionEmitter ?? new CSharpExpressionEmitter(typeMapper);
        _concreteExprEmitter.StatementEmitter = this;
        _lowerer = new CSharpExpressionLowerer(typeMapper, _concreteExprEmitter, this);
        _controlFlowEmitter = new CSharpControlFlowEmitter(typeMapper, exprEmitter, _concreteExprEmitter, _lowerer, this);
    }

    public void EmitFunction(
        StringBuilder output,
        FunctionDecl fn,
        EmitterScope parentScope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent,
        bool isStatic,
        bool isPublic,
        string? overrideName = null)
    {
        var scope = BuildFunctionScope(fn, parentScope, symbols);
        string ret = _typeMapper.MapType(fn.ReturnType, symbols);
        string typeParams = CSharpTypeMapper.FormatTypeParams(fn.TypeParams);
        string constraints = _typeMapper.FormatTypeConstraintsOrEmpty(fn.TypeParams, symbols);
        string ps = _typeMapper.FormatMethodParams(fn, symbols);
        string mods = $"{(isPublic ? "public " : "")}{(isStatic ? "static " : "")}";
        string csFnName = overrideName ?? _typeMapper.GetEmittedMethodNameOrEscaped(fn, symbols);

        AppendIndent(output, indent);
        output.AppendLine($"{mods}{ret} {csFnName}{typeParams}({ps}){constraints}");
        EmitFunctionBody(output, fn, ret, scope, symbols, implEmitter, context, indent);
        output.AppendLine();
    }

    public void EmitTestNode(
        StringBuilder output,
        TestNode test,
        EmitterScope parentScope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        if (context.Mode != CompileMode.Test)
            return;

        string nameCs = test.Name switch
        {
            LiteralTestName lit => _lowerer.Lower(lit.NameExpr, output, parentScope, symbols, context, indent).CsExpr,
            SourceTestName src => $"\"{_typeMapper.EscapeStringLiteral(src.Text)}\"",
            _ => "\"\""
        };

        string fileName = Path.GetFileName(test.Span.File);
        string locationCs = $"\"{_typeMapper.EscapeStringLiteral($"{fileName}:{test.Span.Line}")}\"";

        AppendIndent(output, indent);
        output.AppendLine($"__ShardTests.Run({nameCs}, {locationCs}, () =>");
        AppendIndent(output, indent);
        output.AppendLine("{");

        var testScope = new EmitterScope(parentScope) { CurrentReturnType = null };
        EmitTestBody(output, test.Body, testScope, symbols, implEmitter, context, indent + 1);

        AppendIndent(output, indent);
        output.AppendLine("});");
    }

    public void EmitBlock(
        StringBuilder output,
        BlockStmt block,
        EmitterScope parentScope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        var scope = new EmitterScope(parentScope);
        AppendIndent(output, indent);
        output.AppendLine("{");
        foreach (var stmt in block.Statements)
            EmitStatement(output, stmt, scope, symbols, implEmitter, context, indent + 1);
        AppendIndent(output, indent);
        output.AppendLine("}");
    }

    public void EmitStatement(
        StringBuilder output,
        Stmt stmt,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        switch (stmt)
        {
            case BlockStmt block:
                EmitBlock(output, block, scope, symbols, implEmitter, context, indent);
                break;
            case UseStmt useStmt:
                EmitUseStmt(output, useStmt, scope, symbols, implEmitter, context, indent);
                break;
            case RevokeStmt revoke:
                EmitRevokeStmt(revoke, scope, symbols);
                break;
            case SelectStmt selectStmt:
                EmitSelectStmt(selectStmt, scope, symbols);
                break;
            case VarDeclStmt varDecl:
                EmitVarDeclStmt(output, varDecl, scope, symbols, context, indent);
                break;
            case AssignStmt assign:
                EmitAssignStmt(output, assign, scope, symbols, context, indent);
                break;
            case ExprStmt exprStmt:
                EmitExprStmt(output, exprStmt, scope, symbols, context, indent);
                break;
            case LocalFunctionStmt localFn:
                EmitLocalFunctionStmt(output, localFn, scope, symbols, implEmitter, context, indent);
                break;
            case TestStmt testStmt:
                EmitTestNode(output, testStmt.Test, scope, symbols, implEmitter, context, indent);
                break;
            case ReturnStmt ret:
                _lowerer.EmitReturn(ret.Value, output, scope, symbols, context, indent);
                break;
            case BreakStmt or ContinueStmt:
                EmitJumpStmt(output, stmt, indent);
                break;
            default:
                _controlFlowEmitter.EmitControlFlowStmt(output, stmt, scope, symbols, implEmitter, context, indent);
                break;
        }
    }

    internal void EmitStatementsList(
        StringBuilder output,
        IReadOnlyList<Stmt> statements,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        foreach (var stmt in statements)
            EmitStatement(output, stmt, scope, symbols, NullImplementationEmitter.Instance, context, indent);
    }

    internal void EmitLambdaBody(
        StringBuilder output,
        LambdaExpr lambda,
        ShardType? returnType,
        EmitterScope lambdaScope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        for (int i = 0; i < lambda.Body.Count; i++)
        {
            var stmt = lambda.Body[i];
            bool isLast = i == lambda.Body.Count - 1;
            if (isLast && stmt is ExprStmt lastExpr && returnType is not null and not ShardType.VoidType)
                _lowerer.EmitReturn(lastExpr.Expression, output, lambdaScope, symbols, context, indent);
            else
                EmitStatement(output, stmt, lambdaScope, symbols, NullImplementationEmitter.Instance, context, indent);
        }

        if (returnType is ShardType.ErrorUnionType { ValueType: ShardType.VoidType }
            && (lambda.Body.Count == 0 || !FlowNarrowing.AlwaysExits(lambda.Body[^1], symbols)))
        {
            string retCs = _typeMapper.MapShardType(returnType, symbols);
            AppendIndent(output, indent);
            output.AppendLine($"return {retCs}.Ok(ShardUnit.Value);");
        }
    }

    internal LoweredExpr LowerExpression(
        Expr expr,
        StringBuilder preamble,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent) =>
        _lowerer.Lower(expr, preamble, scope, symbols, context, indent);

    internal (string TypeStr, string CsName) BindLocalVarDecl(VarDeclStmt varDecl, EmitterScope scope, ISymbolTable symbols)
    {
        string typeStr = varDecl.ExplicitType is not null ? _typeMapper.MapType(varDecl.ExplicitType, symbols) : "var";
        string? inferred = varDecl.ExplicitType is not null
            ? symbols.ResolveTypeRefName(varDecl.ExplicitType)
            : (varDecl.Initializer is not null ? _exprEmitter.InferType(varDecl.Initializer, scope, symbols) : null);

        string csName = _typeMapper.EscapeIdentifier(varDecl.Name);
        if (inferred is not null)
        {
            var fullType = varDecl.ExplicitType is not null
                ? ShardType.FromTypeRef(varDecl.ExplicitType, symbols)
                : (varDecl.Initializer is not null ? symbols.GetExprType(varDecl.Initializer) : null);
            scope.Locals[varDecl.Name] = new LocalBinding(inferred, csName, fullType);
        }

        return (typeStr, csName);
    }

    internal static void AppendIndent(StringBuilder output, int indent) => output.Append(' ', indent * 4);

    private void EmitTestBody(
        StringBuilder output,
        Stmt body,
        EmitterScope testScope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        if (body is BlockStmt block)
        {
            foreach (var stmt in block.Statements)
                EmitStatement(output, stmt, testScope, symbols, implEmitter, context, indent);
            return;
        }

        if (body is ExprStmt exprStmt)
        {
            EmitTestExprBody(output, exprStmt, testScope, symbols, context, indent);
            return;
        }

        EmitStatement(output, body, testScope, symbols, implEmitter, context, indent);
    }

    private void EmitTestExprBody(
        StringBuilder output,
        ExprStmt exprStmt,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        if (symbols.GetExprType(exprStmt.Expression) is ShardType.ErrorUnionType)
        {
            var lowered = _lowerer.Lower(exprStmt.Expression, output, scope, symbols, context, indent);
            string tempVar = context.NextTempVar("testRes");
            AppendIndent(output, indent);
            output.AppendLine($"var {tempVar} = {lowered.CsExpr};");
            AppendIndent(output, indent);
            output.AppendLine($"if (!{tempVar}.IsOk) throw new ShardPanicException(((object?){tempVar}.Error)?.ToString() ?? \"error\");");
            return;
        }

        EmitExprStmt(output, exprStmt, scope, symbols, context, indent);
    }

    private static void EmitRevokeStmt(RevokeStmt revoke, EmitterScope scope, ISymbolTable symbols)
    {
        string capKey = revoke.TargetType is not null
            ? ShardType.CapabilityKey(revoke.TargetType, symbols)
            : revoke.TargetName;
        scope.RevokeCapability(capKey);
    }

    private static void EmitSelectStmt(SelectStmt selectStmt, EmitterScope scope, ISymbolTable symbols)
    {
        if (selectStmt.Target is not ImplRefExpr selectRef)
            return;

        string libKey = symbols.GetResolvedExprSymbol(selectRef)
            ?? SymbolTable.ImplKey(selectRef.ImplName, symbols.ResolveTypeRefName(selectRef.InterfaceType));
        string ifaceKey = symbols.Libraries.TryGetValue(libKey, out var lib) && lib.InterfaceType is not null
            ? symbols.ResolveTypeRefName(lib.InterfaceType)
            : symbols.ResolveTypeRefName(selectRef.InterfaceType);
        scope.SelectLibrary(ifaceKey, libKey);
    }

    private void EmitLocalFunctionStmt(
        StringBuilder output,
        LocalFunctionStmt localFn,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        string csName = symbols.LocalFunctionNames.GetValueOrDefault(localFn)
            ?? $"__local_{localFn.Function.Name}";
        scope.LocalFunctions[localFn.Function.Name] = (localFn.Function, csName);
        EmitFunction(output, localFn.Function, scope, symbols, implEmitter, context, indent, isStatic: false, isPublic: false, overrideName: csName);
    }

    private EmitterScope BuildFunctionScope(FunctionDecl fn, EmitterScope parentScope, ISymbolTable symbols)
    {
        var mergedTypeParams = parentScope.TypeParams.ToList();
        if (fn.TypeParams is { Count: > 0 } ownParams)
        {
            foreach (var tp in ownParams)
            {
                if (mergedTypeParams.All(existing => existing.Name != tp.Name))
                    mergedTypeParams.Add(tp);
            }
        }

        var scope = new EmitterScope(parentScope) { CurrentReturnType = fn.ReturnType, TypeParams = mergedTypeParams };
        scope.SeedAmbient(symbols);
        foreach (var p in fn.Parameters)
        {
            if (p.Name is not null)
                scope.Locals[p.Name] = new LocalBinding(symbols.ResolveTypeRefName(p.Type), _typeMapper.EscapeIdentifier(p.Name), ShardType.FromTypeRef(p.Type, symbols));
        }

        foreach (var cap in fn.WithCapabilities)
        {
            string csParamName = _typeMapper.EscapeIdentifier(CSharpTypeMapper.GetCapabilityParamName(cap, symbols));
            scope.SetCapability(symbols, ShardType.CapabilityKey(cap.Type, symbols), csParamName);
            if (cap.Alias is not null)
                scope.Locals[cap.Alias] = new LocalBinding(symbols.ResolveTypeRefName(cap.Type), csParamName, ShardType.FromTypeRef(cap.Type, symbols));
        }

        return scope;
    }

    private void EmitFunctionBody(
        StringBuilder output,
        FunctionDecl fn,
        string ret,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        switch (fn.Body)
        {
            case BlockBody bb:
                EmitFunctionBlockBody(output, fn, ret, bb.Block, scope, symbols, implEmitter, context, indent);
                break;
            case ExpressionBody eb:
                AppendIndent(output, indent);
                output.AppendLine("{");
                _lowerer.EmitReturn(eb.Expression, output, scope, symbols, context, indent + 1);
                AppendIndent(output, indent);
                output.AppendLine("}");
                break;
            case DelegatedBody db:
                EmitDelegatedBody(output, fn, ret, db, scope, symbols, context, indent);
                break;
            default:
                AppendIndent(output, indent);
                output.AppendLine("{ }");
                break;
        }
    }

    private void EmitFunctionBlockBody(
        StringBuilder output,
        FunctionDecl fn,
        string ret,
        BlockStmt block,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        var bodyScope = new EmitterScope(scope);
        AppendIndent(output, indent);
        output.AppendLine("{");
        foreach (var stmt in block.Statements)
            EmitStatement(output, stmt, bodyScope, symbols, implEmitter, context, indent + 1);

        if (fn.ReturnType?.ErrorType is not null
            && fn.ReturnType.Name == "void"
            && !block.Statements.Any(s => FlowNarrowing.AlwaysExits(s, symbols)))
        {
            AppendIndent(output, indent + 1);
            output.AppendLine($"return {ret}.Ok(ShardUnit.Value);");
        }

        AppendIndent(output, indent);
        output.AppendLine("}");
    }

    private void EmitDelegatedBody(
        StringBuilder output,
        FunctionDecl fn,
        string ret,
        DelegatedBody db,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        string retPrefix = ret == "void" ? "" : "return ";
        string args = CSharpTypeMapper.FormatMethodCallArgs(fn, _typeMapper, symbols);
        AppendIndent(output, indent);
        output.AppendLine("{");
        var target = _lowerer.Lower(db.Target, output, scope, symbols, context, indent + 1);
        string callCs = $"{target.CsExpr}.{_typeMapper.EscapeIdentifier(fn.Name)}({args})";
        var targetShardType = symbols.GetExprType(db.Target);
        if (ret != "void" && targetShardType?.ToSymbolName() is string targetSym)
        {
            var targetMethod = symbols.FindMethod(targetSym, fn.Name);
            var typeMap = targetMethod is not null
                ? GenericTypeSubstitution.BuildMemberTypeMap(targetShardType, symbols, targetMethod.Name, targetMethod)
                : null;
            if (targetMethod is not null && typeMap is { Count: > 0 } && !CSharpOptionHelper.IsTypeParamNullableRef(fn.ReturnType, symbols))
                callCs = CSharpOptionHelper.MaybeUnwrapOption(callCs, targetMethod.ReturnType, typeMap, symbols);
        }
        AppendIndent(output, indent + 1);
        output.AppendLine($"{retPrefix}{callCs};");
        AppendIndent(output, indent);
        output.AppendLine("}");
    }

    private void EmitVarDeclStmt(
        StringBuilder output,
        VarDeclStmt varDecl,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var (typeStr, csName) = BindLocalVarDecl(varDecl, scope, symbols);

        if (varDecl.Initializer is null)
        {
            AppendIndent(output, indent);
            output.AppendLine($"{typeStr} {csName};");
            return;
        }

        if (CSharpOptionHelper.IsTypeParamNullableRef(varDecl.ExplicitType, symbols) && varDecl.Initializer is NullLiteralExpr)
        {
            AppendIndent(output, indent);
            output.AppendLine($"{typeStr} {csName} = {typeStr}.None;");
            return;
        }

        var init = _lowerer.Lower(varDecl.Initializer, output, scope, symbols, context, indent);
        AppendIndent(output, indent);
        output.AppendLine($"{typeStr} {csName} = {init.CsExpr};");
    }

    private void EmitAssignStmt(
        StringBuilder output,
        AssignStmt assign,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        if (assign.Target is IndexExpr idx)
        {
            EmitIndexAssignStmt(output, idx, assign.Operator, assign.Value, scope, symbols, context, indent);
            return;
        }

        if (assign.Target is MemberAccessExpr ma)
        {
            EmitMemberAssignStmt(output, ma, assign.Operator, assign.Value, scope, symbols, context, indent);
            return;
        }

        string targetCs = assign.Target is IdentifierExpr
            ? _concreteExprEmitter.EmitUnnarrowed(assign.Target, scope, symbols)
            : _lowerer.Lower(assign.Target, output, scope, symbols, context, indent).CsExpr;
        string valueCs = assign.Value is NullLiteralExpr
            && CSharpOptionHelper.IsOptionRepresented(symbols.GetExprType(assign.Target), symbols)
                ? $"{_typeMapper.MapShardType(symbols.GetExprType(assign.Target)!, symbols)}.None"
                : _lowerer.Lower(assign.Value, output, scope, symbols, context, indent).CsExpr;
        AppendIndent(output, indent);
        output.AppendLine($"{targetCs} {assign.Operator} {valueCs};");
    }

    private void EmitMemberAssignStmt(
        StringBuilder output,
        MemberAccessExpr ma,
        string op,
        Expr valueExpr,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var loweredTarget = _lowerer.Lower(ma.Target, output, scope, symbols, context, indent);
        string memberCs = ma.Target is ThisExpr
            ? scope.LookupMemberField(ma.MemberName)?.CsExpression ?? _typeMapper.EscapeIdentifier(ma.MemberName)
            : _typeMapper.EscapeIdentifier(ma.MemberName);
        string targetCs = $"{loweredTarget.CsExpr}.{memberCs}";

        var valueLowered = _lowerer.Lower(valueExpr, output, scope, symbols, context, indent);
        string valueCs = valueLowered.CsExpr;

        var targetShardType = symbols.GetExprType(ma.Target);
        if (op == "="
            && targetShardType?.ToSymbolName() is string typeName
            && symbols.FindField(typeName, ma.MemberName) is { } field
            && GenericTypeSubstitution.BuildMemberTypeMap(targetShardType, symbols) is { Count: > 0 } typeMap)
        {
            valueCs = CSharpOptionHelper.ConvertOptionValue(_typeMapper, field.Type, valueExpr, valueCs, typeMap, symbols);
        }
        else if (op == "="
            && valueExpr is NullLiteralExpr
            && CSharpOptionHelper.IsOptionRepresented(symbols.GetExprType(ma), symbols))
        {
            valueCs = $"{_typeMapper.MapShardType(symbols.GetExprType(ma)!, symbols)}.None";
        }

        AppendIndent(output, indent);
        output.AppendLine($"{targetCs} {op} {valueCs};");
    }

    private void EmitIndexAssignStmt(
        StringBuilder output,
        IndexExpr idx,
        string op,
        Expr valueExpr,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        var target = _lowerer.Lower(idx.Target, output, scope, symbols, context, indent);
        var index = _lowerer.Lower(idx.Index, output, scope, symbols, context, indent);

        if (_concreteExprEmitter.IsRawArrayTarget(idx.Target, scope, symbols))
        {
            string rawValueCs = valueExpr is NullLiteralExpr
                && symbols.GetExprType(idx.Target)?.AsNonNullable() is ShardType.NamedType { TypeArgs: [var elemType] }
                && CSharpOptionHelper.IsOptionRepresented(elemType, symbols)
                    ? $"{_typeMapper.MapShardType(elemType, symbols)}.None"
                    : _lowerer.Lower(valueExpr, output, scope, symbols, context, indent).CsExpr;
            AppendIndent(output, indent);
            output.AppendLine($"({target.CsExpr})[{index.CsExpr}] {op} {rawValueCs};");
            return;
        }

        if (op == "=")
        {
            var value = _lowerer.Lower(valueExpr, output, scope, symbols, context, indent);
            string setCall = _concreteExprEmitter.EmitIndexSetCall(idx, target.CsExpr, index.CsExpr, value.CsExpr, valueExpr, scope, symbols);
            AppendIndent(output, indent);
            output.AppendLine($"{setCall};");
            return;
        }

        EmitCompoundIndexAssignStmt(output, idx, op, target.CsExpr, index.CsExpr, valueExpr, scope, symbols, context, indent);
    }

    private void EmitCompoundIndexAssignStmt(
        StringBuilder output,
        IndexExpr idx,
        string op,
        string targetCs,
        string indexCs,
        Expr valueExpr,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        string targetVar = context.NextTempVar("idxTarget");
        string keyVar = context.NextTempVar("idxKey");
        string curVar = context.NextTempVar("idxCur");
        AppendIndent(output, indent);
        output.AppendLine($"var {targetVar} = {targetCs};");
        AppendIndent(output, indent);
        output.AppendLine($"var {keyVar} = {indexCs};");
        AppendIndent(output, indent);
        output.AppendLine($"var {curVar} = {_concreteExprEmitter.EmitIndexUnwrappedGet(idx, targetVar, keyVar, scope, symbols)};");
        var rhs = _lowerer.Lower(valueExpr, output, scope, symbols, context, indent);
        string updatedExpr = CSharpNumericEmitter.WrapSubIntExpr($"{curVar} {op[..^1]} ({rhs.CsExpr})", symbols.GetExprType(idx));
        string compoundSet = _concreteExprEmitter.EmitIndexSetCall(idx, targetVar, keyVar, updatedExpr, null, scope, symbols);
        AppendIndent(output, indent);
        output.AppendLine($"{compoundSet};");
    }

    private void EmitExprStmt(
        StringBuilder output,
        ExprStmt exprStmt,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context,
        int indent)
    {
        if (CSharpExpressionEmitter.IsBuiltinPanicCall(exprStmt.Expression, scope, symbols))
        {
            _lowerer.EmitPanicStmt((CallExpr)exprStmt.Expression, output, scope, symbols, context, indent);
            return;
        }

        if (exprStmt.Expression is PostfixUnaryExpr { Operator: "++" or "--", Operand: IndexExpr postIdx } postExpr
            && !_concreteExprEmitter.IsRawArrayTarget(postIdx.Target, scope, symbols))
        {
            _lowerer.EmitPostfixIndexStmt(postExpr, output, scope, symbols, context, indent);
            return;
        }

        if (exprStmt.Expression is ReturnExpr retExpr)
        {
            _lowerer.EmitReturn(retExpr.Value, output, scope, symbols, context, indent);
            return;
        }

        var lowered = _lowerer.Lower(exprStmt.Expression, output, scope, symbols, context, indent);
        if (lowered.IsVoidOrNever || exprStmt.Expression is OrElseExpr || IsElvisControlFlow(exprStmt.Expression, scope, symbols))
            return;

        AppendIndent(output, indent);
        output.AppendLine($"{lowered.CsExpr};");
    }

    private static bool IsElvisControlFlow(Expr expr, EmitterScope scope, ISymbolTable symbols) =>
        expr is BinaryExpr { Operator: "?:" } bin
        && (bin.Right is ReturnExpr || CSharpExpressionEmitter.IsBuiltinPanicCall(bin.Right, scope, symbols));

    private static void EmitJumpStmt(StringBuilder output, Stmt stmt, int indent)
    {
        AppendIndent(output, indent);
        output.AppendLine(stmt switch
        {
            BreakStmt => "break;",
            ContinueStmt => "continue;",
            _ => throw new NotSupportedException($"Unsupported jump statement: {stmt.GetType().Name}")
        });
    }

    private void EmitUseStmt(
        StringBuilder output,
        UseStmt useStmt,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        (string keyInterface, string initExprCs) = ResolveUseTarget(useStmt, output, scope, symbols, implEmitter, context, indent);
        string capVar = context.NextCapabilityVar();
        AppendIndent(output, indent);
        output.AppendLine($"var {capVar} = {initExprCs};");
        scope.SetCapability(symbols, keyInterface, capVar);
    }

    private (string KeyInterface, string InitExprCs) ResolveUseTarget(
        UseStmt useStmt,
        StringBuilder output,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        if (useStmt.AnonymousImplMembers is not null)
            return ResolveAnonymousUseTarget(useStmt, scope, symbols, implEmitter, context);

        string keyInterface = ResolveExpressionUseCapabilityKey(useStmt.Target, scope, symbols);
        var lowered = _lowerer.Lower(useStmt.Target, output, scope, symbols, context, indent);
        return (keyInterface, lowered.CsExpr);
    }

    private static (string KeyInterface, string InitExprCs) ResolveAnonymousUseTarget(
        UseStmt useStmt,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context)
    {
        string iface = symbols.GetResolvedExprSymbol(useStmt.Target)
            ?? useStmt.Target switch
            {
                IdentifierExpr id => id.Name,
                QualifiedRefExpr qr => ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
                GenericRefExpr gen => ShardType.Named(
                    gen.Namespace is not null ? ModulePathHelper.CanonicalName(gen.Namespace, gen.Name) : gen.Name,
                    typeArgs: gen.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, symbols)).ToList())
                    .ToCapabilityKey(),
                _ => throw new InvalidOperationException($"Unsupported anonymous capability target '{useStmt.Target}'.")
            };
        string init = implEmitter.EmitAnonymous(iface, useStmt.AnonymousImplMembers!, scope, symbols, context);
        return (iface, init);
    }

    private string ResolveExpressionUseCapabilityKey(Expr target, EmitterScope scope, ISymbolTable symbols)
    {
        if (symbols.GetExprType(target) is { } exprShardType && exprShardType.ToSymbolName() is { } targetSym)
        {
            string ifaceType = exprShardType is ShardType.ImplType impl
                ? impl.InterfaceName
                : symbols.GetImplementationInterface(targetSym) ?? targetSym;
            return StatementAnalyzer.ResolveExpressionUseCapabilityKey(exprShardType, ifaceType, symbols);
        }

        string? exprType = _exprEmitter.InferType(target, scope, symbols)
            ?? throw new InvalidOperationException($"Cannot infer capability type for 'use {target}'");
        return symbols.GetImplementationInterface(exprType) ?? exprType;
    }

    private sealed class NullImplementationEmitter : IImplementationEmitter
    {
        public static readonly NullImplementationEmitter Instance = new();
        public void EmitNamed(StringBuilder output, ImplementationDecl impl, ISymbolTable symbols, EmissionContext context) { }
        public string EmitAnonymous(string interfaceName, IReadOnlyList<MemberDecl> members, EmitterScope outerScope, ISymbolTable symbols, EmissionContext context) =>
            throw new NotSupportedException("Nested anonymous implementations inside expression blocks are not supported.");
    }
}
