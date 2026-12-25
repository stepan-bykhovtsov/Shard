using System.Text;
using Shard.Compiler.Ast;
using Shard.Backend.CSharp.Types;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.CSharp;

internal static class CSharpAmbientDefaultsEmitter
{
    public static void Emit(StringBuilder sb, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        if (symbols.UsedAmbientKeys.Count == 0)
            return;

        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(symbols.UsedAmbientKeys.OrderBy(k => k, StringComparer.Ordinal));
        while (queue.Count > 0)
        {
            string key = queue.Dequeue();
            if (!emitted.Add(key))
                continue;
            EmitDefaultForKey(sb, key, symbols, typeMapper, queue);
        }
    }

    private static void EmitDefaultForKey(
        StringBuilder sb,
        string key,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        var (capName, capArgs) = SymbolTable.ParseGenericKey(key);
        if (capArgs.Count == 0 && symbols.Interfaces.ContainsKey(capName) && ModulePathHelper.ShortName(capName) == "Compiler")
        {
            EmitCompilerSingleton(sb, capName, typeMapper.MapTypeName(capName, symbols), AmbientCapabilities.DefaultSingletonClassName(key), symbols, typeMapper);
            return;
        }
        if (capArgs.Count != 1 || !symbols.Interfaces.ContainsKey(capName))
            return;

        string shortCap = ModulePathHelper.ShortName(capName);
        string csCapType = typeMapper.MapTypeName(capName, symbols);
        string targetTypeText = capArgs[0];
        string className = AmbientCapabilities.DefaultSingletonClassName(key);
        string csTargetType = MapKeyTypeToCSharp(targetTypeText, symbols, typeMapper);

        switch (shortCap)
        {
            case "Eq":
                EmitEqSingleton(sb, csCapType, className, targetTypeText, csTargetType, symbols, typeMapper);
                break;
            case "Hash":
                EmitHashSingleton(sb, csCapType, className, targetTypeText, csTargetType, symbols, typeMapper);
                break;
            case "Ord":
                EmitOrdSingleton(sb, capName, csCapType, className, targetTypeText, csTargetType, symbols);
                break;
            case "Display":
                EmitDisplaySingleton(sb, capName, csCapType, className, targetTypeText, csTargetType, symbols, typeMapper, pendingKeys);
                break;
            case "Encode":
                CSharpCodecEmitter.Emit(sb, capName, csCapType, className, targetTypeText, csTargetType, isDecode: false, symbols, typeMapper, pendingKeys);
                break;
            case "Decode":
                CSharpCodecEmitter.Emit(sb, capName, csCapType, className, targetTypeText, csTargetType, isDecode: true, symbols, typeMapper, pendingKeys);
                break;
        }
    }

    private static void EmitCompilerSingleton(
        StringBuilder sb,
        string capName,
        string csCapType,
        string className,
        ISymbolTable symbols,
        ITypeMapper typeMapper)
    {
        EmitTypeNameTable(sb, symbols, typeMapper);
        string getTypeNameMember = "";
        if (symbols.FindMethod(capName, "getTypeName") is { } getTypeNameDecl)
        {
            string getTypeNameCsName = typeMapper.GetEmittedMethodNameOrEscaped(getTypeNameDecl, symbols);
            getTypeNameMember = $"\n    public string {getTypeNameCsName}<T>() => {CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__GetTypeName(typeof(T));";
        }
        sb.AppendLine($$"""
                          internal sealed class {{className}} : {{csCapType}}
                          {
                              public static readonly {{className}} Instance = new();
                              public string getMyArgumentName(int argumentNo) => __ShardRuntime.__GetCompilerArgName(argumentNo);
                              public string getMyArgumentExpression(int argumentNo) => __ShardRuntime.__GetCompilerArgExpr(argumentNo);{{getTypeNameMember}}
                          }

                          """);
    }

    private static void EmitTypeNameTable(StringBuilder sb, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        sb.AppendLine("internal static class __ShardTypeNames");
        sb.AppendLine("{");
        sb.AppendLine("    public static readonly global::System.Collections.Generic.Dictionary<global::System.Type, string> Names = new()");
        sb.AppendLine("    {");

        foreach (var data in symbols.DataTypes.Values)
        {
            string canonical = symbols.GetCanonicalKey(data);
            if (IsC11OnlyStdSymbol(canonical)) continue;
            string typeOfExpr = FormatTypeOfExpr(typeMapper.MapTypeName(canonical, symbols), data.TypeParams?.Count ?? 0);
            sb.AppendLine($"        [{typeOfExpr}] = \"{typeMapper.EscapeStringLiteral(ModulePathHelper.ShortName(canonical))}\",");
        }

        foreach (var iface in symbols.Interfaces.Values)
        {
            string canonical = symbols.GetCanonicalKey(iface);
            if (IsC11OnlyStdSymbol(canonical) || symbols.IsRawArrayName(canonical) || symbols.IsRawArraysName(canonical))
                continue;
            string typeOfExpr = FormatTypeOfExpr(typeMapper.MapTypeName(canonical, symbols), iface.TypeParams?.Count ?? 0);
            sb.AppendLine($"        [{typeOfExpr}] = \"{typeMapper.EscapeStringLiteral(ModulePathHelper.ShortName(canonical))}\",");
        }

        foreach (var impl in symbols.Implementations.Values)
        {
            string canonical = symbols.GetCanonicalKey(impl);
            if (IsC11OnlyStdSymbol(canonical)) continue;
            string displayName = SymbolTable.TryParseImplKey(canonical, out var k)
                ? $"{ModulePathHelper.ShortName(k.ImplName)}:{ModulePathHelper.ShortName(k.IfaceName)}"
                : ModulePathHelper.ShortName(canonical);
            string className = SymbolTable.TryParseImplKey(canonical, out var parsed)
                ? typeMapper.GetImplClassName(parsed.ImplName, parsed.IfaceName)
                : typeMapper.GetImplClassName(impl.Name, symbols.ResolveTypeRefName(impl.InterfaceType));
            string typeOfExpr = FormatTypeOfExpr(className, impl.TypeParams?.Count ?? 0);
            sb.AppendLine($"        [{typeOfExpr}] = \"{typeMapper.EscapeStringLiteral(displayName)}\",");
        }

        foreach (var err in symbols.Errors.Values)
        {
            string canonical = symbols.GetCanonicalKey(err);
            if (IsC11OnlyStdSymbol(canonical)) continue;
            string typeOfExpr = FormatTypeOfExpr(typeMapper.MapTypeName(canonical, symbols), 0);
            sb.AppendLine($"        [{typeOfExpr}] = \"{typeMapper.EscapeStringLiteral(ModulePathHelper.ShortName(canonical))}\",");
        }

        sb.AppendLine("    };");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    internal static bool IsC11OnlyStdSymbol(string canonicalKey) =>
        canonicalKey.StartsWith("std/json#", StringComparison.Ordinal)
        || canonicalKey.StartsWith("std/bytes#", StringComparison.Ordinal)
        || canonicalKey.StartsWith("std/env#", StringComparison.Ordinal)
        || canonicalKey.StartsWith("std/net#", StringComparison.Ordinal);

    private static string FormatTypeOfExpr(string csTypeName, int typeParamCount) =>
        typeParamCount > 0
            ? $"typeof({csTypeName}<{new string(',', typeParamCount - 1)}>)"
            : $"typeof({csTypeName})";

    private static void EmitEqSingleton(
        StringBuilder sb,
        string csCapType,
        string className,
        string targetTypeText,
        string csTargetType,
        ISymbolTable symbols,
        ITypeMapper typeMapper)
    {
        string body = BuildEqBody(targetTypeText, symbols, typeMapper);
        sb.AppendLine($$"""
                          internal sealed class {{className}} : {{csCapType}}<{{csTargetType}}>
                          {
                              public static readonly {{className}} Instance = new();
                              public bool eq({{csTargetType}} a, {{csTargetType}} b) => {{body}};
                          }

                          """);
    }

    private static string BuildEqBody(string targetTypeText, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        if (targetTypeText == "string")
            return "string.Equals(a, b, global::System.StringComparison.Ordinal)";

        if (targetTypeText is "int" or "double" or "bool" or "char")
            return "a == b";

        if (StructuralDataModel.TryCreate(targetTypeText, symbols, typeMapper) is { } model)
        {
            if (model.Fields.Count == 0)
                return "global::System.Object.ReferenceEquals(a, b) || (a is not null && b is not null)";

            var fieldChecks = model.Fields.Select(f =>
                $"global::System.Collections.Generic.EqualityComparer<{f.CsFieldType}>.Default.Equals({f.FormatReadExpr("a")}, {f.FormatReadExpr("b")})");
            return $"global::System.Object.ReferenceEquals(a, b) || (a is not null && b is not null && {string.Join(" && ", fieldChecks)})";
        }

        var (baseName, _) = SymbolTable.ParseGenericKey(targetTypeText);
        if (symbols.Errors.ContainsKey(baseName))
            return "global::System.Object.ReferenceEquals(a, b) || (a is not null && a.Equals(b))";

        return $"global::System.Collections.Generic.EqualityComparer<{MapKeyTypeToCSharp(targetTypeText, symbols, typeMapper)}>.Default.Equals(a, b)";
    }

    private static void EmitHashSingleton(
        StringBuilder sb,
        string csCapType,
        string className,
        string targetTypeText,
        string csTargetType,
        ISymbolTable symbols,
        ITypeMapper typeMapper)
    {
        string body = BuildHashBody(targetTypeText, csTargetType, symbols, typeMapper);
        sb.AppendLine($$"""
                          internal sealed class {{className}} : {{csCapType}}<{{csTargetType}}>
                          {
                              public static readonly {{className}} Instance = new();
                              public int hash({{csTargetType}} value) => {{body}};
                          }

                          """);
    }

    private static string BuildHashBody(
        string targetTypeText,
        string csTargetType,
        ISymbolTable symbols,
        ITypeMapper typeMapper)
    {
        if (StructuralDataModel.TryCreate(targetTypeText, symbols, typeMapper) is { } model)
        {
            if (model.Fields.Count == 0)
                return "value is null ? 0 : 1";

            var parts = model.Fields.Select(f => f.FormatReadExpr("value"));
            if (model.Fields.Count <= 8)
                return $"value is null ? 0 : global::System.HashCode.Combine({string.Join(", ", parts)})";
            return $"value is null ? 0 : ({string.Join(" ^ ", parts.Select(p => $"global::System.HashCode.Combine({p})"))})";
        }

        return $"global::System.Collections.Generic.EqualityComparer<{csTargetType}>.Default.GetHashCode(value!)";
    }

    private static void EmitOrdSingleton(
        StringBuilder sb,
        string capName,
        string csCapType,
        string className,
        string targetTypeText,
        string csTargetType,
        ISymbolTable symbols)
    {
        var compareParam = symbols.FindMethod(capName, "compare")?.Parameters.FirstOrDefault()?.Type;
        bool optionParams = compareParam is not null && CSharpOptionHelper.IsTypeParamNullableRef(compareParam, symbols);
        string paramType = optionParams ? $"ShardOption<{csTargetType}>" : csTargetType;
        string compareNonNull = targetTypeText == "string"
            ? "string.CompareOrdinal(a.Value, b.Value)"
            : "a.Value.CompareTo(b.Value)";
        string body = optionParams
            ? $"!a.HasValue ? (!b.HasValue ? 0 : -1) : (!b.HasValue ? 1 : {compareNonNull})"
            : targetTypeText == "string"
                ? "string.CompareOrdinal(a, b)"
                : "a.CompareTo(b)";
        sb.AppendLine($$"""
                          internal sealed class {{className}} : {{csCapType}}<{{csTargetType}}>
                          {
                              public static readonly {{className}} Instance = new();
                              public int compare({{paramType}} a, {{paramType}} b) => {{body}};
                          }

                          """);
    }

    private static void EmitDisplaySingleton(
        StringBuilder sb,
        string displayCapName,
        string csCapType,
        string className,
        string targetTypeText,
        string csTargetType,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        if (AmbientCapabilities.TryResolveCollectionDisplayKind(targetTypeText, symbols, out var colKind, out var keyOrElem, out var mapVal)
            && keyOrElem is not null)
        {
            string methodBody = BuildCollectionDisplayMethodBody(displayCapName, colKind, keyOrElem, mapVal, symbols, typeMapper, pendingKeys);
            sb.AppendLine($$"""
                              internal sealed class {{className}} : {{csCapType}}<{{csTargetType}}>
                              {
                                  public static readonly {{className}} Instance = new();
                                  public string display({{csTargetType}} value)
                                  {
                                      {{methodBody}}
                                  }
                              }

                              """);
            return;
        }

        string body = targetTypeText switch
        {
            "string" => "value",
            "bool" => "(value ? \"true\" : \"false\")",
            "char" => "value.ToString()",
            _ when NumericTypes.IsNumeric(targetTypeText) => "value.ToString(global::System.Globalization.CultureInfo.InvariantCulture)",
            _ => BuildObjectDisplayBody(targetTypeText, symbols, typeMapper)
        };
        sb.AppendLine($$"""
                          internal sealed class {{className}} : {{csCapType}}<{{csTargetType}}>
                          {
                              public static readonly {{className}} Instance = new();
                              public string display({{csTargetType}} value) => {{body}};
                          }

                          """);
    }

    private static string BuildCollectionDisplayMethodBody(
        string displayCapName,
        AmbientCapabilities.CollectionDisplayKind kind,
        ShardType keyOrElem,
        ShardType? mapVal,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        string iterMethod = GetDisplayMethodName(symbols, typeMapper, symbols.FindBuiltinInterfaceKey("Iterable"), "iterator");
        string hasNextMethod = GetDisplayMethodName(symbols, typeMapper, symbols.FindBuiltinInterfaceKey("Iterator"), "hasNext");
        string nextMethod = GetDisplayMethodName(symbols, typeMapper, symbols.FindBuiltinInterfaceKey("Iterator"), "next");

        string open = kind == AmbientCapabilities.CollectionDisplayKind.List ? "[" : "{";
        string close = kind == AmbientCapabilities.CollectionDisplayKind.List ? "]" : "}";

        string addExpr;
        if (kind == AmbientCapabilities.CollectionDisplayKind.Map && mapVal is not null)
        {
            string keyField = typeMapper.EscapeIdentifier("key");
            string valField = typeMapper.EscapeIdentifier("value");
            string keyExpr = BuildCollectionElementDisplayExpr($"__item.{keyField}", keyOrElem, displayCapName, symbols, pendingKeys);
            string valExpr = BuildCollectionElementDisplayExpr($"__item.{valField}", mapVal, displayCapName, symbols, pendingKeys);
            addExpr = $"\"(\" + {keyExpr} + \": \" + {valExpr} + \")\"";
        }
        else
        {
            addExpr = BuildCollectionElementDisplayExpr("__item", keyOrElem, displayCapName, symbols, pendingKeys);
        }

        return $"if (value is null) return \"null\"; "
            + "var __parts = new global::System.Collections.Generic.List<string>(); "
            + $"var __it = value.{iterMethod}(); "
            + $"while (__it.{hasNextMethod}()) {{ var __item = __it.{nextMethod}(); __parts.Add({addExpr}); }} "
            + $"return \"{open}\" + string.Join(\", \", __parts) + \"{close}\";";
    }

    private static string GetDisplayMethodName(ISymbolTable symbols, ITypeMapper typeMapper, string? ifaceKey, string methodName)
    {
        if (ifaceKey is not null && symbols.FindMethod(ifaceKey, methodName) is { } fn)
            return typeMapper.GetEmittedMethodNameOrEscaped(fn, symbols);
        return typeMapper.EscapeIdentifier(methodName);
    }

    private static string BuildCollectionElementDisplayExpr(
        string varExpr,
        ShardType elemType,
        string displayCapName,
        ISymbolTable symbols,
        Queue<string> pendingKeys)
    {
        if (elemType.IsNullableType)
        {
            var nonNull = elemType.AsNonNullable();
            bool isValueType = nonNull is ShardType.NamedType n && CSharpTypeMapper.IsValueTypeName(n.Name);
            string innerExpr = BuildNonNullCollectionElementDisplayExpr(
                isValueType ? $"{varExpr}.Value" : varExpr,
                nonNull,
                displayCapName,
                symbols,
                pendingKeys);
            return isValueType
                ? $"({varExpr}.HasValue ? {innerExpr} : \"null\")"
                : $"({varExpr} is null ? \"null\" : {innerExpr})";
        }

        return BuildNonNullCollectionElementDisplayExpr(varExpr, elemType, displayCapName, symbols, pendingKeys);
    }

    private static string BuildNonNullCollectionElementDisplayExpr(
        string varExpr,
        ShardType elemType,
        string displayCapName,
        ISymbolTable symbols,
        Queue<string> pendingKeys)
    {
        if (elemType is ShardType.NamedType named)
        {
            if (named.Name == "string")
                return $"\"\\\"\" + {varExpr} + \"\\\"\"";
            if (named.Name == "bool")
                return $"({varExpr} ? \"true\" : \"false\")";
            if (NumericTypes.IsNumeric(named.Name))
                return $"{varExpr}.ToString(global::System.Globalization.CultureInfo.InvariantCulture)";
            if (named.Name == "char")
                return $"{varExpr}.ToString()";

            string elemKey = named.AsReadOnly().ToCapabilityKey();
            if (symbols.DataTypes.ContainsKey(named.Name)
                || symbols.Errors.ContainsKey(named.Name)
                || AmbientCapabilities.TryResolveCollectionDisplayKind(elemKey, symbols, out _, out _, out _))
            {
                string depKey = $"{displayCapName}<{elemKey}>";
                pendingKeys.Enqueue(depKey);
                return $"{AmbientCapabilities.DefaultSingletonClassName(depKey)}.Instance.display({varExpr})";
            }
        }

        return $"({varExpr}?.ToString() ?? \"null\")";
    }

    private static string BuildObjectDisplayBody(string targetTypeText, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        if (StructuralDataModel.TryCreate(targetTypeText, symbols, typeMapper) is { } model)
        {
            var fieldParts = model.Fields.Select(f => $"{f.Name}={{{FormatDataFieldDisplayExpr(f)}}}");
            return $"value is null ? \"null\" : $\"{model.DataDecl.Name}::{{{{ {string.Join(", ", fieldParts)} }}}}\"";
        }
        return "value?.ToString() ?? \"null\"";
    }

    private static string FormatDataFieldDisplayExpr(StructuralDataField field)
    {
        string read = field.FormatReadExpr("value");
        if (field.FieldType is ShardType.NamedType { Name: "bool", IsNullable: false })
            return $"({read} ? \"true\" : \"false\")";
        if (field.FieldType is ShardType.NamedType { IsNullable: false } nf && NumericTypes.IsNumeric(nf.Name))
            return $"({read}).ToString(global::System.Globalization.CultureInfo.InvariantCulture)";
        if (field.FieldType is ShardType.NamedType { Name: "bool", IsNullable: true })
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__FormatBool({read})";
        return read;
    }

    internal static string MapKeyTypeToCSharp(string key, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        var shardType = AmbientCapabilities.ParseSimpleTypeKey(key, symbols) ?? ShardType.Named(key);
        return typeMapper.MapShardType(shardType, symbols);
    }
}
