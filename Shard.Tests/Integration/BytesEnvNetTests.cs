using System.Diagnostics;
using System.Text;
using Shard.Cli;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

[Collection("ConsoleCapture")]
public sealed class BytesEnvNetTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "shard-bytes-env-net-tests", Guid.NewGuid().ToString("N"));
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public BytesEnvNetTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void Bytes_Slice_Endian_Utf8_And_ByteBuffer_DrainFreeze()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console
                use sys.threads
                use sys.cancellation

                // Basic UTF-8 + slice + indexOfBytes (\r\n\r\n)
                val req = Bytes::fromUtf8("GET / HTTP/1.1\r\nHost: x\r\n\r\nBODY")
                val sep = Bytes::fromUtf8("\r\n\r\n")
                val sepIdx = req.indexOfBytes(sep, 0) ?: -1
                val header = req.slice(0, sepIdx)
                val body = req.sliceFrom(sepIdx + 4)
                val headerStr = header.toUtf8() or panic("header utf8 failed")
                val bodyStr = body.toUtf8() or panic("body utf8 failed")
                ConsoleOutput.writeLine("sep={sepIdx} body={bodyStr} start={req.startsWith(Bytes::fromUtf8("GET"))} end={body.endsWith(Bytes::fromUtf8("DY"))}")
                ConsoleOutput.writeLine("h0={header[0]} h1={header.getOrNull(1) ?: panic("h1")} hasR={req.indexOf(13.toByte() ?: panic("b"), 0) ?: -1}")

                // Endian round-trip via ByteBuffer
                mut val bb = ByteBuffer::withCapacity(32)
                val v16 = 4660.toUInt16() ?: panic("u16")
                val v32 = 305419896.toUInt32() ?: panic("u32")
                val v64 = 81985529216486895.toUInt64() ?: panic("u64")
                bb.appendUInt16BE(v16)      // 0x1234
                bb.appendUInt16LE(v16)
                bb.appendUInt32BE(v32)      // 0x12345678
                bb.appendUInt32LE(v32)
                bb.appendUInt64BE(v64)      // 0x0123456789abcdef
                bb.appendUInt64LE(v64)
                val endBytes = bb.freeze()
                ConsoleOutput.writeLine("afterFreeze={bb.length()}")
                ConsoleOutput.writeLine("u16={endBytes.readUInt16BE(0) ?: panic("r")},{endBytes.readUInt16LE(2) ?: panic("r")}")
                ConsoleOutput.writeLine("u32={endBytes.readUInt32BE(4) ?: panic("r")},{endBytes.readUInt32LE(8) ?: panic("r")}")
                ConsoleOutput.writeLine("u64={endBytes.readUInt64BE(12) ?: panic("r")},{endBytes.readUInt64LE(20) ?: panic("r")}")
                ConsoleOutput.writeLine("oob={endBytes.readUInt16BE(27) is null}")

                // Hex + invalid UTF-8 + lossy UTF-8 + ByteBuffer drainPrefix
                val validUtf8 = Bytes::fromUtf8("Привет 🌍")
                val validStr = validUtf8.toUtf8() or panic("unicode utf8 failed")
                ConsoleOutput.writeLine("uni={validStr}")

                val bad = Bytes::fromHex("4142ff43") ?: panic("fromHex failed")
                var errOff = -1
                val badRes = bad.toUtf8() or {
                    match (error) {
                        Utf8Error.InvalidSequence(byteOffset) -> { errOff = byteOffset }
                    }
                    ""
                }
                ConsoleOutput.writeLine("badOff={errOff} hex={bad.toHex()} lossyLen={bad.toUtf8Lossy().length()}")
                val oddHex = Bytes::fromHex("abc")
                ConsoleOutput.writeLine("oddNull={oddHex is null}")

                mut val frame = ByteBuffer::empty()
                frame.appendUtf8("line1\r\nline2\r\n")
                val crlf = Bytes::fromUtf8("\r\n")
                val f1Idx = frame.indexOfBytes(crlf, 0) ?: -1
                val p1 = frame.drainPrefix(f1Idx + 2)
                val p2 = frame.toBytes()
                val s1 = p1.toUtf8() or panic("p1")
                val s2 = p2.toUtf8() or panic("p2")
                ConsoleOutput.writeLine("drain={s1.trim()}|{s2.trim()}")

                // Ambient Eq, Hash, Ord, Display
                val a1 = Bytes::fromUtf8("alpha")
                val a2 = Bytes::fromUtf8("alpha")
                val b1 = Bytes::fromUtf8("beta")
                ConsoleOutput.writeLine("eq={a1 == a2} ne={a1 != b1} ord={Ord<Bytes>.compare(a1, b1) < 0} hashEq={Hash<Bytes>.hash(a1) == Hash<Bytes>.hash(a2)}")
                ConsoleOutput.writeLine("disp={Display<Bytes>.display(a1)}")

                // Zero-copy transfer across OS thread via Shared<Bytes> & Channel<Bytes>
                val shared = Shared::of<Bytes>(Bytes::fromUtf8("cross-thread"))
                val ch = Channel::bounded<Bytes>(1)
                val th = Threads.spawn {
                    val got = shared.get()
                    ch.send(got.slice(6, 12)) or panic("send failed")
                }
                th.join() or panic("join failed")
                val received = ch.tryRecv() ?: panic("missing recv")
                val recStr = received.toUtf8() or panic("rec utf8")
                ConsoleOutput.writeLine("thread={recStr}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal(
            string.Join("\n",
                "sep=23 body=BODY start=true end=true",
                "h0=71 h1=69 hasR=14",
                "afterFreeze=0",
                "u16=4660,4660",
                "u32=305419896,305419896",
                "u64=81985529216486895,81985529216486895",
                "oob=true",
                "uni=Привет 🌍",
                "badOff=2 hex=4142ff43 lossyLen=4",
                "oddNull=true",
                "drain=line1|line2",
                "eq=true ne=true ord=true hashEq=true",
                "disp=Bytes(5: 616c706861)",
                "thread=thread") + "\n",
            output);
    }

    [Fact]
    public void Env_Args_Vars_And_Mocking()
    {
        // 1. Build a real binary and run with CLI args + environment variables
        string projDir = Path.Combine(_tempDir, "env_app");
        Directory.CreateDirectory(Path.Combine(projDir, "src"));
        File.WriteAllText(Path.Combine(projDir, "shard.toml"), """
            [package]
            name = "env_app"
            version = "0.1.0"
            kind = "app"
            """, Utf8NoBom);
        File.WriteAllText(Path.Combine(projDir, "src", "main.shard"), """
            import std/env
            import std/system

            fun main(System sys) -> void {
                use sys.console
                use sys.env
                val args = Env.args()
                ConsoleOutput.writeLine("argc={args.size()}")
                for (a in args) {
                    ConsoleOutput.writeLine("arg={a}")
                }
                ConsoleOutput.writeLine("hasProg={Env.programPath().length() > 0}")
                ConsoleOutput.writeLine("hasCwd={Env.currentDir().length() > 0}")
                val port = Env::requireInt("SHARD_TEST_PORT") or -1
                ConsoleOutput.writeLine("port={port}")
                var badKind = "ok"
                val badRes = Env::getInt("SHARD_BAD_INT") or {
                    match (error) {
                        EnvError.InvalidInt(key, actual) -> { badKind = "{key}:{actual}" }
                        EnvError.Missing(_) -> { badKind = "missing" }
                        EnvError.InvalidBool(_, _) -> { badKind = "bool" }
                    }
                    null
                }
                ConsoleOutput.writeLine("bad={badKind}")
                val missing = Env.get("SHARD_DEFINITELY_MISSING_XYZ")
                ConsoleOutput.writeLine("missingNull={missing is null}")
                val allVars = Env.all()
                ConsoleOutput.writeLine("allPort={allVars.getOrNull("SHARD_TEST_PORT") ?: ""}")
                ConsoleOutput.writeLine("osKnown={Env.os() != OsKind.Unknown}")
                ConsoleOutput.writeLine("archKnown={Env.arch() != ArchKind.Unknown}")
            }
            """, Utf8NoBom);

        using var buildOut = new StringWriter();
        using var buildErr = new StringWriter();
        int buildCode = ShardCliRunner.Run(["build", projDir], TextReader.Null, buildOut, buildErr, _tempDir);
        Assert.True(buildCode == 0, buildErr.ToString());

        string exeName = OperatingSystem.IsWindows() ? "env_app.exe" : "env_app";
        string exePath = Path.Combine(projDir, ".shard", "out", "debug", exeName);
        Assert.True(File.Exists(exePath), $"Expected built exe at '{exePath}'");

        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };
        psi.ArgumentList.Add("foo");
        psi.ArgumentList.Add("bar baz");
        psi.Environment["SHARD_TEST_PORT"] = "9090";
        psi.Environment["SHARD_BAD_INT"] = "abc";

        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"Exit {proc.ExitCode}: {stderr}");

        Assert.Equal(
            string.Join("\n",
                "argc=2",
                "arg=foo",
                "arg=bar baz",
                "hasProg=true",
                "hasCwd=true",
                "port=9090",
                "bad=SHARD_BAD_INT:abc",
                "missingNull=true",
                "allPort=9090",
                "osKnown=true",
                "archKnown=true") + "\n",
            stdout.Replace("\r\n", "\n"));

        // 2. Mock `use Env { ... }` inside a test block without touching OS env
        const string mockTestSrc = """
            test "Env can be mocked via use" {
                use Env {
                    fun args() -> List<string> = ["mock1"]
                    fun programPath() -> string = "/mock/app"
                    fun get(string key) -> string? {
                        if (key == "PORT") return "8081"
                        return null
                    }
                    fun all() -> Map<string, string> = Map::empty<string, string>()
                    fun currentDir() -> string = "/mock"
                    fun os() -> OsKind = OsKind.Linux
                    fun arch() -> ArchKind = ArchKind.Arm64
                }
                val port = Env::requireInt("PORT") or panic("expected mock port")
                Expect::expect(port).toBe(8081)
                Expect::expect(Env.os() == OsKind.Linux).toBe(true)
                Expect::expect(Env.arch() == ArchKind.Arm64).toBe(true)
                Expect::expect(Env.get("REAL_ENV") is null).toBe(true)
            }
            """;

        var (testCode, testOut) = ShardTestHarness.CompileAndRunTests(mockTestSrc);
        Assert.True(testCode == 0, testOut);
    }

    [Fact]
    public void Net_ConcurrentTcpEchoServer_OnFibers()
    {
        const string source = """
            fun handleClient(TcpStream stream) with Cancellation -> void {
                while (true) {
                    val chunk = stream.read(1024) or {
                        stream.close()
                        return
                    }
                    if (chunk.length() == 0) {
                        stream.close()
                        return
                    }
                    stream.writeAll(chunk) or {
                        stream.close()
                        return
                    }
                }
            }

            fun runClient(int port, int id) with Net, Cancellation -> string {
                val stream = Net.connect("127.0.0.1", port) or panic("connect failed")
                val msg = "ping-{id}"
                stream.writeAll(Bytes::fromUtf8(msg)) or panic("writeAll failed")
                stream.shutdownWrite() or panic("shutdownWrite failed")
                mut val acc = ByteBuffer::empty()
                while (true) {
                    val part = stream.read(64) or panic("read failed")
                    if (part.length() == 0) break
                    acc.appendBytes(part)
                }
                stream.close()
                val res = acc.freeze().toUtf8() or panic("utf8 failed")
                return res
            }

            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation
                use sys.net

                val listener = Net.listen("127.0.0.1", 0) or panic("listen failed")
                val port = listener.localAddr().port
                val clientCount = 16

                val matched = Async.scope { s ->
                    val server = s.spawn {
                        Async.scope { cs ->
                            var i = 0
                            while (i < clientCount) {
                                val conn = listener.accept() or panic("accept failed")
                                cs.spawn { handleClient(conn) }
                                i += 1
                            }
                        }
                        listener.close()
                    }

                    mut val tasks = List::empty<Task<string>>()
                    var j = 0
                    while (j < clientCount) {
                        val id = j
                        tasks.add(s.spawn { runClient(port, id) })
                        j += 1
                    }

                    var okCount = 0
                    var k = 0
                    while (k < clientCount) {
                        val got = tasks[k].await()
                        if (got == "ping-{k}") {
                            okCount += 1
                        }
                        k += 1
                    }
                    server.await()
                    okCount
                }

                ConsoleOutput.writeLine("ok={matched}/{clientCount} portValid={port > 0}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("ok=16/16 portValid=true\n", output);
    }

    [Fact]
    public void Net_Cancellation_WakesAcceptAndRead()
    {
        const string source = """
            fun errName(NetError err) -> string = match (err) {
                NetError.Cancelled -> "Cancelled"
                NetError.Closed -> "Closed"
                NetError.ConnectionRefused(_) -> "ConnectionRefused"
                NetError.ConnectionReset -> "ConnectionReset"
                NetError.AddressInUse(_) -> "AddressInUse"
                NetError.BrokenPipe -> "BrokenPipe"
                NetError.TimedOut -> "TimedOut"
                NetError.HostNotFound(_) -> "HostNotFound"
                NetError.InvalidAddress(_) -> "InvalidAddress"
                NetError.IoError(_, _) -> "IoError"
            }

            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation
                use sys.net

                // 1. accept() wakes on withTimeout(100ms) with NetError.Cancelled
                val l1 = Net.listen("127.0.0.1", 0) or panic("listen1")
                var acceptTimeoutErr = "ok"
                val timeout1 = Cancellation::withTimeout(Duration::millis(100))
                val r1 = Async.scope { s ->
                    use timeout1
                    val acc = l1.accept() or {
                        acceptTimeoutErr = errName(error)
                        return "done"
                    }
                    acc.close()
                    "unexpected"
                }
                l1.close()

                // 2. stream.read(1024) on silent connection wakes on withTimeout(100ms) with NetError.Cancelled
                val l2 = Net.listen("127.0.0.1", 0) or panic("listen2")
                val p2 = l2.localAddr().port
                var readTimeoutErr = "ok"
                Async.scope { s ->
                    val srv = s.spawn {
                        val c = l2.accept() or panic("accept2")
                        Async.sleep(Duration::millis(400)) or {}
                        c.close()
                    }
                    val cli = Net.connect("127.0.0.1", p2) or panic("connect2")
                    val timeout2 = Cancellation::withTimeout(Duration::millis(100))
                    val r2 = Async.scope { inner ->
                        use timeout2
                        val b = cli.read(1024) or {
                            readTimeoutErr = errName(error)
                            return "done"
                        }
                        "unexpected"
                    }
                    cli.close()
                    srv.await()
                }
                l2.close()

                // 3. listener.close() from sibling fiber wakes accept() with NetError.Closed
                val l3 = Net.listen("127.0.0.1", 0) or panic("listen3")
                var acceptCloseErr = "ok"
                Async.scope { s ->
                    val closer = s.spawn {
                        Async.sleep(Duration::millis(60)) or {}
                        l3.close()
                    }
                    val r3 = l3.accept() or {
                        acceptCloseErr = errName(error)
                        closer.await()
                        ConsoleOutput.writeLine("acceptTimeout={acceptTimeoutErr} readTimeout={readTimeoutErr} acceptClose={acceptCloseErr}")
                        return
                    }
                    r3.close()
                    closer.await()
                }
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("acceptTimeout=Cancelled readTimeout=Cancelled acceptClose=Closed\n", output);
    }

    [Fact]
    public void Net_ReadExact_And_ConnectionRefused()
    {
        const string source = """
            fun errName(NetError err) -> string = match (err) {
                NetError.Cancelled -> "Cancelled"
                NetError.Closed -> "Closed"
                NetError.ConnectionRefused(_) -> "ConnectionRefused"
                NetError.ConnectionReset -> "ConnectionReset"
                NetError.AddressInUse(_) -> "AddressInUse"
                NetError.BrokenPipe -> "BrokenPipe"
                NetError.TimedOut -> "TimedOut"
                NetError.HostNotFound(_) -> "HostNotFound"
                NetError.InvalidAddress(_) -> "InvalidAddress"
                NetError.IoError(_, _) -> "IoError"
            }

            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation
                use sys.net

                // 1. Find a closed port by binding port 0 and closing immediately
                val tmp = Net.listen("127.0.0.1", 0) or panic("tmp listen")
                val closedPort = tmp.localAddr().port
                tmp.close()

                var refusedErr = "ok"
                val refRes = Net.connect("127.0.0.1", closedPort) or {
                    refusedErr = errName(error)
                    val l = Net.listen("127.0.0.1", 0) or panic("listen")
                    val p = l.localAddr().port

                    // 2. readExact assembles fragmented writes
                    var exactStr = ""
                    var earlyErr = "ok"
                    Async.scope { s ->
                        val srv = s.spawn {
                            val c = l.accept() or panic("acceptA")
                            c.writeAll(Bytes::fromUtf8("hel")) or panic("w1")
                            Async.sleep(Duration::millis(20)) or {}
                            c.writeAll(Bytes::fromUtf8("lo ")) or panic("w2")
                            Async.sleep(Duration::millis(20)) or {}
                            c.writeAll(Bytes::fromUtf8("world")) or panic("w3")
                            c.close()

                            val c2 = l.accept() or panic("acceptB")
                            c2.writeAll(Bytes::fromUtf8("hi")) or panic("w4")
                            c2.close()
                        }

                        val cli1 = Net.connect("127.0.0.1", p) or panic("cli1")
                        val got = cli1.readExact(11) or panic("readExact1")
                        exactStr = got.toUtf8() or panic("utf8")
                        cli1.close()

                        val cli2 = Net.connect("127.0.0.1", p) or panic("cli2")
                        val b2 = cli2.readExact(10) or {
                            earlyErr = errName(error)
                            Bytes::empty()
                        }
                        cli2.close()
                        srv.await()
                    }
                    l.close()
                    ConsoleOutput.writeLine("refused={refusedErr} exact={exactStr} early={earlyErr}")
                    return
                }
                refRes.close()
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("refused=ConnectionRefused exact=hello world early=ConnectionReset\n", output);
    }
}
