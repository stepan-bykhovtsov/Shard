using System.Runtime.CompilerServices;

namespace Shard.Compiler.Ast;

/// <summary>
/// Side-table storing 1-based source line numbers for AST nodes without affecting record equality.
/// </summary>
public static class AstSourceMap
{
    private sealed class LineBox(int line)
    {
        public int Line { get; } = line;
    }

    private static readonly ConditionalWeakTable<AstNode, LineBox> Lines = new();

    public static T WithLine<T>(this T node, int line) where T : AstNode
    {
        if (line > 0)
            Lines.AddOrUpdate(node, new LineBox(line));
        return node;
    }

    public static int GetLine(AstNode? node) =>
        node is not null && Lines.TryGetValue(node, out var box) ? box.Line : 0;
}
