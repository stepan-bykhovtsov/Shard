using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;

namespace Shard.Compiler.CodeGen;

public sealed class CSharpTypeMapper : ITypeMapper
{
    private static readonly HashSet<string> CSharpKeywords =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed",
        "short", "sizeof", "stackalloc", "static", "string", "struct", "switch", "this",
        "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
        "using", "var", "virtual", "void", "volatile", "while"
    ];

    public static string GetParameterName(Parameter parameter, int index) =>
        parameter.Name ?? $"arg{index}";

    public static string GetCapabilityParamName(CapabilityRequirement capability) =>
        capability.Alias ?? $"__with_{capability.Type.Name}";

    public static string FormatMethodCallArgs(FunctionDecl fn, ITypeMapper typeMapper)
    {
        var args = fn.Parameters
            .Select((p, i) => typeMapper.EscapeIdentifier(GetParameterName(p, i)))
            .Concat(fn.WithCapabilities.Select(c => typeMapper.EscapeIdentifier(GetCapabilityParamName(c))));
        return string.Join(", ", args);
    }

    public string EscapeIdentifier(string identifier) =>
        CSharpKeywords.Contains(identifier) ? "@" + identifier : identifier;

    public string GetImplClassName(string implName, string interfaceName) =>
        $"__Impl_{implName}_{interfaceName}";

    public string MapTypeName(string typeName, ISymbolTable symbols)
    {
        if (symbols.Implementations.TryGetValue(typeName, out var impl))
            return GetImplClassName(impl.Name, impl.InterfaceType.Name);

        return typeName is "int" or "double" or "string" or "bool" or "char" or "void"
            ? typeName
            : EscapeIdentifier(typeName);
    }

    public string MapType(TypeRef? typeRef, ISymbolTable symbols)
    {
        if (typeRef is null) return "void";
        if (typeRef.ErrorType is { } errRef)
        {
            var valueRef = typeRef with { ErrorType = null };
            string valCs = valueRef.Name == "void" ? "ShardUnit" : MapType(valueRef, symbols);
            string errCs = MapType(errRef, symbols);
            return $"ShardResult<{valCs}, {errCs}>";
        }

        if (typeRef.Name == "List" && typeRef.TypeArgs is [TypeRefArg elemArg])
        {
            string listType = $"global::System.Collections.Generic.List<{MapType(elemArg.Type, symbols)}>";
            return typeRef.IsNullable ? listType + "?" : listType;
        }

        string baseName = MapTypeName(typeRef.Name, symbols);
        return typeRef.IsNullable && baseName != "void" ? baseName + "?" : baseName;
    }

    public string MapShardType(ShardType type, ISymbolTable symbols) => type switch
    {
        ShardType.VoidType => "void",
        ShardType.NamedType { Name: "List", TypeArgs: [var elemType] } n
            => $"global::System.Collections.Generic.List<{MapShardType(elemType, symbols)}>{(n.IsNullable ? "?" : "")}",
        ShardType.NamedType n => MapTypeName(n.Name, symbols) + (n.IsNullable ? "?" : ""),
        ShardType.ImplType i => GetImplClassName(i.ImplName, i.InterfaceName) + (i.IsNullable ? "?" : ""),
        ShardType.ErrorFamilyType e => EscapeIdentifier(e.Name),
        ShardType.ErrorVariantType v => $"{EscapeIdentifier(v.ErrorName)}.{EscapeIdentifier(v.VariantName)}",
        ShardType.ErrorUnionType u => $"ShardResult<{(u.ValueType is ShardType.VoidType ? "ShardUnit" : MapShardType(u.ValueType, symbols))}, {EscapeIdentifier(u.ErrorTypeName)}>",
        _ => "object?"
    };

    public static bool IsValueTypeName(string typeName) =>
        typeName is "int" or "double" or "bool" or "char";

    public string FormatMethodParams(FunctionDecl fn, ISymbolTable symbols)
    {
        var explicitParams = fn.Parameters
            .Select((p, idx) => $"{MapType(p.Type, symbols)} {EscapeIdentifier(GetParameterName(p, idx))}");
        var capParams = fn.WithCapabilities
            .Select(cap => $"{MapType(cap.Type, symbols)} {EscapeIdentifier(GetCapabilityParamName(cap))}");
        return string.Join(", ", explicitParams.Concat(capParams));
    }

    // Custom/interface reference fields initialized in constructors or left abstract in generated C#
    // require `default!` under `#nullable enable` so Roslyn emits zero CS8618/CS8601 warnings.
    public string DefaultValueFor(string typeName) => typeName switch
    {
        "string" => "\"\"",
        "int" => "0",
        "double" => "0.0",
        "bool" => "false",
        "char" => "'\\0'",
        _ => "default!"
    };

    public static string EscapeString(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");

    public string EscapeStringLiteral(string value) => EscapeString(value);
}
