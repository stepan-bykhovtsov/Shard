using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.CodeGen.Types;

/// <summary>
/// Maps Shard types, implementation keys, identifiers, and defaults to valid C# equivalents.
/// </summary>
public interface ITypeMapper
{
    /// <summary>
    /// Escapes <paramref name="identifier"/> with <c>@</c> if it collides with a C# reserved keyword.
    /// </summary>
    string EscapeIdentifier(string identifier);

    /// <summary>
    /// Returns the deterministic C# class name generated for a named implementation <c>Impl:Interface</c>.
    /// </summary>
    string GetImplClassName(string implName, string interfaceName);

    string GetLibraryClassName(LibraryDecl lib) =>
        lib.InterfaceType is not null ? $"__Lib_{lib.Name}_{lib.InterfaceType.Name}" : EscapeIdentifier(lib.Name);

    string GetLibraryClassName(LibraryDecl lib, ISymbolTable symbols) =>
        GetLibraryClassName(lib);

    string MapFunctionName(string canonicalName) =>
        EscapeIdentifier(canonicalName);

    /// <summary>
    /// Maps a Shard type name (primitive, interface, data, or <c>Impl:Interface</c> key) to its C# type name.
    /// </summary>
    string MapTypeName(string typeName, ISymbolTable symbols);

    /// <summary>
    /// Maps a <see cref="TypeRef"/> (including nullability) to its C# type string; returns <c>"void"</c> when <paramref name="typeRef"/> is <see langword="null"/>.
    /// </summary>
    string MapType(TypeRef? typeRef, ISymbolTable symbols);

    /// <summary>
    /// Maps the value portion of a <see cref="TypeRef"/> while ignoring any attached <c>or Error</c> clause,
    /// preserving AST reference identity for symbol resolution lookups.
    /// </summary>
    string MapValueType(TypeRef typeRef, ISymbolTable symbols) => MapType(typeRef, symbols);

    /// <summary>
    /// Formats a function's explicit parameters followed by its synthesized <c>with</c> capability parameters.
    /// </summary>
    string FormatMethodParams(FunctionDecl fn, ISymbolTable symbols);

    /// <summary>
    /// Returns the C# default initializer expression for <paramref name="typeName"/>.
    /// </summary>
    string DefaultValueFor(string typeName);

    /// <summary>
    /// Escapes string literal content for safe inclusion inside a C# string literal.
    /// </summary>
    string EscapeStringLiteral(string value);

    /// <summary>
    /// Maps a resolved <see cref="ShardType"/> to its C# type string.
    /// </summary>
    string MapShardType(ShardType type, ISymbolTable symbols) =>
        type.ToSymbolName() is { } name ? MapTypeName(name, symbols) : "object?";
}
