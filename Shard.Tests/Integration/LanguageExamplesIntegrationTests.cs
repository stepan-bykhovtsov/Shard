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
    public void UserStringSnippet_WithRawArray_CompileAndRun()
    {
        const string source = """
            fun main(System sys) {
                use sys.console
                val n = String::parseInt("42") ?: 0
                val text = String::fromInt(n)
                mut val parts = RawArrays::filled(2, "a")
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

                mut val nums = RawArrays::alloc<int>(3)
                nums.set(0, 10)
                nums.set(2, 30)
                val n0 = nums.get(0) ?: -1
                val n1IsNull = nums.get(1) is null
                val n2 = nums.get(2) ?: -1

                mut val src = RawArrays::filled(2, "ok")
                mut val dst = RawArrays::filled<string>(3, "init")
                val roSrc = src
                RawArrays::copy(roSrc, 0, dst, 1, 2)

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
}
