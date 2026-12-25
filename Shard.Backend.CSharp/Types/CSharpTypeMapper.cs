using Shard.Compiler.Ast;
using Shard.Backend.CSharp;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.CSharp.Types;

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

    public static string SanitizeCapabilityKey(string raw) => raw
        .Replace("_", "__")
        .Replace("/", "_s_")
        .Replace("#", "_h_")
        .Replace(":", "_c_")
        .Replace("<", "_")
        .Replace(">", "")
        .Replace(", ", "_")
        .Replace(",", "_")
        .Replace("?", "_null")
        .Replace("(", "_")
        .Replace(")", "_")
        .Replace(" -> ", "_to_")
        .Replace(" ", "_");

    public static string GetCapabilityParamName(CapabilityRequirement capability, ISymbolTable? symbols = null)
    {
        string raw = ShardType.CapabilityKey(capability.Type, symbols);
        return capability.Alias ?? $"__with_{SanitizeCapabilityKey(raw)}";
    }

    public static string FormatTypeParams(IReadOnlyList<TypeParameter>? typeParams) =>
        typeParams is { Count: > 0 }
            ? $"<{string.Join(", ", typeParams.Select(t => t.Name))}>"
            : "";

    public string FormatTypeConstraints(IReadOnlyList<TypeParameter>? typeParams, ISymbolTable symbols)
    {
        if (typeParams is null or { Count: 0 })
            return "";

        var parts = typeParams
            .Where(t => t.Constraint is not null)
            .Select(t => $" where {EscapeIdentifier(t.Name)} : {MapType(t.Constraint!, symbols)}");
        return string.Concat(parts);
    }

    public static string FormatMethodCallArgs(FunctionDecl fn, ITypeMapper typeMapper, ISymbolTable? symbols = null)
    {
        var args = fn.Parameters
            .Select((p, i) => typeMapper.EscapeIdentifier(GetParameterName(p, i)))
            .Concat(fn.WithCapabilities.Select(c => typeMapper.EscapeIdentifier(GetCapabilityParamName(c, symbols))));
        return string.Join(", ", args);
    }

    public string EscapeIdentifier(string identifier) =>
        CSharpKeywords.Contains(identifier) ? "@" + identifier : identifier;

    public string MapFunctionName(string canonicalName) =>
        MapCanonicalIdentifier(canonicalName);

    public string GetEmittedTopLevelFunctionName(FunctionDecl fn, string canonicalFnKey, ISymbolTable symbols) =>
        ApplyMangleInfo(MapFunctionName(canonicalFnKey), symbols.GetFunctionMangleInfo(fn));

    public string GetEmittedMethodName(FunctionDecl fn, ISymbolTable symbols)
    {
        if (symbols.GetLocalFunctionCsName(fn) is { } localCs)
            return localCs;
        return ApplyMangleInfo(EscapeIdentifier(fn.Name), symbols.GetFunctionMangleInfo(fn));
    }

    private static string ApplyMangleInfo(string baseName, FunctionMangleInfo? mangle)
    {
        if (mangle is null)
            return baseName;
        string raw = baseName.StartsWith('@') ? baseName[1..] : baseName;
        return mangle.DisambiguatingOwner is { } owner
            ? $"{raw}__{MangleImplPart(owner)}__ov{mangle.OverloadIndex}"
            : $"{raw}__ov{mangle.OverloadIndex}";
    }

    private string MapCanonicalIdentifier(string name)
    {
        if (!name.Contains('#') && !name.Contains('/'))
            return EscapeIdentifier(name);

        var (ns, shortName) = ModulePathHelper.SplitCanonicalName(name);
        return string.IsNullOrEmpty(ns)
            ? EscapeIdentifier(shortName)
            : FormatNamespacedIdentifier(ns, shortName);
    }

    private static string MangleImplPart(string part)
    {
        if (!part.Contains('#') && !part.Contains('/'))
            return part;

        var (ns, shortName) = ModulePathHelper.SplitCanonicalName(part);
        return string.IsNullOrEmpty(ns)
            ? shortName
            : FormatNamespacedIdentifier(ns, shortName);
    }

    private static string FormatNamespacedIdentifier(string ns, string shortName)
    {
        string escapedNs = string.Join("_", ns.Split('/').Select(s => s.Replace("_", "__")));
        string escapedShort = shortName.Replace("_", "__");
        return $"ns_{escapedNs}___{escapedShort}";
    }

    public string GetImplClassName(string implName, string interfaceName) =>
        $"__Impl_{MangleImplPart(implName)}_{MangleImplPart(interfaceName)}";

    public string GetLibraryClassName(LibraryDecl lib) =>
        lib.InterfaceType is not null
            ? $"__Lib_{MangleImplPart(lib.Name)}_{MangleImplPart(lib.InterfaceType.Name)}"
            : $"__Lib_{MangleImplPart(lib.Name)}";

    public string GetLibraryClassName(LibraryDecl lib, ISymbolTable symbols)
    {
        string canonical = symbols.GetCanonicalKey(lib);
        if (SymbolTable.TryParseImplKey(canonical, out var key))
            return $"__Lib_{MangleImplPart(key.ImplName)}_{MangleImplPart(key.IfaceName)}";
        if (!string.IsNullOrEmpty(canonical))
            return $"__Lib_{MangleImplPart(canonical)}";
        return GetLibraryClassName(lib);
    }

    public string MapTypeName(string typeName, ISymbolTable symbols)
    {
        if (symbols.Implementations.ContainsKey(typeName) && SymbolTable.TryParseImplKey(typeName, out var implKey))
            return GetImplClassName(implKey.ImplName, implKey.IfaceName);

        return typeName switch
        {
            "int8" => "sbyte",
            "int16" => "short",
            "int32" => "int",
            "int" or "int64" => "int",
            "uint8" or "byte" => "byte",
            "uint16" => "ushort",
            "uint32" => "uint",
            "uint64" => "ulong",
            "double" or "string" or "bool" or "char" or "void" => typeName,
            _ => MapCanonicalIdentifier(typeName)
        };
    }

    public string MapType(TypeRef? typeRef, ISymbolTable symbols)
    {
        if (typeRef is null) return "void";
        if (typeRef.ErrorType is { } errRef)
        {
            string valCs = typeRef.Name == "void" && !typeRef.IsNullable && !typeRef.IsFunctionType
                ? "ShardUnit"
                : MapTypeCore(typeRef, symbols, ignoreErrorType: true);
            string errCs = MapType(errRef, symbols);
            return $"ShardResult<{valCs}, {errCs}>";
        }

        return MapTypeCore(typeRef, symbols, ignoreErrorType: false);
    }

    public string MapValueType(TypeRef typeRef, ISymbolTable symbols) =>
        MapTypeCore(typeRef, symbols, ignoreErrorType: true);

    private string MapTypeCore(TypeRef typeRef, ISymbolTable symbols, bool ignoreErrorType)
    {
        if (typeRef.IsFunctionType)
        {
            string fnType = MapFunctionType(
                typeRef.FunctionParamTypes!.Select(p => MapType(p, symbols)).ToList(),
                MapType(typeRef.FunctionReturnType, symbols),
                typeRef.FunctionReturnType is null || (typeRef.FunctionReturnType.Name == "void" && !typeRef.FunctionReturnType.IsNullable && typeRef.FunctionReturnType.ErrorType is null));
            return typeRef.IsNullable ? fnType + "?" : fnType;
        }

        string resolvedName = symbols.ResolveTypeRefName(typeRef);
        if (symbols.IsRawArrayName(resolvedName) && typeRef.TypeArgs is [TypeRefArg rawElemArg])
        {
            string arrayType = $"{MapType(rawElemArg.Type, symbols)}[]";
            return typeRef.IsNullable ? arrayType + "?" : arrayType;
        }

        if (typeRef.IsNullable && typeRef.TypeArgs.Count == 0 && !symbols.IsKnownType(resolvedName))
            return $"ShardOption<{EscapeIdentifier(typeRef.Name)}>";

        string baseName = MapTypeName(resolvedName, symbols);
        var refArgs = typeRef.TypeArgs.OfType<TypeRefArg>().ToList();
        if (refArgs.Count > 0)
            baseName = $"{baseName}<{string.Join(", ", refArgs.Select(a => MapType(a.Type, symbols)))}>";
        return typeRef.IsNullable && baseName != "void" ? baseName + "?" : baseName;
    }

    public string MapShardType(ShardType type, ISymbolTable symbols)
    {
        if (type.NullableDepth >= 2)
            return $"ShardOption<{MapShardType(type.UnwrapOptional(), symbols)}>";

        return type switch
        {
            ShardType.VoidType => "void",
            ShardType.NamedType { Name: var rawName, TypeArgs: [var rawElemType] } n when symbols.IsRawArrayName(rawName)
                => $"{MapShardType(rawElemType, symbols)}[]{(n.IsNullable ? "?" : "")}",
            ShardType.NamedType { TypeArgs: { Count: > 0 } args } n
                => $"{MapTypeName(n.Name, symbols)}<{string.Join(", ", args.Select(a => MapShardType(a, symbols)))}>{(n.IsNullable ? "?" : "")}",
            ShardType.NamedType n when n.IsNullable && !symbols.IsKnownType(n.Name)
                => $"ShardOption<{EscapeIdentifier(n.Name)}>",
            ShardType.NamedType n => MapTypeName(n.Name, symbols) + (n.IsNullable ? "?" : ""),
            ShardType.ImplType { TypeArgs: { Count: > 0 } args } i
                => $"{GetImplClassName(i.ImplName, i.InterfaceName)}<{string.Join(", ", args.Select(a => MapShardType(a, symbols)))}>{(i.IsNullable ? "?" : "")}",
            ShardType.ImplType i => GetImplClassName(i.ImplName, i.InterfaceName) + (i.IsNullable ? "?" : ""),
            ShardType.ErrorFamilyType e => MapTypeName(e.Name, symbols),
            ShardType.ErrorVariantType v => $"{MapTypeName(v.ErrorName, symbols)}.{EscapeIdentifier(v.VariantName)}",
            ShardType.ErrorUnionType u => $"ShardResult<{(u.ValueType is ShardType.VoidType ? "ShardUnit" : MapShardType(u.ValueType, symbols))}, {MapTypeName(u.ErrorTypeName, symbols)}>",
            ShardType.FunctionType f => MapFunctionType(
                f.ParamTypes.Select(p => MapShardType(p, symbols)).ToList(),
                MapShardType(f.ReturnType, symbols),
                f.ReturnType is ShardType.VoidType) + (f.IsNullable ? "?" : ""),
            _ => "object?"
        };
    }

    private static string MapFunctionType(IReadOnlyList<string> paramTypes, string returnType, bool isVoidReturn)
    {
        if (isVoidReturn)
            return paramTypes.Count == 0
                ? "global::System.Action"
                : $"global::System.Action<{string.Join(", ", paramTypes)}>";

        return $"global::System.Func<{string.Join(", ", paramTypes.Concat([returnType]))}>";
    }

    public static bool IsValueTypeName(string typeName) =>
        NumericTypes.IsValuePrimitive(typeName);

    public string FormatMethodParams(FunctionDecl fn, ISymbolTable symbols)
    {
        var explicitParams = fn.Parameters
            .Select((p, idx) => $"{MapType(p.Type, symbols)} {EscapeIdentifier(GetParameterName(p, idx))}");
        var capParams = fn.WithCapabilities
            .Select(cap => $"{MapType(cap.Type, symbols)} {EscapeIdentifier(GetCapabilityParamName(cap, symbols))}");
        return string.Join(", ", explicitParams.Concat(capParams));
    }

    // Custom/interface reference fields initialized in constructors or left abstract in generated C#
    // require `default!` under `#nullable enable` so Roslyn emits zero CS8618/CS8601 warnings.
    public string DefaultValueFor(string typeName) => NumericTypes.Canonicalize(typeName) switch
    {
        "string" => "\"\"",
        "int" => "0",
        "int8" => "(sbyte)0",
        "int16" => "(short)0",
        "int32" => "0",
        "uint8" => "(byte)0",
        "uint16" => "(ushort)0",
        "uint32" => "0u",
        "uint64" => "0UL",
        "double" => "0.0",
        "bool" => "false",
        "char" => "'\\0'",
        _ => "default!"
    };

    public static string EscapeString(string value) =>
        value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\n", "\\n")
            .Replace("\r", "\\r")
            .Replace("\t", "\\t")
            .Replace("\b", "\\b")
            .Replace("\f", "\\f");

    public string EscapeStringLiteral(string value) => EscapeString(value);
}
