using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen.Types;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.CodeGen;

internal sealed record StructuralDataField(
    string Name,
    string EscapedNameLiteral,
    string CsFieldName,
    ShardType FieldType,
    string CsFieldType,
    ShardType? OptionBoundType)
{
    public string FormatReadExpr(string targetVar)
    {
        string raw = $"{targetVar}.{CsFieldName}";
        return OptionBoundType is not null
            ? CSharpOptionHelper.UnwrapFromOption(raw, OptionBoundType)
            : raw;
    }

    public string FormatWriteExpr(string valueExpr) =>
        OptionBoundType is not null
            ? CSharpOptionHelper.WrapToOption(valueExpr, OptionBoundType)
            : valueExpr;
}

/// <summary>
/// Shared structural field descriptor for compile-time synthesized <c>Eq&lt;T&gt;</c>,
/// <c>Hash&lt;T&gt;</c>, <c>Display&lt;T&gt;</c>, <c>Encode&lt;T&gt;</c>, and <c>Decode&lt;T&gt;</c>.
/// </summary>
internal sealed record StructuralDataModel(
    DataDecl DataDecl,
    ShardType.NamedType TargetType,
    IReadOnlyList<StructuralDataField> Fields)
{
    public static StructuralDataModel? TryCreate(
        string targetTypeText,
        ISymbolTable symbols,
        ITypeMapper typeMapper)
    {
        var parsed = AmbientCapabilities.ParseSimpleTypeKey(targetTypeText, symbols);
        return parsed is not null ? TryCreate(parsed, symbols, typeMapper) : null;
    }

    public static StructuralDataModel? TryCreate(
        ShardType targetType,
        ISymbolTable symbols,
        ITypeMapper typeMapper)
    {
        if (targetType is not ShardType.NamedType { IsNullable: false } named)
            return null;

        if (!symbols.DataTypes.TryGetValue(named.Name, out var dataDecl))
            return null;

        int expectedArity = dataDecl.TypeParams?.Count ?? 0;
        var actualArgs = named.TypeArgs ?? [];
        if (actualArgs.Count != expectedArity)
            return null;

        IReadOnlyDictionary<string, ShardType>? typeMap = expectedArity > 0
            ? GenericTypeSubstitution.BuildTypeMap(dataDecl.TypeParams!, actualArgs)
            : null;

        var fields = new List<StructuralDataField>(dataDecl.Fields.Count);
        foreach (var field in dataDecl.Fields)
        {
            var fieldType = ShardType.FromTypeRef(field.Type, symbols).AsReadOnly();
            if (typeMap is { Count: > 0 })
                fieldType = GenericTypeSubstitution.Substitute(fieldType, typeMap);

            ShardType? optionBound = typeMap is { Count: > 0 }
                && CSharpOptionHelper.IsTypeParamNullableRef(field.Type, symbols)
                && typeMap.TryGetValue(field.Type.Name, out var bound)
                    ? bound
                    : null;

            fields.Add(new StructuralDataField(
                field.Name,
                typeMapper.EscapeStringLiteral(field.Name),
                typeMapper.EscapeIdentifier(field.Name),
                fieldType,
                typeMapper.MapShardType(fieldType, symbols),
                optionBound));
        }

        return new StructuralDataModel(dataDecl, named, fields);
    }
}
