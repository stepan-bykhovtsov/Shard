using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen;
using Shard.Compiler.CodeGen.Types;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Tests.Unit.CodeGen;

public sealed class CSharpTypeMapperTests
{
    private readonly ITypeMapper _mapper = new CSharpTypeMapper();

    [Fact]
    public void EscapesCSharpKeywords_AndLeavesOthersUntouched()
    {
        Assert.Equal("@base", _mapper.EscapeIdentifier("base"));
        Assert.Equal("@class", _mapper.EscapeIdentifier("class"));
        Assert.Equal("player", _mapper.EscapeIdentifier("player"));
    }

    [Fact]
    public void MapsTypes_Implementations_AndNullables()
    {
        var tokens = new ShardLexer("""
            interface Clock { fun now() -> int }
            Fixed:Clock { fun now() -> int = 1 }
            """, "m.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("m.shard");
        var symbols = new SymbolTable();
        symbols.Register(unit);

        Assert.Equal("void", _mapper.MapType(null, symbols));
        Assert.Equal("int?", _mapper.MapType(new TypeRef("int", [], IsNullable: true), symbols));
        Assert.Equal("__Impl_Fixed_Clock", _mapper.MapTypeName("Fixed:Clock", symbols));
        Assert.Equal("__Impl_Fixed_Clock", _mapper.GetImplClassName("Fixed", "Clock"));
    }

    [Fact]
    public void MapsErrorUnionTypeRefs_ToShardResult_IncludingVoidAndNullableValues()
    {
        var symbols = new SymbolTable();
        var ioErr = new TypeRef("IoError", []);

        Assert.Equal("ShardResult<int, IoError>", _mapper.MapType(new TypeRef("int", [], ErrorType: ioErr), symbols));
        Assert.Equal("ShardResult<ShardUnit, IoError>", _mapper.MapType(new TypeRef("void", [], ErrorType: ioErr), symbols));
        Assert.Equal("ShardResult<string?, IoError>", _mapper.MapType(new TypeRef("string", [], IsNullable: true, ErrorType: ioErr), symbols));
    }

    [Fact]
    public void FormatsMethodParams_WithSynthesizedCapabilities()
    {
        var symbols = new SymbolTable();
        var fn = new FunctionDecl(
            null,
            "log",
            [new Parameter(new TypeRef("string", []), "msg")],
            [
                new CapabilityRequirement(new TypeRef("ConsoleOutput", []), null),
                new CapabilityRequirement(new TypeRef("Clock", []), "clk")
            ],
            null);

        string formatted = _mapper.FormatMethodParams(fn, symbols);
        Assert.Equal("string msg, ConsoleOutput __with_ConsoleOutput, Clock clk", formatted);
    }

    [Fact]
    public void ReturnsDefaults_AndEscapesStrings()
    {
        Assert.Equal("\"\"", _mapper.DefaultValueFor("string"));
        Assert.Equal("0", _mapper.DefaultValueFor("int"));
        Assert.Equal("0.0", _mapper.DefaultValueFor("double"));
        Assert.Equal("false", _mapper.DefaultValueFor("bool"));
        Assert.Equal("default!", _mapper.DefaultValueFor("Custom"));
        Assert.Equal("a\\n\\\"b\\\"\\\\c", _mapper.EscapeStringLiteral("a\n\"b\"\\c"));
    }
}
