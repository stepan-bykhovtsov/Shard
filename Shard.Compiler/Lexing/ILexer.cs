namespace Shard.Compiler.Lexing;

/// <summary>
/// Lexical analyzer contract that transforms Shard source text into a sequence of tokens.
/// </summary>
public interface ILexer
{
    /// <summary>
    /// Tokenizes the entire source input.
    /// </summary>
    /// <returns>
    /// A non-empty list of tokens always terminated by <see cref="TokenKind.EndOfFile"/>.
    /// Consecutive line breaks are collapsed into a single <see cref="TokenKind.NewLine"/>,
    /// leading line breaks before any significant token are omitted, single-line <c>//</c> comments are skipped,
    /// and string interpolations <c>"...{expr}..."</c> are emitted as balanced
    /// <see cref="TokenKind.StringStart"/>, <see cref="TokenKind.StringText"/>,
    /// <see cref="TokenKind.InterpolationStart"/>, expression tokens,
    /// <see cref="TokenKind.InterpolationEnd"/>, and <see cref="TokenKind.StringEnd"/> sequences.
    /// Unrecognized characters and unterminated strings produce <see cref="TokenKind.Error"/> tokens rather than throwing.
    /// </returns>
    IReadOnlyList<Token> Tokenize();
}

/// <summary>
/// Factory contract for creating <see cref="ILexer"/> instances for individual source units.
/// </summary>
public interface ILexerFactory
{
    /// <summary>
    /// Creates a lexer bound to the provided source text and logical file name.
    /// </summary>
    /// <param name="source">Shard source code to tokenize. Must not be <see langword="null"/>.</param>
    /// <param name="fileName">Logical file name attached to <see cref="SourceSpan"/> diagnostics.</param>
    ILexer Create(string source, string fileName = "<input>");
}
