using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen;
using Shard.Compiler.CodeGen.Expressions;
using Shard.Compiler.CodeGen.Types;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Statements;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.CodeGen.Statements;

internal sealed class CSharpControlFlowEmitter(
    ITypeMapper typeMapper,
    IExpressionEmitter exprEmitter,
    CSharpExpressionEmitter concreteExprEmitter,
    CSharpExpressionLowerer lowerer,
    CSharpStatementEmitter stmtEmitter)
{
    public void EmitControlFlowStmt(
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
        var cond = lowerer.Lower(ifStmt.Condition, output, scope, symbols, context, indent);
        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine($"if ({cond.CsExpr})");
        EmitScopedChildStmt(output, ifStmt.ThenBranch, scope, symbols, implEmitter, context, indent);
        if (ifStmt.ElseBranch is not null)
        {
            CSharpStatementEmitter.AppendIndent(output, indent);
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
        var cond = lowerer.Lower(whileStmt.Condition, condPreamble, scope, symbols, context, indent + 1);
        if (condPreamble.Length == 0)
        {
            CSharpStatementEmitter.AppendIndent(output, indent);
            output.AppendLine($"while ({cond.CsExpr})");
            EmitScopedChildStmt(output, whileStmt.Body, scope, symbols, implEmitter, context, indent);
            return;
        }

        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine("while (true)");
        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine("{");
        output.Append(condPreamble);
        CSharpStatementEmitter.AppendIndent(output, indent + 1);
        output.AppendLine($"if (!({cond.CsExpr})) break;");
        EmitWhileBodyStatements(output, whileStmt.Body, scope, symbols, implEmitter, context, indent + 1);
        CSharpStatementEmitter.AppendIndent(output, indent);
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
                stmtEmitter.EmitStatement(output, stmt, bodyScope, symbols, implEmitter, context, indent);
        }
        else
        {
            stmtEmitter.EmitStatement(output, body, bodyScope, symbols, implEmitter, context, indent);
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
        var left = lowerer.Lower(range.Left, output, scope, symbols, context, indent);
        var right = lowerer.Lower(range.Right, output, scope, symbols, context, indent);
        var loopScope = new EmitterScope(scope);
        string csVar = typeMapper.EscapeIdentifier(varName);
        loopScope.Locals[varName] = new LocalBinding("int", csVar);
        CSharpStatementEmitter.AppendIndent(output, indent);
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
        var col = lowerer.Lower(forIn.Collection, output, scope, symbols, context, indent);
        var collType = symbols.GetExprType(forIn.Collection);
        var plan = StatementAnalyzer.ResolveForInPlan(
            collType,
            name => scope.TypeParams.FirstOrDefault(tp => tp.Name == name),
            symbols);

        var loopScope = new EmitterScope(scope);
        string csVar = typeMapper.EscapeIdentifier(forIn.VarName);
        string elemTypeName = plan.ElementType.ToSymbolName() ?? "unknown";
        var localFullType = plan.ElementType is ShardType.UnknownType ? null : plan.ElementType;
        loopScope.Locals[forIn.VarName] = new LocalBinding(elemTypeName, csVar, localFullType);

        if (plan.Kind is StatementAnalyzer.ForInKind.IteratorCall or StatementAnalyzer.ForInKind.DirectIterator
            && plan.IteratorType is { } iterType)
        {
            EmitIteratorForIn(output, forIn.Body, col.CsExpr, collType, iterType, plan.Kind, csVar, scope, loopScope, symbols, implEmitter, context, indent);
            return;
        }

        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine($"foreach (var {csVar} in {col.CsExpr})");
        EmitScopedChildStmt(output, forIn.Body, loopScope, symbols, implEmitter, context, indent);
    }

    private void EmitIteratorForIn(
        StringBuilder output,
        Stmt body,
        string colCs,
        ShardType? collType,
        ShardType iterType,
        StatementAnalyzer.ForInKind kind,
        string csVar,
        EmitterScope scope,
        EmitterScope loopScope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent)
    {
        string iterVar = context.NextTempVar("iter");
        string initExpr = kind == StatementAnalyzer.ForInKind.IteratorCall
            ? concreteExprEmitter.FormatZeroArgMemberCall($"({colCs})", collType, "iterator", scope, symbols)
            : colCs;
        string hasNextExpr = concreteExprEmitter.FormatZeroArgMemberCall(iterVar, iterType, "hasNext", loopScope, symbols);
        string nextExpr = concreteExprEmitter.FormatZeroArgMemberCall(iterVar, iterType, "next", loopScope, symbols);

        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine($"var {iterVar} = {initExpr};");
        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine($"while ({hasNextExpr})");
        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine("{");
        CSharpStatementEmitter.AppendIndent(output, indent + 1);
        output.AppendLine($"var {csVar} = {nextExpr};");
        EmitWhileBodyStatements(output, body, loopScope, symbols, implEmitter, context, indent + 1);
        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine("}");
    }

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
        string cond = forLoop.Condition is not null ? exprEmitter.Emit(forLoop.Condition, loopScope, symbols) : "";
        string step = forLoop.Step is not null ? EmitSimpleInline(forLoop.Step, loopScope, symbols) : "";
        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine($"for ({init}; {cond}; {step})");
        EmitScopedChildStmt(output, forLoop.Body, loopScope, symbols, implEmitter, context, indent);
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
            stmtEmitter.EmitBlock(output, block, parentScope, symbols, implEmitter, context, indent);
            return;
        }

        var childScope = new EmitterScope(parentScope);
        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine("{");
        stmtEmitter.EmitStatement(output, stmt, childScope, symbols, implEmitter, context, indent + 1);
        CSharpStatementEmitter.AppendIndent(output, indent);
        output.AppendLine("}");
    }

    private string EmitSimpleInline(Stmt stmt, EmitterScope scope, ISymbolTable symbols) => stmt switch
    {
        VarDeclStmt varDecl => EmitVarDeclInline(varDecl, scope, symbols),
        AssignStmt assign => $"{(assign.Target is IdentifierExpr ? concreteExprEmitter.EmitUnnarrowed(assign.Target, scope, symbols) : exprEmitter.Emit(assign.Target, scope, symbols))} {assign.Operator} {exprEmitter.Emit(assign.Value, scope, symbols)}",
        ExprStmt exprStmt => exprEmitter.Emit(exprStmt.Expression, scope, symbols),
        _ => throw new NotSupportedException($"Unsupported inline statement: {stmt.GetType().Name}")
    };

    private string EmitVarDeclInline(VarDeclStmt varDecl, EmitterScope scope, ISymbolTable symbols)
    {
        var (typeStr, csName) = stmtEmitter.BindLocalVarDecl(varDecl, scope, symbols);
        return varDecl.Initializer is not null
            ? $"{typeStr} {csName} = {exprEmitter.Emit(varDecl.Initializer, scope, symbols)}"
            : $"{typeStr} {csName}";
    }
}
