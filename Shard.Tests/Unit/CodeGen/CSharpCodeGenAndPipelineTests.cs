using Shard.Backend.C;
using Shard.Backend.CSharp;
using Shard.Backend.CSharp.Expressions;
using Shard.Backend.CSharp.Types;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Tests.Unit.CodeGen;

[Collection("ConsoleCapture")]
public sealed class CSharpCodeGenAndPipelineTests
{
    [Fact]
    public void CodeEmitter_IsIdempotentAcrossRepeatedCalls_IncludingAnonymousImplsAndCapabilities()
    {
        const string source = """
            interface Tag { fun value() -> int }
            fun run(int seed) -> int {
                use Tag { fun value() -> int = seed }
                return Tag.value()
            }
            fun main() -> void { val x = run(7) }
            """;

        var tokens = new ShardLexer(source, "a.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("a.shard");
        var symbols = new SymbolTable();
        symbols.Register(unit);

#pragma warning disable CS0618
        ICodeEmitter emitter = new ShardCSharpEmitter();
#pragma warning restore CS0618
        string first = emitter.Emit(symbols);
        string second = emitter.Emit(symbols);

        Assert.Equal(first, second);
        Assert.Contains("__AnonImpl_0", first);
        Assert.Contains("__cap_0", first);
    }

    [Fact]
    public void ShardCompiler_HandlesParseCompileAndSkipCodeGen()
    {
#pragma warning disable CS0618
        IShardCompiler compiler = new ShardCompiler(new ShardCEmitter(), new ShardCSharpEmitter());
#pragma warning restore CS0618

        var parsed = compiler.Parse([new SourceFile("ok.shard", "fun id(int x) -> int = x")]);
        Assert.Single(parsed);

        var skipped = compiler.Compile([new SourceFile("ok.shard", "fun id(int x) -> int = x")], skipCodeGen: true);
        Assert.False(skipped.HasErrors);
        Assert.Null(skipped.EmittedCode);

        var bad = compiler.Compile([new SourceFile("bad.shard", "fun f() -> void { missing() }")]);
        Assert.True(bad.HasErrors);
        Assert.Null(bad.EmittedCode);

        var goodC = compiler.Compile([new SourceFile("ok.shard", "fun id(int x) -> int = x")]);
        Assert.False(goodC.HasErrors);
        Assert.NotNull(goodC.EmittedCode);
        Assert.Contains("#include", goodC.EmittedCode);
        Assert.DoesNotContain("public static int id(int x)", goodC.EmittedCode);

        var goodCs = compiler.Compile(
            [new SourceFile("ok.shard", "fun id(int x) -> int = x")],
            options: new CompileOptions(CompileMode.Run, CompileBackend.CSharp));
        Assert.False(goodCs.HasErrors);
        Assert.NotNull(goodCs.EmittedCode);
        Assert.Contains("public static int id(int x)", goodCs.EmittedCode);
    }

    [Fact]
    public void ExpressionEmitter_InfersNullElvisPostfixIsAndMemberCallTypesConsistently()
    {
        var tokens = new ShardLexer("""
            interface Clock { fun now() -> int }
            fun probe(string? maybe, int count, Clock clk) -> void { }
            """, "types.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("types.shard");
        var symbols = new SymbolTable();
        symbols.Register(unit);

        IExpressionEmitter exprEmitter = new CSharpExpressionEmitter(new CSharpTypeMapper());
        var scope = new EmitterScope();
        scope.Locals["maybe"] = new LocalBinding("string", "maybe");
        scope.Locals["count"] = new LocalBinding("int", "count");
        scope.Locals["clk"] = new LocalBinding("Clock", "clk");

        var nullLit = new Shard.Compiler.Ast.NullLiteralExpr();
        var elvisNullLeft = new Shard.Compiler.Ast.BinaryExpr(nullLit, "?:", new Shard.Compiler.Ast.StringLiteralExpr("fallback"));
        var elvisTypedLeft = new Shard.Compiler.Ast.BinaryExpr(new Shard.Compiler.Ast.IdentifierExpr("maybe"), "?:", nullLit);
        var postfix = new Shard.Compiler.Ast.PostfixUnaryExpr(new Shard.Compiler.Ast.IdentifierExpr("count"), "++");
        var isNull = new Shard.Compiler.Ast.IsExpr(new Shard.Compiler.Ast.IdentifierExpr("maybe"), false, nullLit);
        var memberCall = new Shard.Compiler.Ast.CallExpr(
            new Shard.Compiler.Ast.MemberAccessExpr(new Shard.Compiler.Ast.IdentifierExpr("clk"), "now"),
            []);

        Assert.Equal("null", exprEmitter.InferType(nullLit, scope, symbols));
        Assert.Equal("string", exprEmitter.InferType(elvisNullLeft, scope, symbols));
        Assert.Equal("string", exprEmitter.InferType(elvisTypedLeft, scope, symbols));
        Assert.Equal("int", exprEmitter.InferType(postfix, scope, symbols));
        Assert.Equal("bool", exprEmitter.InferType(isNull, scope, symbols));
        Assert.Equal("int", exprEmitter.InferType(memberCall, scope, symbols));
    }

    [Fact]
    public void CodeEmitter_EmitsParameterlessMain_WithoutSystemCapability()
    {
        var tokens = new ShardLexer("fun main() -> void { val x = 1 }", "nomainparam.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("nomainparam.shard");
        var symbols = new SymbolTable();
        symbols.Register(unit);

#pragma warning disable CS0618
        string emitted = new ShardCSharpEmitter().Emit(symbols);
#pragma warning restore CS0618
        Assert.Contains("main();", emitted);
        Assert.DoesNotContain("__RuntimeSystem", emitted);
    }

    [Fact]
    public void EndToEnd_SystemAndUtilStd_RuntimeShims_And_MemberWithCapabilities_ExecuteCorrectly()
    {
        string stdRoot = Directory.GetParent(Shard.Tests.Integration.ShardTestHarness.StlDirectory)!.FullName;
        var stdFiles = Directory.GetFiles(Shard.Tests.Integration.ShardTestHarness.StlDirectory, "*.shard", SearchOption.AllDirectories)
            .Where(p => !p.EndsWith(".tests.shard", StringComparison.OrdinalIgnoreCase)
                && !p.EndsWith(Path.Combine("string", "string.shard"), StringComparison.OrdinalIgnoreCase)
                && !p.EndsWith(Path.Combine("string", "string_cursor.shard"), StringComparison.OrdinalIgnoreCase)
                && !p.Contains($"{Path.DirectorySeparatorChar}json{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SourceFile(Path.GetRelativePath(stdRoot, p), File.ReadAllText(p)))
            .ToList();

        const string program = """
            import std/*

            interface Logger {
                fun log(string msg) with ConsoleOutput -> void
            }

            Simple:Logger {
                fun log(string msg) with ConsoleOutput out -> void {
                    out.writeLine("log:{msg}")
                }
            }

            interface Accum {
                fun total(bool flag) -> int
            }

            fun runAccum() with Accum a -> int = a.total(true)

            fun main(System sys) -> void {
                use sys.console
                use sys.clock
                val line = ConsoleInput.readLine()
                val now = Clock.now()
                val bonus = 10
                use Accum {
                    fun total(bool flag) -> int {
                        var sum = 0
                        if (flag) sum += bonus
                        else sum += 0
                        for (i = 1..3) sum += i
                        return sum
                    }
                }
                val logger = Simple:Logger()
                logger.log("{line}:{now > 0}:{runAccum()}")
            }
            """;

        var sources = stdFiles
            .Append(new SourceFile("std/string/string_stub.shard", """
                library String {
                    fun parseInt(string s) -> int? = null
                    fun parseBool(string s) -> bool? = null
                }
                """))
            .Append(new SourceFile("program.shard", program))
            .ToList();
#pragma warning disable CS0618
        var output = new ShardCompiler(new ShardCSharpEmitter()).Compile(sources, options: new CompileOptions(CompileMode.Run, CompileBackend.CSharp));
#pragma warning restore CS0618
        Assert.False(output.HasErrors, string.Join("; ", output.Diagnostics.Select(d => d.Message)));
        Assert.NotNull(output.EmittedCode);

        var asmBytes = Shard.Tests.Integration.ShardTestHarness.CompileCSharpToAssembly(output.EmittedCode!);
        string actual = Shard.Tests.Integration.ShardTestHarness.ExecuteAssemblyMain(asmBytes, "hello\n");
        Assert.Equal("log:hello:true:16\n", actual);
    }
}
