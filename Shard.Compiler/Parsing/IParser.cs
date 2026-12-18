using Shard.Compiler.Ast;

namespace Shard.Compiler.Parsing;

/// <summary>
/// Top-level parser contract that converts a token stream into an AST <see cref="CompilationUnit"/>.
/// </summary>
public interface IParser
{
    /// <summary>
    /// Parses all top-level declarations until <see cref="TokenKind.EndOfFile"/>.
    /// Throws <see cref="ParseException"/> on the first syntactic violation.
    /// </summary>
    CompilationUnit ParseCompilationUnit(string filePath = "<input>");
}

/// <summary>
/// Factory contract for constructing <see cref="IParser"/> instances from tokenized input.
/// </summary>
public interface IParserFactory
{
    /// <summary>
    /// Creates a parser operating on <paramref name="tokens"/> and optional raw <paramref name="sourceText"/>.
    /// </summary>
    IParser Create(IReadOnlyList<Token> tokens, string? sourceText = null);
}
