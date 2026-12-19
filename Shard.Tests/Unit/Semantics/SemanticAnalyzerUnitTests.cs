using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Tests.Unit.Semantics;

public sealed class SemanticAnalyzerUnitTests
{
    private static IReadOnlyList<Diagnostic> Analyze(string source)
    {
        var tokens = new ShardLexer(source, "sem.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("sem.shard");
        var symbols = new SymbolTable();
        symbols.Register(unit);
        ISemanticAnalyzer analyzer = new ShardSemanticAnalyzer(symbols);
        return analyzer.Analyze([unit]);
    }

    [Fact]
    public void RepeatedAnalyzeCalls_DoNotLeakPreviousDiagnostics()
    {
        var badTokens = new ShardLexer("fun bad() -> void { unknownVar }", "bad.shard").Tokenize();
        var badUnit = new ShardParserFactory().Create(badTokens).ParseCompilationUnit("bad.shard");

        var goodTokens = new ShardLexer("fun good() -> int = 1", "good.shard").Tokenize();
        var goodUnit = new ShardParserFactory().Create(goodTokens).ParseCompilationUnit("good.shard");

        var symbols = new SymbolTable();
        symbols.Register(badUnit);
        symbols.Register(goodUnit);
        ISemanticAnalyzer analyzer = new ShardSemanticAnalyzer(symbols);

        Assert.NotEmpty(analyzer.Analyze([badUnit]));
        Assert.Empty(analyzer.Analyze([goodUnit]));
    }

    [Fact]
    public void Validates_AnonymousUseCompleteness_And_UsesRequirements()
    {
        var diags = Analyze("""
            interface Clock { fun now() -> int }
            interface Greeter {
                fun hello() -> string
                fun bye() -> string
            }
            Clocked:Greeter uses Clock {
                fun hello() -> string = "hi"
                fun bye() -> string = "bye"
            }
            fun run() -> void {
                val g = Clocked:Greeter()
                use Greeter {
                    fun hello() -> string = "only one"
                }
            }
            """);

        Assert.Contains(diags, d => d.Message.Contains("requires capability 'Clock'"));
        Assert.Contains(diags, d => d.Message.Contains("does not implement method 'bye'"));
    }

    [Fact]
    public void Validates_MemberAssignDecl_AgainstInterfaceFields()
    {
        var diags = Analyze("""
            interface Config { int limit }
            Bad:Config {
                nonExistent = 10
            }
            """);

        Assert.Contains(diags, d => d.Message.Contains("does not have field 'nonExistent'"));
    }

    [Fact]
    public void CallingNonCallableVariable_ReportsError()
    {
        var diags = Analyze("""
            fun bad() -> void {
                int x = 1
                x()
            }
            """);

        Assert.Contains(diags, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("not callable"));
    }

    [Fact]
    public void DelegateMember_WithUnknownOrUnrelatedInterface_ReportsError()
    {
        var diags = Analyze("""
            interface Input { fun read() -> string }
            interface Clock { fun now() -> int }
            Impl:Input(Clock c) {
                Missing by c
                Clock by c
                fun read() -> string = ""
            }
            """);

        Assert.Contains(diags, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Unknown interface 'Missing'"));
        Assert.Contains(diags, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("not part of 'Input'"));
    }

    [Fact]
    public void ForStmt_WithoutRangeOperator_ReportsError()
    {
        var diags = Analyze("""
            fun badLoop() -> void {
                for (i = 1) {
                }
            }
            """);

        Assert.Contains(diags, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("'..'"));
    }

    [Fact]
    public void PlaceholderStmt_RemainsAllowedInSemantics()
    {
        var diags = Analyze("""
            fun stub(int x) -> int { ... }
            """);

        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ExpressionAndMemberErrors_AreReportedAccurately()
    {
        var diags = Analyze("""
            data Box { int value }
            interface Reader { fun read() -> string }
            fun run(Reader r, Box b) -> void {
                val n = null
                val x = n.missing
                val y = r.missing
                r.missingCall()
                n.missingCall()
                (1 + 2)()
                Box()
                val badCast = 1 as MissingType
                val badIntCast = 1 as string
                val badCheck = b is Reader
                val badIfaceCheck = r is Box
                val okNullCheck = r is null
                val okElvis = null ?: "fallback"
                val num = 1 + 2.5
                val neg = !false
                var int c = 0
                c++
                val s = "val={c}"
            }
            """);

        Assert.Contains(diags, d => d.Message.Contains("does not contain member 'missing'") && d.Message.Contains("'null'"));
        Assert.Contains(diags, d => d.Message.Contains("Type 'Reader' does not contain member 'missing'"));
        Assert.Contains(diags, d => d.Message.Contains("Type 'Reader' does not have method 'missingCall'"));
        Assert.Contains(diags, d => d.Message.Contains("Type 'null' does not have method 'missingCall'"));
        Assert.Contains(diags, d => d.Message.Contains("Expression of type 'int' is not callable"));
        Assert.Contains(diags, d => d.Message.Contains("Expression 'Box' of type 'Box' is not callable"));
        Assert.Contains(diags, d => d.Message.Contains("Unknown target type 'MissingType'"));
        Assert.Contains(diags, d => d.Message.Contains("Cannot cast 'int' to 'string'"));
        Assert.Contains(diags, d => d.Message.Contains("Operator 'is' is forbidden for interfaces ('Reader')"));
        Assert.Contains(diags, d => d.Message.Contains("Operator 'is' cannot be used on interface type 'Reader'"));
        Assert.DoesNotContain(diags, d => d.Message.Contains("okNullCheck"));
        Assert.DoesNotContain(diags, d => d.Message.Contains("okElvis"));
    }

    [Fact]
    public void InvalidImplementationAndUseDirectives_ReportDiagnostics()
    {
        var diags = Analyze("""
            library interface Math { fun abs(int x) -> int }
            Bad:MissingIface {
                fun noop() -> void { }
            }
            fun run(Math m) -> void {
                use Math {
                    fun abs(int x) -> int = x
                }
                use 42 {
                    fun x() -> void { }
                }
                use m
            }
            """);

        Assert.Contains(diags, d => d.Message.Contains("Unknown interface 'MissingIface'"));
        Assert.Contains(diags, d => d.Message.Contains("Cannot 'use' library interface 'Math'"));
        Assert.Contains(diags, d => d.Message.Contains("requires a valid interface name"));
        Assert.Contains(diags, d => d.Message.Contains("Cannot 'use' library 'Math'"));
    }

    [Fact]
    public void DelegatedImpl_And_ScopedLoops_PassWithoutErrors()
    {
        var diags = Analyze("""
            interface Greeter {
                fun hello() -> string
                fun bye() -> string
            }
            Base:Greeter {
                fun hello() -> string = "hi"
                fun bye() -> string = "bye"
            }
            Proxy:Greeter(Greeter inner) {
                by inner
            }
            fun demo(Greeter g, RawArray<int> items) -> void {
                if (true) g.hello()
                else g.bye()
                var i = 0
                while (i < 1) i++
                for (k = 1..3) {
                    if (k == 2) continue
                    break
                }
                for (var j = 0; j < 2; j++) { }
                for (item in items) { }
            }
            """);

        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Analyze_AssignsDistinctContextPrefixPerDeclaration()
    {
        var diags = Analyze("""
            fun first() -> void { missing1 }
            Bad:Missing { }
            fun second() -> void { missing3 }
            """);

        Assert.Contains(diags, d => d.Message.StartsWith("[sem.shard:1 -> first]"));
        Assert.Contains(diags, d => d.Message.StartsWith("[sem.shard:2 -> Bad:Missing]"));
        Assert.Contains(diags, d => d.Message.StartsWith("[sem.shard:3 -> second]"));
    }

    [Fact]
    public void Analyze_ReportsExactLineNumbersInsideMultiLineImplCalls()
    {
        var diags = Analyze("""
            interface Checker {
                fun check(string? msg) -> bool
            }
            Default:Checker {
                fun check(string? msg) -> bool {
                    return checkHelper(
                        msg,
                        msg.contains("x"))
                }
            }
            fun checkHelper(string? a, bool b) -> bool = b
            """);

        Assert.Contains(
            diags,
            d => d.Severity == DiagnosticSeverity.Error
                && d.Message == "[sem.shard:8 -> Default:Checker] Cannot have method 'contains' on nullable type 'string?'.");
    }
}
