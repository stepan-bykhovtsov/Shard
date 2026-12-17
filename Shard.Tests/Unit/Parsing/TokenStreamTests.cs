using Shard.Compiler;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;

namespace Shard.Tests.Unit.Parsing;

public sealed class TokenStreamTests
{
    private static ITokenStream CreateStream(string source) =>
        new TokenStream(new ShardLexer(source, "stream.shard").Tokenize());

    [Fact]
    public void PeekAndAdvance_FollowTokenStreamContract()
    {
        var stream = CreateStream("val x = 1");

        Assert.Equal(TokenKind.KwVal, stream.Peek().Kind);
        Assert.Equal(TokenKind.Identifier, stream.Peek(1).Kind);
        Assert.Equal(TokenKind.KwVal, stream.Advance().Kind);
        Assert.Equal(TokenKind.KwVal, stream.Previous().Kind);
        Assert.True(stream.Check(TokenKind.Identifier));
        Assert.True(stream.Match(TokenKind.Identifier));
        Assert.False(stream.Match(TokenKind.KwFun));
        Assert.Equal(TokenKind.Equals, stream.Consume(TokenKind.Equals, "expected '='").Kind);
    }

    [Fact]
    public void PeekPastEnd_ReturnsEndOfFile()
    {
        var stream = CreateStream("a");
        Assert.Equal(TokenKind.EndOfFile, stream.Peek(10).Kind);
    }

    [Fact]
    public void ConsumeMismatch_ThrowsParseException()
    {
        var stream = CreateStream("val");
        Assert.Throws<ParseException>(() => stream.Consume(TokenKind.KwFun, "Expected 'fun'"));
    }

    [Fact]
    public void SkipNewLinesAndExpectEndOfStatement_HandleTerminators()
    {
        var stream = CreateStream("a\n\n; b}");
        stream.Advance(); // a
        Assert.True(stream.IsStatementTerminator());
        stream.ExpectEndOfStatement(); // newline not consumed by ExpectEndOfStatement
        stream.SkipNewLines();
        stream.ExpectEndOfStatement(); // consumes ';'
        Assert.Equal(TokenKind.Identifier, stream.Peek().Kind);
        Assert.Equal(TokenKind.RBrace, stream.Peek(1).Kind);
    }

    [Fact]
    public void NullOrEmptyTokens_ThrowArgumentExceptions()
    {
        Assert.Throws<ArgumentNullException>(() => new TokenStream(null!));
        Assert.Throws<ArgumentException>(() => new TokenStream([]));
    }

    [Fact]
    public void PreviousBeforeAdvance_ThrowsInvalidOperationException()
    {
        var stream = CreateStream("a");
        Assert.Throws<InvalidOperationException>(() => stream.Previous());
    }

    [Fact]
    public void AdvancePastEndOfFile_ThrowsInvalidOperationException()
    {
        var stream = CreateStream("a");
        Assert.Equal(TokenKind.Identifier, stream.Advance().Kind);
        Assert.Equal(TokenKind.EndOfFile, stream.Advance().Kind);
        Assert.Throws<InvalidOperationException>(() => stream.Advance());
    }

    [Fact]
    public void PeekNegativeOffset_ThrowsArgumentOutOfRangeException()
    {
        var stream = CreateStream("a");
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Peek(-1));
    }
}
