using Shard.Compiler.Ast;

namespace Shard.Compiler.Parsing;

public sealed class TypeRefParser : ITypeRefParser
{
    public TypeRef ParseTypeRef(ITokenStream tokens)
    {
        var valueType = ParsePrimaryTypeRef(tokens);
        if (!tokens.Match(TokenKind.KwOr))
            return valueType;

        var errorType = ParsePrimaryTypeRef(tokens);
        if (tokens.Check(TokenKind.KwOr))
            throw new ParseException("Chained 'or' types are not supported; expected binary 'T or E'", tokens.Peek());

        return valueType with { ErrorType = errorType };
    }

    public TypeRef ParsePrimaryTypeRef(ITokenStream tokens)
    {
        bool isMut = tokens.Match(TokenKind.KwMut);
        string name = tokens.Consume(TokenKind.Identifier, "Expected type name").Lexeme;
        var typeArgs = tokens.Match(TokenKind.Less) ? ParseTypeArgs(tokens) : [];
        bool isNullable = tokens.Match(TokenKind.Question);
        return new TypeRef(name, typeArgs, isNullable, isMut);
    }

    public List<TypeArg> ParseTypeArgs(ITokenStream tokens) =>
        ParsingHelpers.ParseDelimitedSeparatedList(
            tokens,
            TokenKind.Greater,
            "Expected '>'",
            ParseTypeArg,
            allowEmpty: false);

    private TypeArg ParseTypeArg(ITokenStream tokens) =>
        tokens.Match(TokenKind.IntLiteral)
            ? new IntTypeArg(ParsingHelpers.ParseIntLiteral(tokens.Previous(), "Integer type argument"))
            : new TypeRefArg(ParseTypeRef(tokens));
}
