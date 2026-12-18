using Shard.Cli;
using Shard.Compiler;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

public sealed class LocalFunctionsAndTestsIntegrationTests
{
    private static readonly IShardCompiler Compiler = new ShardCompiler();

    // =========================================================================
    // Parser & AST tests: Local Functions
    // =========================================================================

    [Fact]
    public void Parse_LocalFunction_BlockExprGenericAndWith()
    {
        var units = Compiler.Parse([new SourceFile("local.shard", """
            fun main() {
                fun add(int a, int b) -> int {
                    return a + b
                }
                fun sq(int x) -> int = x * x
                fun show<T>(T v) with Display<T> {
                    val s = Display<T>.display(v)
                }
            }
            """)]);

        var main = Assert.IsType<FunctionDecl>(Assert.Single(units[0].Declarations));
        var block = Assert.IsType<BlockBody>(main.Body).Block;
        Assert.Equal(3, block.Statements.Count);
        Assert.All(block.Statements, s => Assert.IsType<LocalFunctionStmt>(s));
    }

    [Fact]
    public void Parse_LocalFunction_MutOrBy_ThrowsParseException()
    {
        Assert.Throws<ParseException>(() => Compiler.Parse([new SourceFile("bad1.shard", """
            fun main() {
                mut fun f() {}
            }
            """)]));

        Assert.Throws<ParseException>(() => Compiler.Parse([new SourceFile("bad2.shard", """
            fun main() {
                fun f() by x
            }
            """)]));
    }

    // =========================================================================
    // Parser & AST tests: test construct
    // =========================================================================

    [Fact]
    public void Parse_Test_AllThreeForms_AndDisambiguation()
    {
        var units = Compiler.Parse([new SourceFile("t.shard", """
            test "group" {
                test "named expr" 1 + 2
                test on([1, 2, 3])
                test "a" + "b"
                test "interp {1 + 2}" {
                    val x = 1
                }
                test on(
                    [1,
                     2]
                )
            }
            """)]);

        var topTest = Assert.IsType<TestDecl>(Assert.Single(units[0].Declarations)).Test;
        Assert.IsType<LiteralTestName>(topTest.Name);
        var stmts = Assert.IsType<BlockStmt>(topTest.Body).Statements;
        Assert.Equal(5, stmts.Count);

        // 1. Named expression
        var t0 = Assert.IsType<TestStmt>(stmts[0]).Test;
        var lit0 = Assert.IsType<LiteralTestName>(t0.Name);
        Assert.Equal("named expr", Assert.IsType<StringLiteralExpr>(lit0.NameExpr).Value);
        Assert.IsType<ExprStmt>(t0.Body);

        // 2. Unnamed expression
        var t1 = Assert.IsType<TestStmt>(stmts[1]).Test;
        Assert.Equal("on([1, 2, 3])", Assert.IsType<SourceTestName>(t1.Name).Text);

        // 3. String followed by '+' is unnamed expression
        var t2 = Assert.IsType<TestStmt>(stmts[2]).Test;
        Assert.Equal("\"a\" + \"b\"", Assert.IsType<SourceTestName>(t2.Name).Text);
        Assert.IsType<BinaryExpr>(Assert.IsType<ExprStmt>(t2.Body).Expression);

        // 4. Interpolated name
        var t3 = Assert.IsType<TestStmt>(stmts[3]).Test;
        Assert.IsType<InterpolatedStringExpr>(Assert.IsType<LiteralTestName>(t3.Name).NameExpr);
        Assert.IsType<BlockStmt>(t3.Body);

        // 5. Multiline expression normalized
        var t4 = Assert.IsType<TestStmt>(stmts[4]).Test;
        Assert.Equal("on( [1, 2] )", Assert.IsType<SourceTestName>(t4.Name).Text);
    }

    [Fact]
    public void Parse_BlockTestWithoutName_ThrowsParseException()
    {
        Assert.Throws<ParseException>(() => Compiler.Parse([new SourceFile("bad.shard", """
            test {
                val x = 1
            }
            """)]));
    }

    // =========================================================================
    // Semantic tests: Local Functions
    // =========================================================================

    [Fact]
    public void Semantics_LocalFunction_UseBeforeDeclaration_AndDuplicateName_ProduceErrors()
    {
        var beforeDecl = ShardTestHarness.CompileSingle("""
            fun main() {
                val x = helper()
                fun helper() -> int = 1
            }
            """, includeStl: false);
        Assert.Contains(beforeDecl.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var dupWithVal = ShardTestHarness.CompileSingle("""
            fun main() {
                val f = 1
                fun f() -> int = 2
            }
            """, includeStl: false);
        Assert.Contains(dupWithVal.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Duplicate local name"));

        var dupValAfterFn = ShardTestHarness.CompileSingle("""
            fun main() {
                fun f() -> int = 2
                val f = 1
            }
            """, includeStl: false);
        Assert.Contains(dupValAfterFn.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Duplicate local name"));
    }

    [Fact]
    public void Semantics_LocalFunction_LexicalCapabilityCapture_RejectsUseAfterDeclaration()
    {
        var result = ShardTestHarness.CompileSingle("""
            interface Logger {
                fun log(string msg) -> void
            }
            Noop:Logger {
                fun log(string msg) -> void {}
            }
            fun main() {
                fun write() {
                    Logger.log("hi")
                }
                use Noop:Logger
                write()
            }
            """, includeStl: false);

        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Logger"));
    }

    [Fact]
    public void Semantics_Test_Rules_ReturnValue_BreakAcrossBoundary_NoSystem()
    {
        var retVal = ShardTestHarness.CompileSingle("""
            test "bad return" {
                return 42
            }
            """, includeStl: false);
        Assert.Contains(retVal.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Cannot return a value"));

        var breakOut = ShardTestHarness.CompileSingle("""
            fun main() {
                while (true) {
                    test "in loop" {
                        break
                    }
                }
            }
            """, includeStl: false);
        Assert.Contains(breakOut.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("break"));

        var noSystem = ShardTestHarness.CompileSingle("""
            test "no system" {
                Console.writeLine("nope")
            }
            """);
        Assert.Contains(noSystem.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Console"));

        var stringOnlyWarning = ShardTestHarness.CompileSingle("""
            test "only string"
            """, includeStl: false);
        Assert.DoesNotContain(stringOnlyWarning.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(stringOnlyWarning.Diagnostics, d => d.Severity == DiagnosticSeverity.Warning);
    }

    // =========================================================================
    // End-to-end tests (Roslyn 0 warnings): Local Functions
    // =========================================================================

    [Fact]
    public void EndToEnd_LocalFunction_CallRecursionCaptureShadowingGenericAndUnused()
    {
        string output = ShardTestHarness.CompileAndRunMain("""
            fun top() -> int = 100

            fun main(System sys) {
                use sys.console
                var int acc = 0

                fun addToAcc(int x) {
                    acc += x
                }
                fun fact(int n) -> int {
                    if (n <= 1) return 1
                    return n * fact(n - 1)
                }
                fun top() -> int = 42
                fun fmt<T>(T v) with Display<T> -> string = Display<T>.display(v)
                fun unusedHelper() -> int = 999

                addToAcc(10)
                addToAcc(5)
                Console.writeLine("acc={acc}")
                Console.writeLine("fact={fact(5)}")
                Console.writeLine("top={top()}")
                Console.writeLine("fmt={fmt(7)}")
            }
            """);

        Assert.Equal("acc=15\nfact=120\ntop=42\nfmt=7\n", output);
    }

    // =========================================================================
    // End-to-end tests (Roslyn 0 warnings): test construct in Test & Run modes
    // =========================================================================

    [Fact]
    public void EndToEnd_TestMode_NestedTree_ParameterizedLocalFun_AndFailureIsolation()
    {
        var (exitCode, output) = ShardTestHarness.CompileAndRunTests("""
            test "Lists::empty" {
                test "Lists::empty returns empty list" {
                    val list = Lists::empty<int>()
                    if (list.size() != 0) panic("expected 0")
                }
            }

            test "Lists::add" {
                test "List<int>::add always increases size" {
                    fun makeOne(int v) -> mut List<int> {
                        mut var l = Lists::empty<int>()
                        l.add(v)
                        return l
                    }
                    fun on(mut List<int> list) {
                        val oldSize = list.size()
                        list.add(0)
                        val delta = list.size() - oldSize
                        if (delta != 1) panic("expected delta 1")
                    }

                    test on(Lists::empty<int>())
                    test on(makeOne(1))
                    test on(makeOne(42))
                }

                test "isolated failure" {
                    test "fails" panic("boom")
                    test "still runs" {
                        val x = 1 + 1
                        if (x != 2) panic("math broke")
                    }
                }
            }
            """);

        Assert.Equal(1, exitCode);
        Assert.Contains("✓ Lists::empty\n", output);
        Assert.Contains("  ✓ Lists::empty returns empty list\n", output);
        Assert.Contains("✗ Lists::add\n", output);
        Assert.Contains("  ✓ List<int>::add always increases size\n", output);
        Assert.Contains("    ✓ on(Lists::empty<int>())\n", output);
        Assert.Contains("    ✓ on(makeOne(1))\n", output);
        Assert.Contains("    ✓ on(makeOne(42))\n", output);
        Assert.Contains("  ✗ isolated failure\n", output);
        Assert.Contains("    ✗ fails   panic: boom", output);
        Assert.Contains("    ✓ still runs\n", output);
        Assert.Contains("5 passed, 1 failed\n", output);
    }

    [Fact]
    public void EndToEnd_TestMode_TestInsideHelperFunction_CreatesNodesPerCaller()
    {
        var (exitCode, output) = ShardTestHarness.CompileAndRunTests("""
            fun checkPositive(int n) {
                test "n={n} is positive" {
                    if (n <= 0) panic("not positive")
                }
            }

            test "suite" {
                checkPositive(5)
                checkPositive(10)
            }
            """, includeStl: false);

        Assert.Equal(0, exitCode);
        Assert.Contains("✓ suite\n", output);
        Assert.Contains("  ✓ n=5 is positive\n", output);
        Assert.Contains("  ✓ n=10 is positive\n", output);
        Assert.Contains("2 passed, 0 failed\n", output);
    }

    [Fact]
    public void EndToEnd_TestMode_ErrorUnionExpr_FailsTestOnError()
    {
        var (exitCode, output) = ShardTestHarness.CompileAndRunTests("""
            error CalcError {
                DivByZero
            }

            fun div(int a, int b) -> int or CalcError {
                if (b == 0) return DivByZero
                return a / b
            }

            test "errors" {
                test div(10, 2)
                test div(10, 0)
            }
            """, includeStl: false);

        Assert.Equal(1, exitCode);
        Assert.Contains("  ✓ div(10, 2)\n", output);
        Assert.Contains("  ✗ div(10, 0)   panic:", output);
        Assert.Contains("1 passed, 1 failed\n", output);
    }

    [Fact]
    public void EndToEnd_RunMode_DoesNotExecuteTestStatements()
    {
        string output = ShardTestHarness.CompileAndRunMain("""
            fun main(System sys) {
                use sys.console
                Console.writeLine("before")
                test "should not run" {
                    Console.writeLine("inside test")
                    panic("should not panic")
                }
                Console.writeLine("after")
            }
            """);

        Assert.Equal("before\nafter\n", output);
    }

    [Fact]
    public void Cli_TestMode_LoadsAndRunsTestShardFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "shard-cli-test-mode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "math.shard"), """
                fun doubleIt(int x) -> int = x * 2
                """);
            File.WriteAllText(Path.Combine(tempDir, "math.test.shard"), """
                test "doubleIt" {
                    test "doubles 21" {
                        if (doubleIt(21) != 42) panic("wrong")
                    }
                }
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exitCode = ShardCliRunner.Run(["--test", tempDir], stdout, stderr);

            Assert.Equal(0, exitCode);
            Assert.Equal("", stderr.ToString());
            string outText = stdout.ToString().Replace("\r\n", "\n");
            Assert.Contains("1 passed, 0 failed", outText);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
