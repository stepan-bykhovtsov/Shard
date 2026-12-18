using Shard.Compiler.Ast;
using Shard.Compiler.Parsing.Expressions;
using Shard.Compiler.Parsing.Structure;

namespace Shard.Compiler.Parsing;

public sealed class ShardParser(ITokenStream tokens, IDeclarationParser declarations) : IParser
{
    public CompilationUnit ParseCompilationUnit(string filePath = "<input>")
    {
        var imports = new List<ImportDecl>();
        var decls = new List<TopLevelDecl>();
        tokens.SkipNewLines();

        while (tokens.Check(TokenKind.KwImport))
        {
            int line = tokens.Peek().Span.Line;
            imports.Add(ParseImportDecl(tokens).WithLine(line));
            tokens.SkipNewLines();
        }

        while (!tokens.Check(TokenKind.EndOfFile))
        {
            decls.Add(declarations.ParseTopLevelDecl(tokens));
            tokens.SkipNewLines();
        }

        return new CompilationUnit(filePath, decls, imports);
    }

    private static ImportDecl ParseImportDecl(ITokenStream tokens)
    {
        tokens.Consume(TokenKind.KwImport, "Expected 'import'");
        var segments = new List<string>
        {
            tokens.Consume(TokenKind.Identifier, "Expected module or namespace path after 'import'").Lexeme
        };

        bool isWildcard = false;
        while (tokens.Match(TokenKind.Slash))
        {
            if (tokens.Match(TokenKind.Star))
            {
                isWildcard = true;
                break;
            }

            segments.Add(tokens.Consume(TokenKind.Identifier, "Expected path segment after '/'").Lexeme);
        }

        string path = string.Join("/", segments);

        if (isWildcard)
        {
            if (tokens.Check(TokenKind.KwAs))
                throw new ParseException("Wildcard import cannot have an 'as' alias", tokens.Peek());
            tokens.ExpectEndOfStatement();
            return new ImportDecl(path, IsWildcard: true);
        }

        if (tokens.Match(TokenKind.LBrace))
        {
            var items = ParsingHelpers.ParseDelimitedSeparatedList(
                tokens,
                TokenKind.RBrace,
                "Expected '}'",
                ParseImportItem,
                allowEmpty: false);
            tokens.ExpectEndOfStatement();
            return new ImportDecl(path, SelectedFiles: items);
        }

        string? alias = tokens.Match(TokenKind.KwAs)
            ? tokens.Consume(TokenKind.Identifier, "Expected alias identifier after 'as'").Lexeme
            : null;
        tokens.ExpectEndOfStatement();
        return new ImportDecl(path, Alias: alias);
    }

    private static ImportItem ParseImportItem(ITokenStream tokens)
    {
        string fileName = tokens.Consume(TokenKind.Identifier, "Expected module file name").Lexeme;
        string? alias = tokens.Match(TokenKind.KwAs)
            ? tokens.Consume(TokenKind.Identifier, "Expected alias identifier after 'as'").Lexeme
            : null;
        return new ImportItem(fileName, alias);
    }
}

public sealed class ShardParserFactory : IParserFactory
{
    private readonly IOperatorPrecedenceTable _precedence = new OperatorPrecedenceTable();
    private readonly ITypeRefParser _typeParser = new TypeRefParser();

    public IParser Create(IReadOnlyList<Token> tokens, string? sourceText = null)
    {
        var stream = new TokenStream(tokens, sourceText);
        var exprParser = new ExpressionParser(_precedence, _typeParser);
        IDeclarationParser? declParser = null;
        var stmtParser = new StatementParser(
            _typeParser,
            exprParser,
            () => declParser ?? throw new InvalidOperationException("Declaration parser has not been initialized."));
        declParser = new DeclarationParser(_typeParser, exprParser, stmtParser);
        return new ShardParser(stream, declParser);
    }
}
