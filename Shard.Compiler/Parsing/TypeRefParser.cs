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
        if (tokens.Check(TokenKind.LParen))
            return ParseParenthesizedOrFunctionTypeRef(tokens);

        bool isMut = tokens.Match(TokenKind.KwMut);
        string? ns = ParsingHelpers.LooksLikeQualifiedPrefix(tokens)
            ? ParsingHelpers.ParseNamespacePrefix(tokens)
            : null;
        string name = tokens.Consume(TokenKind.Identifier, "Expected type name").Lexeme;
        var typeArgs = tokens.Match(TokenKind.Less) ? ParseTypeArgs(tokens) : [];
        bool isNullable = tokens.Match(TokenKind.Question);
        return new TypeRef(name, typeArgs, isNullable, isMut, Namespace: ns);
    }

    private TypeRef ParseParenthesizedOrFunctionTypeRef(ITokenStream tokens)
    {
        tokens.Advance(); // '('
        if (tokens.Match(TokenKind.RParen))
        {
            tokens.Consume(TokenKind.Arrow, "Expected '->' after '()' in function type");
            var retType = ParsePrimaryTypeRef(tokens);
            return TypeRef.Function([], retType);
        }

        var first = ParseTypeRef(tokens);
        if (tokens.Match(TokenKind.Comma))
        {
            var paramTypes = new List<TypeRef> { first };
            do
            {
                paramTypes.Add(ParseTypeRef(tokens));
            } while (tokens.Match(TokenKind.Comma));

            tokens.Consume(TokenKind.RParen, "Expected ')' in function type");
            tokens.Consume(TokenKind.Arrow, "Expected '->' in function type");
            var retType = ParsePrimaryTypeRef(tokens);
            return TypeRef.Function(paramTypes, retType);
        }

        tokens.Consume(TokenKind.RParen, "Expected ')'");
        if (tokens.Match(TokenKind.Arrow))
        {
            var retType = ParsePrimaryTypeRef(tokens);
            return TypeRef.Function([first], retType);
        }

        bool isNullable = tokens.Match(TokenKind.Question);
        return isNullable ? first with { IsNullable = true } : first;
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
