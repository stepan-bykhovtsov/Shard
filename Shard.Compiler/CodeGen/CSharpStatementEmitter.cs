using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Compiler.CodeGen;

public sealed class CSharpStatementEmitter : IStatementEmitter
{
    private readonly ITypeMapper _typeMapper;
    private readonly IExpressionEmitter _exprEmitter;
    private readonly CSharpExpressionEmitter _concreteExprEmitter;
    private readonly CSharpExpressionLowerer _lowerer;

    public CSharpStatementEmitter(ITypeMapper typeMapper, IExpressionEmitter exprEmitter)
    {
        _typeMapper = typeMapper;
        _exprEmitter = exprEmitter;
        _concreteExprEmitter = exprEmitter as CSharpExpressionEmitter ?? new CSharpExpressionEmitter(typeMapper);
        _concreteExprEmitter.StatementEmitter = this;
        _lowerer = new CSharpExpressionLowerer(typeMapper, _concreteExprEmitter, this);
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
        string constraints = _typeMapper is CSharpTypeMapper tm ? tm.FormatTypeConstraints(fn.TypeParams, symbols) : "";
        string ps = _typeMapper.FormatMethodParams(fn, symbols);
        string mods = $"{(isPublic ? "public " : "")}{(isStatic ? "static " : "")}";
        string csFnName = overrideName
            ?? (_typeMapper is CSharpTypeMapper tmFn ? tmFn.GetEmittedMethodName(fn, symbols) : _typeMapper.EscapeIdentifier(fn.Name));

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

        string nameCs;
        if (test.Name is LiteralTestName lit)
        {
            nameCs = _lowerer.Lower(lit.NameExpr, output, parentScope, symbols, context, indent).CsExpr;
        }
        else if (test.Name is SourceTestName src)
        {
            nameCs = $"\"{_typeMapper.EscapeStringLiteral(src.Text)}\"";
        }
        else
        {
            nameCs = "\"\"";
        }

        string fileName = Path.GetFileName(test.Span.File);
        string locationCs = $"\"{_typeMapper.EscapeStringLiteral($"{fileName}:{test.Span.Line}")}\"";

        AppendIndent(output, indent);
        output.AppendLine($"__ShardTests.Run({nameCs}, {locationCs}, () =>");
        AppendIndent(output, indent);
        output.AppendLine("{");

        var testScope = new EmitterScope(parentScope) { CurrentReturnType = null };
        if (test.Body is BlockStmt block)
        {
            foreach (var stmt in block.Statements)
                EmitStatement(output, stmt, testScope, symbols, implEmitter, context, indent + 1);
        }
        else if (test.Body is ExprStmt exprStmt)
        {
            EmitTestExprBody(output, exprStmt, testScope, symbols, context, indent + 1);
        }
        else
        {
            EmitStatement(output, test.Body, testScope, symbols, implEmitter, context, indent + 1);
        }

        AppendIndent(output, indent);
        output.AppendLine("});");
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
            {
                string capKey = revoke.TargetType is not null
                    ? ShardType.CapabilityKey(revoke.TargetType, symbols)
                    : revoke.TargetName;
                scope.RevokeCapability(capKey);
                break;
            }
            case SelectStmt selectStmt:
            {
                if (selectStmt.Target is ImplRefExpr selectRef)
                {
                    string libKey = symbols.GetResolvedExprSymbol(selectRef)
                        ?? SymbolTable.ImplKey(selectRef.ImplName, symbols.ResolveTypeRefName(selectRef.InterfaceType));
                    string ifaceKey = symbols.Libraries.TryGetValue(libKey, out var lib) && lib.InterfaceType is not null
                        ? symbols.ResolveTypeRefName(lib.InterfaceType)
                        : symbols.ResolveTypeRefName(selectRef.InterfaceType);
                    scope.SelectLibrary(ifaceKey, libKey);
                }
                break;
            }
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
            {
                string csName = symbols.LocalFunctionNames.GetValueOrDefault(localFn)
                    ?? $"__local_{localFn.Function.Name}";
                scope.LocalFunctions[localFn.Function.Name] = (localFn.Function, csName);
                EmitFunction(output, localFn.Function, scope, symbols, implEmitter, context, indent, isStatic: false, isPublic: false, overrideName: csName);
                break;
            }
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
                EmitControlFlowStmt(output, stmt, scope, symbols, implEmitter, context, indent);
                break;
        }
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
        for (int i = 0; i < fn.Parameters.Count; i++)
        {
            var p = fn.Parameters[i];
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
        AppendIndent(output, indent + 1);
        output.AppendLine($"{retPrefix}{target.CsExpr}.{_typeMapper.EscapeIdentifier(fn.Name)}({args});");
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

        if (varDecl.Initializer is null)
        {
            AppendIndent(output, indent);
            output.AppendLine($"{typeStr} {csName};");
            return;
        }

        if (CSharpExpressionEmitter.IsTypeParamNullableRef(varDecl.ExplicitType, symbols) && varDecl.Initializer is NullLiteralExpr)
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

        string targetCs = assign.Target is IdentifierExpr
            ? _concreteExprEmitter.EmitUnnarrowed(assign.Target, scope, symbols)
            : _lowerer.Lower(assign.Target, output, scope, symbols, context, indent).CsExpr;
        string valueCs = assign.Value is NullLiteralExpr
            && CSharpExpressionEmitter.IsTypeParamNullableShard(symbols.GetExprType(assign.Target), symbols)
                ? $"{_typeMapper.MapShardType(symbols.GetExprType(assign.Target)!, symbols)}.None"
                : _lowerer.Lower(assign.Value, output, scope, symbols, context, indent).CsExpr;
        AppendIndent(output, indent);
        output.AppendLine($"{targetCs} {assign.Operator} {valueCs};");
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
                && CSharpExpressionEmitter.IsTypeParamNullableShard(elemType, symbols)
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

        string targetVar = context.NextTempVar("idxTarget");
        string keyVar = context.NextTempVar("idxKey");
        string curVar = context.NextTempVar("idxCur");
        AppendIndent(output, indent);
        output.AppendLine($"var {targetVar} = {target.CsExpr};");
        AppendIndent(output, indent);
        output.AppendLine($"var {keyVar} = {index.CsExpr};");
        AppendIndent(output, indent);
        output.AppendLine($"var {curVar} = {_concreteExprEmitter.EmitIndexUnwrappedGet(idx, targetVar, keyVar, scope, symbols)};");
        var rhs = _lowerer.Lower(valueExpr, output, scope, symbols, context, indent);
        string binOp = op[..^1];
        string updatedExpr = $"({curVar} {binOp} ({rhs.CsExpr}))";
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

    private void EmitControlFlowStmt(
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
            case IfStmt ifStmt:
                EmitIfStmt(output, ifStmt, scope, symbols, implEmitter, context, indent);
                break;
            case WhileStmt whileStmt:
                EmitWhileStmt(output, whileStmt, scope, symbols, implEmitter, context, indent);
                break;
            case ForStmt forRange when forRange.Range is BinaryExpr { Operator: ".." } range:
                EmitForRangeStmt(output, forRange.VarName, range, forRange.Body, scope, symbols, implEmitter, context, indent);
                break;
            case ForInStmt forIn:
                EmitForInStmt(output, forIn, scope, symbols, implEmitter, context, indent);
                break;
            case ForLoopStmt forLoop:
                EmitForLoopStmt(output, forLoop, scope, symbols, implEmitter, context, indent);
                break;
            default:
                throw new NotSupportedException($"Unsupported statement in emitter: {stmt.GetType().Name}");
        }
    }

    private void EmitIfStmt(
        StringBuilder output,
        IfStmt ifStmt,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        var cond = _lowerer.Lower(ifStmt.Condition, output, scope, symbols, context, indent);
        AppendIndent(output, indent);
        output.AppendLine($"if ({cond.CsExpr})");
        EmitScopedChildStmt(output, ifStmt.ThenBranch, scope, symbols, implEmitter, context, indent);
        if (ifStmt.ElseBranch is not null)
        {
            AppendIndent(output, indent);
            output.AppendLine("else");
            EmitScopedChildStmt(output, ifStmt.ElseBranch, scope, symbols, implEmitter, context, indent);
        }
    }

    private void EmitWhileStmt(
        StringBuilder output,
        WhileStmt whileStmt,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        var condPreamble = new StringBuilder();
        var cond = _lowerer.Lower(whileStmt.Condition, condPreamble, scope, symbols, context, indent + 1);
        if (condPreamble.Length == 0)
        {
            AppendIndent(output, indent);
            output.AppendLine($"while ({cond.CsExpr})");
            EmitScopedChildStmt(output, whileStmt.Body, scope, symbols, implEmitter, context, indent);
            return;
        }

        AppendIndent(output, indent);
        output.AppendLine("while (true)");
        AppendIndent(output, indent);
        output.AppendLine("{");
        output.Append(condPreamble);
        AppendIndent(output, indent + 1);
        output.AppendLine($"if (!({cond.CsExpr})) break;");
        EmitWhileBodyStatements(output, whileStmt.Body, scope, symbols, implEmitter, context, indent + 1);
        AppendIndent(output, indent);
        output.AppendLine("}");
    }

    private void EmitWhileBodyStatements(
        StringBuilder output,
        Stmt body,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        var bodyScope = new EmitterScope(scope);
        if (body is BlockStmt block)
        {
            foreach (var stmt in block.Statements)
                EmitStatement(output, stmt, bodyScope, symbols, implEmitter, context, indent);
        }
        else
        {
            EmitStatement(output, body, bodyScope, symbols, implEmitter, context, indent);
        }
    }

    private void EmitForRangeStmt(
        StringBuilder output,
        string varName,
        BinaryExpr range,
        Stmt body,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        var left = _lowerer.Lower(range.Left, output, scope, symbols, context, indent);
        var right = _lowerer.Lower(range.Right, output, scope, symbols, context, indent);
        var loopScope = new EmitterScope(scope);
        string csVar = _typeMapper.EscapeIdentifier(varName);
        loopScope.Locals[varName] = new LocalBinding("int", csVar);
        AppendIndent(output, indent);
        output.AppendLine($"for (var {csVar} = {left.CsExpr}; {csVar} <= {right.CsExpr}; {csVar}++)");
        EmitScopedChildStmt(output, body, loopScope, symbols, implEmitter, context, indent);
    }

    private void EmitForInStmt(
        StringBuilder output,
        ForInStmt forIn,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        var col = _lowerer.Lower(forIn.Collection, output, scope, symbols, context, indent);
        var collType = symbols.GetExprType(forIn.Collection);
        var plan = StatementAnalyzer.ResolveForInPlan(
            collType,
            name => scope.TypeParams.FirstOrDefault(tp => tp.Name == name),
            symbols);

        var loopScope = new EmitterScope(scope);
        string csVar = _typeMapper.EscapeIdentifier(forIn.VarName);
        string elemTypeName = plan.ElementType.ToSymbolName() ?? "unknown";
        var localFullType = plan.ElementType is ShardType.UnknownType ? null : plan.ElementType;
        loopScope.Locals[forIn.VarName] = new LocalBinding(elemTypeName, csVar, localFullType);

        if (plan.Kind is StatementAnalyzer.ForInKind.IteratorCall or StatementAnalyzer.ForInKind.DirectIterator
            && plan.IteratorType is { } iterType)
        {
            string iterVar = context.NextTempVar("iter");
            string initExpr = plan.Kind == StatementAnalyzer.ForInKind.IteratorCall
                ? _concreteExprEmitter.FormatZeroArgMemberCall($"({col.CsExpr})", collType, "iterator", scope, symbols)
                : col.CsExpr;
            string hasNextExpr = _concreteExprEmitter.FormatZeroArgMemberCall(iterVar, iterType, "hasNext", loopScope, symbols);
            string nextExpr = _concreteExprEmitter.FormatZeroArgMemberCall(iterVar, iterType, "next", loopScope, symbols);

            AppendIndent(output, indent);
            output.AppendLine($"var {iterVar} = {initExpr};");
            AppendIndent(output, indent);
            output.AppendLine($"while ({hasNextExpr})");
            AppendIndent(output, indent);
            output.AppendLine("{");
            AppendIndent(output, indent + 1);
            output.AppendLine($"var {csVar} = {nextExpr};");
            EmitWhileBodyStatements(output, forIn.Body, loopScope, symbols, implEmitter, context, indent + 1);
            AppendIndent(output, indent);
            output.AppendLine("}");
            return;
        }

        AppendIndent(output, indent);
        output.AppendLine($"foreach (var {csVar} in {col.CsExpr})");
        EmitScopedChildStmt(output, forIn.Body, loopScope, symbols, implEmitter, context, indent);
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
            {
                _lowerer.EmitReturn(lastExpr.Expression, output, lambdaScope, symbols, context, indent);
            }
            else
            {
                EmitStatement(output, stmt, lambdaScope, symbols, NullImplementationEmitter.Instance, context, indent);
            }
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

    private void EmitForLoopStmt(
        StringBuilder output,
        ForLoopStmt forLoop,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        var loopScope = new EmitterScope(scope);
        string init = forLoop.Init is not null ? EmitSimpleInline(forLoop.Init, loopScope, symbols) : "";
        string cond = forLoop.Condition is not null ? _exprEmitter.Emit(forLoop.Condition, loopScope, symbols) : "";
        string step = forLoop.Step is not null ? EmitSimpleInline(forLoop.Step, loopScope, symbols) : "";
        AppendIndent(output, indent);
        output.AppendLine($"for ({init}; {cond}; {step})");
        EmitScopedChildStmt(output, forLoop.Body, loopScope, symbols, implEmitter, context, indent);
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
            string init = implEmitter.EmitAnonymous(iface, useStmt.AnonymousImplMembers, scope, symbols, context);
            return (iface, init);
        }

        string keyInterface;
        if (symbols.GetExprType(useStmt.Target) is { } exprShardType && exprShardType.ToSymbolName() is { } targetSym)
        {
            string ifaceType = exprShardType is ShardType.ImplType impl
                ? impl.InterfaceName
                : symbols.GetImplementationInterface(targetSym) ?? targetSym;
            keyInterface = StatementAnalyzer.ResolveExpressionUseCapabilityKey(exprShardType, ifaceType, symbols);
        }
        else
        {
            string? exprType = _exprEmitter.InferType(useStmt.Target, scope, symbols);
            if (exprType is null)
                throw new InvalidOperationException($"Cannot infer capability type for 'use {useStmt.Target}'");
            keyInterface = symbols.GetImplementationInterface(exprType) ?? exprType;
        }

        var lowered = _lowerer.Lower(useStmt.Target, output, scope, symbols, context, indent);
        return (keyInterface, lowered.CsExpr);
    }

    private void EmitScopedChildStmt(
        StringBuilder output,
        Stmt stmt,
        EmitterScope parentScope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        if (stmt is BlockStmt block)
        {
            EmitBlock(output, block, parentScope, symbols, implEmitter, context, indent);
            return;
        }

        var childScope = new EmitterScope(parentScope);
        AppendIndent(output, indent);
        output.AppendLine("{");
        EmitStatement(output, stmt, childScope, symbols, implEmitter, context, indent + 1);
        AppendIndent(output, indent);
        output.AppendLine("}");
    }

    private string EmitSimpleInline(Stmt stmt, EmitterScope scope, ISymbolTable symbols) => stmt switch
    {
        VarDeclStmt varDecl => EmitVarDeclInline(varDecl, scope, symbols),
        AssignStmt assign => $"{(assign.Target is IdentifierExpr ? _concreteExprEmitter.EmitUnnarrowed(assign.Target, scope, symbols) : _exprEmitter.Emit(assign.Target, scope, symbols))} {assign.Operator} {_exprEmitter.Emit(assign.Value, scope, symbols)}",
        ExprStmt exprStmt => _exprEmitter.Emit(exprStmt.Expression, scope, symbols),
        _ => throw new NotSupportedException($"Unsupported inline statement: {stmt.GetType().Name}")
    };

    private string EmitVarDeclInline(VarDeclStmt varDecl, EmitterScope scope, ISymbolTable symbols)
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

        return varDecl.Initializer is not null
            ? $"{typeStr} {csName} = {_exprEmitter.Emit(varDecl.Initializer, scope, symbols)}"
            : $"{typeStr} {csName}";
    }

    private static void AppendIndent(StringBuilder output, int indent) => output.Append(' ', indent * 4);

    private sealed class NullImplementationEmitter : IImplementationEmitter
    {
        public static readonly NullImplementationEmitter Instance = new();
        public void EmitNamed(StringBuilder output, ImplementationDecl impl, ISymbolTable symbols, EmissionContext context) { }
        public string EmitAnonymous(string interfaceName, IReadOnlyList<MemberDecl> members, EmitterScope outerScope, ISymbolTable symbols, EmissionContext context) =>
            throw new NotSupportedException("Nested anonymous implementations inside expression blocks are not supported.");
    }
}
