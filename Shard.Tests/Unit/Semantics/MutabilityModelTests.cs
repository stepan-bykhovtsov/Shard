using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Tests.Unit.Semantics;

public sealed class MutabilityModelTests
{
    private static IReadOnlyList<Diagnostic> Analyze(string source)
    {
        var tokens = new ShardLexer(source, "mut.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("mut.shard");
        var symbols = new SymbolTable();
        symbols.Register(unit);
        ISemanticAnalyzer analyzer = new ShardSemanticAnalyzer(symbols);
        return analyzer.Analyze([unit]);
    }

    [Fact]
    public void Val_CannotBeReassigned_Var_CanBeReassigned()
    {
        var diags = Analyze("""
            fun run() -> void {
                val x = 1
                x = 2
                int y = 3
                y = 4
                var z = 5
                z = 6
                z++
            }
            """);

        Assert.Equal(2, diags.Count(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains(diags, d => d.Message.Contains("immutable 'val' binding 'x'"));
        Assert.Contains(diags, d => d.Message.Contains("immutable 'val' binding 'y'"));
    }

    [Fact]
    public void PrimitiveMutType_IsRejected()
    {
        var diags = Analyze("""
            fun run(mut int a) -> mut string {
                mut val int b = 1
                return "ok"
            }
            """);

        Assert.Equal(3, diags.Count(d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("cannot be 'mut'")));
    }

    [Fact]
    public void MutWidening_IsAllowed_Narrowing_IsForbidden_IncludingAs()
    {
        var diags = Analyze("""
            interface Counter {
                fun get() -> int
                mut fun inc() -> void
            }

            Simple:Counter {
                var int value = 0
                fun get() -> int = value
                mut fun inc() -> void {
                    value++
                }
            }

            fun takeRo(Counter c) -> int = c.get()
            fun takeMut(mut Counter c) -> void { c.inc() }

            fun run() -> void {
                mut val c1 = Simple:Counter()
                val Counter ro = c1
                val roInferred = Simple:Counter()
                takeRo(c1)
                takeMut(c1)

                mut val Counter bad1 = ro
                mut val bad2 = ro
                takeMut(ro)
                val badCast = ro as mut Counter
            }
            """);

        Assert.Equal(4, diags.Count(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains(diags, d => d.Message.Contains("Cannot assign value of type 'Counter' to variable 'bad1' of type 'mut Counter'"));
        Assert.Contains(diags, d => d.Message.Contains("Cannot initialize 'mut' variable 'bad2' with read-only value"));
        Assert.Contains(diags, d => d.Message.Contains("expects 'mut Counter', got 'Counter'"));
        Assert.Contains(diags, d => d.Message.Contains("Cannot cast read-only 'Counter' to mutable 'mut Counter' with 'as'"));
    }

    [Fact]
    public void GenericMutability_IsOrthogonal()
    {
        var diags = Analyze("""
            interface Box {
                fun get() -> int
                mut fun set(int v) -> void
            }
            interface List {
                fun size() -> int
            }

            fun run(List<mut Box> roListOfMut, mut List<Box> mutListOfRo, mut List<mut Box> mutListOfMut) -> void {
                val List<Box> ok1 = roListOfMut
                val List<mut Box> ok2 = mutListOfMut
                mut val List<Box> bad1 = roListOfMut
                mut val List<Box> bad2 = mutListOfMut
                val List<mut Box> bad3 = mutListOfRo
            }
            """);

        Assert.Equal(3, diags.Count(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void NullableMut_WidensToNullable_NotReverse()
    {
        var diags = Analyze("""
            interface Box { mut fun ping() -> void }

            fun run(mut Box? mb, Box? rb) -> void {
                val Box? ok = mb
                mut val Box? bad = rb
            }
            """);

        Assert.Single(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ImplMethods_EnforceFunVsMutFun_And_FieldTransitivity()
    {
        var diags = Analyze("""
            interface Inner {
                fun read() -> int
                mut fun write(int v) -> void
            }
            interface Outer {
                fun inspect() -> int
                mut fun update() -> void
            }

            MyOuter:Outer(mut Inner innerObj) {
                var int count = 0
                mut val Inner child = innerObj

                fun inspect() -> int {
                    count++
                    child.write(1)
                    update()
                    return child.read()
                }

                mut fun update() -> void {
                    count++
                    child.write(2)
                }
            }
            """);

        Assert.Equal(3, diags.Count(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains(diags, d => d.Message.Contains("Cannot modify field 'count' inside non-mut method"));
        Assert.Contains(diags, d => d.Message.Contains("Cannot call 'mut fun write' on read-only 'Inner'"));
        Assert.Contains(diags, d => d.Message.Contains("Cannot call 'mut fun update' from non-mut method"));
    }

    [Fact]
    public void InterfaceImplementation_SignatureMutabilityRules()
    {
        var diags = Analyze("""
            interface Service {
                fun query() -> int
                mut fun mutate() -> void
            }

            Bad:Service {
                mut fun query() -> int = 1
                fun mutate() -> void { }
            }

            Good:Service {
                fun query() -> int = 1
                fun mutate() -> void { }
            }
            """);

        Assert.Single(diags, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("Method 'query' in 'Bad:Service' cannot be 'mut fun'"));
    }

    [Fact]
    public void InnerFields_AllowedInImplAndAnonymousUse_ForbiddenElsewhere()
    {
        var diags = Analyze("""
            interface Iface {
                inner int badIfaceField
                fun log(string msg) -> void
            }

            data Record {
                inner int badDataField
            }

            Impl:Iface {
                inner var lastLine = ""
                fun log(string msg) -> void {
                    lastLine = msg
                }
            }

            fun run() -> void {
                inner var localBad = 1
                use Iface {
                    inner var count = 0
                    fun log(string msg) -> void {
                        count++
                    }
                }
            }
            """);

        Assert.Equal(3, diags.Count(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains(diags, d => d.Message.Contains("Modifier 'inner' is not allowed on field 'badIfaceField' in interface 'Iface'"));
        Assert.Contains(diags, d => d.Message.Contains("Modifier 'inner' is not allowed on field 'badDataField' in data type 'Record'"));
        Assert.Contains(diags, d => d.Message.Contains("Modifier 'inner' is not allowed on local variable 'localBad'"));
    }

    [Fact]
    public void Capabilities_WithMut_UsesMut_And_InnerUsesMut()
    {
        var diags = Analyze("""
            interface Counter {
                fun get() -> int
                mut fun inc() -> void
            }

            Simple:Counter {
                var int n = 0
                fun get() -> int = n
                mut fun inc() -> void { n++ }
            }

            interface Worker {
                fun work() -> void
                mut fun workMut() -> void
            }

            NormalWorker:Worker uses mut Counter {
                fun work() -> void {
                    Counter.inc()
                }
                mut fun workMut() -> void {
                    Counter.inc()
                }
            }

            InnerWorker:Worker inner uses mut Counter {
                fun work() -> void {
                    Counter.inc()
                }
                mut fun workMut() -> void {
                    Counter.inc()
                }
            }

            fun step() with mut Counter c -> void {
                c.inc()
            }

            fun run() -> void {
                val ro = Simple:Counter()
                use ro
                step()

                use Simple:Counter()
                step()
            }
            """);

        Assert.Equal(2, diags.Count(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains(diags, d => d.Message.Contains("Cannot call 'mut fun inc' on read-only 'Counter'"));
        Assert.Contains(diags, d => d.Message.Contains("requires mutable capability 'mut Counter', but 'Counter' in scope is read-only"));
    }

    [Fact]
    public void MutVar_AllowsBothReassignmentAndMutation()
    {
        var diags = Analyze("""
            interface Counter {
                fun get() -> int
                mut fun inc() -> void
            }

            Simple:Counter {
                var int n = 0
                fun get() -> int = n
                mut fun inc() -> void { n++ }
            }

            fun run() -> void {
                mut var c1 = Simple:Counter()
                c1.inc()
                c1 = Simple:Counter()

                mut var Counter c2 = Simple:Counter()
                c2.inc()
                c2 = Simple:Counter()
            }
            """);

        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void RawArray_EnforcesMut_OnSet_And_CopyDst()
    {
        var diags = Analyze("""
            interface RawArray<T> {
                fun length() -> int
                fun get(int index) -> T
                mut fun set(int index, T value) -> void
            }

            library RawArray {
                fun alloc<T>(int size) -> mut RawArray<T?> = "DONE BY COMPILER"
                fun filled<T>(int size, T value) -> mut RawArray<T> = "DONE BY COMPILER"
                fun copy<T>(RawArray<T> src, int srcIndex, mut RawArray<T> dst, int dstIndex, int count) -> void = "DONE BY COMPILER"
            }

            fun run() -> void {
                val ro = RawArray::filled<int>(2, 1)
                ro.set(0, 2)
                RawArray::copy(ro, 0, ro, 0, 1)
            }
            """);

        Assert.Equal(2, diags.Count(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains(diags, d => d.Message.Contains("Cannot call 'mut fun set' on read-only 'RawArray<int>'"));
        Assert.Contains(diags, d => d.Message.Contains("expects 'mut RawArray<int>', got 'RawArray<int>'"));
    }

    [Fact]
    public void GenericConstraint_RejectsNonConformingTypeArgument()
    {
        var diags = Analyze("""
            interface Printable {
                fun format() -> string
            }

            data Pair<T:Printable> {
                T value
            }

            interface Box<T:Printable> {
                fun get() -> T
            }

            Holder<T:Printable>:Box<T>(T v) {
                fun get() -> T = v
            }

            fun run() -> void {
                val p = Pair<int>::{ value = 1 }
                val b = Holder<int>:Box<int>(1)
            }
            """);

        Assert.Equal(2, diags.Count(d => d.Severity == DiagnosticSeverity.Error));
        Assert.All(diags, d => Assert.Contains("does not satisfy constraint 'Printable'", d.Message));
    }
}
