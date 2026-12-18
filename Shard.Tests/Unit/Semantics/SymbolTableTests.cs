using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Tests.Unit.Semantics;

public sealed class SymbolTableTests
{
    private static ISymbolTable BuildTable(string source)
    {
        var tokens = new ShardLexer(source, "sym.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("sym.shard");
        var table = new SymbolTable();
        table.Register(unit);
        return table;
    }

    [Fact]
    public void InterfaceClosureAndAtomicParts_ResolveHierarchy()
    {
        var table = BuildTable("""
            interface In { fun read() -> string }
            interface Out { fun write(string s) -> void }
            interface Mid : In
            interface Console : Mid, Out
            """);

        var closure = table.GetInterfaceClosure("Console").ToList();
        Assert.Equal(["Console", "Mid", "Out", "In"], closure);

        var atomic = table.GetAtomicParts("Console").ToList();
        Assert.Equal(["Out", "In"], atomic);
    }

    [Fact]
    public void CanCastUp_AllowsUpcastAndRejectsDowncast()
    {
        var table = BuildTable("""
            interface Base { fun a() -> void }
            interface Child : Base { fun b() -> void }
            Impl:Child {
                fun a() -> void { }
                fun b() -> void { }
            }
            data Point { int x }
            """);

        Assert.True(table.CanCastUp("Impl:Child", "Impl:Child"));
        Assert.True(table.CanCastUp("Impl:Child", "Child"));
        Assert.True(table.CanCastUp("Impl:Child", "Base"));
        Assert.True(table.CanCastUp("Child", "Base"));

        Assert.False(table.CanCastUp("Base", "Child"));
        Assert.False(table.CanCastUp("Base", "Impl:Child"));
        Assert.False(table.CanCastUp("Point", "Base"));
    }

    [Fact]
    public void FindFieldMethodAndMemberType_ResolveAcrossHierarchy()
    {
        var table = BuildTable("""
            interface Base {
                int id
                fun ping() -> string
            }
            interface Sub : Base {
                fun count() -> int
            }
            Impl:Sub {
                int ownField = 1
                fun ping() -> string = "ok"
                fun count() -> int = 2
            }
            library interface Math { fun abs(int x) -> int }
            library Fast:Math { fun abs(int x) -> int = x }
            data Person { string name }
            """);

        Assert.True(table.IsKnownType("int"));
        Assert.True(table.IsKnownType("Sub"));
        Assert.True(table.IsKnownType("Impl:Sub"));
        Assert.True(table.IsKnownType("Person"));
        Assert.True(table.IsLibrary("Math"));
        Assert.True(table.IsLibrary("Fast:Math"));
        Assert.False(table.IsLibrary("Fast"));
        Assert.Equal("Sub", table.GetImplementationInterface("Impl:Sub"));

        Assert.Equal("int", table.ResolveMemberType("Impl:Sub", "id"));
        Assert.Equal("int", table.ResolveMemberType("Impl:Sub", "ownField"));
        Assert.Equal("string", table.ResolveMemberType("Sub", "ping"));
        Assert.Equal("int", table.ResolveMemberType("Sub", "count"));
        Assert.Equal("string", table.ResolveMemberType("Person", "name"));
        Assert.Null(table.ResolveMemberType("Person", "missing"));
        Assert.Null(table.GetImplementationInterface("Unknown:Sub"));
        Assert.False(table.IsKnownType("MissingType"));
    }

    [Fact]
    public void GetAllInterfaceMembers_DeduplicatesDiamondHierarchies()
    {
        var table = BuildTable("""
            interface Root {
                int version
                fun ping() -> void
            }
            interface Left : Root {
                fun ping() -> void
                fun leftOnly() -> int
            }
            interface Right : Root {
                int version
                fun rightOnly() -> int
            }
            interface Combined : Left, Right
            """);

        var methodNames = table.GetAllInterfaceMethods("Combined").Select(m => m.Name).ToList();
        var fieldNames = table.GetAllInterfaceFields("Combined").Select(f => f.Name).ToList();

        Assert.Equal(["ping", "leftOnly", "rightOnly"], methodNames);
        Assert.Equal(["version"], fieldNames);
        Assert.NotNull(table.FindMethod("Combined", "leftOnly"));
        Assert.NotNull(table.FindField("Combined", "version"));
        Assert.Null(table.FindMethod("Combined", "nope"));
    }
}
