using System.Text;
using Shard.Compiler.Ast;

namespace Shard.Cli.AstPrinting;

/// <summary>
/// Formats a parsed Shard <see cref="CompilationUnit"/> into an indented AST text representation.
/// </summary>
public sealed class AstPrinter
{
    public string Print(CompilationUnit unit)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CompilationUnit ({unit.FilePath})");
        if (unit.Imports is { Count: > 0 } imports)
        {
            foreach (var imp in imports)
                AstDeclarationPrinter.PrintImport(sb, imp, 1);
        }

        foreach (var decl in unit.Declarations)
            PrintNode(sb, decl, 1);

        return sb.ToString();
    }

    internal static void PrintNode(StringBuilder sb, AstNode node, int indent)
    {
        switch (node)
        {
            case TopLevelDecl decl:
                AstDeclarationPrinter.PrintDecl(sb, decl, indent);
                break;
            case MemberDecl member:
                AstDeclarationPrinter.PrintMemberDecl(sb, member, indent);
                break;
            case FieldDecl field:
                AstDeclarationPrinter.PrintField(sb, field, indent);
                break;
            case ErrorVariantDecl variant:
                AstDeclarationPrinter.PrintErrorVariant(sb, variant, indent);
                break;
            case FunctionBody body:
                AstDeclarationPrinter.PrintBody(sb, body, indent);
                break;
            case Stmt stmt:
                AstStatementPrinter.PrintStmt(sb, stmt, indent);
                break;
            case Expr expr:
                AstExpressionPrinter.PrintExpr(sb, expr, indent);
                break;
            default:
                AstFormatHelpers.Line(sb, indent, $"[Unknown: {node.GetType().Name}]");
                break;
        }
    }
}
