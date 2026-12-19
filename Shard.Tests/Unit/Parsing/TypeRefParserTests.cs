using Shard.Compiler;
using Shard.Compiler.Ast;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Parsing.Structure;

namespace Shard.Tests.Unit.Parsing;

public sealed class TypeRefParserTests
{
    private static TypeRef Parse(string source)
    {
        var stream = new TokenStream(new ShardLexer(source, "type.shard").Tokenize());
        return new TypeRefParser().ParseTypeRef(stream);
    }

    [Fact]
    public void ParsesSimpleNullableMutableAndGenericTypes()
    {
        var simple = Parse("int");
        Assert.Equal("int", simple.Name);
        Assert.False(simple.IsNullable);
        Assert.False(simple.IsMutable);
        Assert.Empty(simple.TypeArgs);

        var mutNull = Parse("mut string?");
        Assert.Equal("string", mutNull.Name);
        Assert.True(mutNull.IsMutable);
        Assert.True(mutNull.IsNullable);

        var generic = Parse("ArrayOf<5, ArrayOf<int?>>");
        Assert.Equal("ArrayOf", generic.Name);
        Assert.Equal(2, generic.TypeArgs.Count);
        var size = Assert.IsType<IntTypeArg>(generic.TypeArgs[0]);
        Assert.Equal(5, size.Value);
        var nested = Assert.IsType<TypeRefArg>(generic.TypeArgs[1]);
        Assert.Equal("ArrayOf", nested.Type.Name);
        var inner = Assert.IsType<TypeRefArg>(nested.Type.TypeArgs[0]);
        Assert.Equal("int", inner.Type.Name);
        Assert.True(inner.Type.IsNullable);
    }

    [Fact]
    public void OverflowingIntTypeArg_ThrowsParseException()
    {
        Assert.Throws<ParseException>(() => Parse("ArrayOf<99999999999999999999, int>"));
    }

    [Fact]
    public void MalformedTypeRefs_ThrowParseException()
    {
        Assert.Throws<ParseException>(() => Parse("ArrayOf<int"));
        Assert.Throws<ParseException>(() => Parse("mut ?"));
        Assert.Throws<ParseException>(() => Parse("File or"));
        Assert.Throws<ParseException>(() => Parse("A or B or C"));
    }

    [Fact]
    public void ParsesBinaryErrorUnionTypes()
    {
        var fileOrIo = Parse("File or IoError");
        Assert.Equal("File", fileOrIo.Name);
        Assert.False(fileOrIo.IsNullable);
        Assert.NotNull(fileOrIo.ErrorType);
        Assert.Equal("IoError", fileOrIo.ErrorType.Name);
        Assert.Null(fileOrIo.ErrorType.ErrorType);

        var voidOrIo = Parse("void or IoError");
        Assert.Equal("void", voidOrIo.Name);
        Assert.Equal("IoError", voidOrIo.ErrorType?.Name);

        var nullableOrDb = Parse("User? or DbError");
        Assert.Equal("User", nullableOrDb.Name);
        Assert.True(nullableOrDb.IsNullable);
        Assert.Equal("DbError", nullableOrDb.ErrorType?.Name);

        var genericMutOrErr = Parse("mut List<string>? or IoError");
        Assert.Equal("List", genericMutOrErr.Name);
        Assert.True(genericMutOrErr.IsMutable);
        Assert.True(genericMutOrErr.IsNullable);
        Assert.Single(genericMutOrErr.TypeArgs);
        Assert.Equal("IoError", genericMutOrErr.ErrorType?.Name);
    }

    [Fact]
    public void ParsesFunctionTypesAndNullableFunctionTypes()
    {
        var zero = Parse("() -> void");
        Assert.True(zero.IsFunctionType);
        Assert.Empty(zero.FunctionParamTypes!);
        Assert.Equal("void", zero.FunctionReturnType!.Name);

        var two = Parse("(int, string) -> bool");
        Assert.True(two.IsFunctionType);
        Assert.Equal(2, two.FunctionParamTypes!.Count);
        Assert.Equal("int", two.FunctionParamTypes[0].Name);
        Assert.Equal("string", two.FunctionParamTypes[1].Name);
        Assert.Equal("bool", two.FunctionReturnType!.Name);

        var nullableFn = Parse("((int) -> int)?");
        Assert.True(nullableFn.IsFunctionType);
        Assert.True(nullableFn.IsNullable);
        Assert.Single(nullableFn.FunctionParamTypes!);
        Assert.Equal("int", nullableFn.FunctionReturnType!.Name);
    }
}
