using Shard.Compiler.Ast;
using Shard.Compiler.Parsing;

namespace Shard.Compiler.Parsing.Structure;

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
        string? ns = ParsingHelpers.ParseOptionalNamespacePrefix(tokens);
        string name = tokens.Consume(TokenKind.Identifier, "Expected type name").Lexeme;
        var typeArgs = tokens.Match(TokenKind.Less) ? ParseTypeArgs(tokens) : [];
        if (tokens.Match(TokenKind.Colon))
        {
            string ifaceName = tokens.Consume(TokenKind.Identifier, "Expected interface name after ':'").Lexeme;
            var ifaceArgs = tokens.Match(TokenKind.Less) ? ParseTypeArgs(tokens) : [];
            name = $"{name}:{ifaceName}";
            if (typeArgs.Count == 0)
                typeArgs = ifaceArgs;
        }
        bool isNullable = tokens.Match(TokenKind.Question);
        return new TypeRef(name, typeArgs, isNullable, isMut, Namespace: ns);
    }

    private TypeRef ParseParenthesizedOrFunctionTypeRef(ITokenStream tokens)
    {
        tokens.Advance(); // '('
        if (tokens.Match(TokenKind.RParen))
            return ParseFunctionTypeAfterArrow(tokens, [], "Expected '->' after '()' in function type");

        var first = ParseTypeRef(tokens);
        if (tokens.Match(TokenKind.Comma))
        {
            var paramTypes = new List<TypeRef> { first };
            do
            {
                paramTypes.Add(ParseTypeRef(tokens));
            } while (tokens.Match(TokenKind.Comma));

            tokens.Consume(TokenKind.RParen, "Expected ')' in function type");
            return ParseFunctionTypeAfterArrow(tokens, paramTypes, "Expected '->' in function type");
        }

        tokens.Consume(TokenKind.RParen, "Expected ')'");
        if (tokens.Match(TokenKind.Arrow))
            return TypeRef.Function([first], ParsePrimaryTypeRef(tokens));

        return tokens.Match(TokenKind.Question) ? first with { IsNullable = true } : first;
    }

    private TypeRef ParseFunctionTypeAfterArrow(ITokenStream tokens, List<TypeRef> paramTypes, string arrowMessage)
    {
        tokens.Consume(TokenKind.Arrow, arrowMessage);
        return TypeRef.Function(paramTypes, ParsePrimaryTypeRef(tokens));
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
