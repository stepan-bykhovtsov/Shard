using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

public sealed class CapabilityPolicyAndOptionTests
{
    private const string StandardCapabilityPrelude = """
        interface Eq<T> {
            fun eq(T a, T b) -> bool
        }

        interface Hash<T> {
            fun hash(T value) -> int
        }

        interface Ord<T> {
            fun compare(T a, T b) -> int
        }

        interface Display<T> {
            fun display(T value) -> string
        }
        """;

    [Fact]
    public void InterfaceEquality_WithDoubleEquals_WithoutEq_ReportsError_WhileTripleEqualsSucceeds()
    {
        const string source = $$"""
            {{StandardCapabilityPrelude}}
            interface Console {
                fun writeLine(string s) -> void
            }
            ImplConsole:Console {
                fun writeLine(string s) -> void { }
            }

            fun compareBad(Console a, Console b) -> bool {
                return a == b
            }

            fun compareIdentity(Console a, Console b) -> bool {
                return a === b && !(a !== b)
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error
            && d.Message.Contains("Eq<Console>")
            && d.Message.Contains("==="));
    }

    [Fact]
    public void TripleEquals_OnPrimitives_ReportsError()
    {
        const string source = """
            fun bad() -> bool {
                return 1 === 1
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        Assert.Contains(result.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("primitive"));
    }

    [Fact]
    public void RevokeGenericEq_BlocksEqualityInLexicalBlock_AndRestoresOutside()
    {
        const string source = $$"""
            {{StandardCapabilityPrelude}}
            fun testRevoke() -> bool {
                {
                    revoke Eq<int>
                    val b = 1 == 2
                }
                return 1 == 1
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.Single(errors);
        Assert.Contains("Eq<int>", errors[0].Message);
        Assert.Contains("was revoked", errors[0].Message);
    }

    [Fact]
    public void HashAndOrd_CanBeActiveSimultaneously_WithoutOverlapError()
    {
        const string source = $$"""
            {{StandardCapabilityPrelude}}
            fun combine(int a, int b) with Eq<int>, Hash<int>, Ord<int> -> bool {
                return a == b && Hash<int>.hash(a) == Hash<int>.hash(b) && Ord<int>.compare(a, b) == 0
            }

            fun main() -> void {
                val ok = combine(7, 7)
            }
            """;

        var result = ShardTestHarness.CompileSingle(source, includeStl: false);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void EndToEnd_AmbientEq_And_ExplicitWithVsLocalDefault_And_BlockRollback()
    {
        string clockSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "clock.shard"));
        string consoleSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "console.shard"));
        string systemSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "system.shard"));
        const string source = $$"""
            {{StandardCapabilityPrelude}}
            interface Dummy {
                fun ping() -> void
            }
            Out:Dummy {
                fun ping() -> void { }
            }

            data Pair<A, B> {
                A first
                B second
            }

            error ParseErr {
                Empty
                Bad(int code)
            }

            CaseInsensitive:Eq<string> {
                fun eq(string a, string b) -> bool = a.length() == b.length()
            }

            fun usesLocalDefault(string a, string b) -> bool = a == b

            fun usesCallerPolicy(string a, string b) with Eq<string> -> bool = a == b

            fun containsItem<T>(T target, T candidate) with Eq<T> -> bool = target == candidate

            fun main(System sys) -> void {
                use sys.console
                val p1 = Pair<int, string>::{ first = 1, second = "hi" }
                val p2 = Pair<int, string>::{ first = 1, second = "hi" }
                val p3 = Pair<int, string>::{ first = 2, second = "hi" }

                val e1 = ParseErr.Bad(404)
                val e2 = ParseErr.Bad(404)
                val e3 = ParseErr.Empty

                int? n1 = 5
                int? n2 = 5
                int? nNull = null

                val c1 = Out:Dummy()
                val c2 = Out:Dummy()

                val before = "abc" == "xyz"
                var insideDefaultCallee = false
                var insideWithCallee = false
                var insideDirect = false
                var insideGeneric = false
                {
                    use CaseInsensitive:Eq<string>()
                    insideDirect = "abc" == "xyz"
                    insideDefaultCallee = usesLocalDefault("abc", "xyz")
                    insideWithCallee = usesCallerPolicy("abc", "xyz")
                    insideGeneric = containsItem<string>("abc", "xyz")
                }
                val afterRollback = "abc" == "xyz"

                var anonInside = false
                {
                    use Eq<int> {
                        fun eq(int x, int y) -> bool = (x % 10) == (y % 10)
                    }
                    anonInside = 15 == 25
                }
                val anonRollback = 15 == 25

                Console.writeLine("{p1 == p2}")
                Console.writeLine("{p1 == p3}")
                Console.writeLine("{e1 == e2}")
                Console.writeLine("{e1 == e3}")
                Console.writeLine("{n1 == n2}")
                Console.writeLine("{n1 == nNull}")
                Console.writeLine("{c1 === c1}")
                Console.writeLine("{c1 === c2}")
                Console.writeLine("{c1 !== c2}")
                Console.writeLine("{before}")
                Console.writeLine("{insideDirect}")
                Console.writeLine("{insideDefaultCallee}")
                Console.writeLine("{insideWithCallee}")
                Console.writeLine("{insideGeneric}")
                Console.writeLine("{afterRollback}")
                Console.writeLine("{anonInside}")
                Console.writeLine("{anonRollback}")
            }
            """;

        var result = ShardTestHarness.Compile([clockSrc, consoleSrc, systemSrc, source], includeStl: false);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        var asm = ShardTestHarness.CompileCSharpToAssembly(result.EmittedCSharp!);
        string output = ShardTestHarness.ExecuteAssemblyMain(asm);
        Assert.Equal(
            "True\nFalse\nTrue\nFalse\nTrue\nFalse\nTrue\nFalse\nTrue\nFalse\nTrue\nFalse\nTrue\nTrue\nFalse\nTrue\nFalse\n",
            output);
    }

    [Fact]
    public void EndToEnd_GenericOption_ShardOption_WorksForValueAndReferenceTypes_AndCollectionsStl()
    {
        string clockSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "clock.shard"));
        string consoleSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "console.shard"));
        string systemSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "system.shard"));
        string arraySrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "collections", "array.shard"));
        string collectionsSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "collections", "collections.shard"));
        const string source = """
            interface Box<T> {
                fun getOrNull(bool has, T itemVal) -> T?
                fun unwrapOrDefault(T? item, T fallback) -> T
                fun isMissing(T? item) -> bool
                fun sameOption(T? a, T? b) with Eq<T> -> bool
            }

            SimpleBox<T>:Box<T> {
                fun getOrNull(bool has, T itemVal) -> T? {
                    if (has) return itemVal
                    return null
                }

                fun unwrapOrDefault(T? item, T fallback) -> T {
                    return item ?: fallback
                }

                fun isMissing(T? item) -> bool {
                    return item == null || item is null
                }

                fun sameOption(T? a, T? b) with Eq<T> -> bool {
                    return a == b
                }
            }

            interface IndexedCollection<T> : Collection<T>, Indexed<T> { }

            TinyArr<T>:IndexedCollection<T> {
                mut RawArray<T?> dataArr = RawArrays::alloc<T>(2)
                int count = 0

                mut fun putFirst(T item) -> void {
                    dataArr.set(0, item)
                }

                fun get(int index) -> T? {
                    if (index < 0 || index >= count) return null
                    return dataArr.get(index)
                }

                fun size() -> int = count
                fun isEmpty() -> bool = count == 0
                fun iterator() -> mut Iterator<T> {
                    panic("not needed")
                }
                fun contains(T item) with Eq<T> -> bool {
                    for (var i = 0; i < count; i++) {
                        val elem = get(i)
                        if (elem != null && elem == item) return true
                    }
                    return false
                }
            }

            fun main(System sys) -> void {
                use sys.console
                val intBox = SimpleBox<int>:Box<int>()
                int? missingInt = intBox.getOrNull(false, 99)
                int? presentInt = intBox.getOrNull(true, 42)
                Console.writeLine("{missingInt == null}")
                Console.writeLine("{presentInt ?: -1}")
                Console.writeLine("{intBox.unwrapOrDefault(null, 7)}")
                Console.writeLine("{intBox.unwrapOrDefault(presentInt, 7)}")
                Console.writeLine("{intBox.isMissing(null)}")
                Console.writeLine("{intBox.isMissing(42)}")
                Console.writeLine("{intBox.sameOption(42, 42)}")
                Console.writeLine("{intBox.sameOption(null, 42)}")

                val strBox = SimpleBox<string>:Box<string>()
                string? missingStr = strBox.getOrNull(false, "x")
                string? presentStr = strBox.getOrNull(true, "hello")
                Console.writeLine("{missingStr == null}")
                Console.writeLine("{presentStr ?: "none"}")
                Console.writeLine("{strBox.unwrapOrDefault(null, "fallback")}")
                Console.writeLine("{strBox.sameOption("hello", "hello")}")

                mut var rawInts = RawArrays::alloc<int>(2)
                rawInts.set(0, 123)
                Console.writeLine("{rawInts.get(0) ?: -1}")
                Console.writeLine("{rawInts.get(1) == null}")

                mut var arr = TinyArr<int>:IndexedCollection<int>()
                arr.putFirst(10)
                Console.writeLine("{arr.get(0) == null}")
            }
            """;

        var result = ShardTestHarness.Compile([clockSrc, consoleSrc, systemSrc, arraySrc, collectionsSrc, source], includeStl: false);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        var asm = ShardTestHarness.CompileCSharpToAssembly(result.EmittedCSharp!);
        string output = ShardTestHarness.ExecuteAssemblyMain(asm);
        Assert.Equal("True\n42\n7\n42\nTrue\nFalse\nTrue\nFalse\nTrue\nhello\nfallback\nTrue\n123\nTrue\nTrue\n", output);
    }

    [Fact]
    public void EndToEnd_AnonImplExpr_WorksAsReturnValue_AndInsideGenericImpl()
    {
        string clockSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "clock.shard"));
        string consoleSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "console.shard"));
        string systemSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "system.shard"));
        string arraySrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "collections", "array.shard"));
        string collectionsSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "collections", "collections.shard"));
        const string source = """
            PairIter<T>:Iterable<T> {
                mut RawArray<T?> _items = RawArrays::alloc<T>(2)
                var int _size = 2

                mut fun initPair(T a, T b) -> void {
                    _items.set(0, a)
                    _items.set(1, b)
                }

                fun iterator() -> mut Iterator<T> = Iterator<T> {
                    var int index = 0
                    fun hasNext() -> bool = index < _size
                    mut fun next() -> T = _items.get(index++) ?: panic("empty")
                }
            }

            fun main(System sys) -> void {
                use sys.console
                mut var pair = PairIter<int>:Iterable<int>()
                pair.initPair(10, 20)
                mut var it = pair.iterator()
                while (it.hasNext()) {
                    Console.writeLine("{it.next()}")
                }
            }
            """;

        var result = ShardTestHarness.Compile([clockSrc, consoleSrc, systemSrc, arraySrc, collectionsSrc, source], includeStl: false);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        var asm = ShardTestHarness.CompileCSharpToAssembly(result.EmittedCSharp!);
        string output = ShardTestHarness.ExecuteAssemblyMain(asm);
        Assert.Equal("10\n20\n", output);
    }
}
