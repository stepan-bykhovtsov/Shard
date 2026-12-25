using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

[Collection("ConsoleCapture")]
public sealed class ConcurrencyTests
{
    [Fact]
    public void AsyncScope_SpawnsFibers_ZeroCopyVal_And_AwaitsResults()
    {
        const string source = """
            data Pair {
                int a
                int b
            }

            fun main(System sys) -> void {
                use sys.console
                use sys.async
                val sharedVal = Pair::{ a = 10, b = 32 }
                val sum = Async.scope { s ->
                    val t1 = s.spawn {
                        Async.yield()
                        sharedVal.a
                    }
                    val t2 = s.spawn {
                        sharedVal.b
                    }
                    t1.await() + t2.await()
                }
                ConsoleOutput.writeLine("sum={sum}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("sum=42\n", output);
    }

    [Fact]
    public void AsyncScope_WaitsForUnawaitedChildFibers()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation
                val ch = Channel::unbounded<int>()
                Async.scope { s ->
                    s.spawn {
                        Async.sleep(Duration::millis(25)) or panic("sleep failed")
                        ch.send(99) or panic("send failed")
                    }
                }
                val v = ch.tryRecv() ?: -1
                ConsoleOutput.writeLine("after={v}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("after=99\n", output);
    }

    [Fact]
    public void AsyncScope_EarlyErrorReturn_CancelsSiblingFiber()
    {
        const string source = """
            error ApiError {
                Failed
            }

            fun fetchUser() with Async, Cancellation -> int or ApiError {
                Async.yield()
                return ApiError.Failed
            }

            fun longJob(Channel<string> events) with Async, Cancellation -> int or ApiError {
                Async.sleep(Duration::seconds(10)) or {
                    events.trySend("cancelled")
                    return ApiError.Failed
                }
                events.trySend("finished")
                return 1
            }

            fun load() with Async, Cancellation -> int or ApiError {
                val events = Channel::unbounded<string>()
                val int or ApiError res = Async.scope { s ->
                    val t1 = s.spawn { fetchUser() }
                    val t2 = s.spawn { longJob(events) }
                    val u = t1.await() or { return error }
                    val j = t2.await() or { return error }
                    u + j
                }
                if (events.tryRecv() is not null) {
                    return res
                }
                return 999
            }

            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation
                val result = load() or { -1 }
                ConsoleOutput.writeLine("res={result}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("res=-1\n", output);
    }

    [Fact]
    public void AsyncScope_ChildPanic_CancelsSibling_And_PropagatesPanic()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.async
                use sys.cancellation
                Async.scope { s ->
                    s.spawn {
                        Async.sleep(Duration::seconds(10)) or { }
                    }
                    s.spawn {
                        Async.yield()
                        panic("child boom")
                    }
                }
            }
            """;

        string? panicMsg = ShardTestHarness.CompileAndRunMainExpectingPanic(source);
        Assert.Equal("child boom", panicMsg);
    }

    [Fact]
    public void Spawn_ImmutProjection_AllowsReadingOuterVar_RejectsMutation()
    {
        const string source = """
            import std/*

            fun main(System sys) -> void {
                use sys.async
                var x = 10
                mut val list = [1, 2, 3]
                Async.scope { s ->
                    s.spawn {
                        x = 20
                        list.add(4)
                        x
                    }
                }
            }
            """;

        var result = ShardTestHarness.Compile([source]);
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Message).ToList();
        Assert.Contains(errors, e => e.Contains("Cannot modify outer variable 'x' inside 'spawn'"));
        Assert.Contains(errors, e => e.Contains("Cannot call 'mut fun add' on read-only"));
    }

    [Fact]
    public void Cancellation_Create_Timeout_And_Hierarchy_Work()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation
                mut val parent = Cancellation::create()
                var childCancelled = false
                {
                    use parent.token()
                    val child = Cancellation::create()
                    val before = child.token().isCancelled()
                    parent.cancel()
                    childCancelled = !before && child.token().isCancelled()
                }
                var timedOut = false
                {
                    use Cancellation::withTimeout(Duration::millis(25))
                    Async.sleep(Duration::seconds(5)) or {
                        timedOut = true
                    }
                }
                ConsoleOutput.writeLine("child={childCancelled},timeout={timedOut}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("child=true,timeout=true\n", output);
    }

    [Fact]
    public void Channels_Bounded_Unbounded_Rendezvous_Close_And_Drain()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation

                val bounded = Channel::bounded<int>(2)
                val ok1 = bounded.trySend(1)
                val ok2 = bounded.trySend(2)
                val full = bounded.trySend(3)
                bounded.close()
                val closedFlag = bounded.isClosed()
                val d1 = bounded.recv() or -1
                val d2 = bounded.recv() or -1
                val d3 = bounded.recv() or -99

                val rdv = Channel::bounded<string>(0)
                val got = Async.scope { s ->
                    val sender = s.spawn {
                        rdv.send("ping") or panic("send failed")
                        "sent"
                    }
                    val receiver = s.spawn {
                        rdv.recv() or "err"
                    }
                    "{sender.await()}:{receiver.await()}"
                }

                ConsoleOutput.writeLine("{ok1}:{ok2}:{full}:{closedFlag}:{d1}:{d2}:{d3}:{got}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("true:true:false:true:1:2:-99:sent:ping\n", output);
    }

    [Fact]
    public void Select_Recv_Send_After_Cancelled_Else_And_ValueExpr()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation

                val empty = Channel::bounded<int>(1)
                val elseRes = select {
                    val v = empty.recv() -> v
                    else -> -7
                }

                val afterRes = select {
                    val v = empty.recv() -> v
                    after(Duration::millis(20)) -> 42
                }

                val inbox = Channel::unbounded<int>()
                var total = 0
                {
                    use Cancellation::withTimeout(Duration::millis(40))
                    Async.scope { s ->
                        s.spawn {
                            inbox.send(10) or panic("send")
                            inbox.send(20) or panic("send")
                        }
                        while (true) {
                            select {
                                val msg = inbox.recv() -> {
                                    total += msg
                                }
                                cancelled -> break
                            }
                        }
                    }
                }

                ConsoleOutput.writeLine("else={elseRes},after={afterRes},total={total}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("else=-7,after=42,total=30\n", output);
    }

    [Fact]
    public void Threads_DeepCopy_Shared_CrossThreadChannel_NonBlockingJoin_And_Panic()
    {
        const string source = """
            data Payload {
                string label
                int value
            }

            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.threads
                use sys.cancellation

                val cpus = Threads.cpuCount()
                val basePayload = Payload::{ label = "ok", value = 21 }
                val baseList = [1, 2, 3, 4]
                val sharedData = Shared::of(basePayload)
                val ch = Channel::unbounded<string>()

                val th = Threads.spawn {
                    val p = sharedData.get()
                    var s = 0
                    for (item in baseList) s += item
                    ch.send("{p.label}:{p.value * 2}:{s}") or panic("send failed")
                    p.value + s
                }

                val fiberCheck = Async.scope { s ->
                    val joinTask = s.spawn {
                        th.join() or { -1 }
                    }
                    val otherTask = s.spawn {
                        Async.yield()
                        100
                    }
                    joinTask.await() + otherTask.await()
                }

                val msg = ch.recv() or "err"

                val boom = Threads.spawn {
                    panic("worker exploded")
                    0
                }
                var errKind = ""
                val ignoredBoom = boom.join() or {
                    errKind = match (error) {
                        .Panicked(msg) -> msg
                    }
                    0
                }
                ConsoleOutput.writeLine("cpusOk={cpus >= 1},msg={msg},sum={fiberCheck},err={errKind}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("cpusOk=true,msg=ok:42:10,sum=131,err=worker exploded\n", output);
    }

    [Fact]
    public void ThreadsSpawn_And_SharedOf_Reject_Var_Mut_And_InnerImpl()
    {
        const string source = """
            import std/*

            interface Counter {
                fun get() -> int
            }

            Leaky:Counter {
                inner var int count = 0
                fun get() -> int = count
            }

            fun main(System sys) -> void {
                use sys.threads
                var x = 1
                mut val list = [1, 2]
                val leaky = Leaky:Counter()
                val sh = Shared::of(leaky)
                val h = Threads.spawn {
                    x + list.size() + leaky.get()
                }
                h.join() or 0
            }
            """;

        var result = ShardTestHarness.Compile([source]);
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Message).ToList();
        Assert.Contains(errors, e => e.Contains("Cannot wrap type") && e.Contains("inner"));
        Assert.Contains(errors, e => e.Contains("Cannot capture mutable 'var' variable 'x' in 'Threads.spawn'"));
        Assert.Contains(errors, e => e.Contains("Cannot capture mutable variable 'list'") && e.Contains("Threads.spawn"));
        Assert.Contains(errors, e => e.Contains("Cannot capture 'leaky'") && e.Contains("inner") && e.Contains("Threads.spawn"));
    }

    [Fact]
    public void LoadDashboard_SpecExample_ExecutesSuccessfully()
    {
        const string source = """
            error ApiError {
                NotFound
            }

            data Dashboard {
                string user
                string orders
            }

            interface UserApi {
                fun getUser(int id) -> string or ApiError
            }

            interface OrderApi {
                fun getOrders(int id) -> string or ApiError
            }

            fun loadDashboard(int userId)
                with UserApi, OrderApi, Async, Cancellation -> Dashboard or ApiError {

                use Cancellation::withTimeout(Duration::seconds(3))

                return Async.scope { s ->
                    val userTask  = s.spawn { UserApi.getUser(userId) }
                    val orderTask = s.spawn { OrderApi.getOrders(userId) }

                    val user   = userTask.await() or { return error }
                    val orders = orderTask.await() or { return error }
                    Dashboard::{ user = user, orders = orders }
                }
            }

            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation
                use UserApi {
                    fun getUser(int id) -> string or ApiError {
                        return "user-{id}"
                    }
                }
                use OrderApi {
                    fun getOrders(int id) -> string or ApiError {
                        return "orders-{id}"
                    }
                }
                val dash = loadDashboard(7) or {
                    ConsoleOutput.writeLine("error")
                    return
                }
                ConsoleOutput.writeLine("{dash.user}|{dash.orders}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("user-7|orders-7\n", output);
    }

    [Fact]
    public void SimultaneousTimerWakeups_DoNotOrphanCurrentFiber()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation

                var int completed = 0
                for (round = 1..5) {
                    val ch = Channel::bounded<int>(4)
                    {
                        use Cancellation::withTimeout(Duration::millis(20))
                        Async.scope { s ->
                            s.spawn {
                                Async.sleep(Duration::millis(500)) or { return }
                            }
                            s.spawn {
                                Async.sleep(Duration::millis(500)) or { return }
                            }
                            s.spawn {
                                val v = ch.recv() or { return }
                            }
                            s.spawn {
                                select {
                                    val v = ch.recv() -> { }
                                    cancelled -> { }
                                }
                            }
                        }
                    }
                    ch.close()
                    completed++
                }
                ConsoleOutput.writeLine("done:{completed}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("done:5\n", output);
    }

    [Fact]
    public void AsyncScope_ExplicitTypeArgsWithOrHandler_InfersLambdaReturnType()
    {
        const string source = """
            error WorkError {
                Failed
                Cancelled
            }

            fun step(bool fail) with Async -> string or WorkError {
                if (fail) return WorkError.Failed
                return "ok"
            }

            fun runWork(bool fail) with Async, Cancellation -> string or WorkError {
                return Async.scope<string or WorkError> { s ->
                    val t = s.spawn { step(fail) }
                    val v = t.await() or { return error }
                    "{v}!"
                } or {
                    return WorkError.Cancelled
                }
            }

            fun main(System sys) -> void {
                use sys.console
                use sys.async
                use sys.cancellation

                val r1 = runWork(false) or {
                    ConsoleOutput.writeLine("err1")
                    return
                }
                val r2 = runWork(true) or {
                    val tag = match (error) {
                        .Failed -> "failed"
                        .Cancelled -> "cancelled"
                    }
                    ConsoleOutput.writeLine("{r1}|{tag}")
                    return
                }
                ConsoleOutput.writeLine("{r1}|{r2}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("ok!|cancelled\n", output);
    }
}
