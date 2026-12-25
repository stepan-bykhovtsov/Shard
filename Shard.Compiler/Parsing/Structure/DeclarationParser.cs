using Shard.Compiler.Ast;
using Shard.Compiler.Parsing;
using Shard.Compiler.Parsing.Expressions;

namespace Shard.Compiler.Parsing.Structure;

public sealed class DeclarationParser(
    ITypeRefParser typeParser,
    IExpressionParser exprParser,
    IStatementParser statementParser) : IDeclarationParser
{
    public TopLevelDecl ParseTopLevelDecl(ITokenStream tokens)
    {
        int line = tokens.Peek().Span.Line;
        TopLevelDecl decl = tokens.Peek().Kind switch
        {
            TokenKind.KwInterface => ParseInterfaceDecl(tokens, isLibrary: false),
            TokenKind.KwLibrary => ParseLibraryOrLibraryInterfaceDecl(tokens),
            TokenKind.KwData => ParseDataDecl(tokens),
            TokenKind.KwEnum => ParseEnumDecl(tokens),
            TokenKind.KwUnion => ParseUnionDecl(tokens),
            TokenKind.KwTypealias => ParseTypeAliasDecl(tokens),
            TokenKind.KwError => ParseErrorDecl(tokens),
            TokenKind.KwFun => ParseFunctionDecl(tokens, FunctionContext.TopLevel),
            TokenKind.KwTest => new TestDecl(statementParser.ParseTestNode(tokens)),
            TokenKind.KwUse => ParseTopLevelUseDecl(tokens),
            TokenKind.KwImport => throw new ParseException("Import directives must appear at the top of the file before declarations", tokens.Peek()),
            _ when IsImplementationDeclStart(tokens) => ParseImplementationDecl(tokens),
            _ => throw new ParseException("Expected top-level declaration", tokens.Peek())
        };
        return decl.WithLine(line);
    }

    private TopLevelDecl ParseLibraryOrLibraryInterfaceDecl(ITokenStream tokens)
    {
        tokens.Advance();
        return tokens.Check(TokenKind.KwInterface)
            ? ParseInterfaceDecl(tokens, isLibrary: true)
            : ParseLibraryDecl(tokens);
    }

    private TopLevelUseDecl ParseTopLevelUseDecl(ITokenStream tokens)
    {
        tokens.Consume(TokenKind.KwUse, "Expected 'use'");
        var target = exprParser.ParseExpression(tokens, statementParser, allowTrailingLambda: false);
        if (tokens.Check(TokenKind.LBrace))
            throw new ParseException("Anonymous implementation blocks are not allowed in top-level 'use'; specify a library name", tokens.Peek());
        tokens.ExpectEndOfStatement();
        return new TopLevelUseDecl(target);
    }

    private static bool IsImplementationDeclStart(ITokenStream tokens)
    {
        if (!tokens.Check(TokenKind.Identifier))
            return false;

        int offset = 1;
        if (tokens.Peek(offset).Kind == TokenKind.Less && !TrySkipTypeParamBrackets(tokens, ref offset))
            return false;

        return tokens.Peek(offset).Kind == TokenKind.Colon;
    }

    private static bool TrySkipTypeParamBrackets(ITokenStream tokens, ref int offset)
    {
        int depth = 1;
        offset++;
        while (depth > 0)
        {
            var kind = tokens.Peek(offset).Kind;
            if (kind == TokenKind.EndOfFile)
                return false;
            if (kind == TokenKind.Less)
                depth++;
            else if (kind == TokenKind.Greater)
                depth--;
            offset++;
        }

        return true;
    }

    public List<MemberDecl> ParseMemberBlock(ITokenStream tokens) =>
        ParsingHelpers.ParseBraceBlock(tokens, ParseMemberDecl);

    private InterfaceDecl ParseInterfaceDecl(ITokenStream tokens, bool isLibrary)
    {
        tokens.Consume(TokenKind.KwInterface, "Expected 'interface'");
        string name = tokens.Consume(TokenKind.Identifier, "Expected interface name").Lexeme;
        var typeParams = TryParseTypeParamList(tokens);

        var bases = ParsingHelpers.TryConsumeClauseKeyword(tokens, TokenKind.Colon)
            ? ParsingHelpers.ParseSeparatedList(tokens, typeParser.ParseTypeRef)
            : [];

        var members = tokens.PeekSkippingNewLines().Kind == TokenKind.LBrace
            ? ParseMemberBlock(tokens)
            : [];

        return new InterfaceDecl(name, isLibrary, bases, members, typeParams);
    }

    private LibraryDecl ParseLibraryDecl(ITokenStream tokens)
    {
        string name = tokens.Consume(TokenKind.Identifier, "Expected library name").Lexeme;
        TypeRef? ifaceType = tokens.Match(TokenKind.Colon) ? typeParser.ParseTypeRef(tokens) : null;
        return new LibraryDecl(name, ifaceType, ParseMemberBlock(tokens));
    }

    private DataDecl ParseDataDecl(ITokenStream tokens)
    {
        tokens.Consume(TokenKind.KwData, "Expected 'data'");
        string name = tokens.Consume(TokenKind.Identifier, "Expected data class name").Lexeme;
        var typeParams = TryParseTypeParamList(tokens);
        var fields = ParsingHelpers.ParseBraceBlock(tokens, ParseDataField);
        return new DataDecl(name, fields, typeParams);
    }

    private EnumDecl ParseEnumDecl(ITokenStream tokens)
    {
        tokens.Consume(TokenKind.KwEnum, "Expected 'enum'");
        string name = tokens.Consume(TokenKind.Identifier, "Expected enum name").Lexeme;
        TypeRef? valueType = null;
        if (tokens.Match(TokenKind.LParen))
        {
            valueType = typeParser.ParseTypeRef(tokens);
            tokens.Consume(TokenKind.RParen, "Expected ')' after enum value type");
        }
        var variants = ParsingHelpers.ParseBraceBlock(tokens, ParseEnumVariantDecl);
        if (variants.Count == 0)
            throw new ParseException($"Enum '{name}' must declare at least one variant", tokens.Previous());
        return new EnumDecl(name, valueType, variants);
    }

    private EnumVariantDecl ParseEnumVariantDecl(ITokenStream tokens)
    {
        int line = tokens.Peek().Span.Line;
        string name = tokens.Consume(TokenKind.Identifier, "Expected enum variant name").Lexeme;
        Expr? value = null;
        if (tokens.Match(TokenKind.Equals))
        {
            tokens.SkipNewLines();
            value = exprParser.ParseExpression(tokens, statementParser, allowTrailingLambda: false);
        }
        ExpectErrorVariantSeparator(tokens);
        return new EnumVariantDecl(name, value).WithLine(line);
    }

    private UnionDecl ParseUnionDecl(ITokenStream tokens)
    {
        tokens.Consume(TokenKind.KwUnion, "Expected 'union'");
        string name = tokens.Consume(TokenKind.Identifier, "Expected union name").Lexeme;
        var typeParams = TryParseTypeParamList(tokens);
        var variants = ParsingHelpers.ParseBraceBlock(tokens, ParseUnionVariantDecl);
        if (variants.Count == 0)
            throw new ParseException($"Union '{name}' must declare at least one variant", tokens.Previous());
        return new UnionDecl(name, variants, typeParams);
    }

    private ErrorVariantDecl ParseUnionVariantDecl(ITokenStream tokens) =>
        ParseVariantDecl(tokens, isUnion: true);

    private Parameter ParseUnionTupleField(ITokenStream tokens)
    {
        var type = typeParser.ParseTypeRef(tokens);
        string name = tokens.Check(TokenKind.Identifier) ? tokens.Advance().Lexeme : "value";
        return new Parameter(type, name);
    }

    private TypeAliasDecl ParseTypeAliasDecl(ITokenStream tokens)
    {
        tokens.Consume(TokenKind.KwTypealias, "Expected 'typealias'");
        string name = tokens.Consume(TokenKind.Identifier, "Expected alias name").Lexeme;
        var typeParams = TryParseTypeParamList(tokens);
        tokens.Consume(TokenKind.Equals, "Expected '=' in typealias declaration");
        var target = typeParser.ParseTypeRef(tokens);
        tokens.ExpectEndOfStatement();
        return new TypeAliasDecl(name, target, typeParams);
    }

    private ErrorDecl ParseErrorDecl(ITokenStream tokens)
    {
        tokens.Consume(TokenKind.KwError, "Expected 'error'");
        string name = tokens.Consume(TokenKind.Identifier, "Expected error type name").Lexeme;

        if (tokens.PeekSkippingNewLines().Kind != TokenKind.LBrace)
            return new ErrorDecl(name, []);

        var variants = ParsingHelpers.ParseBraceBlock(tokens, ParseErrorVariantDecl);
        if (variants.Count == 0)
            throw new ParseException($"Error family '{name}' must declare at least one variant", tokens.Previous());

        return new ErrorDecl(name, variants);
    }

    private ErrorVariantDecl ParseErrorVariantDecl(ITokenStream tokens) =>
        ParseVariantDecl(tokens, isUnion: false);

    private ErrorVariantDecl ParseVariantDecl(ITokenStream tokens, bool isUnion)
    {
        int line = tokens.Peek().Span.Line;
        string name = tokens.Consume(TokenKind.Identifier, isUnion ? "Expected union variant name" : "Expected error variant name").Lexeme;
        bool isStruct = false;
        List<Parameter> fields;
        if (tokens.Match(TokenKind.LParen))
        {
            Func<ITokenStream, Parameter> fieldParser = isUnion ? ParseUnionTupleField : ParseErrorVariantField;
            fields = ParsingHelpers.ParseDelimitedSeparatedList(tokens, TokenKind.RParen, "Expected ')'", fieldParser);
            if (isUnion && fields.Count > 1)
                throw new ParseException($"Union variant '{name}' supports at most 1 positional field; use '{{ ... }}' for multiple named fields", tokens.Previous());
        }
        else if (tokens.Match(TokenKind.LBrace))
        {
            isStruct = true;
            fields = ParsingHelpers.ParseDelimitedSeparatedList(tokens, TokenKind.RBrace, "Expected '}'", ParseErrorVariantField);
        }
        else
        {
            fields = [];
        }
        ExpectErrorVariantSeparator(tokens);
        return new ErrorVariantDecl(name, fields, isStruct).WithLine(line);
    }

    private Parameter ParseErrorVariantField(ITokenStream tokens)
    {
        var type = typeParser.ParseTypeRef(tokens);
        string name = tokens.Consume(TokenKind.Identifier, "Expected field name").Lexeme;
        return new Parameter(type, name);
    }

    private static void ExpectErrorVariantSeparator(ITokenStream tokens)
    {
        if (tokens.Match(TokenKind.Comma) || tokens.Match(TokenKind.Semicolon))
            return;

        if (tokens.Peek().Kind is not (TokenKind.NewLine or TokenKind.RBrace or TokenKind.EndOfFile))
            throw new ParseException("Expected newline, ',', ';', or '}' after error variant", tokens.Peek());
    }

    private FieldDecl ParseDataField(ITokenStream tokens)
    {
        bool isInner = ParsingHelpers.TryConsumeInnerModifier(tokens);
        bool isMutPrefix = false;
        if (tokens.Check(TokenKind.KwMut) && tokens.Peek(1).Kind is TokenKind.KwVal or TokenKind.KwVar)
        {
            tokens.Advance();
            isMutPrefix = true;
        }

        bool isVar = tokens.Match(TokenKind.KwVar);
        if (!isVar)
            tokens.Match(TokenKind.KwVal);

        var field = ParseFieldDecl(tokens, isVar, isInner);
        if (isMutPrefix)
            field = field with { Type = field.Type with { IsMutable = true } };
        tokens.ExpectEndOfStatement();
        return field;
    }

    private ImplementationDecl ParseImplementationDecl(ITokenStream tokens)
    {
        string name = tokens.Consume(TokenKind.Identifier, "Expected implementation name").Lexeme;
        var typeParams = TryParseTypeParamList(tokens);
        tokens.Consume(TokenKind.Colon, "Expected ':'");
        var ifaceType = typeParser.ParseTypeRef(tokens);

        var ctorParams = tokens.Match(TokenKind.LParen) ? ParseParameterList(tokens) : [];
        bool innerUses = false;
        if (ParsingHelpers.IsInnerModifier(tokens) && tokens.Peek(1).Kind == TokenKind.KwUses)
        {
            tokens.Advance();
            innerUses = true;
        }

        var uses = ParsingHelpers.TryConsumeClauseKeyword(tokens, TokenKind.KwUses)
            ? ParseCapabilityList(tokens, innerUses)
            : [];

        return new ImplementationDecl(name, ifaceType, ctorParams, uses, ParseMemberBlock(tokens), typeParams);
    }

    private MemberDecl ParseMemberDecl(ITokenStream tokens)
    {
        int line = tokens.Peek().Span.Line;
        MemberDecl member = ParseMemberDeclCore(tokens);
        if (member is MemberMethodDecl mm)
            mm.Method.WithLine(line);
        return member.WithLine(line);
    }

    private MemberDecl ParseMemberDeclCore(ITokenStream tokens)
    {
        if (tokens.Match(TokenKind.KwBy))
            return ParseDelegateAll(tokens);

        if (tokens.Check(TokenKind.KwFun))
            return new MemberMethodDecl(ParseFunctionDecl(tokens, FunctionContext.Member));

        if (tokens.Check(TokenKind.KwMut) && tokens.Peek(1).Kind == TokenKind.KwFun)
        {
            tokens.Advance();
            return new MemberMethodDecl(ParseFunctionDecl(tokens, FunctionContext.Member, isMutable: true));
        }

        bool isInner = ParsingHelpers.TryConsumeInnerModifier(tokens);

        if (tokens.Check(TokenKind.KwVal)
            || tokens.Check(TokenKind.KwVar)
            || (tokens.Check(TokenKind.KwMut) && tokens.Peek(1).Kind is TokenKind.KwVal or TokenKind.KwVar))
        {
            return ParseMemberVar(tokens, isInner);
        }

        if (!isInner && IsDelegateMemberStart(tokens))
            return ParseDelegateMember(tokens);

        if (!isInner && tokens.Check(TokenKind.Identifier) && tokens.Peek(1).Kind == TokenKind.Equals)
            return ParseMemberAssign(tokens);

        var field = ParseFieldDecl(tokens, isVar: false, isInner: isInner);
        tokens.ExpectEndOfStatement();
        return new MemberFieldDecl(field);
    }

    private static bool IsDelegateMemberStart(ITokenStream tokens)
    {
        int offset = 0;
        return ParsingHelpers.TrySkipQualifiedGenericName(tokens, ref offset)
            && tokens.Peek(offset).Kind == TokenKind.KwBy;
    }

    private DelegateAllDecl ParseDelegateAll(ITokenStream tokens)
    {
        var target = exprParser.ParseExpression(tokens, statementParser);
        tokens.ExpectEndOfStatement();
        return new DelegateAllDecl(target);
    }

    private MemberDecl ParseMemberVar(ITokenStream tokens, bool isInner)
    {
        var varDecl = statementParser.ParseValVarDecl(tokens) with { IsInner = isInner };
        tokens.ExpectEndOfStatement();
        if (varDecl.ExplicitType is { } explicitType)
            return new MemberFieldDecl(new FieldDecl(explicitType, varDecl.Name, varDecl.Initializer, varDecl.IsVar, varDecl.IsInner));

        return new MemberVarDecl(varDecl);
    }

    private DelegateMemberDecl ParseDelegateMember(ITokenStream tokens)
    {
        var ifaceType = typeParser.ParseTypeRef(tokens);
        tokens.Consume(TokenKind.KwBy, "Expected 'by'");
        var target = exprParser.ParseExpression(tokens, statementParser);
        tokens.ExpectEndOfStatement();
        return new DelegateMemberDecl(ifaceType, target);
    }

    private MemberAssignDecl ParseMemberAssign(ITokenStream tokens)
    {
        string name = tokens.Advance().Lexeme;
        tokens.Advance();
        tokens.SkipNewLines();
        var val = exprParser.ParseExpression(tokens, statementParser);
        tokens.ExpectEndOfStatement();
        return new MemberAssignDecl(name, val);
    }

    private FieldDecl ParseFieldDecl(ITokenStream tokens, bool isVar = false, bool isInner = false)
    {
        var type = typeParser.ParseTypeRef(tokens);
        string fieldName = tokens.Consume(TokenKind.Identifier, "Expected field name").Lexeme;
        var init = ParsingHelpers.ParseOptionalInitializer(tokens, t => exprParser.ParseExpression(t, statementParser));
        return new FieldDecl(type, fieldName, init, isVar, isInner);
    }

    public FunctionDecl ParseFunctionDecl(ITokenStream tokens, FunctionContext context, bool isMutable = false)
    {
        if (context == FunctionContext.Local && isMutable)
            throw new ParseException("Local function cannot be declared 'mut'", tokens.Previous());

        tokens.Consume(TokenKind.KwFun, "Expected 'fun'");
        string name = tokens.Consume(TokenKind.Identifier, "Expected function name").Lexeme;
        var typeParams = TryParseTypeParamList(tokens);
        tokens.Consume(TokenKind.LParen, "Expected '('");
        var parameters = ParseParameterList(tokens);

        var withCaps = TryParseWithClause(tokens);
        TypeRef? returnType = ParsingHelpers.TryConsumeClauseKeyword(tokens, TokenKind.Arrow)
            ? typeParser.ParseTypeRef(tokens)
            : null;

        if (withCaps.Count == 0)
            withCaps = TryParseWithClause(tokens);

        bool requireBody = context != FunctionContext.Member;
        FunctionBody? body = ParseFunctionBody(tokens, requireBody, allowDelegation: context != FunctionContext.Local);
        return new FunctionDecl(returnType, name, parameters, withCaps, body, isMutable, typeParams);
    }

    private List<TypeParameter>? TryParseTypeParamList(ITokenStream tokens)
    {
        if (!tokens.Match(TokenKind.Less))
            return null;

        return ParsingHelpers.ParseDelimitedSeparatedList(
            tokens,
            TokenKind.Greater,
            "Expected '>'",
            ParseTypeParameter,
            allowEmpty: false);
    }

    private TypeParameter ParseTypeParameter(ITokenStream tokens)
    {
        string name = tokens.Consume(TokenKind.Identifier, "Expected type parameter name").Lexeme;
        TypeRef? constraint = tokens.Match(TokenKind.Colon) ? typeParser.ParseTypeRef(tokens) : null;
        return new TypeParameter(name, constraint);
    }

    private List<CapabilityRequirement> TryParseWithClause(ITokenStream tokens) =>
        ParsingHelpers.TryConsumeClauseKeyword(tokens, TokenKind.KwWith)
            ? ParseCapabilityList(tokens)
            : [];

    private FunctionBody? ParseFunctionBody(ITokenStream tokens, bool requireBody, bool allowDelegation)
    {
        var nextNonNl = tokens.PeekSkippingNewLines().Kind;

        if (nextNonNl == TokenKind.LBrace)
            return new BlockBody(statementParser.ParseBlock(tokens));

        if (nextNonNl is TokenKind.Equals or TokenKind.KwBy)
        {
            if (nextNonNl == TokenKind.KwBy && !allowDelegation)
                throw new ParseException("Local function cannot use 'by' delegation", tokens.PeekSkippingNewLines());
            return ParseInlineFunctionBody(tokens, nextNonNl == TokenKind.KwBy);
        }

        if (requireBody)
            throw new ParseException(allowDelegation ? "Expected function body ('{', '=' or 'by')" : "Expected function body ('{' or '=')", tokens.Peek());

        tokens.ExpectEndOfStatement();
        return null;
    }

    private FunctionBody ParseInlineFunctionBody(ITokenStream tokens, bool isDelegated)
    {
        tokens.SkipNewLines();
        tokens.Advance();
        tokens.SkipNewLines();
        var expr = exprParser.ParseExpression(tokens, statementParser);
        tokens.ExpectEndOfStatement();
        return isDelegated ? new DelegatedBody(expr) : new ExpressionBody(expr);
    }

    private List<Parameter> ParseParameterList(ITokenStream tokens) =>
        ParsingHelpers.ParseDelimitedSeparatedList(tokens, TokenKind.RParen, "Expected ')'", ParseParameter);

    private Parameter ParseParameter(ITokenStream tokens)
    {
        var type = typeParser.ParseTypeRef(tokens);
        string? name = tokens.Check(TokenKind.Identifier) ? tokens.Advance().Lexeme : null;
        return new Parameter(type, name);
    }

    private List<CapabilityRequirement> ParseCapabilityList(ITokenStream tokens, bool defaultInner = false) =>
        ParsingHelpers.ParseSeparatedList(tokens, t => ParseCapabilityRequirement(t, defaultInner));

    private CapabilityRequirement ParseCapabilityRequirement(ITokenStream tokens, bool defaultInner = false)
    {
        bool isInner = defaultInner || ParsingHelpers.TryConsumeInnerModifier(tokens);
        var type = typeParser.ParseTypeRef(tokens);
        string? alias = tokens.Check(TokenKind.Identifier) ? tokens.Advance().Lexeme : null;
        return new CapabilityRequirement(type, alias, isInner);
    }
}
