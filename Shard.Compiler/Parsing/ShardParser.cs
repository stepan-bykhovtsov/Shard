using Shard.Compiler.Ast;

namespace Shard.Compiler.Parsing;

public sealed class ShardParser(ITokenStream tokens, IDeclarationParser declarations) : IParser
{
    public CompilationUnit ParseCompilationUnit(string filePath = "<input>")
    {
        var decls = new List<TopLevelDecl>();
        tokens.SkipNewLines();

        while (!tokens.Check(TokenKind.EndOfFile))
        {
            decls.Add(declarations.ParseTopLevelDecl(tokens));
            tokens.SkipNewLines();
        }

        return new CompilationUnit(filePath, decls);
    }
}

public sealed class ShardParserFactory : IParserFactory
{
    private readonly IOperatorPrecedenceTable _precedence = new OperatorPrecedenceTable();
    private readonly ITypeRefParser _typeParser = new TypeRefParser();

    public IParser Create(IReadOnlyList<Token> tokens)
    {
        var stream = new TokenStream(tokens);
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
