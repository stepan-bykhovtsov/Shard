using Shard.Compiler;
using Shard.Compiler.Lexing;

namespace Shard.Tests.Unit.Lexing;

public sealed class ShardLexerTests
{
    private static ILexer CreateLexer(string source, string fileName = "test.shard") =>
        new ShardLexerFactory().Create(source, fileName);

    [Fact]
    public void EmptyInput_ProducesOnlyEndOfFile()
    {
        var tokens = CreateLexer("").Tokenize();

        var eof = Assert.Single(tokens);
        Assert.Equal(TokenKind.EndOfFile, eof.Kind);
        Assert.Equal("test.shard", eof.Span.File);
    }

    [Fact]
    public void LeadingAndConsecutiveNewLines_AreOmittedAndCollapsed()
    {
        var tokens = CreateLexer("\n\n\r\nval x = 1\n\n\nval y = 2\n\n").Tokenize();

        Assert.Equal(TokenKind.KwVal, tokens[0].Kind);
        var newLines = tokens.Where(t => t.Kind == TokenKind.NewLine).ToList();
        Assert.Equal(2, newLines.Count);
        Assert.Equal(TokenKind.EndOfFile, tokens[^1].Kind);
    }

    [Fact]
    public void LineComments_AreSkipped()
    {
        var tokens = CreateLexer("// comment\nval a = 1 // trailing\n").Tokenize();

        Assert.Equal(
            [TokenKind.KwVal, TokenKind.Identifier, TokenKind.Equals, TokenKind.IntLiteral, TokenKind.NewLine, TokenKind.EndOfFile],
            tokens.Select(t => t.Kind).ToArray());
    }

    [Fact]
    public void KeywordsAndIdentifiers_AreDistinguished()
    {
        var tokens = CreateLexer("interface library data fun uses with use revoke by val var mut for while in if else return break continue is not null true false custom_id1").Tokenize();

        Assert.Equal(TokenKind.KwInterface, tokens[0].Kind);
        Assert.Equal(TokenKind.KwLibrary, tokens[1].Kind);
        Assert.Equal(TokenKind.KwData, tokens[2].Kind);
        Assert.Equal(TokenKind.KwFun, tokens[3].Kind);
        Assert.Equal(TokenKind.KwUses, tokens[4].Kind);
        Assert.Equal(TokenKind.KwWith, tokens[5].Kind);
        Assert.Equal(TokenKind.KwUse, tokens[6].Kind);
        Assert.Equal(TokenKind.KwRevoke, tokens[7].Kind);
        Assert.Equal(TokenKind.KwBy, tokens[8].Kind);
        Assert.Equal(TokenKind.KwVal, tokens[9].Kind);
        Assert.Equal(TokenKind.KwVar, tokens[10].Kind);
        Assert.Equal(TokenKind.KwMut, tokens[11].Kind);
        Assert.Equal(TokenKind.KwFor, tokens[12].Kind);
        Assert.Equal(TokenKind.KwWhile, tokens[13].Kind);
        Assert.Equal(TokenKind.KwIn, tokens[14].Kind);
        Assert.Equal(TokenKind.KwIf, tokens[15].Kind);
        Assert.Equal(TokenKind.KwElse, tokens[16].Kind);
        Assert.Equal(TokenKind.KwReturn, tokens[17].Kind);
        Assert.Equal(TokenKind.KwBreak, tokens[18].Kind);
        Assert.Equal(TokenKind.KwContinue, tokens[19].Kind);
        Assert.Equal(TokenKind.KwIs, tokens[20].Kind);
        Assert.Equal(TokenKind.KwNot, tokens[21].Kind);
        Assert.Equal(TokenKind.KwNull, tokens[22].Kind);
        Assert.Equal(TokenKind.KwTrue, tokens[23].Kind);
        Assert.Equal(TokenKind.KwFalse, tokens[24].Kind);
        Assert.Equal(TokenKind.Identifier, tokens[25].Kind);
        Assert.Equal("custom_id1", tokens[25].Lexeme);
    }

    [Fact]
    public void CharLiterals_TokenizeValidAndInvalidForms()
    {
        var valid = CreateLexer("'a' '\\n' '\\'' '\\\\' '\\0' '\\b' '\\f'").Tokenize();
        Assert.Equal(TokenKind.CharLiteral, valid[0].Kind);
        Assert.Equal("a", valid[0].Lexeme);
        Assert.Equal(TokenKind.CharLiteral, valid[1].Kind);
        Assert.Equal("\n", valid[1].Lexeme);
        Assert.Equal(TokenKind.CharLiteral, valid[2].Kind);
        Assert.Equal("'", valid[2].Lexeme);
        Assert.Equal(TokenKind.CharLiteral, valid[3].Kind);
        Assert.Equal("\\", valid[3].Lexeme);
        Assert.Equal(TokenKind.CharLiteral, valid[4].Kind);
        Assert.Equal("\0", valid[4].Lexeme);
        Assert.Equal(TokenKind.CharLiteral, valid[5].Kind);
        Assert.Equal("\b", valid[5].Lexeme);
        Assert.Equal(TokenKind.CharLiteral, valid[6].Kind);
        Assert.Equal("\f", valid[6].Lexeme);

        var invalid = CreateLexer("'' 'ab' '\\q' 'x").Tokenize();
        Assert.Equal(4, invalid.Count(t => t.Kind == TokenKind.Error));
    }

    [Fact]
    public void StringLiterals_SupportBF_AndRejectUnknownOrUnterminatedEscapes()
    {
        var valid = CreateLexer("\"a\\bb\\fc\"").Tokenize();
        Assert.DoesNotContain(valid, t => t.Kind == TokenKind.Error);
        var text = Assert.Single(valid, t => t.Kind == TokenKind.StringText);
        Assert.Equal("a\bb\fc", text.Lexeme);

        var unknown = CreateLexer("\"a\\qb\"").Tokenize();
        Assert.Contains(unknown, t => t.Kind == TokenKind.Error && t.Lexeme.Contains("\\q"));

        var unterminated = CreateLexer("\"abc\\").Tokenize();
        Assert.Contains(unterminated, t => t.Kind == TokenKind.Error && t.Lexeme.Contains("Unterminated"));
    }

    [Fact]
    public void Numbers_DistinguishIntDoubleAndRange()
    {
        var tokens = CreateLexer("42 3.14 1..5").Tokenize();

        Assert.Equal(TokenKind.IntLiteral, tokens[0].Kind);
        Assert.Equal("42", tokens[0].Lexeme);
        Assert.Equal(TokenKind.DoubleLiteral, tokens[1].Kind);
        Assert.Equal("3.14", tokens[1].Lexeme);
        Assert.Equal(TokenKind.IntLiteral, tokens[2].Kind);
        Assert.Equal("1", tokens[2].Lexeme);
        Assert.Equal(TokenKind.Range, tokens[3].Kind);
        Assert.Equal(TokenKind.IntLiteral, tokens[4].Kind);
        Assert.Equal("5", tokens[4].Lexeme);
    }

    [Fact]
    public void MultiCharOperators_AreTokenizedCorrectly()
    {
        var tokens = CreateLexer("... .. . :: : ?: ? -> -- -= - ++ += + == = != ! <= < >= > && ||").Tokenize();

        TokenKind[] expected =
        [
            TokenKind.Ellipsis, TokenKind.Range, TokenKind.Dot,
            TokenKind.DoubleColon, TokenKind.Colon,
            TokenKind.Elvis, TokenKind.Question,
            TokenKind.Arrow, TokenKind.MinusMinus, TokenKind.MinusEquals, TokenKind.Minus,
            TokenKind.PlusPlus, TokenKind.PlusEquals, TokenKind.Plus,
            TokenKind.EqualsEquals, TokenKind.Equals,
            TokenKind.BangEquals, TokenKind.Bang,
            TokenKind.LessEquals, TokenKind.Less,
            TokenKind.GreaterEquals, TokenKind.Greater,
            TokenKind.AndAnd, TokenKind.OrOr,
            TokenKind.EndOfFile
        ];

        Assert.Equal(expected, tokens.Select(t => t.Kind).ToArray());
    }

    [Fact]
    public void StringInterpolation_WithNestedBraces_MaintainsBalancedTokens()
    {
        var tokens = CreateLexer("\"a\\n{foo { x -> x + 1 }}b\"").Tokenize();

        Assert.Equal(TokenKind.StringStart, tokens[0].Kind);
        Assert.Equal(TokenKind.StringText, tokens[1].Kind);
        Assert.Equal("a\n", tokens[1].Lexeme);
        Assert.Equal(TokenKind.InterpolationStart, tokens[2].Kind);
        Assert.Contains(tokens, t => t.Kind == TokenKind.LBrace);
        Assert.Contains(tokens, t => t.Kind == TokenKind.RBrace);
        Assert.Contains(tokens, t => t.Kind == TokenKind.InterpolationEnd);
        Assert.Equal(TokenKind.StringText, tokens[^3].Kind);
        Assert.Equal("b", tokens[^3].Lexeme);
        Assert.Equal(TokenKind.StringEnd, tokens[^2].Kind);
        Assert.Equal(TokenKind.EndOfFile, tokens[^1].Kind);
    }

    [Fact]
    public void UnterminatedStringAndInvalidChar_EmitErrorTokens()
    {
        var unterminated = CreateLexer("\"abc").Tokenize();
        Assert.Contains(unterminated, t => t.Kind == TokenKind.Error && t.Lexeme == "Unterminated string");

        var invalidChar = CreateLexer("@").Tokenize();
        Assert.Contains(invalidChar, t => t.Kind == TokenKind.Error && t.Lexeme == "@");
    }

    [Fact]
    public void SourceSpans_TrackLineAndColumnAccurately()
    {
        var tokens = CreateLexer("val x\n  y").Tokenize();

        Assert.Equal(new SourceSpan("test.shard", 1, 1, 3, 0), tokens[0].Span);
        Assert.Equal(new SourceSpan("test.shard", 1, 5, 1, 4), tokens[1].Span);
        Assert.Equal(new SourceSpan("test.shard", 2, 3, 1, 8), tokens[3].Span);
    }

    [Fact]
    public void NullSource_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new ShardLexer(null!));
        Assert.Throws<ArgumentNullException>(() => new ShardLexerFactory().Create(null!));
    }

    [Fact]
    public void StringSegmentWithEscapes_ReportsConsumedSourceLengthInSpan()
    {
        var tokens = CreateLexer("\"a\\nb\\\"c\"").Tokenize();

        var textToken = Assert.Single(tokens, t => t.Kind == TokenKind.StringText);
        Assert.Equal("a\nb\"c", textToken.Lexeme);
        Assert.Equal(new SourceSpan("test.shard", 1, 2, 7, 1), textToken.Span);
        Assert.Equal(new SourceSpan("test.shard", 1, 9, 1, 8), tokens[^2].Span);
    }

    [Fact]
    public void SingleAmpersandProducesError_AndSinglePipeProducesPipeToken()
    {
        var tokens = CreateLexer("& |").Tokenize();

        Assert.Equal([TokenKind.Error, TokenKind.Pipe, TokenKind.EndOfFile], tokens.Select(t => t.Kind).ToArray());
    }

    [Fact]
    public void BlockComments_SingleLine_AreSkippedWithAccurateSpan()
    {
        var tokens = CreateLexer("val a = /* hidden */ 1").Tokenize();

        Assert.Equal(
            [TokenKind.KwVal, TokenKind.Identifier, TokenKind.Equals, TokenKind.IntLiteral, TokenKind.EndOfFile],
            tokens.Select(t => t.Kind).ToArray());
        Assert.Equal(new SourceSpan("test.shard", 1, 22, 1, 21), tokens[3].Span);
    }

    [Fact]
    public void BlockComments_MultiLine_TrackLineAndColumnAccurately()
    {
        var tokens = CreateLexer("val a = 1 /* line1\nline2\n  */ val b = 2").Tokenize();

        Assert.DoesNotContain(tokens, t => t.Kind == TokenKind.NewLine);
        Assert.Equal(new SourceSpan("test.shard", 1, 1, 3, 0), tokens[0].Span);
        Assert.Equal(new SourceSpan("test.shard", 3, 6, 3, 30), tokens[4].Span);
        Assert.Equal(new SourceSpan("test.shard", 3, 10, 1, 34), tokens[5].Span);
    }

    [Fact]
    public void BlockComments_AreNonNested_AndCloseAtFirstTerminator()
    {
        var tokens = CreateLexer("/* outer /* inner */ val x = 1").Tokenize();

        Assert.Equal(
            [TokenKind.KwVal, TokenKind.Identifier, TokenKind.Equals, TokenKind.IntLiteral, TokenKind.EndOfFile],
            tokens.Select(t => t.Kind).ToArray());
    }

    [Fact]
    public void BlockComments_InsideStringLiteral_ArePreservedAsStringText()
    {
        var tokens = CreateLexer("\"/* not comment */\"").Tokenize();

        var textToken = Assert.Single(tokens, t => t.Kind == TokenKind.StringText);
        Assert.Equal("/* not comment */", textToken.Lexeme);
    }

    [Fact]
    public void UnterminatedBlockComment_TerminatesGracefullyWithoutInfiniteLoop()
    {
        var tokens = CreateLexer("val a = 1 /* unterminated\nstill comment").Tokenize();

        Assert.Equal(
            [TokenKind.KwVal, TokenKind.Identifier, TokenKind.Equals, TokenKind.IntLiteral, TokenKind.EndOfFile],
            tokens.Select(t => t.Kind).ToArray());
    }

    [Fact]
    public void ErrorAndOrKeywords_AreTokenizedCorrectly()
    {
        var tokens = CreateLexer("error or error_code order").Tokenize();

        Assert.Equal(
            [TokenKind.KwError, TokenKind.KwOr, TokenKind.Identifier, TokenKind.Identifier, TokenKind.EndOfFile],
            tokens.Select(t => t.Kind).ToArray());
    }

    [Fact]
    public void ImportWildcardAndHash_AreTokenizedWithoutSwallowingCodeAsBlockComment()
    {
        const string source = """
            import std/*
            import std/collections/* // recursive
            import /* comment */ app/*
            val x = std/collections/list#Lists
            """;

        var tokens = CreateLexer(source).Tokenize();

        Assert.Contains(tokens, t => t.Kind == TokenKind.KwImport);
        Assert.Equal(3, tokens.Count(t => t.Kind == TokenKind.Star));
        Assert.Contains(tokens, t => t.Kind == TokenKind.Hash);
        Assert.Contains(tokens, t => t.Kind == TokenKind.Identifier && t.Lexeme == "Lists");
    }
}
