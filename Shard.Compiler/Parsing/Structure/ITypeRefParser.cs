using Shard.Compiler.Ast;
using Shard.Compiler.Parsing;

namespace Shard.Compiler.Parsing.Structure;

/// <summary>
/// Parses Shard type references and generic type argument lists.
/// </summary>
public interface ITypeRefParser
{
    /// <summary>
    /// Parses a type reference of the form <c>[mut] Name[&lt;Arg1, Arg2, ...&gt;][?]</c>
    /// optionally followed by <c>or ErrorType</c>.
    /// Throws <see cref="ParseException"/> if the token stream does not start with a valid type name.
    /// </summary>
    TypeRef ParseTypeRef(ITokenStream tokens);

    /// <summary>
    /// Parses a single non-union type reference of the form <c>[mut] Name[&lt;Arg1, Arg2, ...&gt;][?]</c>
    /// without consuming a trailing <c>or ErrorType</c> union suffix.
    /// </summary>
    TypeRef ParsePrimaryTypeRef(ITokenStream tokens) => ParseTypeRef(tokens);

    /// <summary>
    /// Parses generic type arguments following an already consumed <see cref="TokenKind.Less"/> token,
    /// consuming the closing <see cref="TokenKind.Greater"/> token.
    /// Arguments may be integer literals or nested <see cref="TypeRef"/>s.
    /// </summary>
    List<TypeArg> ParseTypeArgs(ITokenStream tokens);
}
