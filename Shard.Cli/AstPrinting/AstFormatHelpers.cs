using System.Text;
using Shard.Compiler.Ast;

namespace Shard.Cli.AstPrinting;

internal static class AstFormatHelpers
{
    public static void PrintChildren<TNode>(StringBuilder sb, IEnumerable<TNode> children, int indent)
        where TNode : AstNode
    {
        foreach (var child in children)
            AstPrinter.PrintNode(sb, child, indent);
    }

    public static void Line(StringBuilder sb, int indent, string text)
    {
        sb.Append(' ', indent * 2);
        sb.AppendLine(text);
    }

    public static string FormatType(TypeRef t)
    {
        if (t.IsFunctionType)
            return FormatFunctionType(t);

        var mut = t.IsMutable ? "mut " : "";
        var ns = FormatNamespacePrefix(t.Namespace);
        var args = t.TypeArgs.Count > 0 ? $"<{string.Join(", ", t.TypeArgs.Select(FormatTypeArg))}>" : "";
        var nul = t.IsNullable ? "?" : "";
        var err = t.ErrorType is not null ? $" or {FormatType(t.ErrorType)}" : "";
        return $"{mut}{ns}{t.Name}{args}{nul}{err}";
    }

    public static string FormatTypeArg(TypeArg arg) => arg switch
    {
        IntTypeArg i => i.Value.ToString(),
        TypeRefArg tr => FormatType(tr.Type),
        _ => "?"
    };

    public static string FormatNamespacePrefix(string? ns) => ns is not null ? $"{ns}#" : "";

    public static string FormatParams(List<Parameter> ps) =>
        string.Join(", ", ps.Select(p => p.Name is null ? FormatType(p.Type) : $"{FormatType(p.Type)} {p.Name}"));

    public static string FormatCaps(List<CapabilityRequirement> caps) =>
        string.Join(", ", caps.Select(c => c.Alias is null ? FormatType(c.Type) : $"{FormatType(c.Type)} {c.Alias}"));

    public static string Escape(string s) => s
        .Replace("\\", "\\\\")
        .Replace("\"", "\\\"")
        .Replace("\n", "\\n")
        .Replace("\r", "\\r")
        .Replace("\t", "\\t")
        .Replace("\b", "\\b")
        .Replace("\f", "\\f");

    private static string FormatFunctionType(TypeRef t)
    {
        var fnParams = string.Join(", ", t.FunctionParamTypes!.Select(FormatType));
        var fnRet = FormatType(t.FunctionReturnType!);
        var fnCore = $"({fnParams}) -> {fnRet}";
        if (t.IsNullable)
            fnCore = $"({fnCore})?";
        return t.ErrorType is not null ? $"{fnCore} or {FormatType(t.ErrorType)}" : fnCore;
    }
}
