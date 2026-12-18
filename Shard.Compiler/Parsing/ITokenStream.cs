namespace Shard.Compiler.Parsing;

/// <summary>
/// Cursor abstraction over a sequence of <see cref="Token"/>s produced by a lexer.
/// </summary>
public interface ITokenStream
{
    /// <summary>
    /// Returns the token at <paramref name="offset"/> ahead of the current cursor position without advancing.
    /// If <paramref name="offset"/> reaches past the end of the stream, returns the terminal <see cref="TokenKind.EndOfFile"/> token.
    /// </summary>
    Token Peek(int offset = 0);

    /// <summary>
    /// Returns the token immediately preceding the current cursor position.
    /// Requires at least one prior call to <see cref="Advance"/>, <see cref="Match"/>, or <see cref="Consume"/>.
    /// </summary>
    Token Previous();

    /// <summary>
    /// Consumes and returns the current token, advancing the cursor by one position.
    /// </summary>
    Token Advance();

    /// <summary>
    /// Returns <see langword="true"/> if the current token has <paramref name="kind"/>.
    /// </summary>
    bool Check(TokenKind kind);

    /// <summary>
    /// If the current token has <paramref name="kind"/>, advances the cursor and returns <see langword="true"/>;
    /// otherwise leaves the cursor unchanged and returns <see langword="false"/>.
    /// </summary>
    bool Match(TokenKind kind);

    /// <summary>
    /// Asserts that the current token has <paramref name="kind"/>, advances the cursor, and returns it;
    /// otherwise throws <see cref="ParseException"/> with <paramref name="message"/> and the offending token.
    /// </summary>
    Token Consume(TokenKind kind, string message);

    /// <summary>
    /// Advances past any contiguous <see cref="TokenKind.NewLine"/> tokens at the cursor.
    /// </summary>
    void SkipNewLines();

    /// <summary>
    /// Returns the first token at or after the cursor whose kind is not <see cref="TokenKind.NewLine"/>,
    /// without mutating cursor position.
    /// </summary>
    Token PeekSkippingNewLines();

    /// <summary>
    /// Verifies that the current statement is terminated by a newline, semicolon (which is consumed),
    /// closing brace, or end-of-file; otherwise throws <see cref="ParseException"/>.
    /// </summary>
    void ExpectEndOfStatement();

    /// <summary>
    /// Returns <see langword="true"/> when the current token terminates a statement without consuming it.
    /// </summary>
    bool IsStatementTerminator();

    /// <summary>
    /// Returns <see langword="true"/> when the current token terminates an expression inside delimiters or statements.
    /// </summary>
    bool IsExprTerminator();

    /// <summary>
    /// Returns the raw source slice spanning from <paramref name="first"/> through <paramref name="last"/> inclusive.
    /// </summary>
    string SliceSource(Token first, Token last);
}
