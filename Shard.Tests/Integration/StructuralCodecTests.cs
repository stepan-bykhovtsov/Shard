using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

public sealed class StructuralCodecTests
{
    private static string LoadStlFile(string relativePath) =>
        File.ReadAllText(Path.Combine(ShardTestHarness.StlDirectory, relativePath));

    private static string LoadExampleFile(string relativePath)
    {
        string repoRoot = Directory.GetParent(Directory.GetParent(ShardTestHarness.StlDirectory)!.FullName)!.FullName;
        return File.ReadAllText(Path.Combine(repoRoot, "examples", "json-parser", relativePath));
    }

    [Fact]
    public void JsonParserExample_RoundTripsUser_And_ReportsStructuredDecodeErrors()
    {
        var files = new[]
        {
            new SourceFile("util.shard", LoadExampleFile("util.shard")),
            new SourceFile("json.shard", LoadExampleFile("json.shard")),
            new SourceFile("json_serialization.shard", LoadExampleFile("json_serialization.shard")),
            new SourceFile("main.shard", """
                import stl/system
                import stl/collections
                import stl/reflection
                import stl/string

                data Address {
                    string city
                    string? street
                }

                data User {
                    int id
                    string name
                    int age
                    Address address
                    List<int> friendIds
                }

                fun formatErr(DecodeError err) -> string {
                    if (err is DecodeError.MissingField) return "missing:{err.field}"
                    if (err is DecodeError.UnexpectedType) return "type:{err.expected}:{err.actual}"
                    if (err is DecodeError.InvalidValue) return "invalid:{err.message}"
                    return "other"
                }

                fun main(System sys) {
                    use sys.console
                    use CompactOptions:SerializationOptions()

                    val okRaw = "\{\"id\":1,\"name\":\"Alice\",\"age\":30,\"address\":\{\"city\":\"Berlin\"},\"friendIds\":[2,3,42]}"
                    val user = JsonSerializer::deserializeJson<User>(okRaw) or panic("unexpected decode failure")
                    Console.writeLine("ok:{user.id}:{user.name}:{user.age}:{user.address.city}:{user.friendIds.size()}")
                    Console.writeLine("streetNull:{user.address.street is null}")

                    val reEncoded = JsonSerializer::serialize<User>(user)
                    val roundTripped = JsonSerializer::deserializeJson<User>(reEncoded) or panic("round-trip failed")
                    Console.writeLine("rt:{roundTripped.id}:{roundTripped.address.city}:{roundTripped.friendIds[2]}")

                    val missingRaw = "\{\"id\":1,\"name\":\"Alice\",\"address\":\{\"city\":\"Berlin\"},\"friendIds\":[]}"
                    val dummy1 = JsonSerializer::deserializeJson<User>(missingRaw) or {
                        Console.writeLine("e1:{formatErr(error)}")
                        User::{ id = 0, name = "", age = 0, address = Address::{ city = "", street = null }, friendIds = List::empty<int>() }
                    }

                    val badTypeRaw = "\{\"id\":\"nope\",\"name\":\"Alice\",\"age\":30,\"address\":\{\"city\":\"Berlin\"},\"friendIds\":[]}"
                    val dummy2 = JsonSerializer::deserializeJson<User>(badTypeRaw) or {
                        Console.writeLine("e2:{formatErr(error)}")
                        User::{ id = 0, name = "", age = 0, address = Address::{ city = "", street = null }, friendIds = List::empty<int>() }
                    }

                    val badIntRaw = "\{\"id\":1.5,\"name\":\"Alice\",\"age\":30,\"address\":\{\"city\":\"Berlin\"},\"friendIds\":[]}"
                    val dummy3 = JsonSerializer::deserializeJson<User>(badIntRaw) or {
                        Console.writeLine("e3:{formatErr(error)}")
                        User::{ id = 0, name = "", age = 0, address = Address::{ city = "", street = null }, friendIds = List::empty<int>() }
                    }
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal(
            "ok:1:Alice:30:Berlin:3\n" +
            "streetNull:True\n" +
            "rt:1:Berlin:42\n" +
            "e1:missing:age\n" +
            "e2:type:number:string\n" +
            "e3:invalid:Expected integer number, got '1.5'\n",
            output);
    }

    [Fact]
    public void StructuralCodec_SupportsPrimitivesGenericDataRecursiveDataCollectionsAndMutFields()
    {
        var files = new[]
        {
            new SourceFile("util.shard", LoadExampleFile("util.shard")),
            new SourceFile("json.shard", LoadExampleFile("json.shard")),
            new SourceFile("json_serialization.shard", LoadExampleFile("json_serialization.shard")),
            new SourceFile("main.shard", """
                import stl/system
                import stl/collections
                import stl/reflection
                import stl/string

                data Empty {
                }

                data Box<T> {
                    T value
                    T? opt
                }

                data Node {
                    int value
                    Node? next
                }

                data Bag {
                    mut List<int> items
                    char grade
                    bool active
                    double score
                }

                fun encodeIterable(Iterable<int> seq) with Encode<Iterable<int>>, SerializationOptions -> string {
                    return JsonSerializer::serialize<Iterable<int>>(seq)
                }

                fun main(System sys) {
                    use sys.console
                    use CompactOptions:SerializationOptions()

                    val empty = JsonSerializer::deserializeJson<Empty>("\{}") or panic("empty")
                    Console.writeLine("empty:{JsonSerializer::serialize<Empty>(empty)}")

                    val intBox = JsonSerializer::deserializeJson<Box<int>>("\{\"value\":7,\"opt\":9}") or panic("intBox")
                    val intBoxNull = JsonSerializer::deserializeJson<Box<int>>("\{\"value\":7,\"opt\":null}") or panic("intBoxNull")
                    val strBox = JsonSerializer::deserializeJson<Box<string>>("\{\"value\":\"hi\",\"opt\":\"yo\"}") or panic("strBox")
                    val intBoxObj = Json::parseJsonValue(JsonSerializer::serialize<Box<int>>(intBox)).asJsonObject()
                    val intBoxNullObj = Json::parseJsonValue(JsonSerializer::serialize<Box<int>>(intBoxNull)).asJsonObject()
                    val strBoxObj = Json::parseJsonValue(JsonSerializer::serialize<Box<string>>(strBox)).asJsonObject()
                    val ibVal = intBoxObj["value"].asJsonLiteral().asNumber()
                    val ibOpt = intBoxObj["opt"].asJsonLiteral().asNumber()
                    val ibNullIsNull = intBoxNullObj["opt"].isNull()
                    val sbVal = strBoxObj["value"].asJsonLiteral().asString()
                    val sbOpt = strBoxObj["opt"].asJsonLiteral().asString()
                    Console.writeLine("box:{String::fromDouble(ibVal)}:{String::fromDouble(ibOpt)}:{ibNullIsNull}:{sbVal}:{sbOpt}")

                    val listOpt = JsonSerializer::deserializeJson<List<string?>>("[\"a\",null,\"b\"]") or panic("listOpt")
                    Console.writeLine("listOpt:{listOpt.size()}:{listOpt[1] is null}:{JsonSerializer::serialize<List<string?>>(listOpt)}")

                    val node = Node::{ value = 1, next = Node::{ value = 2, next = null } }
                    val nodeJson = JsonSerializer::serialize<Node>(node)
                    val node2 = JsonSerializer::deserializeJson<Node>(nodeJson) or panic("node")
                    val n2Next = node2.next ?: panic("missing next")
                    Console.writeLine("node:{node2.value}:{n2Next.value}:{n2Next.next is null}")

                    val intSet = JsonSerializer::deserializeJson<Set<int>>("[3,1,3,2]") or panic("set")
                    Console.writeLine("set:{intSet.size()}:{intSet.contains(2)}")

                    val scores = JsonSerializer::deserializeJson<Map<string, int>>("\{\"a\":10,\"b\":20}") or panic("map")
                    val scoreA = scores["a"]
                    val scoreB = scores["b"]
                    Console.writeLine("map:{scores.size()}:{scoreA}:{scoreB}")

                    val bagJson = "\{\"items\":[5,6],\"grade\":\"A\",\"active\":true,\"score\":9.5}"
                    val bag = JsonSerializer::deserializeJson<Bag>(bagJson) or panic("bag")
                    Console.writeLine("bag:{bag.items.size()}:{bag.grade}:{bag.active}:{String::fromDouble(bag.score)}")

                    mut val seqItems = List::empty<int>()
                    seqItems.add(4)
                    seqItems.add(5)
                    Console.writeLine("iter:{encodeIterable(seqItems)}")
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal(
            "empty:{}\n" +
            "box:7:9:True:hi:yo\n" +
            "listOpt:3:True:[\"a\",null,\"b\"]\n" +
            "node:1:2:True\n" +
            "set:3:True\n" +
            "map:2:10:20\n" +
            "bag:2:A:True:9.5\n" +
            "iter:[4,5]\n",
            output);
    }

    [Fact]
    public void StructuralCodec_SupportsNullableSetAndMapKeys()
    {
        const string source = """
            import stl/system
            import stl/collections
            import stl/reflection

            interface Dummy { fun noop() -> void }

            TestSeqDecoder:SeqDecoder {
                var int idx = 0
                fun hasNext() -> bool = idx < 2
                mut fun next<T>() with Decode<T> -> T or DecodeError {
                    val i = idx
                    idx++
                    mut val dec = TestValDecoder:Decoder(i == 0)
                    return Decode<T>.decode(dec)
                }
            }

            TestMapDecoder:MapDecoder {
                var int idx = 0
                var bool readingNull = false
                fun hasNext() -> bool = idx < 2
                mut fun nextKey<K>() with Decode<K> -> K or DecodeError {
                    readingNull = idx == 0
                    mut val dec = TestValDecoder:Decoder(readingNull)
                    return Decode<K>.decode(dec)
                }
                mut fun nextValue<V>() with Decode<V> -> V or DecodeError {
                    val isNullKey = readingNull
                    idx++
                    mut val dec = TestValDecoder:Decoder(false)
                    if (isNullKey) {
                        return Decode<V>.decode(TestStrDecoder:Decoder("zero"))
                    }
                    return Decode<V>.decode(TestStrDecoder:Decoder("one"))
                }
            }

            TestValDecoder:Decoder(bool _isNull) {
                fun isNull() -> bool = _isNull
                fun readInt() -> int or DecodeError = 7
                fun readDouble() -> double or DecodeError = 7.0
                fun readBool() -> bool or DecodeError = true
                fun readChar() -> char or DecodeError = 'a'
                fun readString() -> string or DecodeError = "x"
                mut fun beginStruct(string typeName) -> mut StructDecoder or DecodeError = DecodeError.UnexpectedType("object", "scalar")
                mut fun endStruct(mut StructDecoder structIn) -> void or DecodeError { return }
                mut fun beginSeq() -> mut SeqDecoder or DecodeError = TestSeqDecoder:SeqDecoder()
                mut fun endSeq(mut SeqDecoder seqIn) -> void or DecodeError { return }
                mut fun beginMap() -> mut MapDecoder or DecodeError = TestMapDecoder:MapDecoder()
                mut fun endMap(mut MapDecoder mapIn) -> void or DecodeError { return }
            }

            TestStrDecoder:Decoder(string _s) {
                fun isNull() -> bool = false
                fun readInt() -> int or DecodeError = 0
                fun readDouble() -> double or DecodeError = 0.0
                fun readBool() -> bool or DecodeError = false
                fun readChar() -> char or DecodeError = 'z'
                fun readString() -> string or DecodeError = _s
                mut fun beginStruct(string typeName) -> mut StructDecoder or DecodeError = DecodeError.UnexpectedType("object", "string")
                mut fun endStruct(mut StructDecoder structIn) -> void or DecodeError { return }
                mut fun beginSeq() -> mut SeqDecoder or DecodeError = DecodeError.UnexpectedType("array", "string")
                mut fun endSeq(mut SeqDecoder seqIn) -> void or DecodeError { return }
                mut fun beginMap() -> mut MapDecoder or DecodeError = DecodeError.UnexpectedType("object", "string")
                mut fun endMap(mut MapDecoder mapIn) -> void or DecodeError { return }
            }

            fun decodeSet(mut Decoder d) with Decode<Set<int?>> -> Set<int?> or DecodeError = Decode<Set<int?>>.decode(d)
            fun decodeMap(mut Decoder d) with Decode<Map<int?, string>> -> Map<int?, string> or DecodeError = Decode<Map<int?, string>>.decode(d)

            fun main(System sys) {
                use sys.console
                mut val d1 = TestValDecoder:Decoder(false)
                val s = decodeSet(d1) or panic("set")
                mut val d2 = TestValDecoder:Decoder(false)
                val m = decodeMap(d2) or panic("map")
                Console.writeLine("{s.size()}:{s.contains(null)}:{s.contains(7)}:{m.size()}:{m.get(null)}:{m.get(7)}")
            }
            """;

        string output = ShardTestHarness.CompileAndRunProject([new SourceFile("main.shard", source)]);
        Assert.Equal("2:True:True:2:zero:one\n", output);
    }

    [Fact]
    public void StructuralCodec_SupportsLexicalUseOverride_And_Revoke()
    {
        var files = new[]
        {
            new SourceFile("util.shard", LoadExampleFile("util.shard")),
            new SourceFile("json.shard", LoadExampleFile("json.shard")),
            new SourceFile("json_serialization.shard", LoadExampleFile("json_serialization.shard")),
            new SourceFile("main.shard", """
                import stl/system
                import stl/reflection

                data Tag {
                    string name
                }

                fun main(System sys) {
                    use sys.console
                    use CompactOptions:SerializationOptions()

                    val tag = Tag::{ name = "shard" }
                    val before = JsonSerializer::serialize<Tag>(tag)
                    var string inside = ""
                    {
                        use Encode<Tag> {
                            fun encode(Tag value, mut Encoder target) -> void {
                                target.writeString("custom:{value.name}")
                            }
                        }
                        inside = JsonSerializer::serialize<Tag>(tag)
                    }
                    val after = JsonSerializer::serialize<Tag>(tag)
                    Console.writeLine("{before}|{inside}|{after}")
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal("{\"name\":\"shard\"}|\"custom:shard\"|{\"name\":\"shard\"}\n", output);

        var revoked = ShardTestHarness.CompileSingle("""
            import stl/collections
            import stl/reflection

            data Item { int id }

            fun badRevoked() -> void {
                revoke Encode<Item>
                revoke Decode<List<int>>
                fun takeEncode(Item i) with Encode<Item> -> void { }
                fun takeDecode() with Decode<List<int>> -> void { }
                takeEncode(Item::{ id = 1 })
                takeDecode()
            }
            """);
        var errors = revoked.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Message).ToList();
        Assert.Contains(errors, m => m.Contains("Encode<Item>") && m.Contains("was revoked"));
        Assert.Contains(errors, m => m.Contains("Decode<") && m.Contains("List<int>") && m.Contains("was revoked"));
    }

    [Fact]
    public void StructuralCodec_RejectsUnsupportedTypes_And_EmitsZeroSystemReflection()
    {
        var unsupported = ShardTestHarness.CompileSingle("""
            import stl/collections
            import stl/reflection

            interface Service { fun ping() -> void }
            data Holder { Service svc }

            fun useHolderEncode() with Encode<Holder> -> void { }
            fun useHolderDecode() with Decode<Holder> -> void { }
            fun useServiceEncode() with Encode<Service> -> void { }
            fun useIterableDecode() with Decode<Iterable<int>> -> void { }

            fun main() {
                useHolderEncode()
                useHolderDecode()
                useServiceEncode()
                useIterableDecode()
            }
            """);
        var errors = unsupported.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Message).ToList();
        Assert.Contains(errors, m => m.Contains("Encode<Holder>"));
        Assert.Contains(errors, m => m.Contains("Decode<Holder>"));
        Assert.Contains(errors, m => m.Contains("Encode<Service>"));
        Assert.Contains(errors, m => m.Contains("Decode<") && m.Contains("Iterable<int>"));

        var filesWithoutCompiler = new[]
        {
            new SourceFile("stl/collections/array.shard", LoadStlFile("collections/array.shard")),
            new SourceFile("stl/collections/collections.shard", LoadStlFile("collections/collections.shard")),
            new SourceFile("stl/collections/list.shard", LoadStlFile("collections/list.shard")),
            new SourceFile("stl/collections/map.shard", LoadStlFile("collections/map.shard")),
            new SourceFile("stl/collections/set.shard", LoadStlFile("collections/set.shard")),
            new SourceFile("stl/reflection/codec.shard", LoadStlFile("reflection/codec.shard")),
            new SourceFile("main.shard", """
                import stl/collections
                import stl/reflection

                data Person {
                    string name
                    int age
                }

                NoopEncoder:Encoder {
                    mut fun writeNull() -> void { }
                    mut fun writeInt(int value) -> void { }
                    mut fun writeDouble(double value) -> void { }
                    mut fun writeBool(bool value) -> void { }
                    mut fun writeChar(char value) -> void { }
                    mut fun writeString(string value) -> void { }
                    mut fun beginStruct(string typeName) -> mut StructEncoder = StructEncoder {
                        mut fun field<T>(string name, T value) with Encode<T> -> void { }
                    }
                    mut fun endStruct(mut StructEncoder structOut) -> void { }
                    mut fun beginSeq() -> mut SeqEncoder = SeqEncoder {
                        mut fun item<T>(T value) with Encode<T> -> void { }
                    }
                    mut fun endSeq(mut SeqEncoder seqOut) -> void { }
                    mut fun beginMap() -> mut MapEncoder = MapEncoder {
                        mut fun entry<K, V>(K key, V value) with Encode<K>, Encode<V> -> void { }
                    }
                    mut fun endMap(mut MapEncoder mapOut) -> void { }
                }

                fun runEncode(Person p) with Encode<Person> -> void {
                    mut val enc = NoopEncoder:Encoder()
                    Encode<Person>.encode(p, enc)
                }

                fun main() {
                    runEncode(Person::{ name = "Alice", age = 30 })
                }
                """)
        };

        var result = ShardTestHarness.CompileProject(filesWithoutCompiler, includeStl: false);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.NotNull(result.EmittedCSharp);
        Assert.DoesNotContain("System.Reflection", result.EmittedCSharp);
        Assert.DoesNotContain("Activator.CreateInstance", result.EmittedCSharp);
        Assert.DoesNotContain("MakeGenericMethod", result.EmittedCSharp);
    }
}
