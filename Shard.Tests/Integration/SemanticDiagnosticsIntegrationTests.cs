using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

public sealed class SemanticDiagnosticsIntegrationTests
{
    [Fact]
    public void MissingCapability_ReportsError()
    {
        const string source = """
            fun log() with ConsoleOutput {
                ConsoleOutput.writeLine("hi")
            }

            fun main(System sys) -> void {
                log()
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("ConsoleOutput"));
    }

    [Fact]
    public void RevokedCapability_ReportsRevokedError()
    {
        const string source = """
            fun log() with ConsoleOutput {
                ConsoleOutput.writeLine("hi")
            }

            fun main(System sys) -> void {
                use sys.console
                revoke Console
                log()
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("was revoked"));
    }

    [Fact]
    public void RedundantUseInSameBlock_WithoutRead_ReportsWarning()
    {
        const string source = """
            A:Clock { fun now() -> int = 1 }
            B:Clock { fun now() -> int = 2 }

            fun main(System sys) -> void {
                use A:Clock()
                use B:Clock()
                val t = Clock.now()
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Warning && d.Message.Contains("Redundant 'use Clock'"));
    }

    [Fact]
    public void UsingSubPart_WhenCompositeIsActive_ReportsError()
    {
        const string source = """
            Silent:ConsoleOutput { fun writeLine(string s) -> void { } }

            fun main(System sys) -> void {
                use sys.console
                use Silent:ConsoleOutput()
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("already provided by composite 'Console'"));
    }

    [Fact]
    public void UsingComposite_WhenPartIsActive_ReportsError()
    {
        const string source = """
            Silent:ConsoleOutput { fun writeLine(string s) -> void { } }

            fun main(System sys) -> void {
                use Silent:ConsoleOutput()
                use sys.console
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("part 'ConsoleOutput' is already active"));
    }

    [Fact]
    public void RevokingSubPartOfComposite_ReportsError()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console
                revoke ConsoleOutput
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Cannot revoke 'ConsoleOutput'"));
    }

    [Fact]
    public void ImplicitCompositeAssembly_FromAtomicParts_ReportsError()
    {
        const string source = """
            StubIn:ConsoleInput { fun readLine() -> string = "" }
            StubOut:ConsoleOutput { fun writeLine(string s) -> void { } }

            fun needsConsole() with Console {
                Console.writeLine("hi")
            }

            fun main(System sys) -> void {
                use StubIn:ConsoleInput()
                use StubOut:ConsoleOutput()
                needsConsole()
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("cannot be implicitly assembled"));
    }

    [Fact]
    public void InterfaceDowncast_WithAs_ReportsError()
    {
        const string source = """
            fun testCast(ConsoleOutput out) -> Console {
                return out as Console
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Interface downcast"));
    }

    [Fact]
    public void IsOperator_OnInterface_ReportsError()
    {
        const string source = """
            fun check(ConsoleOutput out) -> bool {
                return out is Console
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("forbidden for interfaces"));
    }

    [Fact]
    public void IsOperator_OnDataType_IsAllowed()
    {
        const string source = """
            data Person {
                string name
            }

            fun check(Person p) -> bool {
                return p is Person
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void IncompleteImplementation_ReportsMissingMethodError()
    {
        const string source = """
            interface Greeter {
                fun hello() -> string
                fun bye() -> string
            }

            Half:Greeter {
                fun hello() -> string = "hi"
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("does not implement method 'bye'"));
    }

    [Fact]
    public void LibraryInWithOrUse_ReportsError()
    {
        const string source = """
            library Math {
                fun add(int a, int b) -> int = a + b
            }

            fun bad() with Math {
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("library 'Math'"));
    }

    [Fact]
    public void RevokeUnknownOrLibrary_AndUseNonInterface_ReportErrors()
    {
        const string source = """
            library Math { fun one() -> int = 1 }

            fun bad() -> void {
                revoke Math
                revoke MissingCap
                use 42
                use Missing:Iface()
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot revoke library 'Math'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot revoke unknown capability 'MissingCap'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("'use' expects an interface implementation"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Unknown implementation 'Missing:Iface'"));
    }

    [Fact]
    public void CallingNonCallableLocal_AndInvalidDelegateOrForRange_ReportErrors()
    {
        const string source = """
            interface Greeter { fun greet() -> string }
            Fake:Greeter(int x) {
                Missing by x
                fun greet() -> string = "hi"
            }

            fun bad() -> void {
                int x = 1
                x()
                for (i = 1) {
                }
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("not callable"));
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Unknown interface 'Missing'"));
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("'..'"));
    }

    [Fact]
    public void ErrorHandling_And_SmartCast_EndToEndSemantics()
    {
        const string validSource = """
            error IoError {
                NotFound(string path)
                UnexpectedEnd
            }
            error ReadError {
                IoError(IoError inner)
            }

            fun readRaw(string path) -> string or IoError {
                if (path == "") return IoError.NotFound(path)
                return "42"
            }

            fun readWrapped(string path) -> string or ReadError {
                val raw = readRaw(path) or IoError(error)
                return raw
            }

            fun readOrNull(string path) -> string? {
                val maybe = readRaw(path) or null
                if (maybe is null) return null
                return maybe
            }
            """;

        var compiler = new Shard.Compiler.Pipeline.ShardCompiler();
        var validResult = compiler.Compile(
            [new Shard.Compiler.Pipeline.SourceFile("err_ok.shard", validSource)],
            skipCodeGen: true);
        Assert.DoesNotContain(validResult.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        const string invalidSource = """
            error IoError {
                NotFound(string path)
            }

            fun produce() -> int or IoError = 1

            fun bad() -> int {
                val raw = produce()
                return raw + 1
            }
            """;

        var invalidResult = ShardTestHarness.CompileSingle(invalidSource, includeStl: false);
        Assert.Contains(invalidResult.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void StandaloneRange_MissingDataField_BadDataInitializer_And_GenericImplArity_ReportErrors()
    {
        const string source = """
            interface Box<T> {
                fun get() -> T
            }

            BadImpl:Box {
                fun get() -> int = 1
            }

            data Item {
                string name
                int count = "bad"
            }

            library interface MathLib {
                fun abs(int x) -> int
            }

            fun run() -> void {
                val r = 1..5
                val item = Item::{ count = 1 }
                val m = MathLib::abs(1)
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("expects 1 type argument(s), got 0"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot initialize field 'count' of data type 'Item'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Range operator '..' can only be used inside 'for"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Required field 'name' of data type 'Item' must be initialized"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot call method 'abs' directly on library interface 'MathLib'"));
    }

    [Fact]
    public void Lambdas_And_FunctionTypes_ReportTypeAndNullabilityErrors()
    {
        const string source = """
            fun needFn((int) -> int fn) -> int = fn(1)

            fun bad() -> void {
                val untyped = { x -> x + 1 }
                val (int) -> int badArity = { a, b -> a + b }
                val (int) -> int badRet = { x -> "nope" }
                val ((int) -> int)? maybeFn = null
                val r = maybeFn(1)
                val r2 = needFn(maybeFn)
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot infer type for lambda parameter 'x'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Lambda expects 1 parameter(s), got 2"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot return value of type 'string' from lambda returning 'int'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot call nullable function 'maybeFn'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Argument 1 of function 'needFn' expects '(int) -> int', got '((int) -> int)?'"));
    }
}
