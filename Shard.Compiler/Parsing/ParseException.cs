namespace Shard.Compiler;

public sealed class ParseException(string message, Token token)
    : Exception($"{message} at {token.Span.File}:{token.Span.Line}:{token.Span.Column} (got {token.Kind} '{token.Lexeme}')")
{
    public string RawMessage { get; } = message;
    public Token Token { get; } = token;
}
