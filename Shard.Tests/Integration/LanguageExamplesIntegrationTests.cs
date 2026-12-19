using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

[Collection("ConsoleCapture")]
public sealed class LanguageExamplesIntegrationTests
{
    [Fact]
    public void Variables_Interpolation_And_Elvis_CompileAndRun()
    {
        const string source = """
            fun calcDemo() -> int {
                val base = 10
                var int acc = 0
                acc += base * 2
                val double ratio = 0.5
                val string msg = "Result: {acc}, half: {acc * ratio}"
                return acc
            }

            fun nullableDemo(string? maybeText) -> string {
                val text = maybeText ?: "default"
                return text
            }

            fun main(System sys) -> void {
                use sys.console
                val n = calcDemo()
                val s1 = nullableDemo(null)
                val s2 = nullableDemo("hello")
                val double d = n * 0.5
                ConsoleOutput.writeLine("n={n}, d={d}, s1={s1}, s2={s2}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("n=20, d=10, s1=default, s2=hello\n", output);
    }

    [Fact]
    public void Functions_ExpressionBody_And_WithCapabilities_CompileAndRun()
    {
        const string source = """
            fun add(int a, int b) -> int = a + b

            fun greet(string name) with ConsoleOutput out -> void {
                out.writeLine("Hello, {name}! Sum={add(2, 3)}")
            }

            fun main(System sys) -> void {
                use sys.console
                greet("Shard")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("Hello, Shard! Sum=5\n", output);
    }

    [Fact]
    public void Function_DelegatedBody_And_NamedImplementation_CompileAndRun()
    {
        const string source = """
            interface Greeter {
                fun greet(string name) -> string
            }

            Formal:Greeter(string prefix) {
                fun greet(string name) -> string = "{prefix}, {name}."
            }

            Wrapped:Greeter(Greeter inner) {
                fun greet(string name) -> string by inner
            }

            fun main(System sys) -> void {
                use sys.console
                val g = Wrapped:Greeter(Formal:Greeter("Welcome"))
                ConsoleOutput.writeLine(g.greet("Alice"))
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("Welcome, Alice.\n", output);
    }

    [Fact]
    public void CapabilityScoping_Use_Revoke_And_AnonymousImpl_CompileAndRun()
    {
        const string source = """
            interface Sink {
                fun emit(string msg) -> void
            }

            fun writeViaSink(string msg) with Sink {
                Sink.emit(msg)
            }

            fun main(System sys) -> void {
                use sys.console
                use Sink {
                    fun emit(string msg) -> void {
                        ConsoleOutput.writeLine("outer:" + msg)
                    }
                }
                writeViaSink("1")
                {
                    revoke Sink
                    use Sink {
                        var prefix = "anon:"
                        fun emit(string msg) -> void {
                            ConsoleOutput.writeLine(prefix + msg)
                        }
                    }
                    writeViaSink("2")
                }
                writeViaSink("3")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("outer:1\nanon:2\nouter:3\n", output);
    }

    [Fact]
    public void AnonymousImpl_Captures_LocalAndCapability_FromOuterScope()
    {
        const string source = """
            interface Flag {
                fun isEnabled() -> bool
            }

            fun check() with Flag f -> bool = f.isEnabled()

            fun run(System sys, bool expected) -> bool {
                use sys.console
                use Flag {
                    fun isEnabled() -> bool {
                        ConsoleOutput.writeLine("checked:{expected}")
                        return expected
                    }
                }
                return check()
            }

            fun main(System sys) -> void {
                use sys.console
                if (run(sys, true)) {
                    ConsoleOutput.writeLine("enabled")
                } else {
                    ConsoleOutput.writeLine("disabled")
                }
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("checked:True\nenabled\n", output);
    }

    [Fact]
    public void MultiLevelComposite_WithAliases_And_Keywords_CompileAndRun()
    {
        const string validSource = """
            interface Reader { fun read() -> string }
            interface Writer { fun write(string event) -> void }
            interface Duplex : Reader, Writer

            Impl:Duplex(string base) uses ConsoleOutput out {
                inner var int count = 0
                fun read() -> string = base
                fun write(string event) -> void {
                    count++
                    out.writeLine("{base}:{event}:{count}")
                }
            }

            fun roundTrip(string class) with Duplex d, ConsoleOutput out -> void {
                d.write(class)
                out.writeLine(d.read())
            }

            fun main(System sys) -> void {
                use sys.console
                use Impl:Duplex("tag")
                roundTrip("ok")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(validSource);
        Assert.Equal("tag:ok:1\ntag\n", output);
    }

    [Fact]
    public void LexicalScoping_InsideIfAndWhile_DoesNotLeakCapabilities()
    {
        const string source = """
            interface Tag { fun value() -> string }
            A:Tag { fun value() -> string = "A" }
            B:Tag { fun value() -> string = "B" }

            fun currentTag() with Tag -> string = Tag.value()

            fun main(System sys) -> void {
                use sys.console
                use A:Tag()
                if (true) {
                    use B:Tag()
                    ConsoleOutput.writeLine(currentTag())
                }
                var i = 0
                while (i < 1) {
                    use B:Tag()
                    ConsoleOutput.writeLine(currentTag())
                    i++
                }
                ConsoleOutput.writeLine(currentTag())
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("B\nB\nA\n", output);
    }

    [Fact]
    public void Implementation_Delegation_MixedComposite_CompilesAndRuns()
    {
        const string source = """
            Scripted:ConsoleInput(string fixedLine) {
                fun readLine() -> string = fixedLine
            }

            Mixed:Console(ConsoleInput input, ConsoleOutput output) {
                ConsoleInput by input
                ConsoleOutput by output
            }

            fun echo() with Console {
                val line = Console.readLine()
                Console.writeLine("Echo: {line}")
            }

            fun main(System sys) -> void {
                use sys.console
                val realOut = Console as ConsoleOutput
                revoke Console
                use Mixed:Console(Scripted:ConsoleInput("ping"), realOut)
                echo()
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("Echo: ping\n", output);
    }

    [Fact]
    public void InterfaceFields_And_MemberAssignDecl_CompileAndRun()
    {
        const string source = """
            interface Config {
                var int limit
                fun label() -> string
            }

            Custom:Config(int initial) {
                limit = initial
                fun label() -> string = "limit={limit}"
            }

            fun main(System sys) -> void {
                use sys.console
                mut val cfg = Custom:Config(5)
                ConsoleOutput.writeLine(cfg.label())
                cfg.limit = 12
                ConsoleOutput.writeLine(cfg.label())
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("limit=5\nlimit=12\n", output);
    }

    [Fact]
    public void Upcast_And_NullCheck_CompileAndRun()
    {
        const string source = """
            fun nullCheckExample(string? text) -> bool {
                if (text is not null) {
                    return true
                }
                return false
            }

            fun main(System sys) -> void {
                use sys.console
                val out = Console as ConsoleOutput
                val a = nullCheckExample("ok")
                val b = nullCheckExample(null)
                out.writeLine("{a},{b}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("True,False\n", output);
    }

    [Fact]
    public void ControlFlow_ForRange_While_Break_Continue_CompileAndRun()
    {
        const string source = """
            fun sumOdd(int n) -> int {
                var total = 0
                for (i = 1..n) {
                    if (i % 2 == 0) continue
                    total += i
                }
                return total
            }

            fun countDown(int start) -> int {
                var x = start
                var steps = 0
                while (x > 0) {
                    x--
                    steps++
                    if (steps == 4) break
                }
                return steps
            }

            fun cStyleLoop() -> int {
                var s = 0
                for (var i = 0; i < 4; i++) {
                    s += i
                }
                return s
            }

            fun main(System sys) -> void {
                use sys.console
                ConsoleOutput.writeLine("{sumOdd(5)}|{countDown(10)}|{cStyleLoop()}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("9|4|6\n", output);
    }

    [Fact]
    public void Stl_ClockedRandom_WithUsesDependency_CompilesAndRuns()
    {
        const string source = """
            Fixed:Clock(int fixedNow) {
                fun now() -> int = fixedNow
            }

            fun roll() with mut Random -> int = Random.nextIntBetween(1, 6)

            fun main(System sys) -> void {
                use sys.console
                use Fixed:Clock(12345)
                use Clocked:Random()
                val v1 = roll()
                val v2 = roll()
                val ok = v1 >= 1 && v1 <= 6 && v2 >= 1 && v2 <= 6
                ConsoleOutput.writeLine("ok={ok}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("ok=True\n", output);
    }

    [Fact]
    public void ParameterlessMain_And_WithCapabilityMain_CompileAndRun()
    {
        const string noParamsSource = """
            fun helper() -> int = 42
            fun main() -> void {
                val x = helper()
            }
            """;
        Assert.Equal("", ShardTestHarness.CompileAndRunMain(noParamsSource, includeStl: false));

        const string withCapSource = """
            fun main() with ConsoleOutput out -> void {
                out.writeLine("direct-cap")
            }
            """;
        Assert.Equal("direct-cap\n", ShardTestHarness.CompileAndRunMain(withCapSource));
    }

    [Fact]
    public void Stl_ClockNow_And_ConsoleReadLine_CompileAndRun()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console
                use sys.clock
                val line = ConsoleInput.readLine()
                val now = Clock.now()
                ConsoleOutput.writeLine("read={line},nowPositive={now > 0}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source, standardInput: "hello-stdin\n");
        Assert.Equal("read=hello-stdin,nowPositive=True\n", output);
    }

    [Fact]
    public void MemberMethod_WithCapabilityInjection_CompilesAndRuns()
    {
        const string source = """
            interface Logger {
                fun log(string msg) with ConsoleOutput -> void
            }

            Simple:Logger {
                fun log(string msg) with ConsoleOutput out -> void {
                    out.writeLine("log:{msg}")
                }
            }

            fun main(System sys) -> void {
                use sys.console
                val logger = Simple:Logger()
                logger.log("injected")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("log:injected\n", output);
    }

    [Fact]
    public void AnonymousImpl_CapturesInsideForLoopAndSingleStatementBranches_CompileAndRun()
    {
        const string source = """
            interface Counter {
                fun compute(bool flag) -> int
            }

            fun runWith(int bonus, int limit) with Counter c -> int = c.compute(true)

            fun main(System sys) -> void {
                use sys.console
                val bonus = 10
                val limit = 3
                use Counter {
                    fun compute(bool flag) -> int {
                        var sum = 0
                        if (flag) sum += bonus
                        else sum += 0
                        for (i = 1..limit) sum += i
                        return sum
                    }
                }
                ConsoleOutput.writeLine("sum={runWith(bonus, limit)}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("sum=16\n", output);
    }

    [Fact]
    public void BlockComments_ErrorFamilies_IsVariantSmartCast_And_AllOrModes_CompileAndRun()
    {
        const string validSource = """
            /* Multi-line
               non-nested /* ignored inner */
            error NotFound

            error IoError {
                Missing(string path)
                UnexpectedEnd
            }

            error ParseError {
                InvalidNumber(string raw)
            }

            error ReadPortError {
                IoError(IoError inner)
                ParseError(ParseError inner)
            }

            fun readRaw(string path) -> string or IoError {
                if (path == "") return Missing("empty")
                if (path == "eof") return IoError.UnexpectedEnd
                if (path == "bad") return "abc"
                return "8080"
            }

            fun parseInt(string raw) -> int or ParseError {
                if (raw == "8080") return 8080
                if (raw == "9000") return 9000
                return InvalidNumber(raw)
            }

            fun checkNotFound(bool fail) -> int or NotFound {
                if (fail) return NotFound
                return 7
            }

            fun readPort(string path) -> int or ReadPortError {
                val text = readRaw(path) or IoError(error)
                val port = parseInt(text) or ParseError(error)
                return port
            }

            fun readPortPropagate(string path) -> string or IoError {
                val text = readRaw(path) or error
                return text
            }

            fun writeStep(bool fail) with ConsoleOutput out -> void or NotFound {
                if (fail) return NotFound
                out.writeLine("step-ok")
            }

            fun runStep(bool fail) with ConsoleOutput out -> void or NotFound {
                writeStep(fail) or error
            }

            fun describeReadPort(string path) -> string {
                val port = readPort(path) or {
                    val err = error
                    if (err is ReadPortError.IoError) {
                        val inner = err.inner
                        if (inner is IoError.Missing) return "missing:{inner.path}"
                        if (inner is IoError.UnexpectedEnd) return "eof"
                    }
                    if (err is ReadPortError.ParseError) {
                        val inner = err.inner
                        if (inner is ParseError.InvalidNumber) return "bad:{inner.raw}"
                    }
                    return "other"
                }
                return "port:{port}"
            }

            fun earlyOrReturn(string path) -> string {
                val raw = readRaw(path) or return "early"
                return raw
            }

            fun main(System sys) -> void {
                use sys.console
                val ok = readPort("cfg") or panic("unexpected")
                val e1 = describeReadPort("")
                val e2 = describeReadPort("eof")
                val e3 = describeReadPort("bad")
                val p1 = readPortPropagate("cfg") or "none"
                val f1 = readRaw("eof") or "fallback"
                val f2 = readRaw("eof") or {
                    ConsoleOutput.writeLine("blk")
                    "from-blk"
                }
                val maybe = checkNotFound(true) or null
                val c1 = maybe ?: 99
                val c2 = (checkNotFound(false) or null) ?: 99
                val er = earlyOrReturn("eof")
                runStep(false) or panic("step")
                ConsoleOutput.writeLine("{ok}|{e1}|{e2}|{e3}|{p1}|{f1}|{f2}|{c1}|{c2}|{er}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(validSource);
        Assert.Equal("blk\nstep-ok\n8080|missing:empty|eof|bad:abc|8080|fallback|from-blk|99|7|early\n", output);
    }

    [Fact]
    public void NullableSmartCasts_ElvisReturn_And_Panic_CompileAndRun()
    {
        const string source = """
            interface Box {
                fun tag() -> string
            }

            TagBox:Box(string label) {
                fun tag() -> string = label
            }

            fun sumNullable(int? a, double? b, bool? flag, Box? box) -> string {
                if (a is null) return "no-a"
                val bx = box ?: return "no-box"
                if (flag is not null && flag) {
                    val v = b ?: 1.0
                    val total = a + 10
                    val okDouble = v > 1.5
                    return "{bx.tag()}:{total}:{okDouble}"
                }
                return "{bx.tag()}:{a}"
            }

            fun unwrapInt(int? x) -> int = x ?: panic("missing-int")

            fun main(System sys) -> void {
                use sys.console
                val b = TagBox:Box("T")
                val r1 = sumNullable(null, 2.0, true, b)
                val r2 = sumNullable(5, 2.0, true, null)
                val r3 = sumNullable(5, 2.5, true, b)
                val r4 = sumNullable(5, null, false, b)
                val u = unwrapInt(12)
                ConsoleOutput.writeLine("{r1}|{r2}|{r3}|{r4}|{u}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("no-a|no-box|T:15:True|T:5|12\n", output);
    }

    [Fact]
    public void Panic_InOrElse_And_Elvis_ThrowsShardPanicException()
    {
        const string orPanicSource = """
            error Boom
            fun fail() -> int or Boom = Boom
            fun main() -> void {
                val x = fail() or panic("or-boom")
            }
            """;

        var ex1 = ShardTestHarness.CompileAndRunMainExpectingException(orPanicSource, includeStl: false);
        Assert.NotNull(ex1);
        Assert.Equal("ShardPanicException", ex1!.GetType().Name);
        Assert.Equal("or-boom", ex1.Message);

        const string elvisPanicSource = """
            fun getNum(bool ok) -> int? {
                if (ok) return 1
                return null
            }
            fun main() -> void {
                val x = getNum(false) ?: panic("elvis-boom")
            }
            """;

        var ex2 = ShardTestHarness.CompileAndRunMainExpectingException(elvisPanicSource, includeStl: false);
        Assert.NotNull(ex2);
        Assert.Equal("ShardPanicException", ex2!.GetType().Name);
        Assert.Equal("elvis-boom", ex2.Message);
    }

    [Fact]
    public void NestedOr_ShortCircuit_NullableErrorUnion_And_IsNotVariantEarlyExit_CompileAndRun()
    {
        const string source = """
            error IoError {
                Missing(string path)
                Timeout
            }

            fun getNum(string tag) -> int or IoError {
                if (tag == "miss") return Missing("/tmp/x")
                if (tag == "time") return Timeout
                if (tag == "big") return 20
                return 5
            }

            fun findName(int id) -> string? or IoError {
                if (id < 0) return Timeout
                if (id == 0) return null
                return "item-{id}"
            }

            fun addOr(string a, string b) -> int or IoError =
                (getNum(a) or error) + (getNum(b) or error)

            fun nestedHandler(string a, string b) -> int {
                return getNum(a) or {
                    val inner = getNum(b) or 100
                    inner + 1
                }
            }

            fun earlyIsNotVariant(IoError err) -> string {
                if (err is not IoError.Missing) return "not-missing"
                return err.path
            }

            fun elvisStmtCheck(string? s) -> string {
                s ?: return "was-null"
                s ?: panic("unreachable")
                if (s is null) return "was-null"
                return s
            }

            fun main(System sys) -> void {
                use sys.console
                val sum = addOr("big", "ok") or -1
                val nest1 = nestedHandler("miss", "ok")
                val nest2 = nestedHandler("miss", "time")
                var condHit = false
                if ((getNum("big") or 0) > 10 && (getNum("ok") or 0) == 5) {
                    condHit = true
                }
                val n1 = (findName(0) or null) ?: "none"
                val n2 = (findName(3) or null) ?: "none"
                val v1 = getNum("miss") or {
                    val e = error
                    ConsoleOutput.writeLine("early:{earlyIsNotVariant(e)}")
                    0
                }
                val v2 = getNum("time") or {
                    val e = error
                    ConsoleOutput.writeLine("early2:{earlyIsNotVariant(e)}")
                    0
                }
                val es1 = elvisStmtCheck(null)
                val es2 = elvisStmtCheck("hi")
                ConsoleOutput.writeLine("{sum}|{nest1}|{nest2}|{condHit}|{n1}|{n2}|{v1}|{v2}|{es1}|{es2}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("early:/tmp/x\nearly2:not-missing\n25|6|101|True|none|item-3|0|0|was-null|hi\n", output);
    }

    [Fact]
    public void BlockExpr_TrailingPanic_And_VoidSideEffect_InOrElse_CompileAndRun()
    {
        const string intBlockPanicSource = """
            error Boom
            fun fail() -> int or Boom = Boom
            fun main() -> void {
                val x = fail() or {
                    panic("int-blk-boom")
                }
            }
            """;

        var ex1 = ShardTestHarness.CompileAndRunMainExpectingException(intBlockPanicSource, includeStl: false);
        Assert.NotNull(ex1);
        Assert.Equal("ShardPanicException", ex1!.GetType().Name);
        Assert.Equal("int-blk-boom", ex1.Message);

        const string voidBlockPanicSource = """
            error Boom
            fun failVoid() -> void or Boom = Boom
            fun main() -> void {
                failVoid() or {
                    panic("void-blk-boom")
                }
            }
            """;

        var ex2 = ShardTestHarness.CompileAndRunMainExpectingException(voidBlockPanicSource, includeStl: false);
        Assert.NotNull(ex2);
        Assert.Equal("ShardPanicException", ex2!.GetType().Name);
        Assert.Equal("void-blk-boom", ex2.Message);

        const string voidBlockSideEffectSource = """
            error Boom
            fun failVoid(bool fail) -> void or Boom {
                if (fail) return Boom
            }
            fun main(System sys) -> void {
                use sys.console
                failVoid(true) or {
                    ConsoleOutput.writeLine("handled:{error}")
                }
                ConsoleOutput.writeLine("after")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(voidBlockSideEffectSource);
        Assert.Equal("handled:Boom { }\nafter\n", output);
    }

    [Fact]
    public void MutModel_Inner_And_Capabilities_CompileAndRun()
    {
        const string source = """
            interface Counter {
                fun get() -> int
                mut fun inc() -> void
            }

            Simple:Counter(int start) {
                var int value = start
                fun get() -> int = value
                mut fun inc() -> void {
                    value++
                }
            }

            interface Logger {
                fun log(string msg) -> void
                fun last() -> string
            }

            Buffered:Logger inner uses mut Counter c {
                inner var lastMsg = ""
                fun log(string msg) -> void {
                    c.inc()
                    lastMsg = "{c.get()}:{msg}"
                }
                fun last() -> string = lastMsg
            }

            fun step() with mut Counter c -> void {
                c.inc()
            }

            fun main(System sys) -> void {
                use sys.console
                mut val cnt = Simple:Counter(0)
                use cnt
                step()
                use Buffered:Logger()
                Logger.log("hello")
                ConsoleOutput.writeLine(Logger.last())
                ConsoleOutput.writeLine("{cnt.get()}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("2:hello\n2\n", output);
    }

    [Fact]
    public void Stl_StringLibrary_And_StringInstanceMethods_CompileAndRun()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console

                val empty = String::empty()
                val s = "  Hello, Shard!  "
                val trimmed = s.trim()
                val ch = trimmed.charAt(0)
                val rep = String::charRepeated(ch, 3)
                val fromCh = String::fromChar(ch)
                val chars = "ab".toChars()
                val fromChars = String::fromChars(chars)

                val n = String::parseInt("42") ?: 0
                val d = String::parseDouble("3.5") ?: 0.0
                val b = String::parseBool("true") ?: false
                val badN = String::parseInt("nope") ?: -1

                val parts = "a,b,c".split(",")
                val joined = String::join("-", parts)
                val concated = String::concat(parts)

                val idx = trimmed.indexOf("Shard") ?: -1
                val idxFrom = "ababa".indexOfFrom("ba", 2) ?: -1
                val lastIdx = "ababa".lastIndexOf("ba") ?: -1
                val sub = trimmed.substring(7, 5)
                val subFrom = trimmed.substringFrom(7)
                val chOrNull = "hi".charAtOrNull(10)
                val hasNoCh = chOrNull is null

                val paddedL = "7".padLeft(3, ch)
                val paddedR = "7".padRight(3, ch)
                val replaced = "foo bar".replace("bar", "baz")
                val removed = "abcdef".remove(2, 2)
                val inserted = "ad".insert(1, "bc")
                val lines = "x\ny\r\nz".splitLines()
                val splitCh = "p:q".splitChar(trimmed.charAt(6))

                val hasShard = trimmed.contains("Shard")
                val startsHello = trimmed.startsWith("Hello")
                val endsBang = trimmed.endsWith("!")
                val joinedLines = String::join("|", lines)
                val joinedSplitCh = String::join(";", splitCh)
                val isNullEmp = String::isNullOrEmpty(null)
                val isNullBlk = String::isNullOrBlank("  ")
                val cmpOk = String::compare("a", "b") < 0
                val eqIgn = String::equalsIgnoreCase("Abc", "aBC")

                ConsoleOutput.writeLine("{empty.isEmpty()},{s.isBlank()},{empty.length()}")
                ConsoleOutput.writeLine("{rep},{fromCh},{fromChars}")
                ConsoleOutput.writeLine("{String::fromInt(n)},{String::fromDouble(d)},{String::fromBool(b)},{badN}")
                ConsoleOutput.writeLine("{joined},{concated}")
                ConsoleOutput.writeLine("{trimmed.toLower()},{trimmed.toUpper()},{s.trimStart().length()},{s.trimEnd().length()}")
                ConsoleOutput.writeLine("{hasShard},{startsHello},{endsBang}")
                ConsoleOutput.writeLine("{idx},{idxFrom},{lastIdx},{sub},{subFrom},{hasNoCh}")
                ConsoleOutput.writeLine("{paddedL},{paddedR},{replaced},{removed},{inserted}")
                ConsoleOutput.writeLine("{joinedLines},{joinedSplitCh}")
                ConsoleOutput.writeLine("{isNullEmp},{isNullBlk},{cmpOk},{eqIgn}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal(
            "True,False,0\n" +
            "HHH,H,ab\n" +
            "42,3.5,true,-1\n" +
            "a-b-c,abc\n" +
            "hello, shard!,HELLO, SHARD!,15,15\n" +
            "True,True,True\n" +
            "7,3,3,Shard,Shard!,True\n" +
            "HH7,7HH,foo baz,abef,abcd\n" +
            "x|y|z,p:q\n" +
            "True,True,True,True\n",
            output);
    }

    [Fact]
    public void UserStringSnippet_WithList_CompileAndRun()
    {
        const string source = """
            fun main(System sys) {
                use sys.console
                val n = String::parseInt("42") ?: 0
                val text = String::fromInt(n)
                mut val parts = ["a", "a"]
                parts.set(1, "b")
                val joined = String::join(", ", parts)
                Console.writeLine(text)
                Console.writeLine(joined)
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("42\na, b\n", output);
    }

    [Fact]
    public void Generics_Interface_Data_Impl_And_Constraints_CompileAndRun()
    {
        const string source = """
            interface Printable {
                fun format() -> string
            }

            Tag:Printable(string label) {
                fun format() -> string = "[{label}]"
            }

            data Pair<A, B> {
                A first
                B second
            }

            interface Box<T:Printable> {
                fun read() -> T
                fun describe() -> string
            }

            Holder<T:Printable>:Box<T>(T item) {
                fun read() -> T = item
                fun describe() -> string = item.format()
            }

            fun render<T:Printable>(T value) -> string = value.format()

            fun main(System sys) -> void {
                use sys.console
                val p = Pair<int, string>::{ first = 7, second = "shard" }
                val tag = Tag:Printable("ok")
                val box = Holder<Printable>:Box<Printable>(tag)
                ConsoleOutput.writeLine("{p.first}:{p.second}:{box.describe()}:{render(tag)}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("7:shard:[ok]:[ok]\n", output);
    }

    [Fact]
    public void CustomLibrary_LibraryInterface_Delegation_And_WithCapabilities_CompileAndRun()
    {
        const string source = """
            library interface MathOps {
                fun add(int a, int b) -> int
                fun mul(int a, int b) -> int
            }

            library Base:MathOps {
                fun add(int a, int b) -> int = a + b
                fun mul(int a, int b) -> int = a * b
            }

            library Fast:MathOps {
                by Base:MathOps
                fun mul(int a, int b) -> int = a * b + 1
            }

            library Reporter {
                fun logSum(int a, int b) with ConsoleOutput -> void {
                    val s = Fast:MathOps::add(a, b)
                    select Fast:MathOps
                    ConsoleOutput.writeLine("sum={s},mul={MathOps::mul(a, b)}")
                }
            }

            fun main(System sys) -> void {
                use sys.console
                Reporter::logSum(3, 4)
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("sum=7,mul=13\n", output);
    }

    [Fact]
    public void Stl_RawArrays_And_RawArray_CompileAndRun()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console

                mut val nums = RawArray::alloc<int>(3)
                nums.set(0, 10)
                nums.set(2, 30)
                val n0 = nums.get(0) ?: -1
                val n1IsNull = nums.get(1) is null
                val n2 = nums.get(2) ?: -1

                mut val src = RawArray::filled(2, "ok")
                mut val dst = RawArray::filled<string>(3, "init")
                val roSrc = src
                RawArray::copy(roSrc, 0, dst, 1, 2)

                ConsoleOutput.writeLine("{nums.length()}:{n0}:{n1IsNull}:{n2}")
                ConsoleOutput.writeLine("{dst.length()}:{dst.get(0)}:{dst.get(1)}:{dst.get(2)}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("3:10:True:30\n3:init:ok:ok\n", output);
    }

    [Fact]
    public void CharLiterals_DataInitializers_LibraryFields_ImplGenerics_And_ForInString_CompileAndRun()
    {
        const string source = """
            interface ConsoleInput { fun readLine() -> string }
            interface ConsoleOutput { fun writeLine(string str) -> void }
            interface Console : ConsoleInput, ConsoleOutput
            interface Clock { fun now() -> int }
            interface System { Console console; Clock clock }
            library String { fun fromChar(char c) -> string = "DONE BY COMPILER" }

            error CharError {
                BadChar(char ch)
            }

            data Config {
                string name
                int retries = 3
            }

            library CounterLib {
                int baseVal = 10
                fun addBase(int x) -> int = baseVal + x
            }

            library interface EmitLib {
                fun emit(string msg) with ConsoleOutput -> void
            }

            library Console:EmitLib {
                fun emit(string msg) with ConsoleOutput out -> void {
                    out.writeLine(msg)
                }
            }

            interface Box<T> {
                fun read() -> T
            }

            Holder<T>:Box<T>(T item) {
                fun read() -> T = item
            }

            fun identity<T>(T value) -> T = value

            fun parseUpperChar(char c) -> char or CharError {
                if (c == 'x') return BadChar(c)
                return c
            }

            fun main(System sys) -> void {
                use sys.console
                val cfg = Config::{ name = "ok" }
                val c = parseUpperChar('a') or '?'
                var letters = ""
                for (ch in "ab") {
                    letters += String::fromChar(ch)
                }
                val direct = Holder<int>:Box<int>(7).read()
                val explicitId = identity<int>(42)
                Console:EmitLib::emit("{cfg.name}:{cfg.retries}:{c}:{letters}:{CounterLib::addBase(5)}:{direct}:{explicitId}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source, includeStl: false);
        Assert.Equal("ok:3:a:ab:15:7:42\n", output);
    }

    [Fact]
    public void Lambdas_And_FunctionTypes_CompileAndRun()
    {
        const string source = """
            interface ConsoleInput { fun readLine() -> string }
            interface ConsoleOutput { fun writeLine(string str) -> void }
            interface Console : ConsoleInput, ConsoleOutput
            interface Clock { fun now() -> int }
            interface System { Console console; Clock clock }

            data Formatter {
                (int) -> string format
            }

            fun apply(int x, (int) -> int fn) -> int = fn(x)

            fun transform<T, R>(T value, (T) -> R fn) -> R = fn(value)

            fun maybeApply(int x, ((int) -> int)? fn) -> int {
                if (fn is not null) {
                    return fn(x)
                }
                return x
            }

            fun main(System sys) -> void {
                use sys.console

                val (int) -> int inc = { x -> x + 1 }
                val mul2 = { int x -> x * 2 }
                val (int, int) -> int addFn = { a, b -> a + b }
                val () -> int seven = { -> 7 }
                val () -> void logHi = {
                    ConsoleOutput.writeLine("hi-from-lambda")
                }

                val r1 = apply(10) { x -> x + 5 }
                val r2 = transform(5) { x -> x * 3 }
                val fmt = Formatter::{ format = { n -> "n={n}" } }
                val multi = apply(4) { x ->
                    var acc = x
                    if (acc > 2) {
                        acc = acc + 10
                    }
                    return acc
                }

                logHi()
                ConsoleOutput.writeLine("{inc(3)}:{mul2(6)}:{addFn(2, 5)}:{seven()}:{r1}:{r2}:{fmt.format(9)}:{multi}:{maybeApply(8, null)}:{maybeApply(8, inc)}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source, includeStl: false);
        Assert.Equal("hi-from-lambda\n4:12:7:7:15:15:n=9:14:8:9\n", output);
    }

    [Fact]
    public void SameNamedInterfaceAndLibrary_DisambiguatedByOperator_And_ListOf_WithArrayLiterals_WorkEndToEnd()
    {
        const string source = """
            interface Greeter {
                fun greet(string target) -> string
            }

            library Greeter {
                fun hello(string target) -> string = "lib:{target}"
            }

            DiGreeter:Greeter(string prefix) {
                fun greet(string target) -> string = "{prefix}:{target}"
            }

            fun callDi() with Greeter -> string = Greeter.greet("world")

            fun acceptList(mut List<int> list) -> int {
                list.add(99)
                return list.size()
            }

            fun main(System sys) -> void {
                use sys.console
                use DiGreeter:Greeter("di")

                val fromDi = Greeter.greet("shard")
                val fromWith = callDi()
                val fromLib = Greeter::hello("shard")

                mut List<int> emptyFromExpected = []
                mut val nums = [10, 20, 30]
                nums.add(40)
                val emptyCount = acceptList([])
                val filledCount = acceptList([1, 2])

                RawArray<string> roArr = ["a", "b"]
                RawArray<int> emptyArr = []

                Console.writeLine("{fromDi}|{fromWith}|{fromLib}")
                Console.writeLine("{emptyFromExpected.size()}:{nums.size()}:{nums[0]}:{nums[3]}:{emptyCount}:{filledCount}")
                Console.writeLine("{roArr.length()}:{roArr.get(1)}:{emptyArr.length()}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("di:shard|di:world|lib:shard\n0:4:10:40:1:3\n2:b:0\n", output);

        var bad = ShardTestHarness.CompileSingle("""
            interface OnlyIface { fun ping() -> int }
            fun bad() -> void {
                val x = []
                val y = [1, "str"]
                val z = OnlyIface::ping()
            }
            """);
        var errors = bad.Diagnostics.Where(d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error).Select(d => d.Message).ToList();
        Assert.Contains(errors, m => m.Contains("empty list literal"));
        Assert.Contains(errors, m => m.Contains("Incompatible element types"));
        Assert.Contains(errors, m => m.Contains("Unknown library 'OnlyIface'"));
    }

    [Fact]
    public void AmbientCompilerCapability_ArgumentNamesExpressionsAndLexicalOverrides_WorkEndToEnd()
    {
        const string source = """
            data Box {
                int value
            }

            interface Inspector {
                fun inspect(int a, int b) -> string
            }

            DefaultInspector:Inspector {
                fun inspect(int a, int b) -> string {
                    return "{Compiler.getMyArgumentName(0)}={Compiler.getMyArgumentExpression(0)}|{Compiler.getMyArgumentName(1)}={Compiler.getMyArgumentExpression(1)}|oob={Compiler.getMyArgumentExpression(5)}"
                }
            }

            fun inner(int v) -> string = Compiler.getMyArgumentExpression(0)

            fun outer(string s) -> string {
                val myExpr = Compiler.getMyArgumentExpression(0)
                val empty = noArgs()
                return "{myExpr}/{empty}"
            }

            fun noArgs() -> string = Compiler.getMyArgumentExpression(0)

            fun callWithCompiler(int x) with Compiler -> string = Compiler.getMyArgumentExpression(0)

            fun main(System sys) -> void {
                use sys.console
                val count = 7
                val b = Box::{ value = 10 }
                val insp = DefaultInspector:Inspector()

                val r1 = insp.inspect(count, b.value + 1)
                val r2 = insp.inspect(b.value, count)
                val r3 = outer(inner(1 + 2))

                var string overridden = ""
                var string ambientKept = ""
                {
                    use Compiler {
                        fun getMyArgumentName(int argumentNo) -> string = "custom-name"
                        fun getMyArgumentExpression(int argumentNo) -> string = "custom-expr"
                        fun getType<T>() -> Type = panic("not implemented")
                    }
                    overridden = callWithCompiler(123)
                    ambientKept = inner(456)
                }

                Console.writeLine(r1)
                Console.writeLine(r2)
                Console.writeLine(r3)
                Console.writeLine("{overridden}|{ambientKept}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal(
            "count=count|=b.value + 1|oob=\n" +
            "value=b.value|count=count|oob=\n" +
            "inner(1 + 2)/\n" +
            "custom-expr|456\n",
            output);

        var revoked = ShardTestHarness.CompileSingle("""
            fun bad() -> string {
                revoke Compiler
                return Compiler.getMyArgumentExpression(0)
            }
            """);
        Assert.Contains(revoked.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error && d.Message.Contains("Compiler"));
    }

    [Fact]
    public void TopLevelUseLibrary_And_ImplLibrary_AllowUnqualifiedCallsScopedToFile()
    {
        var files = new Shard.Compiler.Pipeline.SourceFile[]
        {
            new("math/ops.shard", """
                library interface MathOps {
                    fun add(int a, int b) -> int
                    fun mul(int a, int b) -> int
                }

                library Base:MathOps {
                    fun add(int a, int b) -> int = a + b
                    fun mul(int a, int b) -> int = a * b
                }

                library Fast:MathOps {
                    by Base:MathOps
                    fun mul(int a, int b) -> int = a * b + 1
                }
                """),
            new("app/helper.shard", """
                import stl/collections
                import math/ops
                use List
                use Base:MathOps

                fun helperCalc() -> int {
                    val emptyList = empty<int>()
                    return mul(3, 4) + emptyList.size()
                }
                """),
            new("app/main.shard", """
                import stl/system/*
                import stl/collections
                import stl/string
                import math/ops
                import app/helper

                use List
                use String
                use Fast:MathOps

                fun main(System sys) -> void {
                    use sys.console
                    mut val xs = empty<int>()
                    xs.add(10)
                    xs.add(20)
                    val ys = List::empty<int>()
                    val s = fromInt(mul(3, 4) + add(1, 2))
                    Console.writeLine("{xs.size()}:{ys.size()}:{s}:{helperCalc()}")
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal("2:0:16:12\n", output);

        var badProject = ShardTestHarness.CompileProject(
        [
            new("math/ops.shard", """
                library interface MathOps { fun add(int a, int b) -> int }
                library Fast:MathOps { fun add(int a, int b) -> int = a + b }
                """),
            new("a.shard", """
                library A { fun dup() -> int = 1 }
                library B { fun dup() -> int = 2 }
                """),
            new("main.shard", """
                import stl/collections
                import math/ops
                import a

                use List
                use Set
                use MathOps
                use MissingLib
                use A
                use B

                fun main() -> void {
                    val x = empty<int>()
                    val y = dup()
                }
                """)
        ]);
        var errors = badProject.Diagnostics
            .Where(d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error)
            .Select(d => d.Message)
            .ToList();
        Assert.Contains(errors, m => m.Contains("Cannot 'use' library interface 'MathOps' directly at top level"));
        Assert.Contains(errors, m => m.Contains("Unknown library 'MissingLib'"));
        Assert.Contains(errors, m => m.Contains("Ambiguous library function 'empty'"));
        Assert.Contains(errors, m => m.Contains("Ambiguous library function 'dup'"));
    }

    [Fact]
    public void OverloadResolution_TopDownOrder_LibraryInterfacePriority_Mangling_And_DeferredArgs()
    {
        var files = new Shard.Compiler.Pipeline.SourceFile[]
        {
            new("overloads.shard", """
                import stl/system/*
                import stl/collections
                import stl/reflection

                interface TagA { fun tagA() -> string }
                interface TagB { fun tagB() -> string }
                OnlyA:TagA { fun tagA() -> string = "A" }
                OnlyB:TagB { fun tagB() -> string = "B" }

                interface Formatter {
                    fun fmt(mut List<int> xs) -> string
                    fun fmt(List<int> xs) -> string
                    fun fmt(int? x) -> string
                }
                interface DerivedFormatter : Formatter {
                    fun fmt(string s) -> string
                    fun fmt<T: TagA>(T v) -> string
                    fun fmt<T: TagB>(T v) -> string
                }
                Default:DerivedFormatter {
                    fun fmt(string s) -> string = "str:{s}"
                    fun fmt<T: TagA>(T v) -> string = "tagA:{v.tagA()}"
                    fun fmt<T: TagB>(T v) -> string = "tagB:{v.tagB()}"
                    fun fmt(int? x) -> string = "nullint"
                    fun fmt(List<int> xs) -> string = "ro:{xs.size()}"
                    fun fmt(mut List<int> xs) -> string = "mut:{xs.size()}"
                }

                // Library interface defines overload priority (even when implementation reverses declaration order or delegates)
                library interface SmartPrinter {
                    fun show(int x) -> string
                    fun show<T>(T x) with Display<T> -> string
                }
                library Base:SmartPrinter {
                    fun show<T>(T x) with Display<T> -> string = "generic:{x}"
                    fun show(int x) -> string = "int:{x}"
                }
                library Custom:SmartPrinter {
                    by Base:SmartPrinter
                    fun show(int x) -> string = "custom-int:{x}"
                }

                library ExpectDsl {
                    fun check<V, T: Collection<V>>(T col) with Display<V> -> string = "coll:{Compiler.getMyArgumentExpression(0)}:{col.size()}"
                    fun check<T>(T val_) with Display<T> -> string = "gen:{Compiler.getMyArgumentExpression(0)}:{val_}"
                }

                library DisjointA { fun pick(int x) -> string = "A:{x}" }
                library DisjointB { fun pick(string s) -> string = "B:{s}" }

                use ExpectDsl
                use DisjointA
                use DisjointB

                // Top-level overloads with same erased C# arity (mut vs readonly, different constraints, T vs T?)
                fun describe<T: TagA>(T x) -> string = "topA:{x.tagA()}"
                fun describe<T: TagB>(T x) -> string = "topB:{x.tagB()}"
                fun describe(mut List<int> xs) -> string = "topMut"
                fun describe(List<int> xs) -> string = "topRo"

                fun applyDeferred(int x) -> string = "d-int:{x}"
                fun applyDeferred(RawArray<int> arr) -> string = "d-arr:{arr.length()}"
                fun applyDeferred((int) -> int f) -> string = "d-fn:{f(10)}"

                fun main(System sys) -> void {
                    use sys.console

                    mut val mList = [1, 2]
                    val List<int> roList = [3, 4, 5]
                    val a = OnlyA:TagA()
                    val b = OnlyB:TagB()

                    // Local function overloads
                    fun localFn(int x) -> string = "loc-int:{x}"
                    fun localFn(string s) -> string = "loc-str:{s}"

                    // Top-down matching on top-level & local overloads
                    Console.writeLine("{describe(a)}|{describe(b)}|{describe(mList)}|{describe(roList)}")
                    Console.writeLine("{localFn(7)}|{localFn("ok")}")

                    // Library interface priority & `by` delegation
                    select Base:SmartPrinter
                    val baseRes = "{SmartPrinter::show(5)}|{SmartPrinter::show("hi")}"
                    val customRes = "{Custom:SmartPrinter::show(5)}|{Custom:SmartPrinter::show("hi")}"
                    Console.writeLine("{baseRes}|{customRes}")

                    // Inherited + overloaded interface & anonymous use override
                    val DerivedFormatter df = Default:DerivedFormatter()
                    Console.writeLine("{df.fmt(mList)}|{df.fmt(roList)}|{df.fmt(null)}|{df.fmt("z")}|{df.fmt(a)}|{df.fmt(b)}")

                    use Formatter {
                        fun fmt(mut List<int> xs) -> string = "anon-mut"
                        fun fmt(List<int> xs) -> string = "anon-ro"
                        fun fmt(int? x) -> string = "anon-null"
                    }
                    Console.writeLine("{Formatter.fmt(mList)}|{Formatter.fmt(roList)}")

                    // Auto-inferred V from T: Collection<V> in overloaded ExpectDsl.check
                    Console.writeLine("{check(mList)}|{check(42)}")

                    // Disjoint overloads across multiple top-level `use` libraries
                    Console.writeLine("{pick(9)}|{pick("hey")}")

                    // Deferred args (`[]` and lambda) picking matching overload
                    Console.writeLine("{applyDeferred([])}|{applyDeferred({ x -> x + 1 })}")
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal(
            "topA:A|topB:B|topMut|topRo\n" +
            "loc-int:7|loc-str:ok\n" +
            "int:5|generic:hi|custom-int:5|generic:hi\n" +
            "mut:2|ro:3|nullint|str:z|tagA:A|tagB:B\n" +
            "anon-mut|anon-ro\n" +
            "coll:mList:2|gen:42:42\n" +
            "A:9|B:hey\n" +
            "d-arr:0|d-fn:11\n",
            output);
    }

    [Fact]
    public void OverloadResolution_ConstraintInference_Diamond_OuterTypeParam_And_Diagnostics()
    {
        // 1. Constraint inference through outer constrained type param & diamond inheritance
        string okOutput = ShardTestHarness.CompileAndRunMain("""
            interface Wrapper<V> {
                fun unwrap() -> V
            }
            interface LeftWrap<V> : Wrapper<V> {}
            interface RightWrap<V> : Wrapper<V> {}
            interface Diamond<V> : LeftWrap<V>, RightWrap<V> {}
            Box<V>:Diamond<V>(V item) {
                fun unwrap() -> V = item
            }

            fun extract<V, T: Wrapper<V>>(T w) with Display<V> -> string = "v={w.unwrap()}"

            fun forward<L: List<int>>(L xs) -> string {
                return extractCollectionSize(xs)
            }
            fun extractCollectionSize<V, T: Collection<V>>(T col) with Display<V> -> string = "len={col.size()}"

            fun main(System sys) -> void {
                use sys.console
                val Diamond<string> d = Box<string>:Diamond<string>("diamond")
                val xs = [10, 20, 30]
                Console.writeLine("{extract(d)}|{forward(xs)}")
            }
            """);
        Assert.Equal("v=diamond|len=3\n", okOutput);

        // 2. Duplicate signature error, shadowing warnings, cross-file error, and missing overload error
        var diagResult = ShardTestHarness.CompileProject(
        [
            new("a.shard", """
                fun crossFile(int x) -> int = x

                fun dup(int x) -> int = x
                fun dup(int y) -> int = y + 1

                fun shadowed<T>(T x) -> int = 1
                fun shadowed(int x) -> int = 2

                library Lib {
                    fun m(int? x) -> int = 1
                    fun m(int x) -> int = 2
                }

                interface Iface {
                    fun f(mut List<int> xs) -> int
                    fun f(List<int> xs) -> int
                }

                fun badCall() -> void {
                    dup(1)
                    Lib::m(1)
                    crossFile(1)
                    val x = dup("bad", true)
                }
                """),
            new("b.shard", """
                fun crossFile(string s) -> int = 0
                """)
        ]);

        var errors = diagResult.Diagnostics
            .Where(d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error)
            .Select(d => d.Message)
            .ToList();
        var warnings = diagResult.Diagnostics
            .Where(d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Warning)
            .Select(d => d.Message)
            .ToList();

        Assert.Contains(errors, m => m.Contains("Duplicate overload 'dup(int)'"));
        Assert.Contains(errors, m => m.Contains("Duplicate function 'crossFile'"));
        Assert.Contains(errors, m => m.Contains("No matching overload for 'dup'"));
        Assert.Contains(warnings, m => m.Contains("shadowed") && m.Contains("shadowed(int)"));
        Assert.Contains(warnings, m => m.Contains("shadowed") && m.Contains("m(int)"));
        Assert.DoesNotContain(warnings, m => m.Contains("f(List<int>)"));
    }

    [Fact]
    public void StringListMethods_InMultiFileProject_And_AnonImplReturnInsideTest_Work()
    {
        string projectOutput = ShardTestHarness.CompileAndRunProject(
        [
            new("main.shard", """
                import stl/system
                import stl/collections
                import stl/string

                fun main(System sys) {
                    use sys.console
                    val parts = "a|b|c".splitChar('|')
                    val chars = "xy".toChars()
                    val rebuilt = String::fromChars(chars)
                    val joined = String::join(", ", parts)
                    Console.writeLine("{parts.size()}:{rebuilt}:{joined}")
                }
                """)
        ]);
        Assert.Equal("3:xy:a, b, c\n", projectOutput);

        const string testSource = """
            interface Worker {
                mut fun run(int x) -> string
            }

            fun invokeWorker(int x) with mut Worker -> string = Worker.run(x)

            test "AnonImpl inside test" {
                test "allows return statement inside method body" {
                    use Worker {
                        inner var int calls = 0
                        mut fun run(int x) -> string {
                            calls++
                            return "call-{calls}-{x}"
                        }
                    }

                    val res = invokeWorker(42)
                    if (res != "call-1-42") panic("unexpected: {res}")
                }
            }
            """;

        var (exitCode, testOutput) = ShardTestHarness.CompileAndRunTests(testSource);
        Assert.Equal(0, exitCode);
        Assert.Contains("1 passed, 0 failed", testOutput);
    }

    [Fact]
    public void String_Get_And_Indexing_CompileAndRun_And_ValidateSemantics()
    {
        const string source = """
            fun firstAndLast(string s) -> string = "{s[0]}{s.get(s.length() - 1)}"

            fun main(System sys) -> void {
                use sys.console
                val s = "hello"
                val a = s[1]
                val b = s.get(4)
                val c = "world"[0]
                val d = firstAndLast(s)
                Console.writeLine("{a}|{b}|{c}|{d}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("e|o|w|ho\n", output);

        var badAssign = ShardTestHarness.CompileSingle("""
            fun f(string s) -> void {
                s[0] = 'x'
            }
            """);
        Assert.Contains(badAssign.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);

        var badInc = ShardTestHarness.CompileSingle("""
            fun f(string s) -> void {
                s[0]++
            }
            """);
        Assert.Contains(badInc.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);

        var badKey = ShardTestHarness.CompileSingle("""
            fun f(string s) -> char = s["0"]
            """);
        Assert.Contains(badKey.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);

        var badNullable = ShardTestHarness.CompileSingle("""
            fun f(string? s) -> char = s[0]
            """);
        Assert.Contains(badNullable.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);
    }

    [Fact]
    public void This_Keyword_In_Named_Generic_And_Anonymous_Impls_Works_And_EnforcesMutability()
    {
        const string source = """
            interface Counter {
                fun get() -> int
                mut fun add(int count) -> Counter
                fun selfRef() -> Counter
            }

            Simple:Counter(int initial) {
                var int count = initial

                fun get() -> int = this.count

                mut fun add(int count) -> Counter {
                    this.count = this.count + count
                    return this
                }

                fun selfRef() -> Counter = this
            }

            interface Named {
                fun value() -> string
            }

            Collision:Named(string label) {
                val string value = label
                fun value() -> string = this.value
            }

            interface Box<T> {
                fun item() -> T
                fun me() -> Box<T>
            }

            Cell<T>:Box<T>(T initial) {
                val T current = initial
                fun item() -> T = this.current
                fun me() -> Box<T> = this
            }

            fun main(System sys) -> void {
                use sys.console
                mut val c = Simple:Counter(10)
                val same = c.selfRef() === c
                val after = c.add(5).get()
                val col = Collision:Named("ok").value()
                val box = Cell<int>:Box<int>(7)
                val boxSame = box.me() === box
                val anon = Named {
                    val string v = "anon"
                    fun value() -> string = this.v
                }
                Console.writeLine("{same}|{after}|{col}|{box.item()}|{boxSame}|{anon.value()}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("True|15|ok|7|True|anon\n", output);

        var outsideImpl = ShardTestHarness.CompileSingle("fun f() -> int = this");
        Assert.Contains(outsideImpl.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);

        var mutInReadOnly = ShardTestHarness.CompileSingle("""
            interface I { fun f() -> void }
            Impl:I {
                var int x = 0
                fun f() -> void { this.x = 1 }
            }
            """);
        Assert.Contains(mutInReadOnly.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);

        var reassignThis = ShardTestHarness.CompileSingle("""
            interface I { mut fun f(I other) -> void }
            Impl:I {
                mut fun f(I other) -> void { this = other }
            }
            """);
        Assert.Contains(reassignThis.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);

        var mutValField = ShardTestHarness.CompileSingle("""
            interface I { mut fun f() -> void }
            Impl:I {
                val int x = 0
                mut fun f() -> void { this.x = 1 }
            }
            """);
        Assert.Contains(mutValField.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);

        var callMutOnReadOnlyThis = ShardTestHarness.CompileSingle("""
            interface I {
                mut fun bump() -> void
                fun f() -> void
            }
            Impl:I {
                mut fun bump() -> void { }
                fun f() -> void { this.bump() }
            }
            """);
        Assert.Contains(callMutOnReadOnlyThis.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);
    }

    [Fact]
    public void Compiler_Reflection_GetType_And_Instantiate_Data_And_Impl()
    {
        const string source = """
            data Tag {
                string label
            }

            data User {
                string name
                var int age
                mut val Tag tag
            }

            interface Greeter {
                fun greet() -> string
            }

            Friendly:Greeter(string who, int times) {
                fun greet() -> string = "{who}:{times}"
            }

            fun inspect() with Compiler -> string {
                val userType = Compiler.getType<User>()
                val greeterType = Compiler.getType<Greeter>()
                val friendlyType = Compiler.getType<Friendly:Greeter>()
                val intType = Compiler.getType<int>()

                val sameRef = Compiler.getType<int>() === intType
                val checks = "{userType.isDataType()}|{userType.isInterfaceType()}|{greeterType.isInterfaceType()}|{friendlyType.isImplementationType()}|{intType.isDataType()}|{sameRef}"

                val createdUser = userType.asDataType().instantiate<User>(PropertyValueProvider {
                    fun provideValue<T>(DataProperty prop) -> T {
                        if (prop.name() == "name" && prop.isReferenceConst() && !prop.isMutable()) {
                            return ("Alice" as T)
                        }
                        if (prop.name() == "age" && !prop.isReferenceConst() && !prop.isMutable() && prop.type() === Compiler.getType<int>()) {
                            return (30 as T)
                        }
                        if (prop.name() == "role") {
                            return panic("unexpected role")
                        }
                        if (prop.name() == "tag" && prop.isReferenceConst() && prop.isMutable() && prop.type() === Compiler.getType<Tag>()) {
                            return (Tag::{ label = "admin" } as T)
                        }
                        return panic("unexpected prop: {prop.name()}")
                    }
                })

                val createdGreeter = friendlyType.asImplementationType().instantiate<Greeter>(ParameterValueProvider {
                    fun provideValue<T>(Parameter param) -> T {
                        if (param.name() == "who") return ("Bob" as T)
                        if (param.name() == "times") return (3 as T)
                        return panic("unexpected param: {param.name()}")
                    }
                })

                return "{checks}|{createdUser.name}:{createdUser.age}:{createdUser.tag.label}|{createdGreeter.greet()}"
            }

            fun main(System sys) -> void {
                use sys.console
                Console.writeLine(inspect())
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("True|False|True|True|False|True|Alice:30:admin|Bob:3\n", output);
    }

    [Fact]
    public void AnonImpl_Inside_LibraryMethod_CanCall_EnclosingLibraryGenericMethods()
    {
        const string source = """
            data Box {
                string label
            }

            library Factory {
                fun make<U>(string key) -> U {
                    if (Compiler.getType<U>() === Compiler.getType<string>()) {
                        return ("val:{key}" as U)
                    }
                    return panic("unsupported")
                }

                fun build<T>(string key) -> T {
                    val tp = Compiler.getType<T>()
                    return tp.asDataType().instantiate<T>(PropertyValueProvider {
                        fun provideValue<U>(DataProperty prop) -> U {
                            return make<U>("{key}:{prop.name()}")
                        }
                    })
                }

                fun buildBox(string key) -> Box {
                    return build<Box>(key)
                }
            }

            fun main(System sys) -> void {
                use sys.console
                val b = Factory::buildBox("root")
                Console.writeLine(b.label)
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("val:root:label\n", output);
    }
}
