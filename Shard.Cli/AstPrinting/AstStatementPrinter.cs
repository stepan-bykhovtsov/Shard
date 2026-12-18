using System.Text;
using Shard.Compiler.Ast;

namespace Shard.Cli.AstPrinting;

internal static class AstStatementPrinter
{
    public static void PrintStmt(StringBuilder sb, Stmt stmt, int indent)
    {
        switch (stmt)
        {
            case BlockStmt block:
                AstFormatHelpers.Line(sb, indent, "Block");
                AstFormatHelpers.PrintChildren(sb, block.Statements, indent + 1);
                break;
            case VarDeclStmt varDecl:
                PrintVarDeclStmt(sb, varDecl, indent);
                break;
            case UseStmt useStmt:
                PrintUseStmt(sb, useStmt, indent);
                break;
            case RevokeStmt revoke:
                var target = revoke.TargetType is not null
                    ? AstFormatHelpers.FormatType(revoke.TargetType)
                    : revoke.TargetName;
                AstFormatHelpers.Line(sb, indent, $"Revoke {target}");
                break;
            case SelectStmt selectStmt:
                AstFormatHelpers.Line(sb, indent, "Select");
                AstPrinter.PrintNode(sb, selectStmt.Target, indent + 1);
                break;
            case AssignStmt assign:
                AstFormatHelpers.Line(sb, indent, $"Assign '{assign.Operator}'");
                AstPrinter.PrintNode(sb, assign.Target, indent + 1);
                AstPrinter.PrintNode(sb, assign.Value, indent + 1);
                break;
            case ExprStmt exprStmt:
                AstFormatHelpers.Line(sb, indent, "ExprStmt");
                AstPrinter.PrintNode(sb, exprStmt.Expression, indent + 1);
                break;
            case LocalFunctionStmt localFn:
                AstDeclarationPrinter.PrintFunctionDecl(sb, localFn.Function, indent, isLocal: true);
                break;
            case TestStmt testStmt:
                AstDeclarationPrinter.PrintTestNode(sb, testStmt.Test, indent);
                break;
            default:
                PrintControlOrJumpStmt(sb, stmt, indent);
                break;
        }
    }

    private static void PrintVarDeclStmt(StringBuilder sb, VarDeclStmt varDecl, int indent)
    {
        var innerPrefix = varDecl.IsInner ? "inner " : "";
        var prefix = varDecl.IsVar ? "var" : "val";
        var mutPrefix = varDecl.ExplicitType is null && varDecl.IsMutable ? " mut" : "";
        var kind = varDecl.ExplicitType is not null
            ? $"{innerPrefix}{prefix} {AstFormatHelpers.FormatType(varDecl.ExplicitType)}"
            : $"{innerPrefix}{prefix}{mutPrefix}";
        AstFormatHelpers.Line(sb, indent, $"VarDecl {kind} {varDecl.Name}");
        if (varDecl.Initializer is not null)
            AstPrinter.PrintNode(sb, varDecl.Initializer, indent + 1);
    }

    private static void PrintUseStmt(StringBuilder sb, UseStmt useStmt, int indent)
    {
        AstFormatHelpers.Line(sb, indent, "Use");
        AstPrinter.PrintNode(sb, useStmt.Target, indent + 1);
        if (useStmt.AnonymousImplMembers is null)
            return;

        AstFormatHelpers.Line(sb, indent + 1, "AnonymousImpl");
        AstFormatHelpers.PrintChildren(sb, useStmt.AnonymousImplMembers, indent + 2);
    }

    private static void PrintControlOrJumpStmt(StringBuilder sb, Stmt stmt, int indent)
    {
        switch (stmt)
        {
            case IfStmt ifStmt:
                PrintIfStmt(sb, ifStmt, indent);
                break;
            case WhileStmt whileStmt:
                AstFormatHelpers.Line(sb, indent, "While");
                AstPrinter.PrintNode(sb, whileStmt.Condition, indent + 1);
                AstPrinter.PrintNode(sb, whileStmt.Body, indent + 1);
                break;
            case ForStmt forStmt:
                AstFormatHelpers.Line(sb, indent, $"For {forStmt.VarName} =");
                AstPrinter.PrintNode(sb, forStmt.Range, indent + 1);
                AstPrinter.PrintNode(sb, forStmt.Body, indent + 1);
                break;
            case ForInStmt forIn:
                AstFormatHelpers.Line(sb, indent, $"For {forIn.VarName} in");
                AstPrinter.PrintNode(sb, forIn.Collection, indent + 1);
                AstPrinter.PrintNode(sb, forIn.Body, indent + 1);
                break;
            case ForLoopStmt forLoop:
                PrintForLoopStmt(sb, forLoop, indent);
                break;
            default:
                PrintJumpOrLeafStmt(sb, stmt, indent);
                break;
        }
    }

    private static void PrintIfStmt(StringBuilder sb, IfStmt ifStmt, int indent)
    {
        AstFormatHelpers.Line(sb, indent, "If");
        AstPrinter.PrintNode(sb, ifStmt.Condition, indent + 1);
        AstFormatHelpers.Line(sb, indent + 1, "Then");
        AstPrinter.PrintNode(sb, ifStmt.ThenBranch, indent + 2);
        if (ifStmt.ElseBranch is null)
            return;

        AstFormatHelpers.Line(sb, indent + 1, "Else");
        AstPrinter.PrintNode(sb, ifStmt.ElseBranch, indent + 2);
    }

    private static void PrintForLoopStmt(StringBuilder sb, ForLoopStmt forLoop, int indent)
    {
        AstFormatHelpers.Line(sb, indent, "ForLoop");
        PrintLabeledChild(sb, indent + 1, "Init:", forLoop.Init);
        PrintLabeledChild(sb, indent + 1, "Cond:", forLoop.Condition);
        PrintLabeledChild(sb, indent + 1, "Step:", forLoop.Step);
        AstPrinter.PrintNode(sb, forLoop.Body, indent + 1);
    }

    private static void PrintLabeledChild(StringBuilder sb, int indent, string label, AstNode? node)
    {
        if (node is null)
            return;

        AstFormatHelpers.Line(sb, indent, label);
        AstPrinter.PrintNode(sb, node, indent + 1);
    }

    private static void PrintJumpOrLeafStmt(StringBuilder sb, Stmt stmt, int indent)
    {
        switch (stmt)
        {
            case ReturnStmt retStmt:
                AstFormatHelpers.Line(sb, indent, "Return");
                if (retStmt.Value is not null)
                    AstPrinter.PrintNode(sb, retStmt.Value, indent + 1);
                break;
            case BreakStmt:
                AstFormatHelpers.Line(sb, indent, "Break");
                break;
            case ContinueStmt:
                AstFormatHelpers.Line(sb, indent, "Continue");
                break;
            case PlaceholderStmt:
                AstFormatHelpers.Line(sb, indent, "...");
                break;
            default:
                AstFormatHelpers.Line(sb, indent, $"[Unknown: {stmt.GetType().Name}]");
                break;
        }
    }
}
