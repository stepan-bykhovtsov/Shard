using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

public sealed class Stage1WaveATests
{
    [Fact]
    public void LR004_FunctionTypesInsideGenerics_ParseCompileAndExecute()
    {
        const string source = """
            import std/collections
            import std/system/*

            data TransitionContext {
                string actor
                int level
            }

            interface PredicateBox<T> {
                fun check(T value) -> bool
            }

            fun main(System sys) -> void {
                use sys.console
                mut val Map<string, (TransitionContext) -> bool> guards = Map::empty<string, (TransitionContext) -> bool>()
                guards["admin"] = { ctx -> ctx.actor == "root" && ctx.level > 0 }
                guards["any"] = { ctx -> true }

                val ctx = TransitionContext::{ actor = "root", level = 2 }
                val g1 = guards.get("admin") ?: { TransitionContext c -> false }
                val g2 = guards.get("any") ?: { TransitionContext c -> false }
                Console.writeLine("{g1(ctx)},{g2(ctx)}")

                mut val List<(TransitionContext) -> void> hooks = List::empty<(TransitionContext) -> void>()
                hooks.add { c -> Console.writeLine("hook:{c.actor}") }
                val h = hooks[0]
                h(ctx)

                mut val List<((int) -> bool)?> optPreds = List::empty<((int) -> bool)?>()
                optPreds.add(null)
                optPreds.add({ n -> n == 42 })
                val p0 = optPreds[0]
                val p1 = optPreds[1]
                Console.writeLine("{p0 is null},{p1 is not null}")

                use PredicateBox<(int) -> bool> {
                    fun check((int) -> bool fn) -> bool = fn(7)
                }
                Console.writeLine("{PredicateBox<(int) -> bool>.check { x -> x > 5 }}")

                val a = 1
                val b = 5
                val c = 2
                val d = 0
                val cmp = a < (b - c)
                val cmp2 = (b - c) > d
                Console.writeLine("{cmp},{cmp2}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunProject([new SourceFile("main.shard", source)]);
        Assert.Equal("true,true\nhook:root\ntrue,true\ntrue\ntrue,true", output.Replace("\r\n", "\n").Trim());
    }

    [Fact]
    public void NumericTypes_Aliases_Wrapping_Conversions_And_Formatting_WorkInC11()
    {
        const string validSource = """
            import std/collections
            import std/system/*

            fun takeByte(byte b) -> int = b.toInt()

            fun main(System sys) -> void {
                use sys.console

                val int64 big = 5000000000
                val int bigAlias = big
                val int minI64 = -9223372036854775808
                val uint64 maxU64 = 18446744073709551615
                val byte bLit = 255
                val uint8 u8Alias = bLit
                Console.writeLine("aliases:{bigAlias},{minI64},{maxU64},{u8Alias}")

                Console.writeLine("call:{takeByte(42)}")

                // Wrapping arithmetic on fixed widths
                val byte bWrap = bLit + 1
                var byte bVar = 0
                bVar--
                val int8 i8Max = 127
                val int8 i8Wrap = i8Max + 1
                val int8 i8Min = -128
                val int8 i8Neg = -i8Min
                val int16 i16Max = 32767
                val int16 i16Wrap = i16Max + 1
                val int32 i32Max = 2147483647
                val int32 i32Wrap = i32Max + 1
                val uint16 u16Zero = 0
                val uint16 u16Wrap = u16Zero - 1
                val uint32 u32Zero = 0
                val uint32 u32Wrap = u32Zero - 1
                val uint64 u64Wrap = maxU64 + 1
                Console.writeLine("wrap:{bWrap},{bVar},{i8Wrap},{i8Neg},{i16Wrap},{i32Wrap},{u16Wrap},{u32Wrap},{u64Wrap}")

                // Lossless widening conversions (non-nullable)
                val int8 s8 = -42
                val int16 w16 = s8.toInt16()
                val int32 w32 = w16.toInt32()
                val int w64 = w32.toInt()
                val double wd = w64.toDouble()
                val uint16 wu16 = bLit.toUInt16()
                val uint32 wu32 = wu16.toUInt32()
                val uint64 wu64 = wu32.toUInt64()
                val int uToI64 = wu32.toInt()
                Console.writeLine("widen:{w16},{w32},{w64},{wd},{wu16},{wu32},{wu64},{uToI64}")

                // Checked narrowing & signed<->unsigned & double->int conversions (T?)
                val int okVal = 100
                val int bigVal = 300
                val int negVal = -1
                val byte? c1 = okVal.toByte()
                val byte? c2 = bigVal.toByte()
                val byte? c3 = negVal.toByte()
                val int32? c4 = bigVal.toInt32()
                val int32? c5 = big.toInt32()
                val int? c6 = maxU64.toInt()
                val int? c7 = (3.9).toInt()
                val int8? c8 = (128.0).toInt8()
                val uint8? c9 = (-0.5).toUInt8()
                Console.writeLine("checked:{c1 ?: 0},{c2 is null},{c3 is null},{c4 ?: 0},{c5 is null},{c6 is null},{c7 ?: 0},{c8 is null},{c9 ?: 99}")

                // Explicit wrapping conversions
                val byte x1 = bigVal.toByteWrapping()
                val int8 x2 = bigVal.toInt8Wrapping()
                val byte x3 = negVal.toByteWrapping()
                val int8 x4 = (-1.9).toInt8Wrapping()
                val byte x5 = (-1.0).toByteWrapping()
                val byte x6 = (300.9).toByteWrapping()
                val int32 x7 = big.toInt32Wrapping()
                Console.writeLine("wrapconv:{x1},{x2},{x3},{x4},{x5},{x6},{x7}")

                // Ambient Eq, Hash, Ord, Display on new integer types
                mut val Map<byte, string> map = Map::empty<byte, string>()
                map[1] = "one"
                map[255] = "max"
                val string mv1 = map.get(1) ?: ""
                val string mv2 = map.get(255) ?: ""
                val int ordRes = Ord<byte>.compare(1, 255)
                val string dispRes = Display<uint64>.display(maxU64)
                Console.writeLine("amb:{mv1},{mv2},{ordRes},{dispRes}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunProject([new SourceFile("main.shard", validSource)]).Replace("\r\n", "\n").Trim();
        Assert.Equal(string.Join("\n", [
            "aliases:5000000000,-9223372036854775808,18446744073709551615,255",
            "call:42",
            "wrap:0,255,-128,-128,-32768,-2147483648,65535,4294967295,0",
            "widen:-42,-42,-42,-42,255,255,255,255",
            "checked:100,true,true,300,true,true,3,true,0",
            "wrapconv:44,44,255,-1,255,44,705032704",
            "amb:one,max,-1,18446744073709551615"
        ]), output);
    }

    [Fact]
    public void NumericTypes_StrictErrors_And_AsRemainsUpcastOnly()
    {
        const string source = """
            fun bad() -> void {
                val int x = 10
                val double d = 2.5
                val int8 a = 1
                val int16 b = 2
                val uint8 u = 3
                val byte b2 = x
                val int32 i32 = x
                val double d2 = x
                val int f1 = d
                val int f2 = d as int
                val double f3 = x as double
                val int32 f4 = x as int32
                val int16 f5 = a + b
                val int f6 = x + u
                val bool f7 = a < b
                val uint8 f8 = -u
                val mut int8 f9 = 1
                val int8 f10 = 128
                val uint8 f11 = -1
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot assign value of type 'int' to variable 'b2'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot assign value of type 'int' to variable 'i32'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot assign value of type 'int' to variable 'd2'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot assign value of type 'double' to variable 'f1'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot cast 'double' to 'int' with 'as'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot cast 'int' to 'double' with 'as'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot cast 'int' to 'int32' with 'as'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot apply operator '+' to 'int8' and 'int16'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot apply operator '+' to 'int' and 'uint8'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot compare 'int8' and 'int16' with '<'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot apply unary '-' to unsigned type 'uint8'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Primitive type 'int8' cannot be 'mut'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot assign value of type 'int' to variable 'f10'"));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Cannot assign value of type 'int' to variable 'f11'"));
    }

    [Fact]
    public void StdMath_AllFunctions_And_RateLimiterScenario_ExecuteInC11()
    {
        const string source = """
            import std/math
            import std/system/*

            fun main(System sys) -> void {
                use sys.console

                Console.writeLine("round:{Math::floor(2.9)},{Math::floor(-2.1)},{Math::ceil(2.1)},{Math::ceil(-2.9)},{Math::round(2.5)},{Math::round(-2.5)},{Math::trunc(2.9)},{Math::trunc(-2.9)}")

                val int? fi = Math::floorToInt(3.9)
                val int? ci = Math::ceilToInt(3.1)
                val int? ri = Math::roundToInt(3.5)
                val int? ti = Math::truncToInt(-3.9)
                val int? nanI = Math::floorToInt(Math::sqrt(-1.0))
                val int? posInfI = Math::floorToInt(1.0 / 0.0)
                val int? negInfI = Math::ceilToInt(-1.0 / 0.0)
                val int? overI = Math::floorToInt(Math::pow(2.0, 63.0))
                val int? minEdgeI = Math::floorToInt(-Math::pow(2.0, 63.0))
                Console.writeLine("toInt:{fi ?: 0},{ci ?: 0},{ri ?: 0},{ti ?: 0},{nanI is null},{posInfI is null},{negInfI is null},{overI is null},{minEdgeI ?: 0}")

                Console.writeLine("mm:{Math::min(3, 7)},{Math::max(3, 7)},{Math::min(1.5, 2.5)},{Math::max(1.5, 2.5)}")
                Console.writeLine("clamp:{Math::clamp(15, 0, 10)},{Math::clamp(-5, 0, 10)},{Math::clamp(0.5, 0.0, 1.0)}")
                val int minI64 = -9223372036854775808
                Console.writeLine("abs:{Math::abs(-9)},{Math::abs(-2.5)},{Math::abs(minI64)}")
                Console.writeLine("ps:{Math::pow(2.0, 10.0)},{Math::sqrt(81.0)}")

                // LR-003 Token Bucket rate limiter scenario
                val int capacity = 10
                val double refillPerSecond = 2.5
                val int elapsed = 3
                val double tokens = Math::min(capacity.toDouble(), 1.2 + elapsed * refillPerSecond)
                val int remaining = Math::floorToInt(tokens) ?: 0
                val int retryAfterSeconds = Math::ceilToInt(Math::max(0.0, (1.0 - 0.25) / refillPerSecond)) ?: 0
                Console.writeLine("rl:{remaining},{retryAfterSeconds}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunProject([new SourceFile("main.shard", source)]).Replace("\r\n", "\n").Trim();
        Assert.Equal(string.Join("\n", [
            "round:2,-3,3,-2,3,-3,2,-2",
            "toInt:3,4,4,-3,true,true,true,true,-9223372036854775808",
            "mm:3,7,1.5,2.5",
            "clamp:10,0,0.5",
            "abs:9,2.5,-9223372036854775808",
            "ps:1024,9",
            "rl:8,1"
        ]), output);
    }

    [Fact]
    public void StdMath_ClampInvalidRange_And_Int8DivOverflow_Panic()
    {
        const string clampPanic = """
            import std/math
            fun main() -> void {
                val x = Math::clamp(5, 10, 2)
            }
            """;
        Assert.Contains("Math::clamp", ShardTestHarness.CompileAndRunProjectExpectingPanic([new SourceFile("main.shard", clampPanic)]) ?? "");

        const string int8DivOverflow = """
            fun main() -> void {
                val int8 a = -128
                val int8 b = -1
                val int8 c = a / b
            }
            """;
        Assert.Contains("overflow", ShardTestHarness.CompileAndRunMainExpectingPanic(int8DivOverflow) ?? "");
    }

    [Fact]
    public void NumericTypes_StructuralCodec_SupportsNewWidthsAndRangeValidation()
    {
        const string validSource = """
            import std/reflection
            import std/system/*

            IntOnly:Decoder(int value) {
                fun isNull() -> bool = false
                fun readInt() -> int or DecodeError = value
                fun readDouble() -> double or DecodeError = 0.0
                fun readBool() -> bool or DecodeError = false
                fun readChar() -> char or DecodeError = 'a'
                fun readString() -> string or DecodeError = ""
                mut fun beginStruct(string typeName) -> mut StructDecoder or DecodeError = panic("unused")
                mut fun endStruct(mut StructDecoder structIn) -> void or DecodeError = panic("unused")
                mut fun beginSeq() -> mut SeqDecoder or DecodeError = panic("unused")
                mut fun endSeq(mut SeqDecoder seqIn) -> void or DecodeError = panic("unused")
                mut fun beginMap() -> mut MapDecoder or DecodeError = panic("unused")
                mut fun endMap(mut MapDecoder mapIn) -> void or DecodeError = panic("unused")
            }

            fun decodeByte(int raw) -> string {
                val byte b = Decode<byte>.decode(IntOnly:Decoder(raw)) or {
                    if (error is DecodeError.InvalidValue) return "invalid"
                    return "other"
                }
                return "ok:{b}"
            }

            fun decodeI8(int raw) -> string {
                val int8 v = Decode<int8>.decode(IntOnly:Decoder(raw)) or {
                    if (error is DecodeError.InvalidValue) return "invalid"
                    return "other"
                }
                return "ok:{v}"
            }

            fun main(System sys) -> void {
                use sys.console
                Console.writeLine("{decodeByte(200)},{decodeByte(300)},{decodeByte(-1)}")
                Console.writeLine("{decodeI8(-128)},{decodeI8(127)},{decodeI8(128)}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunProject([new SourceFile("main.shard", validSource)]).Replace("\r\n", "\n").Trim();
        Assert.Equal("ok:200,invalid,invalid\nok:-128,ok:127,invalid", output);
    }

    [Fact]
    public void CSharpBackend_SupportsMathAndNumericConversions()
    {
        const string source = """
            import std/math
            import std/system/*

            fun main(System sys) -> void {
                use sys.console
                val int a = 7
                val byte b = 250
                val int? f = Math::floorToInt(a.toDouble() / 2.0)
                val byte w = b + 10
                Console.writeLine("{f ?: 0},{w},{Math::clamp(12, 0, 10)}")
            }
            """;

        var result = ShardTestHarness.CompileProject(
            [new SourceFile("main.shard", source)],
            options: new CompileOptions(CompileMode.Run, CompileBackend.CSharp));
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        var asmBytes = ShardTestHarness.CompileCSharpToAssembly(result.EmittedCode!);
        Assert.NotEmpty(asmBytes);
    }
}
