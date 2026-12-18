using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Tests.Unit.Semantics;

public sealed class NullSafetyAndSmartCastTests
{
    private static IReadOnlyList<Diagnostic> Analyze(string source)
    {
        var tokens = new ShardLexer(source, "null.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("null.shard");
        var symbols = new SymbolTable();
        symbols.Register(unit);
        ISemanticAnalyzer analyzer = new ShardSemanticAnalyzer(symbols);
        return analyzer.Analyze([unit]);
    }

    [Fact]
    public void NullAssignedOrPassedOrReturnedToNonNullable_ReportsErrors()
    {
        var diags = Analyze("""
            fun takeInt(int x) -> void { }

            fun badInit() -> void {
                int x = null
            }

            fun badAssign() -> void {
                var int x = 1
                x = null
            }

            fun badReturn() -> string {
                return null
            }

            fun badArg() -> void {
                takeInt(null)
            }
            """);

        Assert.Contains(diags, d => d.Message.Contains("badInit") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("badAssign") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("badReturn") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("badArg") && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ImplicitWidening_ToNullable_IsAllowed()
    {
        var diags = Analyze("""
            fun takeNullable(string? s) -> string? {
                val string? local = "hello"
                return local
            }

            fun run() -> string? {
                val x = takeNullable("ok")
                return "non-null"
            }
            """);

        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void DirectMemberOrMethodOrParamUseOfNullable_ReportsErrors()
    {
        var diags = Analyze("""
            data Box { int value }
            interface Greeter { fun greet() -> string }

            fun needBox(Box b) -> void { }

            fun badMember(Box? b) -> int {
                return b.value
            }

            fun badCall(Greeter? g) -> string {
                return g.greet()
            }

            fun badPass(Box? b) -> void {
                needBox(b)
            }

            fun badArith(int? n) -> int {
                return n + 1
            }
            """);

        Assert.Contains(diags, d => d.Message.Contains("badMember") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("badCall") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("badPass") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("badArith") && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void SmartCast_IsNotNull_And_EarlyExitIsNull_NarrowVariables()
    {
        var diags = Analyze("""
            data Box { int value }

            fun needInt(int x) -> int = x + 1

            fun testIfNotNull(Box? b) -> int {
                if (b is not null) {
                    return b.value
                } else {
                    return 0
                }
            }

            fun testEarlyReturn(Box? b) -> int {
                if (b is null) {
                    return 0
                }
                return b.value
            }

            fun testElseAfterIsNull(int? n) -> int {
                if (n is null) {
                    return 0
                } else {
                    return needInt(n)
                }
            }

            fun testEarlyPanic(Box? b) -> int {
                if (b is null) panic("missing box")
                return b.value
            }
            """);

        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void SmartCast_ErrorVariant_And_NegatedEarlyExit_ResolveVariantFields()
    {
        var diags = Analyze("""
            error IoError {
                NotFound(string path)
                UnexpectedEnd
            }

            fun describeOk(IoError err) -> string {
                if (err is IoError.NotFound) {
                    return err.path
                }
                return "other"
            }

            fun describeEarlyExit(IoError err) -> string {
                if (err is not IoError.NotFound) {
                    return "other"
                }
                return err.path
            }

            fun badFieldOutsideSmartCast(IoError err) -> string {
                return err.path
            }
            """);

        Assert.DoesNotContain(diags, d => d.Message.Contains("describeOk"));
        Assert.DoesNotContain(diags, d => d.Message.Contains("describeEarlyExit"));
        Assert.Contains(diags, d => d.Message.Contains("badFieldOutsideSmartCast") && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ElvisOperator_TypesNullableAndReturnAndPanicCorrectly()
    {
        var diags = Analyze("""
            fun takeNonNull(int x) -> int = x
            fun takeNullable(int? x) -> int? = x

            fun okElvis(int? a, int? b) -> int {
                val x = a ?: 10
                val int? y = a ?: b
                val z = a ?: return 0
                val w = a ?: panic("missing")
                val int? keep = takeNullable(y)
                return takeNonNull(x) + z + w
            }

            fun badElvisReturnToNonNull(int? a, int? b) -> int {
                val x = a ?: b
                return x
            }
            """);

        Assert.DoesNotContain(diags, d => d.Message.Contains("okElvis"));
        Assert.Contains(diags, d => d.Message.Contains("badElvisReturnToNonNull") && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void SymbolTable_RecordsNarrowedIdentifiers_ForSmartCasts()
    {
        var tokens = new ShardLexer("""
            data Box { int value }
            fun inspect(Box? b) -> int {
                if (b is null) return 0
                return b.value
            }
            """, "narrow.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("narrow.shard");
        var symbols = new SymbolTable();
        symbols.Register(unit);
        var diags = new ShardSemanticAnalyzer(symbols).Analyze([unit]);

        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        ISymbolTable sym = symbols;
        Assert.Contains(sym.NarrowedIdentifiers, kv =>
            kv.Key.Name == "b" && kv.Value == ShardType.Named("Box", isNullable: false));
    }

    [Fact]
    public void CompoundAndCondition_NarrowsRightSide_AndReassignToNull_ClearsNarrowing()
    {
        var diags = Analyze("""
            data Box { int value }
            fun needInt(int x) -> int = x

            fun okCompound(Box? b) -> int {
                if (b is not null && b.value > 0) {
                    return b.value
                }
                return 0
            }

            fun badAfterReset() -> int {
                var Box? b = null
                if (b is null) return 0
                b = null
                return b.value
            }
            """);

        Assert.DoesNotContain(diags, d => d.Message.Contains("okCompound"));
        Assert.Contains(diags, d => d.Message.Contains("badAfterReset") && d.Severity == DiagnosticSeverity.Error);
    }
}
