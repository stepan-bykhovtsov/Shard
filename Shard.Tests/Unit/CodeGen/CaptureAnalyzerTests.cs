using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen;
using Shard.Compiler.CodeGen.Statements;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Tests.Unit.CodeGen;

public sealed class CaptureAnalyzerTests
{
    [Fact]
    public void CollectsOuterLocalsAndCapabilities_ExcludingOwnMembersAndParams()
    {
        var unit = ParseUnit("""
            interface ConsoleOutput { fun writeLine(string s) -> void }
            interface Flag { fun ok(int paramVal) -> bool }
            fun runTest() -> void {
                use Flag {
                    var own = 1
                    fun ok(int paramVal) -> bool {
                        val local = own + paramVal
                        ConsoleOutput.writeLine("{outerVal}")
                        return outerFlag
                    }
                }
            }
            """);

        var symbols = new SymbolTable();
        symbols.Register(unit);
        var useStmt = ExtractFirstUseStmt(unit, 2);

        var scope = new EmitterScope();
        scope.Locals["outerVal"] = new LocalBinding("int", "outerVal");
        scope.Locals["outerFlag"] = new LocalBinding("bool", "outerFlag");
        scope.Locals["unused"] = new LocalBinding("int", "unused");
        scope.Locals["paramVal"] = new LocalBinding("int", "outerParamVal");
        scope.SetCapability(symbols, "ConsoleOutput", "__cap_0");

        ICaptureAnalyzer analyzer = new CaptureAnalyzer();
        var captured = analyzer.CollectCapturedVars(useStmt.AnonymousImplMembers!, scope, symbols);
        var names = captured.Select(c => c.ShardName).ToHashSet();

        Assert.Equal(["ConsoleOutput", "outerFlag", "outerVal"], names.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain("unused", names);
        Assert.DoesNotContain("own", names);
        Assert.DoesNotContain("paramVal", names);
    }

    [Fact]
    public void CollectsOuterLocals_AcrossLoopsAndSingleStatementBranches()
    {
        var unit = ParseUnit("""
            interface Runner { fun run() -> void }
            fun host(
                bool condFlag,
                int thenVar,
                int elseVar,
                bool whileCond,
                int whileBodyVar,
                int rangeBound,
                int rangeBodyVar,
                int colVar,
                int forInBodyVar,
                int forInitVar,
                int forCondVar,
                int forStepVar,
                int forBodyVar) -> void {
                use Runner {
                    fun run() -> void {
                        if (condFlag) thenVar = thenVar + 1
                        else elseVar = elseVar + 1
                        while (whileCond) whileBodyVar = whileBodyVar + 1
                        for (i = 1..rangeBound) rangeBodyVar = rangeBodyVar + i
                        for (item in colVar) forInBodyVar = forInBodyVar + item
                        for (var k = forInitVar; k < forCondVar; k += forStepVar) forBodyVar = forBodyVar + k
                    }
                }
            }
            """);

        var captured = AnalyzeFirstAnonymousImpl(
            unit,
            "condFlag", "thenVar", "elseVar", "whileCond", "whileBodyVar",
            "rangeBound", "rangeBodyVar", "colVar", "forInBodyVar",
            "forInitVar", "forCondVar", "forStepVar", "forBodyVar",
            "i", "item", "k");
        var names = captured.Select(c => c.ShardName).ToHashSet();

        Assert.Contains("condFlag", names);
        Assert.Contains("thenVar", names);
        Assert.Contains("elseVar", names);
        Assert.Contains("whileCond", names);
        Assert.Contains("whileBodyVar", names);
        Assert.Contains("rangeBound", names);
        Assert.Contains("rangeBodyVar", names);
        Assert.Contains("colVar", names);
        Assert.Contains("forInBodyVar", names);
        Assert.Contains("forInitVar", names);
        Assert.Contains("forCondVar", names);
        Assert.Contains("forStepVar", names);
        Assert.Contains("forBodyVar", names);
        Assert.DoesNotContain("i", names);
        Assert.DoesNotContain("item", names);
        Assert.DoesNotContain("k", names);
    }

    [Fact]
    public void CollectsOuterLocals_InsideArrayTypedObjectAndLambdaWithShadowing()
    {
        var unit = ParseUnit("""
            interface Box { fun eval() -> void }
            fun host(int x, int y, int shadowed) -> void {
                use Box {
                    fun eval() -> void {
                        val arr = [x]
                        val obj = Item::{ value = y }
                        val fn = arr.map { shadowed -> shadowed + x }
                    }
                }
            }
            """);

        var captured = AnalyzeFirstAnonymousImpl(unit, "x", "y", "shadowed");
        var names = captured.Select(c => c.ShardName).ToHashSet();

        Assert.Contains("x", names);
        Assert.Contains("y", names);
        Assert.DoesNotContain("shadowed", names);
    }

    private static CompilationUnit ParseUnit(string source)
    {
        var tokens = new ShardLexer(source, "cap.shard").Tokenize();
        return new ShardParserFactory().Create(tokens).ParseCompilationUnit("cap.shard");
    }

    private static UseStmt ExtractFirstUseStmt(CompilationUnit unit, int declIndex)
    {
        var fn = Assert.IsType<FunctionDecl>(unit.Declarations[declIndex]);
        return Assert.IsType<UseStmt>(Assert.IsType<BlockBody>(fn.Body).Block.Statements[0]);
    }

    private static IReadOnlyList<CapturedVar> AnalyzeFirstAnonymousImpl(CompilationUnit unit, params string[] outerLocalNames)
    {
        var symbols = new SymbolTable();
        symbols.Register(unit);
        var useStmt = ExtractFirstUseStmt(unit, 1);

        var scope = new EmitterScope();
        foreach (var name in outerLocalNames)
            scope.Locals[name] = new LocalBinding("int", name);

        return new CaptureAnalyzer().CollectCapturedVars(useStmt.AnonymousImplMembers!, scope, symbols);
    }
}
