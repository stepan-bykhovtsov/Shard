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
    public void Parse_Test_TwoForms_AndDisambiguation()
    {
        var units = Compiler.Parse([new SourceFile("t.shard", """
            test "group" {
                test on([1, 2, 3])
                test val x = 1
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

        // 1. Call statement
        var t0 = Assert.IsType<TestStmt>(stmts[0]).Test;
        Assert.Equal("on([1, 2, 3])", Assert.IsType<SourceTestName>(t0.Name).Text);
        Assert.IsType<ExprStmt>(t0.Body);

        // 2. Variable declaration statement
        var t1 = Assert.IsType<TestStmt>(stmts[1]).Test;
        Assert.Equal("val x = 1", Assert.IsType<SourceTestName>(t1.Name).Text);
        Assert.IsType<VarDeclStmt>(t1.Body);

        // 3. String followed by '+' is a statement expression
        var t2 = Assert.IsType<TestStmt>(stmts[2]).Test;
        Assert.Equal("\"a\" + \"b\"", Assert.IsType<SourceTestName>(t2.Name).Text);
        Assert.IsType<BinaryExpr>(Assert.IsType<ExprStmt>(t2.Body).Expression);

        // 4. Interpolated name block
        var t3 = Assert.IsType<TestStmt>(stmts[3]).Test;
        Assert.IsType<InterpolatedStringExpr>(Assert.IsType<LiteralTestName>(t3.Name).NameExpr);
        Assert.IsType<BlockStmt>(t3.Body);

        // 5. Multiline statement normalized
        var t4 = Assert.IsType<TestStmt>(stmts[4]).Test;
        Assert.Equal("on( [1, 2] )", Assert.IsType<SourceTestName>(t4.Name).Text);

        // Named single-statement form without braces is rejected
        Assert.Throws<ParseException>(() => Compiler.Parse([new SourceFile("bad_named.shard", """
            test "named expr" 1 + 2
            """)]));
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
            test "outer" {
                while (true) {
                    test "in loop" {
                        break
                    }
                }
            }
            """, includeStl: false);
        Assert.Contains(breakOut.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("break"));

        var testInDisallowedContexts = ShardTestHarness.CompileSingle("""
            interface I { fun m() -> void }
            Impl:I {
                fun m() -> void {
                    test "in impl" { val a = 1 }
                }
            }
            library Lib {
                fun f() -> void {
                    test "in lib" { val b = 1 }
                }
            }
            fun main() -> void {
                test "in fn" { val c = 1 }
            }
            test "outer" {
                fun localFn() -> void {
                    test "in local fn" { val d = 1 }
                }
                val lam = { ->
                    test "in lambda" { val e = 1 }
                }
            }
            """, includeStl: false);
        Assert.Equal(5, testInDisallowedContexts.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("'test' is only allowed at top level or inside another 'test'")));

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
            test "List::empty" {
                test "List::empty returns empty list" {
                    val list = List::empty<int>()
                    if (list.size() != 0) panic("expected 0")
                }
            }

            test "List::add" {
                test "List<int>::add always increases size" {
                    fun makeOne(int v) -> mut List<int> {
                        mut var l = List::empty<int>()
                        l.add(v)
                        return l
                    }
                    fun on(mut List<int> list) {
                        val oldSize = list.size()
                        list.add(0)
                        val delta = list.size() - oldSize
                        if (delta != 1) panic("expected delta 1")
                    }

                    test on(List::empty<int>())
                    test on(makeOne(1))
                    test on(makeOne(42))
                }

                test "isolated failure" {
                    test "fails" { panic("boom") }
                    test "still runs" {
                        val x = 1 + 1
                        if (x != 2) panic("math broke")
                    }
                }
            }
            """);

        Assert.Equal(1, exitCode);
        Assert.Contains("✓ List::empty\n", output);
        Assert.Contains("  ✓ List::empty returns empty list\n", output);
        Assert.Contains("✗ List::add\n", output);
        Assert.Contains("  ✓ List<int>::add always increases size\n", output);
        Assert.Contains("    ✓ on(List::empty<int>())\n", output);
        Assert.Contains("    ✓ on(makeOne(1))\n", output);
        Assert.Contains("    ✓ on(makeOne(42))\n", output);
        Assert.Contains("  ✗ isolated failure\n", output);
        Assert.Contains("    ✗ fails   panic: boom", output);
        Assert.Contains("    ✓ still runs\n", output);
        Assert.Contains("5 passed, 1 failed\n", output);
    }

    [Fact]
    public void EndToEnd_TestMode_TestInsideLoop_CreatesNodesPerIteration()
    {
        var (exitCode, output) = ShardTestHarness.CompileAndRunTests("""
            test "suite" {
                for (n in [5, 10]) {
                    test "n={n} is positive" {
                        if (n <= 0) panic("not positive")
                    }
                }
            }
            """);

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
            test "should not run" {
                panic("should not panic")
            }

            fun main(System sys) {
                use sys.console
                Console.writeLine("before")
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
            File.WriteAllText(Path.Combine(tempDir, "math.tests.shard"), """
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

    [Fact]
    public void Semantics_Test_ImmutabilityBoundary_BlocksOuterMutationAndAllowsLocalMutation()
    {
        const string badSource = """
            data Box {
                var int value
            }

            interface Counter {
                fun read() -> int
                mut fun inc() -> void
            }

            ImplCounter:Counter {
                inner var int n = 0
                fun read() -> int = n
                mut fun inc() -> void {
                    test "inside impl mut fun" {
                        n = 10
                    }
                }
            }

            fun mutateList(mut List<int> list) -> void {
                list.add(1)
            }

            fun main() -> void {
                var int outerVar = 1
                mut val outerList = List::empty<int>()
                mut val outerBox = Box::{ value = 5 }
                use Counter {
                    var int c = 0
                    fun read() -> int = c
                    mut fun inc() -> void { c++ }
                }

                test "outer immutability" {
                    outerVar = 2
                    outerVar++
                    outerList.add(10)
                    outerList[0] = 20
                    outerBox.value = 9
                    Counter.inc()
                    mutateList(outerList)

                    fun innerHelper() -> void {
                        outerVar = 3
                    }
                    innerHelper()

                    mut val localList = List::empty<int>()
                    localList.add(1)
                    test "nested" {
                        localList.add(2)
                    }
                }
            }
            """;

        var result = ShardTestHarness.CompileSingle(badSource);
        var errors = result.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Message)
            .ToList();

        Assert.Contains(errors, m => m.Contains("Cannot modify outer variable 'n' inside 'test'"));
        Assert.Contains(errors, m => m.Contains("Cannot modify outer variable 'outerVar' inside 'test'"));
        Assert.Contains(errors, m => m.Contains("Cannot call 'mut fun add' on read-only 'List<int>'"));
        Assert.Contains(errors, m => m.Contains("Cannot modify element of read-only 'List<int>'"));
        Assert.Contains(errors, m => m.Contains("Cannot modify field 'value' on read-only 'Box'"));
        Assert.Contains(errors, m => m.Contains("Cannot call 'mut fun inc' on read-only 'Counter'"));
        Assert.Contains(errors, m => m.Contains("expects 'mut List<int>', got 'List<int>'"));
    }

    [Fact]
    public void EndToEnd_TestMode_LocalMutationInsideTest_StatementTests_And_ListOf()
    {
        var (exitCode, output) = ShardTestHarness.CompileAndRunTests("""
            test "outer group" {
                var int outerCount = 10
                mut val outerList = [1, 2, 3]

                test "can read outer and mutate local" {
                    var int acc = outerCount
                    acc += outerList.size()
                    mut val localList = [4, 5]
                    localList.add(acc)
                    if (localList.size() != 3 || localList[2] != 13) panic("unexpected")
                }

                test if (outerList.size() != 3) panic("bad size")
                test val snap = outerCount + 5
                test "nested group" {
                    test "deepest" {
                        mut List<int> empty = []
                        empty.add(42)
                        if (empty.get(0) != 42) panic("bad")
                    }
                }
            }
            """);

        Assert.Equal(0, exitCode);
        Assert.Contains("✓ outer group\n", output);
        Assert.Contains("  ✓ can read outer and mutate local\n", output);
        Assert.Contains("  ✓ if (outerList.size() != 3) panic(\"bad size\")\n", output);
        Assert.Contains("  ✓ val snap = outerCount + 5\n", output);
        Assert.Contains("  ✓ nested group\n", output);
        Assert.Contains("    ✓ deepest\n", output);
        Assert.Contains("4 passed, 0 failed\n", output);
    }

    [Fact]
    public void Semantics_TestRunner_ActiveInTests_NotActiveOutside_And_HonorsRevokeAndOuterImmutability()
    {
        var disallowedOutside = ShardTestHarness.CompileSingle("""
            use Expect

            fun badMain() -> void {
                expect(1).toBe(1)
            }

            fun badDirect() -> void {
                TestRunner.assert("s", "m", true)
            }
            """);
        var outsideErrors = disallowedOutside.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Message)
            .ToList();
        Assert.Contains(outsideErrors, m => m.Contains("TestRunner"));
        Assert.Contains(outsideErrors, m => m.Contains("TestRunner") && m.Contains("not available"));

        var testRules = ShardTestHarness.CompileSingle("""
            use Expect

            fun checkEqual(int a, int b) with mut TestRunner -> void {
                expect(a).toBe(b)
            }

            test "allowed and restricted" {
                checkEqual(2, 2)
                revoke TestRunner
                expect(1).toBe(1)
            }

            test "outer custom runner becomes read-only in nested test" {
                use TestRunner {
                    mut fun assert(string statement, string message, bool pass) {}
                    mut fun fail(string message) {}
                    mut fun runCatchingPanic(() -> void action) -> string? = null
                }
                test "nested" {
                    TestRunner.assert("x", "y", true)
                }
            }
            """);
        var ruleErrors = testRules.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Message)
            .ToList();
        Assert.Contains(ruleErrors, m => m.Contains("TestRunner") && m.Contains("revoked"));
        Assert.Contains(ruleErrors, m => m.Contains("mut fun assert") && m.Contains("read-only"));
    }

    [Fact]
    public void EndToEnd_TestMode_TestRunner_Expectations_TreeOutput_And_FailureIsolation()
    {
        var (exitCode, output) = ShardTestHarness.CompileAndRunTests("""
            use Expect

            fun verifyPositive(int n) with mut TestRunner -> void {
                TestRunner.assert("n > 0", "got {n}", n > 0)
            }

            test "math" {
                test "addition" {
                    val sum = 2 + 3
                    expect(sum).toBe(5)
                }

                test "failing expect" {
                    val actual = 10
                    expect(actual).toBe(42)
                }

                test "failing direct assert" {
                    verifyPositive(0)
                }

                test "local custom runner override" {
                    mut val log = List::empty<string>()
                    use TestRunner {
                        mut fun assert(string statement, string message, bool pass) {
                            val passStr = if (pass) "true" else "false"
                            log.add("{statement}|{passStr}")
                        }
                        mut fun fail(string message) {
                            log.add("fail|{message}")
                        }
                        mut fun runCatchingPanic(() -> void action) -> string? = null
                    }
                    expect(1 + 1).toBe(99)
                    if (log.size() != 1 || log.get(0) != "1 + 1 should be 99|false") {
                        panic("unexpected log")
                    }
                }
            }

            test expect("ok").toBe("ok")
            """);

        Assert.Equal(1, exitCode);
        Assert.Contains("✗ math\n", output);
        Assert.Contains("  ✓ addition\n", output);
        Assert.True(
            output.Contains("  ✗ failing expect   assertion failed:")
            && output.Contains("actual")
            && output.Contains("42")
            && output.Contains("10"),
            output);
        Assert.Contains("  ✗ failing direct assert   assertion failed: n > 0 (got 0)", output);
        Assert.Contains("  ✓ local custom runner override\n", output);
        Assert.Contains("✓ expect(\"ok\").toBe(\"ok\")\n", output);
        Assert.Contains("3 passed, 2 failed\n", output);
    }

    [Fact]
    public void Cli_TestMode_RunsStdListTests_WithExpectationsAndTestRunner()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exitCode = ShardCliRunner.Run(["--test", "std/collections/list.tests.shard"], stdout, stderr);

        Assert.Equal("", stderr.ToString());
        string outText = stdout.ToString().Replace("\r\n", "\n");
        Assert.Contains("✓ List::empty", outText);
        Assert.Contains("  ✓ returns empty list with size 0", outText);
        Assert.Contains("List::add", outText);
        Assert.Contains("  ✓ adds element to the end", outText);
        Assert.Contains("    ✓ on([])", outText);
        Assert.Equal(0, exitCode);
        Assert.Contains("0 failed", outText);
    }
}
