using Shard.Backend.CSharp;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Unit.CodeGen;

public sealed class ErrorHandlingAndNullSafetyCodeGenTests
{
    private static string CompileToCSharp(string source)
    {
#pragma warning disable CS0618
        var output = new ShardCompiler(new ShardCSharpEmitter()).Compile(
            [new SourceFile("test.shard", source)],
            options: new CompileOptions(CompileMode.Run, CompileBackend.CSharp));
#pragma warning restore CS0618
        Assert.False(output.HasErrors, string.Join(Environment.NewLine, output.Diagnostics.Select(d => d.Message)));
        Assert.NotNull(output.EmittedCode);
        return output.EmittedCode!;
    }

    [Fact]
    public void EmitsRuntimeSupport_And_ErrorRecords_IncludingSameNameWrappedVariant()
    {
        const string source = """
            error NotFound
            error IoError {
                Missing(string path)
                UnexpectedEnd
            }
            error ReadPortError {
                IoError(IoError inner)
            }
            fun main() -> void { }
            """;

        string cs = CompileToCSharp(source);

        Assert.Contains("public readonly struct ShardUnit", cs);
        Assert.Contains("public readonly struct ShardResult<T, E>", cs);
        Assert.Contains("public sealed class ShardPanicException", cs);
        Assert.Contains("__ShardPanic<T>", cs);
        Assert.Contains("public sealed record NotFound;", cs);
        Assert.Contains("public abstract record IoError", cs);
        Assert.Contains("public sealed record Missing(string path) : IoError;", cs);
        Assert.Contains("public sealed record UnexpectedEnd : IoError;", cs);
        Assert.Contains("public sealed record IoError(global::ShardApp.IoError inner) : ReadPortError;", cs);
    }

    [Fact]
    public void EmitsErrorFieldEscaping_And_AnonymousImplWithOrElseAndBlockExpr()
    {
        const string program = """
            error ParseError {
                Invalid(string class)
            }

            interface Reader {
                fun read() -> int
            }

            fun parseInt(string raw) -> int or ParseError {
                if (raw == "ok") return 42
                return Invalid(raw)
            }

            fun run(string raw) -> int {
                val offset = 8
                use Reader {
                    fun read() -> int {
                        val parsed = parseInt(raw) or {
                            val err = error
                            if (err is ParseError.Invalid) {
                                val bad = err.class
                                if (bad == "zero") return 0
                            }
                            1
                        }
                        return parsed + offset
                    }
                }
                return Reader.read()
            }

            fun main() -> void { val x = run("ok") }
            """;

        string cs = CompileToCSharp(program);
        Assert.Contains("public sealed record Invalid(string @class) : ParseError;", cs);
        Assert.Contains("__cap_local_offset", cs);
        _ = Shard.Tests.Integration.ShardTestHarness.CompileCSharpToAssembly(cs);
    }

    [Fact]
    public void EmitsSmartCasts_ForValueAndReferenceNullables_And_ElvisReturnPanic()
    {
        const string validSource = """
            fun addIfPresent(int? n, string? prefix) -> string {
                val p = prefix ?: return "none"
                if (n is not null) {
                    val m = n + 1
                    return "{p}:{m}"
                }
                return p
            }

            fun unwrapOrPanic(int? n) -> int = n ?: panic("missing")

            fun main() -> void { }
            """;

        string cs = CompileToCSharp(validSource);
        Assert.Contains(".Value", cs);
        _ = Shard.Tests.Integration.ShardTestHarness.CompileCSharpToAssembly(cs);
    }

    [Fact]
    public void VoidOrError_EmitsShardUnitReturnOnFallthroughAndBareReturn()
    {
        const string source = """
            error WriteError
            fun writeStep(bool early) -> void or WriteError {
                if (early) return
            }
            fun main() -> void { }
            """;

        string cs = CompileToCSharp(source);
        Assert.Contains("public static ShardResult<ShardUnit, WriteError> writeStep(bool early)", cs);
        Assert.Contains("ShardResult<ShardUnit, WriteError>.Ok(ShardUnit.Value)", cs);
        _ = Shard.Tests.Integration.ShardTestHarness.CompileCSharpToAssembly(cs);
    }
}
