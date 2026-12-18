using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;

namespace Shard.Compiler.CodeGen;

internal static class CSharpAmbientDefaultsEmitter
{
    public static void Emit(StringBuilder sb, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        if (symbols.UsedAmbientKeys.Count == 0)
            return;

        foreach (var key in symbols.UsedAmbientKeys.OrderBy(k => k, StringComparer.Ordinal))
            EmitDefaultForKey(sb, key, symbols, typeMapper);
    }

    private static void EmitDefaultForKey(StringBuilder sb, string key, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        var (capName, capArgs) = SymbolTable.ParseGenericKey(key);
        if (capArgs.Count == 0 && symbols.Interfaces.ContainsKey(capName) && ModulePathHelper.ShortName(capName) == "Compiler")
        {
            EmitCompilerSingleton(sb, typeMapper.MapTypeName(capName, symbols), AmbientCapabilities.DefaultSingletonClassName(key));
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
                EmitDisplaySingleton(sb, csCapType, className, targetTypeText, csTargetType, symbols, typeMapper);
                break;
        }
    }

    private static void EmitCompilerSingleton(StringBuilder sb, string csCapType, string className)
    {
        sb.AppendLine($$"""
                          internal sealed class {{className}} : {{csCapType}}
                          {
                              public static readonly {{className}} Instance = new();
                              public string getMyArgumentName(int argumentNo) => __ShardRuntime.__GetCompilerArgName(argumentNo);
                              public string getMyArgumentExpression(int argumentNo) => __ShardRuntime.__GetCompilerArgExpr(argumentNo);
                          }

                          """);
    }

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

        var (baseName, dataArgs) = SymbolTable.ParseGenericKey(targetTypeText);
        if (symbols.DataTypes.TryGetValue(baseName, out var dataDecl))
        {
            var typeMap = BuildDataTypeMap(dataDecl, dataArgs, symbols);
            if (dataDecl.Fields.Count == 0)
                return "global::System.Object.ReferenceEquals(a, b) || (a is not null && b is not null)";

            var fieldChecks = dataDecl.Fields.Select(f =>
            {
                var fieldShard = ShardType.FromTypeRef(f.Type, symbols);
                if (typeMap is not null)
                    fieldShard = GenericTypeSubstitution.Substitute(fieldShard, typeMap);
                string csFieldType = typeMapper.MapShardType(fieldShard, symbols);
                string csFieldName = typeMapper.EscapeIdentifier(f.Name);
                return $"global::System.Collections.Generic.EqualityComparer<{csFieldType}>.Default.Equals(a.{csFieldName}, b.{csFieldName})";
            });
            return $"global::System.Object.ReferenceEquals(a, b) || (a is not null && b is not null && {string.Join(" && ", fieldChecks)})";
        }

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
        var (baseName, _) = SymbolTable.ParseGenericKey(targetTypeText);
        if (symbols.DataTypes.TryGetValue(baseName, out var dataDecl))
        {
            if (dataDecl.Fields.Count == 0)
                return "value is null ? 0 : 1";

            var parts = dataDecl.Fields.Select(f => $"value.{typeMapper.EscapeIdentifier(f.Name)}");
            string combine = dataDecl.Fields.Count == 1
                ? $"global::System.HashCode.Combine({parts.First()})"
                : $"HashCombineAll({string.Join(", ", parts)})";
            if (dataDecl.Fields.Count <= 8)
                return $"value is null ? 0 : global::System.HashCode.Combine({string.Join(", ", parts)})";
            return $"value is null ? 0 : ({string.Join(" ^ ", dataDecl.Fields.Select(f => $"global::System.HashCode.Combine(value.{typeMapper.EscapeIdentifier(f.Name)})"))})";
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
        bool optionParams = compareParam is not null && CSharpExpressionEmitter.IsTypeParamNullableRef(compareParam, symbols);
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
        string csCapType,
        string className,
        string targetTypeText,
        string csTargetType,
        ISymbolTable symbols,
        ITypeMapper typeMapper)
    {
        string body = targetTypeText switch
        {
            "string" => "value",
            "bool" => "(value ? \"true\" : \"false\")",
            "int" or "double" => "value.ToString(global::System.Globalization.CultureInfo.InvariantCulture)",
            "char" => "value.ToString()",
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

    private static string BuildObjectDisplayBody(string targetTypeText, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        var (baseName, _) = SymbolTable.ParseGenericKey(targetTypeText);
        if (symbols.DataTypes.TryGetValue(baseName, out var dataDecl))
        {
            var fieldParts = dataDecl.Fields.Select(f => $"{f.Name}={{value.{typeMapper.EscapeIdentifier(f.Name)}}}");
            return $"value is null ? \"null\" : $\"{dataDecl.Name}::{{{{ {string.Join(", ", fieldParts)} }}}}\"";
        }
        return "value?.ToString() ?? \"null\"";
    }

    private static Dictionary<string, ShardType>? BuildDataTypeMap(
        DataDecl dataDecl,
        IReadOnlyList<string> rawArgs,
        ISymbolTable symbols)
    {
        if (dataDecl.TypeParams is not { Count: > 0 } tp || rawArgs.Count != tp.Count)
            return null;
        var resolved = rawArgs.Select(a => ParseShardTypeKey(a, symbols)).ToList();
        return GenericTypeSubstitution.BuildTypeMap(tp, resolved);
    }

    internal static string MapKeyTypeToCSharp(string key, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        var shardType = ParseShardTypeKey(key, symbols);
        return typeMapper.MapShardType(shardType, symbols);
    }

    private static ShardType ParseShardTypeKey(string key, ISymbolTable symbols)
    {
        key = key.Trim();
        bool isNullable = key.EndsWith('?');
        string core = isNullable ? key[..^1] : key;
        var (name, args) = SymbolTable.ParseGenericKey(core);
        var resolvedArgs = args.Count > 0 ? args.Select(a => ParseShardTypeKey(a, symbols)).ToList() : null;
        if (symbols.Errors.ContainsKey(name) && !isNullable)
            return ShardType.ErrorType(name);
        return ShardType.Named(name, isNullable: isNullable, typeArgs: resolvedArgs);
    }
}
