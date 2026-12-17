using Shard.Compiler;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

public sealed class AstParsingIntegrationTests
{
    private static readonly IShardCompiler Compiler = new ShardCompiler();

    [Fact]
    public void Parses_DataDecl_And_TypedObjectInit()
    {
        const string source = """
            data Person {
                string name
                int age = 18
            }

            fun make() -> Person {
                return Person::{ name = "Alice", age = 25 }
            }
            """;

        var unit = Compiler.Parse([new SourceFile("data.shard", source)])[0];

        var data = Assert.IsType<DataDecl>(unit.Declarations[0]);
        Assert.Equal("Person", data.Name);
        Assert.Equal(2, data.Fields.Count);
        Assert.Equal("name", data.Fields[0].Name);
        Assert.Equal("age", data.Fields[1].Name);
        Assert.IsType<IntLiteralExpr>(data.Fields[1].Initializer);

        var fn = Assert.IsType<FunctionDecl>(unit.Declarations[1]);
        var body = Assert.IsType<BlockBody>(fn.Body);
        var ret = Assert.IsType<ReturnStmt>(body.Block.Statements[0]);
        var init = Assert.IsType<TypedObjectInitExpr>(ret.Value);
        Assert.Equal(2, init.Fields.Count);
    }

    [Fact]
    public void Parses_LibraryInterface_LibraryImpl_And_StaticAccess()
    {
        const string source = """
            library interface Math {
                fun floor(double x) -> int
                fun sqrt(double x) -> double
            }

            library Stable:Math {
                fun floor(double x) -> int { ... }
                fun sqrt(double x) -> double = x
            }

            library Fast:Math {
                by Stable:Math
                fun sqrt(double x) -> double = x
            }

            fun calc(double v) -> int {
                return Math::floor(v)
            }
            """;

        var unit = Compiler.Parse([new SourceFile("lib.shard", source)])[0];

        var libIface = Assert.IsType<InterfaceDecl>(unit.Declarations[0]);
        Assert.True(libIface.IsLibrary);

        var stable = Assert.IsType<LibraryDecl>(unit.Declarations[1]);
        Assert.Equal("Stable", stable.Name);
        Assert.Equal("Math", stable.InterfaceType?.Name);

        var fast = Assert.IsType<LibraryDecl>(unit.Declarations[2]);
        Assert.Contains(fast.Members, m => m is DelegateAllDecl);

        var calc = Assert.IsType<FunctionDecl>(unit.Declarations[3]);
        var ret = Assert.IsType<ReturnStmt>(Assert.IsType<BlockBody>(calc.Body).Block.Statements[0]);
        var call = Assert.IsType<CallExpr>(ret.Value);
        var staticAccess = Assert.IsType<StaticAccessExpr>(call.Callee);
        Assert.Equal("floor", staticAccess.MemberName);
    }

    [Fact]
    public void Parses_And_Analyzes_TestDecl_And_Parses_ArrayLiteral_Generics_Lambdas()
    {
        const string source = """
            interface Box {
                fun count() -> int
            }

            fun helper(int x) -> int = x

            test "scoring check" {
                val x = helper(42)
            }

            fun astOnlySyntax() -> void {
                val arr = [1, 2, 3]
                val items = ArrayOf<5, int>()
                val filtered = items.filter { v -> v > 1 }
                for (item in arr) {
                    helper(item)
                }
            }
            """;

        var unit = Compiler.Parse([new SourceFile("tests.shard", source)])[0];

        var test = Assert.IsType<TestDecl>(unit.Declarations[2]);
        Assert.Equal("scoring check", test.Name);

        var fn = Assert.IsType<FunctionDecl>(unit.Declarations[3]);
        var block = Assert.IsType<BlockBody>(fn.Body).Block;
        Assert.Equal(4, block.Statements.Count);

        const string testOnlySource = """
            fun helper(int x) -> int = x

            test "scoring check" {
                val x = helper(42)
            }
            """;
        var result = Compiler.Compile([new SourceFile("test_only.shard", testOnlySource)], skipCodeGen: true);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Parses_ReturnExpr_InsideElvis()
    {
        const string source = """
            fun parsePositive(int? v) -> int? {
                val x = v ?: return null
                return x
            }
            """;

        var unit = Compiler.Parse([new SourceFile("ret.shard", source)])[0];

        var fn = Assert.IsType<FunctionDecl>(unit.Declarations[0]);
        var varDecl = Assert.IsType<VarDeclStmt>(Assert.IsType<BlockBody>(fn.Body).Block.Statements[0]);
        var bin = Assert.IsType<BinaryExpr>(varDecl.Initializer);
        Assert.Equal("?:", bin.Operator);
        Assert.IsType<ReturnExpr>(bin.Right);
    }

    [Fact]
    public void Parses_GenericTypedDecls_MemberDelegation_And_TrailingLambdaWithArgs()
    {
        const string source = """
            interface Box {
                fun get() -> int
            }

            Holder:Box(Box inner, int initial) {
                int count = 0
                count = initial
                Box by inner
                fun filterWith(int seed) with Box b -> int {
                    ArrayOf<5, int> xs = ArrayOf<5, int>()
                    val outVal = xs.filter(seed) { v -> v > 0 }
                    return seed
                }
            }
            """;

        var unit = Compiler.Parse([new SourceFile("generics.shard", source)])[0];
        var impl = Assert.IsType<ImplementationDecl>(unit.Declarations[1]);
        Assert.IsType<MemberFieldDecl>(impl.Members[0]);
        Assert.IsType<MemberAssignDecl>(impl.Members[1]);
        Assert.IsType<DelegateMemberDecl>(impl.Members[2]);

        var method = Assert.IsType<MemberMethodDecl>(impl.Members[3]).Method;
        var stmts = Assert.IsType<BlockBody>(method.Body).Block.Statements;
        var typedVar = Assert.IsType<VarDeclStmt>(stmts[0]);
        Assert.Equal("ArrayOf", typedVar.ExplicitType?.Name);
        Assert.Equal("xs", typedVar.Name);

        var callInit = Assert.IsType<CallExpr>(Assert.IsType<VarDeclStmt>(stmts[1]).Initializer);
        Assert.Equal(2, callInit.Arguments.Count);
        Assert.IsType<LambdaExpr>(callInit.Arguments[1]);
    }

    [Fact]
    public void Parse_ThrowsParseExceptionWithLocation_OnNumericOverflow()
    {
        var ex = Assert.Throws<ParseException>(() =>
            Compiler.Parse([new SourceFile("overflow.shard", "fun f() -> int = 99999999999999999999")]));

        Assert.Contains("overflow.shard:1:", ex.Message);
    }

    [Fact]
    public void Parses_ErrorHandlingDeclarations_Unions_OrExpressions_And_BlockComments()
    {
        const string source = """
            /* Error declarations and handling */
            error NotFound

            error IoError {
                NotFound(string path)
                AccessDenied(string path)
                UnexpectedEnd
            }

            error ReadPortError {
                IoError(IoError inner)
                ParseError(ParseError inner)
            }

            fun readPort(string path) with FileSystemRead -> int or ReadPortError {
                val text = readFile(path).readText() or IoError(error)
                val port = String::parseInt(text) or ParseError(error)
                val fallback = readText(path) or {
                    ConsoleOutput.writeLine("Read failed")
                    ""
                }
                val maybePort = (String::parseInt(text) or null) ?: 8080
                val mustHave = readText(path) or panic(error)
                return port
            }

            fun inspectError(IoError err) -> void {
                if (err is IoError.NotFound) {
                    ConsoleOutput.writeLine(err.path)
                }
            }
            """;

        var unit = Compiler.Parse([new SourceFile("errors.shard", source)])[0];
        Assert.Equal(5, unit.Declarations.Count);
        Assert.IsType<ErrorDecl>(unit.Declarations[0]);
        Assert.IsType<ErrorDecl>(unit.Declarations[1]);
        Assert.IsType<ErrorDecl>(unit.Declarations[2]);

        var readPort = Assert.IsType<FunctionDecl>(unit.Declarations[3]);
        Assert.Equal("int", readPort.ReturnType?.Name);
        Assert.Equal("ReadPortError", readPort.ReturnType?.ErrorType?.Name);
        var stmts = Assert.IsType<BlockBody>(readPort.Body).Block.Statements;
        Assert.Equal(6, stmts.Count);

        var fallbackInit = Assert.IsType<OrElseExpr>(Assert.IsType<VarDeclStmt>(stmts[2]).Initializer);
        var blockExpr = Assert.IsType<BlockExpr>(fallbackInit.Handler);
        Assert.Single(blockExpr.Statements);
        Assert.IsType<StringLiteralExpr>(blockExpr.ResultExpr);

        var maybePortInit = Assert.IsType<BinaryExpr>(Assert.IsType<VarDeclStmt>(stmts[3]).Initializer);
        Assert.Equal("?:", maybePortInit.Operator);
        Assert.IsType<OrElseExpr>(maybePortInit.Left);
    }
}
