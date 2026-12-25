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
        string concurrencySrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "concurrency", "concurrency.shard"));
        string systemSrc = ShardTestHarness.StripTopLevelImports(File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "system.shard")));
        const string envNetStub = "interface Env {}\ninterface Net {}\n";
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

        string output = ShardTestHarness.CompileAndRun([clockSrc, consoleSrc, concurrencySrc, envNetStub, systemSrc, source], includeStl: false);
        Assert.Equal(
            "true\nfalse\ntrue\nfalse\ntrue\nfalse\ntrue\nfalse\ntrue\nfalse\ntrue\nfalse\ntrue\ntrue\nfalse\ntrue\nfalse\n",
            output);
    }

    [Fact]
    public void EndToEnd_GenericOption_ShardOption_WorksForValueAndReferenceTypes_AndCollectionsStl()
    {
        string clockSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "clock.shard"));
        string consoleSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "console.shard"));
        string concurrencySrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "concurrency", "concurrency.shard"));
        string systemSrc = ShardTestHarness.StripTopLevelImports(File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "system.shard")));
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

            interface IndexedCollection<T> : Collection<T>, Indexed<T, int> { }

            TinyArr<T>:IndexedCollection<T> {
                mut RawArray<T?> dataArr = RawArray::alloc<T>(2)
                int count = 0

                mut fun putFirst(T item) -> void {
                    dataArr.set(0, item)
                }

                fun get(int index) -> T {
                    if (index < 0 || index >= count) panic("oob")
                    return dataArr.get(index)!
                }

                fun getOrNull(int index) -> T? {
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
                        val elem = getOrNull(i)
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

                mut var rawInts = RawArray::alloc<int>(2)
                rawInts.set(0, 123)
                Console.writeLine("{rawInts.get(0) ?: -1}")
                Console.writeLine("{rawInts.get(1) == null}")

                mut var arr = TinyArr<int>:IndexedCollection<int>()
                arr.putFirst(10)
                Console.writeLine("{arr.getOrNull(0) == null}")
            }
            """;

        string output = ShardTestHarness.CompileAndRun([clockSrc, consoleSrc, concurrencySrc, "interface Env {}\ninterface Net {}\n", systemSrc, arraySrc, collectionsSrc, source], includeStl: false);
        Assert.Equal("true\n42\n7\n42\ntrue\nfalse\ntrue\nfalse\ntrue\nhello\nfallback\ntrue\n123\ntrue\ntrue\n", output);
    }

    [Fact]
    public void EndToEnd_AnonImplExpr_WorksAsReturnValue_AndInsideGenericImpl()
    {
        string clockSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "clock.shard"));
        string consoleSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "console.shard"));
        string concurrencySrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "concurrency", "concurrency.shard"));
        string systemSrc = ShardTestHarness.StripTopLevelImports(File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "system", "system.shard")));
        string arraySrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "collections", "array.shard"));
        string collectionsSrc = File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, "collections", "collections.shard"));
        const string source = """
            PairIter<T>:Iterable<T> {
                mut RawArray<T?> _items = RawArray::alloc<T>(2)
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

        string output = ShardTestHarness.CompileAndRun([clockSrc, consoleSrc, concurrencySrc, "interface Env {}\ninterface Net {}\n", systemSrc, arraySrc, collectionsSrc, source], includeStl: false);
        Assert.Equal("10\n20\n", output);
    }

    [Fact]
    public void EndToEnd_DataUser_WithMutableElementList_AllowsFieldMutation_AndRejectsReadOnlyMutation()
    {
        const string badSource = """
            data User {
                string name
                var int age
            }

            fun inspect(List<User> users) -> void {
                val u = users.first() ?: panic("empty")
                u.age = 99
            }

            fun inspectBadMut(List<User> users) -> void {
                mut val u = users.first() ?: panic("empty")
            }
            """;

        var badResult = ShardTestHarness.CompileSingle(badSource);
        Assert.Contains(badResult.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("read-only 'User'"));
        Assert.Contains(badResult.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Cannot initialize 'mut' variable 'u'"));

        const string badImplCast = """
            data User {
                string name
                var int age
            }

            fun bad(mut List<User> dst) -> void { }

            fun main() -> void {
                mut var m = Array<mut User>:List<mut User>()
                bad(m)
            }
            """;

        var badCastResult = ShardTestHarness.CompileSingle(badImplCast);
        Assert.Contains(badCastResult.Diagnostics, d =>
            d.Severity == DiagnosticSeverity.Error && d.Message.Contains("mut List<User>"));

        const string goodSource = """
            data User {
                string name
                var int age
            }

            fun countAdults(Collection<User> users) -> int {
                var int count = 0
                mut var it = users.iterator()
                while (it.hasNext()) {
                    val u = it.next()
                    if (u.age >= 18) count++
                }
                return count
            }

            fun main(System sys) -> void {
                use sys.console
                mut var users = List::empty<mut User>()
                users.add(User::{ name = "Alice", age = 17 })
                users.add(User::{ name = "Bob", age = 25 })

                mut val alice = users.first() ?: panic("empty")
                alice.age = 18

                mut val second = users.get(1)
                second.age += 1

                Console.writeLine("{alice.name}:{alice.age}")
                Console.writeLine("{second.name}:{second.age}")
                Console.writeLine("{users.contains(User::{ name = "Alice", age = 18 })}")
                Console.writeLine("{countAdults(users)}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(goodSource);
        Assert.Equal("Alice:18\nBob:26\ntrue\n2\n", output);
    }

    [Fact]
    public void EndToEnd_IndexedOperators_ArbitraryKey_Bang_BangBang_And_OrdNullable()
    {
        const string source = """
            error MyErr {
                Boom
            }

            data Item {
                string name
                var int qty
            }

            interface StrIntDict : Indexed<int, string> {
                mut fun set(string key, int valArg) -> void
            }

            SimpleDict:StrIntDict {
                mut RawArray<string?> _keys = RawArray::alloc<string>(4)
                mut RawArray<int?> _vals = RawArray::alloc<int>(4)
                var int count = 0

                fun find(string key) -> int {
                    for (var i = 0; i < count; i++) {
                        if (_keys[i] == key) return i
                    }
                    return -1
                }

                fun get(string key) -> int {
                    val idx = find(key)
                    if (idx < 0) panic("missing key")
                    return _vals[idx]!
                }

                fun getOrNull(string key) -> int? {
                    val idx = find(key)
                    if (idx < 0) return null
                    return _vals[idx]
                }

                mut fun set(string key, int valArg) -> void {
                    val idx = find(key)
                    if (idx >= 0) {
                        _vals[idx] = valArg
                        return
                    }
                    _keys[count] = key
                    _vals[count] = valArg
                    count++
                }
            }

            fun parsePositive(int x) -> int or MyErr {
                if (x <= 0) return MyErr.Boom
                return x * 10
            }

            fun unwrapGeneric<T>(bool present, T v) -> T {
                val OptBox<T> box = SimpleBox<T>:OptBox<T>()
                if (present) return box.opt(v)!
                T? missing = null
                return missing!
            }

            interface OptBox<T> {
                fun opt(T v) -> T?
            }

            SimpleBox<T>:OptBox<T> {
                fun opt(T v) -> T? = v
            }

            fun compareNullable(int? a, int? b) with Ord<int> -> int = Ord<int>.compare(a, b)

            data Counter {
                var int calls = 0
            }

            fun nextZero(mut Counter c) -> int {
                c.calls++
                return 0
            }

            fun main(System sys) -> void {
                use sys.console

                mut var counter = Counter::{ calls = 0 }
                mut var list = List::empty<int>()
                list.add(10)
                list.add(20)
                list[0] = 5
                list[0] += 3
                val old = list[nextZero(counter)]++
                list[1]--
                Console.writeLine("{old}:{list[0]}:{list[1]}:{counter.calls}")

                mut var users = List::empty<mut Item>()
                users.add(Item::{ name = "Bolt", qty = 1 })
                users[0].qty = 7
                Console.writeLine("{users[0].name}:{users[0].qty}")

                mut var dict = SimpleDict:StrIntDict()
                dict["apples"] = 4
                dict["apples"] += 6
                dict["apples"]++
                Console.writeLine("{dict["apples"]}:{dict.getOrNull("missing") == null}:{list.getOrNull(99) == null}")

                val ok = parsePositive(3) or panic("unexpected error")
                Console.writeLine("{ok}")

                Console.writeLine("{unwrapGeneric<int>(true, 99)}")
                Console.writeLine("{compareNullable(null, 1) < 0}:{compareNullable(5, 5) == 0}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("8:9:19:1\nBolt:7\n11:true:true\n30\n99\ntrue:true\n", output);

        const string nullPanicSource = """
            fun main() -> void {
                mut var list = List::empty<int>()
                val x = list.getOrNull(99)!
            }
            """;
        var nullEx = ShardTestHarness.CompileAndRunMainExpectingException(nullPanicSource);
        Assert.NotNull(nullEx);
        Assert.Equal("unexpected null", nullEx!.Message);

        const string errPanicSource = """
            error BoomErr { Failed }
            fun fail() -> int or BoomErr = BoomErr.Failed
            fun main() -> void {
                val x = fail() or panic("unexpected error")
            }
            """;
        var errEx = ShardTestHarness.CompileAndRunMainExpectingException(errPanicSource);
        Assert.NotNull(errEx);
        Assert.Equal("unexpected error", errEx!.Message);
    }

    [Fact]
    public void IndexMutation_And_BangValidation_RejectsInvalidUsages()
    {
        const string source = """
            error MyErr { Fail }
            fun getErr() -> int or MyErr = MyErr.Fail

            fun bad(List<int> roList, List<string> strList, int notNullable) -> void {
                roList[0] = 1
                roList[0] += 1
                roList[0]++
                val a = notNullable!
                val b = notNullable!!
                val c = getErr()!
                val d = getErr()!!
            }
            """;

        var result = ShardTestHarness.CompileSingle(source);
        var errors = result.Diagnostics.Where(d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error).ToList();
        Assert.Contains(errors, d => d.Message.Contains("read-only"));
        Assert.Contains(errors, d => d.Message.Contains("'++'"));
        Assert.Contains(errors, d => d.Message.Contains("requires a nullable"));
        Assert.Contains(errors, d => d.Message.Contains("postfix '!'"));
        Assert.Contains(errors, d => d.Message.Contains("or panic"));
    }

    [Fact]
    public void EndToEnd_NullableElementList_IntAndString_PreservesNullElementsVsEmptySlots()
    {
        const string source = """
            fun main(System sys) -> void {
                use sys.console

                mut var ints = List::empty<int?>()
                ints.add(10)
                ints.add(null)
                ints.add(30)

                Console.writeLine("{ints[0] == 10}:{ints[1] == null}:{ints[2] == 30}")
                val presentNull = ints.getOrNull(1)
                val missingSlot = ints.getOrNull(99)
                val unwrappedNull = presentNull ?: panic("expected Some(null)")
                Console.writeLine("{presentNull == null}:{unwrappedNull == null}:{missingSlot == null}")
                Console.writeLine("{ints.contains(null)}:{ints.contains(30)}:{ints.contains(99)}")

                var int sum = 0
                var int nullCount = 0
                mut var it = ints.iterator()
                while (it.hasNext()) {
                    val item = it.next()
                    if (item == null) nullCount++
                    else sum += item!
                }
                Console.writeLine("{sum}:{nullCount}")

                ints.removeAt(1)
                Console.writeLine("{ints.size()}:{ints.contains(null)}")

                mut var strs = List::empty<string?>()
                strs.add("hi")
                strs.add(null)
                Console.writeLine("{strs[1] == null}:{strs.contains(null)}:{strs.contains("hi")}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("true:true:true\nfalse:true:true\ntrue:true:false\n40:1\n2:false\ntrue:true:true\n", output);
    }

    [Fact]
    public void EndToEnd_IfExpr_Ternary_Blocks_SmartCast_Interfaces_And_GenericOption()
    {
        const string source = """
            interface Greeter {
                fun greet() -> string
            }
            HiGreeter:Greeter { fun greet() -> string = "hi" }
            ByeGreeter:Greeter { fun greet() -> string = "bye" }

            fun classify(int n) -> string =
                if (n < 0) "neg"
                else if (n == 0) "zero"
                else "pos"

            fun pickOrNull<T>(bool keep, T v) -> T? =
                if (keep) {
                    val copied = v
                    copied
                } else {
                    val ignored = v
                    null
                }

            fun positiveOrPanic(int x) -> int =
                if (x > 0) x else panic("must be positive")

            fun describeNullable(string? s) -> int =
                if (s is not null) s.length() else -1

            fun makeGreeter(bool hi) -> Greeter =
                if (hi) HiGreeter:Greeter() else ByeGreeter:Greeter()

            fun nullableFromTernary(bool some) -> int? =
                if (some) 42 else null

            fun main(System sys) -> void {
                use sys.console
                Console.writeLine("{classify(-5)}:{classify(0)}:{classify(7)}")
                Console.writeLine("{describeNullable("hello")}:{describeNullable(null)}")
                Console.writeLine("{makeGreeter(true).greet()}:{makeGreeter(false).greet()}")
                Console.writeLine("{nullableFromTernary(true) ?: -1}:{nullableFromTernary(false) == null}")
                Console.writeLine("{pickOrNull<int>(true, 9) ?: -1}:{pickOrNull<int>(false, 9) == null}")
                Console.writeLine("{positiveOrPanic(12)}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("neg:zero:pos\n5:-1\nhi:bye\n42:true\n9:true\n12\n", output);

        const string badSource = """
            fun bad(int? condOpt, bool flag) -> void {
                val a = if (condOpt) 1 else 2
                val b = if (flag) 1 else "str"
            }
            """;
        var badResult = ShardTestHarness.CompileSingle(badSource);
        var errors = badResult.Diagnostics.Where(d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error).ToList();
        Assert.Contains(errors, d => d.Message.Contains("cannot be nullable"));
        Assert.Contains(errors, d => d.Message.Contains("Incompatible branch types"));

        Assert.Throws<Shard.Compiler.ParseException>(() =>
            ShardTestHarness.CompileSingle("fun bad() -> int = if (true) 1"));
    }

    [Fact]
    public void EndToEnd_ForEach_Over_List_Set_Map_And_Iterator()
    {
        const string source = """
            data User {
                var string name
                var int age
            }

            fun main(System sys) -> void {
                use sys.console

                mut val nums = List::empty<int>()
                nums.add(1)
                nums.add(2)
                nums.add(3)
                nums.add(4)
                var sum = 0
                for (n in nums) {
                    if (n == 2) continue
                    sum += n
                    if (n == 3) break
                }

                mut val users = List::empty<mut User>()
                users.add(User::{ name = "Alice", age = 18 })
                for (u in users) {
                    u.age += 1
                }

                mut val set = Set::empty<string>()
                set.add("go")
                set.add("shard")
                var setChars = 0
                for (val tag in set) {
                    setChars += tag.length()
                }

                mut val map = Map::empty<string, int>()
                map["a"] = 10
                map["b"] = 20
                var mapSum = 0
                for (entry in map) {
                    mapSum += entry.value
                }
                var keyChars = 0
                for (k in map.keys()) keyChars += k.length()
                var valSum = 0
                for (v in map.values()) valSum += v

                mut val directIt = nums.iterator()
                var directSum = 0
                for (item in directIt) directSum += item

                Console.writeLine("{sum}:{users[0].age}:{setChars}:{mapSum}:{keyChars}:{valSum}:{directSum}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("4:19:7:30:2:30:10\n", output);

        const string badSource = """
            fun bad(int n, Iterator<int> roIter, List<int>? optList) -> void {
                for (x in n) { }
                for (y in roIter) { }
                for (z in optList) { }
            }
            """;
        var badResult = ShardTestHarness.CompileSingle(badSource);
        var errors = badResult.Diagnostics.Where(d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error).ToList();
        Assert.Contains(errors, d => d.Message.Contains("not iterable"));
        Assert.Contains(errors, d => d.Message.Contains("must be") || d.Message.Contains("read-only"));
        Assert.Contains(errors, d => d.Message.Contains("nullable"));
    }

    [Fact]
    public void EndToEnd_LibraryCompositeKey_SelectScoping_And_LibraryImmutabilityErrors()
    {
        const string source = """
            library interface Math {
                fun baseOffset() -> int
                fun max(int a, int b) -> int
            }

            library interface Extra {
                fun tag() -> string
            }

            library Base:Math {
                val factor = 10
                fun baseOffset() -> int = factor
                fun max(int a, int b) -> int = if (a > b) a else b
            }

            library Fast:Math {
                by Base:Math
                fun max(int a, int b) -> int = if (a > b) a * 2 else b * 2
            }

            library Fast:Extra {
                val prefix = "ok"
                fun tag() -> string = prefix
            }

            fun main(System sys) -> void {
                use sys.console
                val direct = Fast:Math::max(2, 5)
                val fieldDirect = Base:Math::factor
                val extra = Fast:Extra::tag()

                uselib Base:Math
                val outer = Math::max(2, 5)
                var inner = 0
                {
                    uselib Fast:Math
                    inner = Math::max(2, 5) + Math::baseOffset()
                }
                val restored = Math::max(2, 5)
                Console.writeLine("{direct}:{fieldDirect}:{Fast:Extra::prefix}:{extra}:{outer}:{inner}:{restored}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("10:10:ok:ok:5:20:5\n", output);

        const string badSource = """
            library interface MathOps {
                fun add(int a, int b) -> int
                mut fun badIfaceMut() -> void
            }

            library Base:MathOps {
                var int a = 1
                var b = 2
                mut val c = 3
                mut var d = 4
                mut List<int> mutList = List::empty<int>()
                fun add(int x, int y) -> int = x + y
                mut fun badLibMut() -> void { }
            }

            library Standalone {
                fun ping() -> int = 1
            }

            fun testErrors() -> void {
                val err1 = Base::add(1, 2)
                val err2 = MathOps::add(1, 2)
                uselib Standalone
                uselib MathOps
                uselib Missing:MathOps
            }
            """;

        var badResult = ShardTestHarness.CompileSingle(badSource);
        var errors = badResult.Diagnostics
            .Where(d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error)
            .Select(d => d.Message)
            .ToList();

        Assert.Contains(errors, m => m.Contains("mut fun badIfaceMut"));
        Assert.Contains(errors, m => m.Contains("'var' field 'a'"));
        Assert.Contains(errors, m => m.Contains("'var' member 'b'"));
        Assert.Contains(errors, m => m.Contains("'mut' is not allowed on member 'c'"));
        Assert.Contains(errors, m => m.Contains("'var' member 'd'"));
        Assert.Contains(errors, m => m.Contains("'mut' is not allowed on field 'mutList'"));
        Assert.Contains(errors, m => m.Contains("mut fun badLibMut"));
        Assert.Contains(errors, m => m.Contains("Base"));
        Assert.Contains(errors, m => m.Contains("Cannot call method 'add' directly on library interface 'MathOps'"));
        Assert.Contains(errors, m => m.Contains("Library 'Standalone' does not implement a 'library interface'"));
        Assert.Contains(errors, m => m.Contains("Cannot 'uselib' library interface 'MathOps' directly"));
        Assert.Contains(errors, m => m.Contains("Unknown library 'Missing:MathOps'"));
    }

    [Fact]
    public void EndToEnd_GenericDelegation_OpenAndSpecialized_WithInheritedGenericInterface_Works()
    {
        const string source = """
            interface Cache<K, V> : Indexed<V, K>, Sized {
                mut fun put(K key, V value) -> V?
                fun peek(K key) -> V?
                fun hasValue(K key, V expected) with Eq<V> -> bool
            }

            MapCache<K, V>:Cache<K, V>() uses Hash<K>, Eq<K> {
                mut val _store = Map::empty<K, V>()

                fun size() -> int = _store.size()
                fun isEmpty() -> bool = _store.isEmpty()
                fun get(K index) -> V = _store.get(index)
                fun getOrNull(K index) -> V? = _store.getOrNull(index)
                fun peek(K key) -> V? = _store.getOrNull(key)
                mut fun put(K key, V value) -> V? = _store.put(key, value)
                fun hasValue(K key, V expected) with Eq<V> -> bool {
                    val found = _store.getOrNull(key)
                    if (found is null) return false
                    return found == expected
                }
            }

            Metered<K, V>:Cache<K, V>(mut Cache<K, V> next) {
                by next

                var int _peeks = 0

                fun peek(K key) -> V? = next.peek(key)
                mut fun put(K key, V value) -> V? {
                    _peeks++
                    return next.put(key, value)
                }
            }

            IntCache:Cache<string, int>(mut Cache<string, int> next) {
                by next
            }

            fun main(System sys) -> void {
                use sys.console

                mut Cache<string, int> inner = MapCache<string, int>:Cache<string, int>()
                mut Cache<string, int> metered = Metered<string, int>:Cache<string, int>(inner)
                mut Cache<string, int> specialized = IntCache:Cache<string, int>(metered)

                val p1 = specialized.put("a", 10)
                val p2 = specialized.put("a", 20)
                val got = specialized.getOrNull("a")
                val miss = specialized.getOrNull("z")

                Console.writeLine("{p1 == null}:{p2 ?: -1}:{got ?: -1}:{miss == null}:{specialized.size()}:{specialized.hasValue("a", 20)}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("true:10:20:true:1:true\n", output);
    }

    [Fact]
    public void EndToEnd_NestedOptionality_DistinguishesSomeNullFromNone_AcrossElvisNarrowingAndExpect()
    {
        const string source = """
            interface Cache<K, V> {
                mut fun put(K key, V value) -> V?
                fun peek(K key) -> V?
            }

            Simple<K, V>:Cache<K, V>() uses Hash<K>, Eq<K> {
                mut val _store = Map::empty<K, V>()

                mut fun put(K key, V value) -> V? = _store.put(key, value)
                fun peek(K key) -> V? = _store.getOrNull(key)
            }

            fun main(System sys) -> void {
                use sys.console

                mut Cache<string, string?> cache = Simple<string, string?>:Cache<string, string?>()
                val firstInsert = cache.put("null-key", null)
                val overwriteNull = cache.put("null-key", "filled")
                val backToNull = cache.put("null-key", null)

                val peekPresentNull = cache.peek("null-key")
                val peekMissing = cache.peek("missing")
                val unwrappedElvis = peekPresentNull ?: panic("expected Some(null)")
                val unwrappedBang = peekPresentNull!

                var string narrowed = "miss"
                if (peekPresentNull is not null) {
                    if (peekPresentNull is null) {
                        narrowed = "some-null"
                    } else {
                        narrowed = peekPresentNull
                    }
                }

                val sameNullEntries = peekPresentNull == cache.peek("null-key")
                val nullVsMiss = peekPresentNull == peekMissing

                Console.writeLine("{firstInsert == null}:{overwriteNull == null}:{(overwriteNull ?: panic("x")) == null}:{backToNull ?: "none"}")
                Console.writeLine("{peekPresentNull == null}:{peekMissing == null}:{unwrappedElvis == null}:{unwrappedBang == null}:{narrowed}:{sameNullEntries}:{nullVsMiss}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("true:false:true:filled\nfalse:true:true:true:some-null:true:false\n", output);
    }

    [Fact]
    public void EndToEnd_NestedOptionality_WorksWithExpectMatchers()
    {
        const string source = """
            use Expect

            test "nested optionality in Map<string, string?> with Expect" {
                mut val m = Map::empty<string, string?>()
                val inserted = m.put("k", null)
                expect(inserted).toBeNull()

                val peeked = m.getOrNull("k")
                expect(peeked).toNotBeNull()
                expect(peeked).toBeSome(null)

                val unwrapped = peeked ?: panic("expected Some(null)")
                expect(unwrapped).toBeNull()

                val removed = m.remove("k")
                expect(removed).toNotBeNull()
                expect(removed).toBeSome(null)
                expect(m.remove("k")).toBeNull()
            }
            """;

        var (exitCode, testOutput) = ShardTestHarness.CompileAndRunTests(source);
        Assert.Equal(0, exitCode);
        Assert.Contains("1 passed, 0 failed", testOutput);
    }

    [Fact]
    public void EndToEnd_GenericNullableErrorUnionReturn_AndLibraryCallingTopLevelFunction_Work()
    {
        const string source = """
            error PutError {
                InvalidTtl(int ttl)
            }

            interface Store<K, V> {
                mut fun put(K key, V value, int ttl) -> V? or PutError
            }

            Mem<K, V>:Store<K, V>() uses Hash<K>, Eq<K> {
                mut val Map<K, V> _data = Map::empty<K, V>()

                mut fun put(K key, V value, int ttl) -> V? or PutError {
                    if (ttl <= 0) return PutError.InvalidTtl(ttl)
                    val prev = _data.put(key, value)
                    if (prev is null) return null
                    return prev
                }
            }

            fun formatPct(int num, int den) -> string = if (den <= 0) "0%" else "{(num * 100) / den}%"

            library Fmt {
                fun render(int num, int den) -> string = "rate={formatPct(num, den)}"
            }

            fun main(System sys) -> void {
                use sys.console

                mut Store<string, int> ints = Mem<string, int>:Store<string, int>()
                val i1 = ints.put("a", 10, 60) or panic("i1")
                val i2 = ints.put("a", 20, 60) or panic("i2")
                val iBad = ints.put("b", 1, 0) or -1

                mut Store<string, string?> strs = Mem<string, string?>:Store<string, string?>()
                val s1 = strs.put("k", null, 60) or panic("s1")
                val s2 = strs.put("k", "hi", 60) or panic("s2")
                val s2Val = s2 ?: panic("expected Some(null)")
                val sBad = strs.put("bad", "x", 0) or {
                    val _err = error
                    null
                }

                Console.writeLine("{i1 == null}:{i2 ?: -1}:{iBad}:{s1 == null}:{s2 == null}:{s2Val == null}:{sBad is null}:{Fmt::render(3, 4)}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("true:10:-1:true:false:true:true:rate=75%\n", output);
    }

    [Fact]
    public void EndToEnd_CrossNamespaceNullableErrorUnionReturnNull_Works()
    {
        var files = new Shard.Compiler.Pipeline.SourceFile[]
        {
            new("domain/models.shard", """
                data Heading {
                    int level
                    string title
                }

                error ParseError {
                    InvalidHeadingLevel(int level)
                }
                """),
            new("parser/scanner.shard", """
                import domain
                import std/string

                library HeadingScanner {
                    fun parseAtxHeading(string line) -> Heading? or ParseError {
                        if (line.isEmpty()) return null
                        if (line == "bad") return ParseError.InvalidHeadingLevel(7)
                        return Heading::{ level = 1, title = line }
                    }
                }
                """),
            new("main.shard", """
                import domain
                import parser
                import std/system

                fun main(System sys) -> void {
                    use sys.console

                    val emptyRes = HeadingScanner::parseAtxHeading("") or panic("empty")
                    val okRes = HeadingScanner::parseAtxHeading("Intro") or panic("ok")
                    var string errTag = "none"
                    val badRes = HeadingScanner::parseAtxHeading("bad") or {
                        val e = error
                        if (e is ParseError.InvalidHeadingLevel) errTag = "level:{e.level}"
                        null
                    }
                    val okTitle = if (okRes is not null) okRes.title else "none"
                    Console.writeLine("{emptyRes is null}:{okTitle}:{badRes is null}:{errTag}")
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal("true:Intro:true:level:7\n", output);
    }
}
