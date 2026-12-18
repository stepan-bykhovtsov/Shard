using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.CodeGen.Types;

internal static class TypeMapperExtensions
{
    public static string FormatTypeConstraintsOrEmpty(
        this ITypeMapper typeMapper,
        IReadOnlyList<TypeParameter>? typeParams,
        ISymbolTable symbols) =>
        typeMapper is CSharpTypeMapper tm ? tm.FormatTypeConstraints(typeParams, symbols) : "";

    public static string GetEmittedMethodNameOrEscaped(
        this ITypeMapper typeMapper,
        FunctionDecl fn,
        ISymbolTable symbols) =>
        typeMapper is CSharpTypeMapper tm ? tm.GetEmittedMethodName(fn, symbols) : typeMapper.EscapeIdentifier(fn.Name);

    public static string GetEmittedTopLevelFunctionNameOrMapped(
        this ITypeMapper typeMapper,
        FunctionDecl fn,
        string canonicalFnKey,
        ISymbolTable symbols) =>
        typeMapper is CSharpTypeMapper tm ? tm.GetEmittedTopLevelFunctionName(fn, canonicalFnKey, symbols) : typeMapper.MapFunctionName(canonicalFnKey);
}
