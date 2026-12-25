using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

public sealed class Stage2WaveBTests
{
    [Fact]
    public void Enum_PlainAndTyped_MembersAmbientAndCodecWork()
    {
        const string source = """
            import std/collections
            import std/reflection
            import std/json
            import std/system/*

            enum LogLevel {
                Debug
                Info
                Warn
                Error
            }

            enum HttpCode(int) {
                Ok = 200
                Created = 201
                NotFound = 404
            }

            enum OrderStatus(string) {
                PendingPayment = "pending_payment"
                Paid = "paid"
                Cancelled = "cancelled"
            }

            data Envelope {
                LogLevel level
                HttpCode code
                OrderStatus status
            }

            fun main(System sys) -> void {
                use sys.console
                use CompactOptions:SerializationOptions()

                val l = LogLevel.Warn
                val l2 = LogLevel::fromOrdinal(1) ?: .Debug
                val ordCmp = Ord<LogLevel>.compare(LogLevel.Debug, l) < 0
                val vals = LogLevel::values()
                Console.writeLine("plain:{l.ordinal()},{l2},{ordCmp},{vals.size()},{Display<LogLevel>.display(l)},{l == LogLevel.Warn}")

                val c = HttpCode.NotFound
                val c2 = HttpCode::fromValue(201) ?: .Ok
                val cMiss = HttpCode::fromValue(999) is null
                Console.writeLine("int:{c.value},{c.ordinal()},{c2},{cMiss},{HttpCode::values().size()}")

                val s = OrderStatus.PendingPayment
                val s2 = OrderStatus::fromValue("paid") ?: .Cancelled
                Console.writeLine("str:{s.value},{s2},{s == OrderStatus.PendingPayment}")

                val env = Envelope::{ level = LogLevel.Error, code = HttpCode.Created, status = OrderStatus.Paid }
                val json = JsonSerializer::serialize<Envelope>(env)
                val env2 = JsonSerializer::deserializeJson<Envelope>(json) or panic("decode failed")
                Console.writeLine("json:{json}")
                Console.writeLine("rt:{env2.level},{env2.code.value},{env2.status.value}")
            }
            """;

        string[] lines = ShardTestHarness.CompileAndRunProject([new SourceFile("main.shard", source)])
            .Replace("\r\n", "\n")
            .Trim()
            .Split('\n');
        Assert.Equal(5, lines.Length);
        Assert.Equal("plain:2,Info,true,4,Warn,true", lines[0]);
        Assert.Equal("int:404,2,Created,true,3", lines[1]);
        Assert.Equal("str:pending_payment,Paid,true", lines[2]);
        Assert.Contains("\"level\":\"Error\"", lines[3]);
        Assert.Contains("\"code\":201", lines[3]);
        Assert.Contains("\"status\":\"paid\"", lines[3]);
        Assert.Equal("rt:Error,201,paid", lines[4]);
    }

    [Fact]
    public void Enum_StrictValidationErrors()
    {
        var noImplicitInt = ShardTestHarness.CompileSingle("""
            enum HttpCode(int) {
                Ok = 200
            }
            fun bad() -> int = HttpCode.Ok + 1
            """);
        Assert.Contains(noImplicitInt.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var dupValue = ShardTestHarness.CompileSingle("""
            enum Dup(int) {
                A = 1
                B = 1
            }
            """);
        Assert.Contains(dupValue.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Duplicate value"));

        var missingValue = ShardTestHarness.CompileSingle("""
            enum Missing(int) {
                A = 1
                B
            }
            """);
        Assert.Contains(missingValue.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("explicit value"));

        var badType = ShardTestHarness.CompileSingle("""
            enum Bad(double) {
                A = 1.0
            }
            """);
        Assert.Contains(badType.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Union_FlatAndRecursiveHeap_MutPropagationAndAmbientWork()
    {
        const string source = """
            import std/collections
            import std/reflection
            import std/json
            import std/system/*

            union HttpEvent {
                Connected(string remoteAddr, int port)
                Closed(int code, string? reason)
            }

            union Tree<T> {
                Leaf(T value)
                Node(Tree<T> left, Tree<T> right)
            }

            fun sumTree(Tree<int> t) -> int = match (t) {
                .Leaf(v) -> v
                .Node(left, right) -> sumTree(left) + sumTree(right)
            }

            fun describeEvent(HttpEvent e) -> string = match (e) {
                .Closed(1000, null) -> "clean"
                .Closed(code, _) -> "closed:{code}"
                .Connected as c -> "conn:{c.remoteAddr}:{c.port}"
            }

            fun main(System sys) -> void {
                use sys.console
                use CompactOptions:SerializationOptions()

                val e1 = HttpEvent.Connected("127.0.0.1", 8080)
                val e2 = HttpEvent.Closed(1000, null)
                val e3 = HttpEvent.Closed(1006, "reset")
                Console.writeLine("{describeEvent(e1)}|{describeEvent(e2)}|{describeEvent(e3)}")

                val tree = Tree<int>.Node(Tree<int>.Leaf(10), Tree<int>.Node(Tree<int>.Leaf(20), Tree<int>.Leaf(12)))
                Console.writeLine("tree:{sumTree(tree)},{tree == tree}")

                // Smart-cast `is` + deep mut propagation when unpacking mut JsonValue.
                mut val arr = List::empty<JsonValue>()
                arr.add(.Number(1.0))
                mut val doc = JsonValue.Array(arr)
                if (doc is JsonValue.Array) {
                    doc.items.add(.Bool(true))
                }
                if (doc is .Array(items2)) {
                    Console.writeLine("mutArr:{items2.size()}")
                }

                val e1Json = JsonSerializer::serialize<HttpEvent>(e1)
                val e1Back = JsonSerializer::deserializeJson<HttpEvent>(e1Json) or panic("union decode")
                Console.writeLine("ujson:{e1 == e1Back},{e1Json}")
                Console.writeLine("disp:{Display<HttpEvent>.display(e2)}")
            }
            """;

        string[] lines = ShardTestHarness.CompileAndRunProject([new SourceFile("main.shard", source)])
            .Replace("\r\n", "\n")
            .Trim()
            .Split('\n');
        Assert.Equal(5, lines.Length);
        Assert.Equal("conn:127.0.0.1:8080|clean|closed:1006", lines[0]);
        Assert.Equal("tree:42,true", lines[1]);
        Assert.Equal("mutArr:2", lines[2]);
        Assert.StartsWith("ujson:true,{", lines[3]);
        Assert.Contains("\"tag\":\"Connected\"", lines[3]);
        Assert.Contains("\"remoteAddr\":\"127.0.0.1\"", lines[3]);
        Assert.Contains("\"port\":8080", lines[3]);
        Assert.Equal("disp:Closed(1000, )", lines[4]);
    }

    [Fact]
    public void Match_OrPatterns_Ranges_Guards_MultiMatch_And_IsPatterns()
    {
        const string source = """
            import std/system/*

            enum HttpMethod { Get, Head, Post, Delete }
            enum State { Draft, Pending, Cancelled }
            enum Event { Submit, Cancel }

            error TransitionError {
                InvalidTransition(State from, Event event)
            }

            union ResultBox {
                IntA(int value)
                IntB(int value)
                Empty
            }

            fun isSafe(HttpMethod m) -> bool = m is .Get | .Head

            fun classifyChar(char c) -> string = match (c) {
                'a'..'z' -> "lower"
                'A'..'Z' -> "upper"
                '0'..'9' -> "digit"
                else -> "other"
            }

            fun classifyStatus(int code) -> string = match (code) {
                200..299 -> "ok"
                400..499 -> "client"
                500..599 -> "server"
                else -> "other"
            }

            fun step(State state, Event event) -> State or TransitionError = match (state, event) {
                (.Draft, .Submit) -> .Pending
                (.Draft | .Pending, .Cancel) -> .Cancelled
                else -> return .InvalidTransition(state, event)
            }

            fun extractOr(ResultBox r) -> int = match (r) {
                .IntA(x) | .IntB(x) if x > 0 -> x * 2
                .IntA(x) | .IntB(x) -> -x
                .Empty -> 0
            }

            fun main(System sys) -> void {
                use sys.console
                Console.writeLine("safe:{isSafe(.Get)},{isSafe(.Head)},{isSafe(.Post)}")
                Console.writeLine("ch:{classifyChar('m')},{classifyChar('Z')},{classifyChar('7')},{classifyChar('!')}")
                Console.writeLine("st:{classifyStatus(204)},{classifyStatus(404)},{classifyStatus(503)},{classifyStatus(100)}")

                val s1 = step(.Draft, .Submit) or panic("s1")
                val s2 = step(s1, .Cancel) or panic("s2")
                val bad = step(.Cancelled, .Submit) or {
                    Console.writeLine("err:{error is TransitionError.InvalidTransition}")
                    .Cancelled
                }
                Console.writeLine("states:{s1},{s2},{bad}")
                Console.writeLine("or:{extractOr(.IntA(5))},{extractOr(.IntB(-3))},{extractOr(.Empty)}")

                var rangeSum = 0
                var matchHits = 0
                for (i = 1..3) {
                    rangeSum += i
                    val hit = match (i) {
                        1..3 -> 1
                        else -> 0
                    }
                    matchHits += hit
                }
                Console.writeLine("range:{rangeSum},{matchHits}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunProject([new SourceFile("main.shard", source)]).Replace("\r\n", "\n").Trim();
        Assert.Equal(string.Join("\n", [
            "safe:true,true,false",
            "ch:lower,upper,digit,other",
            "st:ok,client,server,other",
            "err:true",
            "states:Pending,Cancelled,Cancelled",
            "or:10,3,0",
            "range:6,3"
        ]), output);
    }

    [Fact]
    public void Match_Exhaustiveness_UnreachableElse_And_GuardCoverageErrors()
    {
        var missing = ShardTestHarness.CompileSingle("""
            enum Color { Red, Green, Blue }
            fun f(Color c) -> int = match (c) {
                .Red -> 1
                .Green -> 2
            }
            """);
        Assert.Contains(missing.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Non-exhaustive") && d.Message.Contains("Blue"));

        var unreachable = ShardTestHarness.CompileSingle("""
            enum Color { Red, Green }
            fun f(Color c) -> int = match (c) {
                .Red -> 1
                .Green -> 2
                else -> 3
            }
            """);
        Assert.Contains(unreachable.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Unreachable"));

        var guardedNotExhaustive = ShardTestHarness.CompileSingle("""
            enum Color { Red, Green }
            fun f(Color c) -> int = match (c) {
                .Red if true -> 1
                .Green -> 2
            }
            """);
        Assert.Contains(guardedNotExhaustive.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Non-exhaustive"));

        var badOrBindings = ShardTestHarness.CompileSingle("""
            union U { A(int value), B(int value) }
            fun f(U u) -> int = match (u) {
                .A(x) | .B(y) -> x
            }
            """);
        Assert.Contains(badOrBindings.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("same variable names"));

        var ifaceIs = ShardTestHarness.CompileSingle("""
            interface Greeter { fun greet() -> string }
            fun f(Greeter g) -> bool = g is .Something
            """);
        Assert.Contains(ifaceIs.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("forbidden for interfaces"));
    }

    [Fact]
    public void Unification_RejectsOldVariantSyntax_And_FreesSelectKeyword()
    {
        var enumColonColon = ShardTestHarness.CompileSingle("""
            enum HttpCode(int) { Ok = 200 }
            fun f() -> HttpCode = HttpCode::Ok
            """);
        Assert.Contains(enumColonColon.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Use '.'"));

        var unionColonColon = ShardTestHarness.CompileSingle("""
            union Box { Empty, Val(int value) }
            fun f() -> Box = Box::Empty
            """);
        Assert.Contains(unionColonColon.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Use '.'"));

        var unionCallColonColon = ShardTestHarness.CompileSingle("""
            union Box { Empty, Val(int value) }
            fun f() -> Box = Box::Val(1)
            """);
        Assert.Contains(unionCallColonColon.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Use '.'"));

        Assert.Throws<Shard.Compiler.ParseException>(() => ShardTestHarness.CompileSingle("""
            union Event { Closed { int code } }
            """));

        var selectAsIdentifier = ShardTestHarness.CompileSingle("""
            fun pick(int select) -> int = select + 1
            """);
        Assert.DoesNotContain(selectAsIdentifier.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Typealias_And_RawMultilineStrings_WorkEndToEnd()
    {
        const string source = """"
            import std/collections
            import std/system/*

            typealias Pred = (int) -> bool
            typealias StringMap<V> = Map<string, V>

            fun runPred(int x, Pred p) -> bool = p(x)

            fun main(System sys) -> void {
                use sys.console
                mut val StringMap<int> m = Map::empty<string, int>()
                m["ok"] = 42
                val raw = r"C:\tmp\{not_interp}\n"
                val name = "Shard"
                val multi = """line1:{name}
            "quoted" line2"""
                val rawMulti = r"""{"a": 1, "b": "two"}
            second"""
                Console.writeLine("pred:{runPred(10, { n -> n > 5 })},{m["ok"]}")
                Console.writeLine("raw:{raw}")
                Console.writeLine("multi:{multi}")
                Console.writeLine("rawMulti:{rawMulti}")
            }
            """";

        string output = ShardTestHarness.CompileAndRunProject([new SourceFile("main.shard", source)]).Replace("\r\n", "\n").Trim();
        Assert.Equal(string.Join("\n", [
            "pred:true,42",
            "raw:C:\\tmp\\{not_interp}\\n",
            "multi:line1:Shard",
            "\"quoted\" line2",
            "rawMulti:{\"a\": 1, \"b\": \"two\"}",
            "second"
        ]), output);
    }

    [Fact]
    public void StdJson_Utf8Cursor_UnionMatch_And_ParseErrors()
    {
        const string source = """"
            import std/json
            import std/collections
            import std/system/*

            fun main(System sys) -> void {
                use sys.console
                use CompactOptions:SerializationOptions()

                val raw = r"""{"msg":"Привет, 🌍 日本語!","nums":[1,2.5,-3],"ok":true,"nil":null,"esc":"a\nb\"c\\d"}"""
                val doc = Json::parse(raw) or panic(Json::formatError(error))
                Console.writeLine("isObj:{doc is .Object(_)}")
                val outJson = Json::serialize(doc)
                val reparsed = Json::parse(outJson) or panic("reparse failed")
                if (reparsed is .Object(entries)) {
                    val msg = match (entries["msg"]) {
                        .String(s) -> s
                        else -> "bad"
                    }
                    val esc = match (entries["esc"]) {
                        .String(s) -> s
                        else -> "bad"
                    }
                    Console.writeLine("msg:{msg}")
                    Console.writeLine("escLen:{esc.length()}")
                }

                // Error cases
                val e1 = Json::parse(r"""{"a":}""") or {
                    Console.writeLine("e1:{Json::formatError(error)}")
                    JsonValue.Null
                }
                val e2 = Json::parse(r"""{"a":"unterminated""") or {
                    Console.writeLine("e2:{Json::formatError(error)}")
                    JsonValue.Null
                }
                val e3 = Json::parse(r"""{"a":"\x"}""") or {
                    Console.writeLine("e3:{Json::formatError(error)}")
                    JsonValue.Null
                }
                val e4 = Json::parse("true 123") or {
                    Console.writeLine("e4:{Json::formatError(error)}")
                    JsonValue.Null
                }
                Console.writeLine("done:{e1 is .Null},{e2 is .Null},{e3 is .Null},{e4 is .Null}")
            }
            """";

        string output = ShardTestHarness.CompileAndRunProject([new SourceFile("main.shard", source)]).Replace("\r\n", "\n").Trim();
        Assert.Equal(string.Join("\n", [
            "isObj:true",
            "msg:Привет, 🌍 日本語!",
            "escLen:7",
            "e1:Unexpected character '}'",
            "e2:Unterminated string literal at byte 5",
            "e3:Invalid escape sequence '\\x'",
            "e4:Unexpected trailing characters at byte 5",
            "done:true,true,true,true"
        ]), output);
    }
}
