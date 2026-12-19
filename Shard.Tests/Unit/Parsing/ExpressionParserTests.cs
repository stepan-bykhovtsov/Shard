using Shard.Compiler;
using Shard.Compiler.Ast;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Parsing.Expressions;
using Shard.Compiler.Parsing.Structure;

namespace Shard.Tests.Unit.Parsing;

public sealed class ExpressionParserTests
{
    private static Expr ParseExpr(string source, bool allowTrailingLambda = true)
    {
        var stream = new TokenStream(new ShardLexer(source, "expr.shard").Tokenize());
        var typeParser = new TypeRefParser();
        var exprParser = new ExpressionParser(new OperatorPrecedenceTable(), typeParser);
        var stmtParser = new StatementParser(typeParser, exprParser);
        return exprParser.ParseExpression(stream, stmtParser, allowTrailingLambda: allowTrailingLambda);
    }

    [Fact]
    public void RespectsOperatorPrecedence_AndElvisRightAssociativity()
    {
        var expr = ParseExpr("a + b * c");
        var add = Assert.IsType<BinaryExpr>(expr);
        Assert.Equal("+", add.Operator);
        Assert.IsType<IdentifierExpr>(add.Left);
        var mul = Assert.IsType<BinaryExpr>(add.Right);
        Assert.Equal("*", mul.Operator);

        var elvis = ParseExpr("x ?: y ?: z");
        var outer = Assert.IsType<BinaryExpr>(elvis);
        Assert.Equal("?:", outer.Operator);
        Assert.IsType<IdentifierExpr>(outer.Left);
        var inner = Assert.IsType<BinaryExpr>(outer.Right);
        Assert.Equal("?:", inner.Operator);
    }

    [Fact]
    public void Parses_As_Is_IsNot_And_InterpolatedString()
    {
        var asExpr = Assert.IsType<AsExpr>(ParseExpr("obj as ConsoleOutput"));
        Assert.Equal("ConsoleOutput", asExpr.TargetType.Name);

        var isNot = Assert.IsType<IsExpr>(ParseExpr("x is not null"));
        Assert.True(isNot.IsNegated);
        Assert.IsType<NullLiteralExpr>(isNot.TypeOrNull);

        var interp = Assert.IsType<InterpolatedStringExpr>(ParseExpr("\"hi {name}!\""));
        Assert.Equal(3, interp.Parts.Count);
    }

    [Fact]
    public void Parses_TrailingLambda_OnlyWhenAllowed()
    {
        var withLambda = Assert.IsType<CallExpr>(ParseExpr("items.filter { v -> v > 1 }", allowTrailingLambda: true));
        Assert.Single(withLambda.Arguments);
        var lambda = Assert.IsType<LambdaExpr>(withLambda.Arguments[0]);
        Assert.Equal(["v"], lambda.Parameters);

        var withoutLambda = ParseExpr("Console { }", allowTrailingLambda: false);
        Assert.IsType<IdentifierExpr>(withoutLambda);
    }

    [Fact]
    public void Parses_GenericCall_ImplRef_And_TypedObjectInit()
    {
        var genCall = Assert.IsType<CallExpr>(ParseExpr("ArrayOf<5, int>()"));
        var gen = Assert.IsType<GenericRefExpr>(genCall.Callee);
        Assert.Equal("ArrayOf", gen.Name);
        Assert.Equal(2, gen.TypeArgs.Count);

        var implCall = Assert.IsType<CallExpr>(ParseExpr("Seeded:Random(42)"));
        var implRef = Assert.IsType<ImplRefExpr>(implCall.Callee);
        Assert.Equal("Seeded", implRef.ImplName);
        Assert.Equal("Random", implRef.InterfaceType.Name);

        var init = Assert.IsType<TypedObjectInitExpr>(ParseExpr("Person::{ name = \"Ann\", age = 20 }"));
        Assert.Equal(2, init.Fields.Count);
    }

    [Fact]
    public void TrailingLambdaAfterArgs_AppendsLambdaWithoutMutatingPriorCalls()
    {
        var call = Assert.IsType<CallExpr>(ParseExpr("items.filter(1) { v -> v > 1 }"));
        Assert.Equal(2, call.Arguments.Count);
        Assert.IsType<IntLiteralExpr>(call.Arguments[0]);
        Assert.IsType<LambdaExpr>(call.Arguments[1]);

        var standalone = Assert.IsType<LambdaExpr>(ParseExpr("{ int x, string y -> x }"));
        Assert.Equal(["x", "y"], standalone.Parameters);
        Assert.NotNull(standalone.ParameterTypes);
        Assert.Equal("int", standalone.ParameterTypes![0]?.Name);
        Assert.Equal("string", standalone.ParameterTypes![1]?.Name);

        var zeroParam = Assert.IsType<LambdaExpr>(ParseExpr("{ -> 42 }"));
        Assert.Empty(zeroParam.Parameters);
    }

    [Fact]
    public void NumericOverflow_ThrowsParseException()
    {
        Assert.Throws<ParseException>(() => ParseExpr("99999999999999999999"));
        Assert.Throws<ParseException>(() => ParseExpr("1" + new string('0', 400) + ".0"));
    }

    [Fact]
    public void MalformedExpressions_ThrowParseException()
    {
        Assert.Throws<ParseException>(() => ParseExpr("\"unterminated"));
        Assert.Throws<ParseException>(() => ParseExpr("(a + b"));
        Assert.Throws<ParseException>(() => ParseExpr("[1, 2"));
        Assert.Throws<ParseException>(() => ParseExpr("Person::{ name = \"Ann\""));
        Assert.Throws<ParseException>(() => ParseExpr("* 1"));
    }

    [Fact]
    public void Parses_OrElseExpr_Variants_And_ErrorVar()
    {
        var wrap = Assert.IsType<OrElseExpr>(ParseExpr("readFile(path).readText() or IoError(error)"));
        var targetCall = Assert.IsType<CallExpr>(wrap.Target);
        Assert.Equal("readText", Assert.IsType<MemberAccessExpr>(targetCall.Callee).MemberName);
        var wrapCall = Assert.IsType<CallExpr>(wrap.Handler);
        Assert.Equal("IoError", Assert.IsType<IdentifierExpr>(wrapCall.Callee).Name);
        Assert.IsType<ErrorVarExpr>(Assert.Single(wrapCall.Arguments));

        var passthrough = Assert.IsType<OrElseExpr>(ParseExpr("readFile(path) or error"));
        Assert.IsType<ErrorVarExpr>(passthrough.Handler);

        var toNull = Assert.IsType<OrElseExpr>(ParseExpr("String::parseInt(raw) or null"));
        Assert.IsType<NullLiteralExpr>(toNull.Handler);

        var panic = Assert.IsType<OrElseExpr>(ParseExpr("readText(path) or panic(error)"));
        var panicCall = Assert.IsType<CallExpr>(panic.Handler);
        Assert.Equal("panic", Assert.IsType<IdentifierExpr>(panicCall.Callee).Name);
        Assert.IsType<ErrorVarExpr>(Assert.Single(panicCall.Arguments));

        var retEmpty = Assert.IsType<OrElseExpr>(ParseExpr("readText(path) or return"));
        Assert.Null(Assert.IsType<ReturnExpr>(retEmpty.Handler).Value);

        var retValue = Assert.IsType<OrElseExpr>(ParseExpr("readText(path) or return IoError(error)"));
        Assert.IsType<CallExpr>(Assert.IsType<ReturnExpr>(retValue.Handler).Value);
    }

    [Fact]
    public void OrElseExpr_RespectsPrecedence_LooserThanBinaryElvisAndAs()
    {
        var addOr = Assert.IsType<OrElseExpr>(ParseExpr("a + b or 0"));
        Assert.Equal("+", Assert.IsType<BinaryExpr>(addOr.Target).Operator);

        var elvisTargetOr = Assert.IsType<OrElseExpr>(ParseExpr("a ?: b or c"));
        Assert.Equal("?:", Assert.IsType<BinaryExpr>(elvisTargetOr.Target).Operator);

        var orElvisHandler = Assert.IsType<OrElseExpr>(ParseExpr("a() or b ?: c"));
        Assert.Equal("?:", Assert.IsType<BinaryExpr>(orElvisHandler.Handler).Operator);

        var parenthesizedElvis = Assert.IsType<BinaryExpr>(ParseExpr("(String::parseInt(raw) or null) ?: 8080"));
        Assert.Equal("?:", parenthesizedElvis.Operator);
        Assert.IsType<OrElseExpr>(parenthesizedElvis.Left);

        var asOr = Assert.IsType<OrElseExpr>(ParseExpr("obj as int or 0"));
        Assert.IsType<AsExpr>(asOr.Target);
    }

    [Fact]
    public void Parses_OrElseExpr_WithBlockExpr_ResultOrEarlyReturn()
    {
        var blockWithResult = Assert.IsType<OrElseExpr>(ParseExpr("""
            readText(path) or {
                ConsoleOutput.writeLine("Read failed, using empty")
                ""
            }
            """));
        var blockExpr = Assert.IsType<BlockExpr>(blockWithResult.Handler);
        Assert.Single(blockExpr.Statements);
        Assert.IsType<ExprStmt>(blockExpr.Statements[0]);
        Assert.Equal("", Assert.IsType<StringLiteralExpr>(blockExpr.ResultExpr).Value);

        var blockWithReturn = Assert.IsType<OrElseExpr>(ParseExpr("""
            readText(path) or {
                val msg = "fatal"
                return IoError(error)
            }
            """));
        var returnBlock = Assert.IsType<BlockExpr>(blockWithReturn.Handler);
        Assert.Equal(2, returnBlock.Statements.Count);
        Assert.IsType<VarDeclStmt>(returnBlock.Statements[0]);
        Assert.IsType<ReturnStmt>(returnBlock.Statements[1]);
        Assert.Null(returnBlock.ResultExpr);
    }

    [Fact]
    public void Parses_IsExpr_WithErrorVariantMemberAccess()
    {
        var isVariant = Assert.IsType<IsExpr>(ParseExpr("err is IoError.NotFound"));
        Assert.False(isVariant.IsNegated);
        var member = Assert.IsType<MemberAccessExpr>(isVariant.TypeOrNull);
        Assert.Equal("IoError", Assert.IsType<IdentifierExpr>(member.Target).Name);
        Assert.Equal("NotFound", member.MemberName);
    }
}
