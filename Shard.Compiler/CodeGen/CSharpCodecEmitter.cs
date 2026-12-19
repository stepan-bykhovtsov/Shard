using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen.Types;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.CodeGen;

/// <summary>
/// Emits compile-time synthesized <c>Encode&lt;T&gt;</c> and <c>Decode&lt;T&gt;</c> singletons
/// with zero <c>System.Reflection</c> usage.
/// </summary>
internal static class CSharpCodecEmitter
{
    public static void Emit(
        StringBuilder sb,
        string capName,
        string csCapType,
        string className,
        string targetTypeText,
        string csTargetType,
        bool isDecode,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        var targetType = AmbientCapabilities.ParseSimpleTypeKey(targetTypeText, symbols);
        if (targetType is null)
            return;

        var info = CodecSynthesizability.ResolveTarget(targetType, isDecode, symbols);
        if (info is null)
            return;

        if (isDecode)
            EmitDecodeSingleton(sb, capName, csCapType, className, csTargetType, info, symbols, typeMapper, pendingKeys);
        else
            EmitEncodeSingleton(sb, capName, csCapType, className, csTargetType, info, symbols, typeMapper, pendingKeys);
    }

    private static void EmitEncodeSingleton(
        StringBuilder sb,
        string encodeCapName,
        string csCapType,
        string className,
        string csTargetType,
        CodecTargetInfo info,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        string encoderKey = symbols.FindBuiltinInterfaceKey("Encoder")!;
        string csEncoderType = typeMapper.MapTypeName(encoderKey, symbols);
        string encodeMethod = GetMethodName(symbols, typeMapper, encodeCapName, "encode");
        string body = BuildEncodeBody(encodeCapName, encoderKey, info, symbols, typeMapper, pendingKeys);

        sb.AppendLine($$"""
                          internal sealed class {{className}} : {{csCapType}}<{{csTargetType}}>
                          {
                              public static readonly {{className}} Instance = new();
                              public void {{encodeMethod}}({{csTargetType}} value, {{csEncoderType}} target)
                              {
                                  {{body}}
                              }
                          }

                          """);
    }

    private static void EmitDecodeSingleton(
        StringBuilder sb,
        string decodeCapName,
        string csCapType,
        string className,
        string csTargetType,
        CodecTargetInfo info,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        string decoderKey = symbols.FindBuiltinInterfaceKey("Decoder")!;
        string errorKey = CodecSynthesizability.FindBuiltinErrorKey(symbols, "DecodeError")!;
        string csDecoderType = typeMapper.MapTypeName(decoderKey, symbols);
        string csErrorType = typeMapper.MapTypeName(errorKey, symbols);
        string csResultType = $"ShardResult<{csTargetType}, {csErrorType}>";
        string decodeMethod = GetMethodName(symbols, typeMapper, decodeCapName, "decode");
        string body = BuildDecodeBody(decodeCapName, decoderKey, csTargetType, csErrorType, csResultType, info, symbols, typeMapper, pendingKeys);

        sb.AppendLine($$"""
                          internal sealed class {{className}} : {{csCapType}}<{{csTargetType}}>
                          {
                              public static readonly {{className}} Instance = new();
                              public {{csResultType}} {{decodeMethod}}({{csDecoderType}} source)
                              {
                                  {{body}}
                              }
                          }

                          """);
    }

    private static string BuildEncodeBody(
        string encodeCapName,
        string encoderKey,
        CodecTargetInfo info,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        string writeNull = GetMethodName(symbols, typeMapper, encoderKey, "writeNull");

        switch (info.Kind)
        {
            case CodecTargetKind.Primitive:
                return info.TargetType.AsNonNullable().DisplayName switch
                {
                    "int" => $"target.{GetMethodName(symbols, typeMapper, encoderKey, "writeInt")}(value);",
                    "double" => $"target.{GetMethodName(symbols, typeMapper, encoderKey, "writeDouble")}(value);",
                    "bool" => $"target.{GetMethodName(symbols, typeMapper, encoderKey, "writeBool")}(value);",
                    "char" => $"target.{GetMethodName(symbols, typeMapper, encoderKey, "writeChar")}(value);",
                    "string" => $"target.{GetMethodName(symbols, typeMapper, encoderKey, "writeString")}(value);",
                    _ => throw new NotSupportedException($"Unsupported primitive codec type '{info.TargetType.DisplayName}'.")
                };

            case CodecTargetKind.Nullable:
            {
                var inner = info.InnerOrKeyType!.AsReadOnly();
                string innerKey = EnqueueCodecKey(encodeCapName, inner, pendingKeys);
                string encodeMethod = GetMethodName(symbols, typeMapper, encodeCapName, "encode");
                bool isValue = CSharpOptionHelper.IsValueType(inner);
                string nullCheck = isValue ? "!value.HasValue" : "value is null";
                string innerArg = isValue ? "value.Value" : "value";
                return $"if ({nullCheck}) {{ target.{writeNull}(); return; }} "
                    + $"{AmbientCapabilities.DefaultSingletonClassName(innerKey)}.Instance.{encodeMethod}({innerArg}, target);";
            }

            case CodecTargetKind.Data:
                return BuildEncodeDataBody(encodeCapName, encoderKey, writeNull, info, symbols, typeMapper, pendingKeys);

            case CodecTargetKind.List:
            case CodecTargetKind.Set:
            case CodecTargetKind.Iterable:
                return BuildEncodeSeqBody(encodeCapName, encoderKey, writeNull, info.InnerOrKeyType!, symbols, typeMapper, pendingKeys);

            case CodecTargetKind.Map:
                return BuildEncodeMapBody(encodeCapName, encoderKey, writeNull, info.InnerOrKeyType!, info.ValueType!, symbols, typeMapper, pendingKeys);

            default:
                throw new NotSupportedException($"Unsupported encode target '{info.TargetType.DisplayName}'.");
        }
    }

    private static string BuildEncodeDataBody(
        string encodeCapName,
        string encoderKey,
        string writeNull,
        CodecTargetInfo info,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        var dataDecl = info.DataDecl!;
        string structEncoderKey = symbols.FindBuiltinInterfaceKey("StructEncoder")!;
        string beginStruct = GetMethodName(symbols, typeMapper, encoderKey, "beginStruct");
        string endStruct = GetMethodName(symbols, typeMapper, encoderKey, "endStruct");
        string fieldMethod = GetMethodName(symbols, typeMapper, structEncoderKey, "field");

        var sb = new StringBuilder();
        sb.Append($"if (value is null) {{ target.{writeNull}(); return; }} ");
        sb.Append($"var __s = target.{beginStruct}(\"{typeMapper.EscapeStringLiteral(dataDecl.Name)}\"); ");

        foreach (var field in dataDecl.Fields)
        {
            var fieldType = ResolveDataFieldType(field, info.DataTypeMap, symbols);
            string fieldKey = EnqueueCodecKey(encodeCapName, fieldType, pendingKeys);
            string csFieldType = typeMapper.MapShardType(fieldType, symbols);
            string csFieldName = typeMapper.EscapeIdentifier(field.Name);
            string rawAccess = $"value.{csFieldName}";
            string fieldExpr = FormatDataFieldReadExpr(rawAccess, field, info.DataTypeMap, symbols);

            sb.Append($"__s.{fieldMethod}<{csFieldType}>(\"{typeMapper.EscapeStringLiteral(field.Name)}\", {fieldExpr}, {AmbientCapabilities.DefaultSingletonClassName(fieldKey)}.Instance); ");
        }

        sb.Append($"target.{endStruct}(__s);");
        return sb.ToString();
    }

    private static string BuildEncodeSeqBody(
        string encodeCapName,
        string encoderKey,
        string writeNull,
        ShardType elemType,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        string seqEncoderKey = symbols.FindBuiltinInterfaceKey("SeqEncoder")!;
        string beginSeq = GetMethodName(symbols, typeMapper, encoderKey, "beginSeq");
        string endSeq = GetMethodName(symbols, typeMapper, encoderKey, "endSeq");
        string itemMethod = GetMethodName(symbols, typeMapper, seqEncoderKey, "item");
        string iterMethod = GetMethodName(symbols, typeMapper, symbols.FindBuiltinInterfaceKey("Iterable"), "iterator");
        string hasNext = GetMethodName(symbols, typeMapper, symbols.FindBuiltinInterfaceKey("Iterator"), "hasNext");
        string next = GetMethodName(symbols, typeMapper, symbols.FindBuiltinInterfaceKey("Iterator"), "next");

        var cleanElem = elemType.AsReadOnly();
        string elemKey = EnqueueCodecKey(encodeCapName, cleanElem, pendingKeys);
        string csElemType = typeMapper.MapShardType(cleanElem, symbols);

        return $"if (value is null) {{ target.{writeNull}(); return; }} "
            + $"var __seq = target.{beginSeq}(); "
            + $"var __it = value.{iterMethod}(); "
            + $"while (__it.{hasNext}()) {{ var __item = __it.{next}(); __seq.{itemMethod}<{csElemType}>(__item, {AmbientCapabilities.DefaultSingletonClassName(elemKey)}.Instance); }} "
            + $"target.{endSeq}(__seq);";
    }

    private static string BuildEncodeMapBody(
        string encodeCapName,
        string encoderKey,
        string writeNull,
        ShardType keyType,
        ShardType valueType,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        string mapEncoderKey = symbols.FindBuiltinInterfaceKey("MapEncoder")!;
        string beginMap = GetMethodName(symbols, typeMapper, encoderKey, "beginMap");
        string endMap = GetMethodName(symbols, typeMapper, encoderKey, "endMap");
        string entryMethod = GetMethodName(symbols, typeMapper, mapEncoderKey, "entry");
        string iterMethod = GetMethodName(symbols, typeMapper, symbols.FindBuiltinInterfaceKey("Iterable"), "iterator");
        string hasNext = GetMethodName(symbols, typeMapper, symbols.FindBuiltinInterfaceKey("Iterator"), "hasNext");
        string next = GetMethodName(symbols, typeMapper, symbols.FindBuiltinInterfaceKey("Iterator"), "next");
        string keyProp = typeMapper.EscapeIdentifier("key");
        string valProp = typeMapper.EscapeIdentifier("value");

        var cleanKey = keyType.AsReadOnly();
        var cleanVal = valueType.AsReadOnly();
        string kCapKey = EnqueueCodecKey(encodeCapName, cleanKey, pendingKeys);
        string vCapKey = EnqueueCodecKey(encodeCapName, cleanVal, pendingKeys);
        string csKeyType = typeMapper.MapShardType(cleanKey, symbols);
        string csValType = typeMapper.MapShardType(cleanVal, symbols);

        return $"if (value is null) {{ target.{writeNull}(); return; }} "
            + $"var __map = target.{beginMap}(); "
            + $"var __it = value.{iterMethod}(); "
            + $"while (__it.{hasNext}()) {{ var __entry = __it.{next}(); __map.{entryMethod}<{csKeyType}, {csValType}>(__entry.{keyProp}, __entry.{valProp}, {AmbientCapabilities.DefaultSingletonClassName(kCapKey)}.Instance, {AmbientCapabilities.DefaultSingletonClassName(vCapKey)}.Instance); }} "
            + $"target.{endMap}(__map);";
    }

    private static string BuildDecodeBody(
        string decodeCapName,
        string decoderKey,
        string csTargetType,
        string csErrorType,
        string csResultType,
        CodecTargetInfo info,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        switch (info.Kind)
        {
            case CodecTargetKind.Primitive:
                return info.TargetType.AsNonNullable().DisplayName switch
                {
                    "int" => $"return source.{GetMethodName(symbols, typeMapper, decoderKey, "readInt")}();",
                    "double" => $"return source.{GetMethodName(symbols, typeMapper, decoderKey, "readDouble")}();",
                    "bool" => $"return source.{GetMethodName(symbols, typeMapper, decoderKey, "readBool")}();",
                    "char" => $"return source.{GetMethodName(symbols, typeMapper, decoderKey, "readChar")}();",
                    "string" => $"return source.{GetMethodName(symbols, typeMapper, decoderKey, "readString")}();",
                    _ => throw new NotSupportedException($"Unsupported primitive codec type '{info.TargetType.DisplayName}'.")
                };

            case CodecTargetKind.Nullable:
            {
                string isNull = GetMethodName(symbols, typeMapper, decoderKey, "isNull");
                string decodeMethod = GetMethodName(symbols, typeMapper, decodeCapName, "decode");
                var inner = info.InnerOrKeyType!.AsReadOnly();
                string innerKey = EnqueueCodecKey(decodeCapName, inner, pendingKeys);
                return $"if (source.{isNull}()) return {csResultType}.Ok(null); "
                    + $"var __inner = {AmbientCapabilities.DefaultSingletonClassName(innerKey)}.Instance.{decodeMethod}(source); "
                    + $"if (!__inner.IsOk) return {csResultType}.Err(__inner.Error); "
                    + $"return {csResultType}.Ok(__inner.Value);";
            }

            case CodecTargetKind.Data:
                return BuildDecodeDataBody(decodeCapName, decoderKey, csTargetType, csResultType, info, symbols, typeMapper, pendingKeys);

            case CodecTargetKind.List:
                return BuildDecodeSeqBody(decodeCapName, decoderKey, csResultType, info.InnerOrKeyType!, "List", "add", symbols, typeMapper, pendingKeys);

            case CodecTargetKind.Set:
                return BuildDecodeSeqBody(decodeCapName, decoderKey, csResultType, info.InnerOrKeyType!, "Set", "add", symbols, typeMapper, pendingKeys);

            case CodecTargetKind.Map:
                return BuildDecodeMapBody(decodeCapName, decoderKey, csResultType, info.InnerOrKeyType!, info.ValueType!, symbols, typeMapper, pendingKeys);

            default:
                throw new NotSupportedException($"Unsupported decode target '{info.TargetType.DisplayName}'.");
        }
    }

    private static string BuildDecodeDataBody(
        string decodeCapName,
        string decoderKey,
        string csTargetType,
        string csResultType,
        CodecTargetInfo info,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        var dataDecl = info.DataDecl!;
        string structDecoderKey = symbols.FindBuiltinInterfaceKey("StructDecoder")!;
        string beginStruct = GetMethodName(symbols, typeMapper, decoderKey, "beginStruct");
        string endStruct = GetMethodName(symbols, typeMapper, decoderKey, "endStruct");
        string hasField = GetMethodName(symbols, typeMapper, structDecoderKey, "hasField");
        string fieldMethod = GetMethodName(symbols, typeMapper, structDecoderKey, "field");

        var sb = new StringBuilder();
        sb.Append($"var __sr = source.{beginStruct}(\"{typeMapper.EscapeStringLiteral(dataDecl.Name)}\"); ");
        sb.Append($"if (!__sr.IsOk) return {csResultType}.Err(__sr.Error); ");
        sb.Append("var __s = __sr.Value; ");

        var assignments = new List<string>(dataDecl.Fields.Count);
        for (int i = 0; i < dataDecl.Fields.Count; i++)
        {
            var field = dataDecl.Fields[i];
            var fieldType = ResolveDataFieldType(field, info.DataTypeMap, symbols);
            string fieldKey = EnqueueCodecKey(decodeCapName, fieldType, pendingKeys);
            string csFieldType = typeMapper.MapShardType(fieldType, symbols);
            string escapedName = typeMapper.EscapeStringLiteral(field.Name);
            string csFieldName = typeMapper.EscapeIdentifier(field.Name);
            string valVar = $"__v{i}";
            string resVar = $"__r{i}";

            if (fieldType.IsNullableType)
            {
                sb.Append($"{csFieldType} {valVar}; ");
                sb.Append($"if (__s.{hasField}(\"{escapedName}\")) {{ ");
                sb.Append($"var {resVar} = __s.{fieldMethod}<{csFieldType}>(\"{escapedName}\", {AmbientCapabilities.DefaultSingletonClassName(fieldKey)}.Instance); ");
                sb.Append($"if (!{resVar}.IsOk) return {csResultType}.Err({resVar}.Error); ");
                sb.Append($"{valVar} = {resVar}.Value; }} ");
                sb.Append($"else {{ {valVar} = null; }} ");
            }
            else
            {
                sb.Append($"var {resVar} = __s.{fieldMethod}<{csFieldType}>(\"{escapedName}\", {AmbientCapabilities.DefaultSingletonClassName(fieldKey)}.Instance); ");
                sb.Append($"if (!{resVar}.IsOk) return {csResultType}.Err({resVar}.Error); ");
                sb.Append($"var {valVar} = {resVar}.Value; ");
            }

            string assignedExpr = FormatDataFieldWriteExpr(valVar, field, info.DataTypeMap, symbols);
            assignments.Add($"{csFieldName} = {assignedExpr}");
        }

        sb.Append($"var __er = source.{endStruct}(__s); ");
        sb.Append($"if (!__er.IsOk) return {csResultType}.Err(__er.Error); ");

        string init = assignments.Count > 0 ? $" {{ {string.Join(", ", assignments)} }}" : "";
        sb.Append($"return {csResultType}.Ok(new {csTargetType}(){init});");
        return sb.ToString();
    }

    private static string BuildDecodeSeqBody(
        string decodeCapName,
        string decoderKey,
        string csResultType,
        ShardType elemType,
        string ifaceShortName,
        string addMethodShortName,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        string ifaceKey = symbols.FindBuiltinInterfaceKey(ifaceShortName)!;
        var implDecl = CodecSynthesizability.FindDefaultCollectionImpl(ifaceKey, symbols)!;
        string seqDecoderKey = symbols.FindBuiltinInterfaceKey("SeqDecoder")!;
        string beginSeq = GetMethodName(symbols, typeMapper, decoderKey, "beginSeq");
        string endSeq = GetMethodName(symbols, typeMapper, decoderKey, "endSeq");
        string hasNext = GetMethodName(symbols, typeMapper, seqDecoderKey, "hasNext");
        string nextMethod = GetMethodName(symbols, typeMapper, seqDecoderKey, "next");
        string addMethod = GetMethodName(symbols, typeMapper, ifaceKey, addMethodShortName);

        var cleanElem = elemType.AsReadOnly();
        string elemKey = EnqueueCodecKey(decodeCapName, cleanElem, pendingKeys);
        string csElemType = typeMapper.MapShardType(cleanElem, symbols);
        string ctorExpr = BuildCollectionImplCtor(implDecl, ifaceKey, [cleanElem], symbols, typeMapper, pendingKeys);

        return $"var __sr = source.{beginSeq}(); "
            + $"if (!__sr.IsOk) return {csResultType}.Err(__sr.Error); "
            + "var __seq = __sr.Value; "
            + $"var __col = {ctorExpr}; "
            + $"while (__seq.{hasNext}()) {{ "
            + $"var __ir = __seq.{nextMethod}<{csElemType}>({AmbientCapabilities.DefaultSingletonClassName(elemKey)}.Instance); "
            + $"if (!__ir.IsOk) return {csResultType}.Err(__ir.Error); "
            + $"__col.{addMethod}(__ir.Value); }} "
            + $"var __er = source.{endSeq}(__seq); "
            + $"if (!__er.IsOk) return {csResultType}.Err(__er.Error); "
            + $"return {csResultType}.Ok(__col);";
    }

    private static string BuildDecodeMapBody(
        string decodeCapName,
        string decoderKey,
        string csResultType,
        ShardType keyType,
        ShardType valueType,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        string mapKey = symbols.FindBuiltinInterfaceKey("Map")!;
        var implDecl = CodecSynthesizability.FindDefaultCollectionImpl(mapKey, symbols)!;
        string mapDecoderKey = symbols.FindBuiltinInterfaceKey("MapDecoder")!;
        string beginMap = GetMethodName(symbols, typeMapper, decoderKey, "beginMap");
        string endMap = GetMethodName(symbols, typeMapper, decoderKey, "endMap");
        string hasNext = GetMethodName(symbols, typeMapper, mapDecoderKey, "hasNext");
        string nextKey = GetMethodName(symbols, typeMapper, mapDecoderKey, "nextKey");
        string nextValue = GetMethodName(symbols, typeMapper, mapDecoderKey, "nextValue");
        string setMethod = GetMethodName(symbols, typeMapper, mapKey, "set");

        var cleanKey = keyType.AsReadOnly();
        var cleanVal = valueType.AsReadOnly();
        string kCapKey = EnqueueCodecKey(decodeCapName, cleanKey, pendingKeys);
        string vCapKey = EnqueueCodecKey(decodeCapName, cleanVal, pendingKeys);
        string csKeyType = typeMapper.MapShardType(cleanKey, symbols);
        string csValType = typeMapper.MapShardType(cleanVal, symbols);
        string ctorExpr = BuildCollectionImplCtor(implDecl, mapKey, [cleanKey, cleanVal], symbols, typeMapper, pendingKeys);

        return $"var __mr = source.{beginMap}(); "
            + $"if (!__mr.IsOk) return {csResultType}.Err(__mr.Error); "
            + "var __map = __mr.Value; "
            + $"var __col = {ctorExpr}; "
            + $"while (__map.{hasNext}()) {{ "
            + $"var __kr = __map.{nextKey}<{csKeyType}>({AmbientCapabilities.DefaultSingletonClassName(kCapKey)}.Instance); "
            + $"if (!__kr.IsOk) return {csResultType}.Err(__kr.Error); "
            + $"var __vr = __map.{nextValue}<{csValType}>({AmbientCapabilities.DefaultSingletonClassName(vCapKey)}.Instance); "
            + $"if (!__vr.IsOk) return {csResultType}.Err(__vr.Error); "
            + $"__col.{setMethod}(__kr.Value, __vr.Value); }} "
            + $"var __er = source.{endMap}(__map); "
            + $"if (!__er.IsOk) return {csResultType}.Err(__er.Error); "
            + $"return {csResultType}.Ok(__col);";
    }

    private static string BuildCollectionImplCtor(
        ImplementationDecl implDecl,
        string ifaceKey,
        IReadOnlyList<ShardType> typeArgs,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        string canonical = symbols.GetCanonicalKey(implDecl);
        string className = SymbolTable.TryParseImplKey(canonical, out var parsed)
            ? typeMapper.GetImplClassName(parsed.ImplName, parsed.IfaceName)
            : typeMapper.GetImplClassName(implDecl.Name, ifaceKey);
        string csTypeArgs = string.Join(", ", typeArgs.Select(a => typeMapper.MapShardType(a, symbols)));

        var capArgs = new List<string>(implDecl.UsesDependencies.Count);
        var typeMap = implDecl.TypeParams is { Count: > 0 }
            ? GenericTypeSubstitution.BuildTypeMap(implDecl.TypeParams, typeArgs)
            : new Dictionary<string, ShardType>();

        foreach (var dep in implDecl.UsesDependencies)
        {
            var depType = ShardType.FromTypeRef(dep.Type, symbols).AsReadOnly().AsNonNullable();
            if (typeMap.Count > 0)
                depType = GenericTypeSubstitution.Substitute(depType, typeMap);
            capArgs.Add(FormatPolicyArg(depType, symbols, typeMapper, pendingKeys));
        }

        return $"new {className}<{csTypeArgs}>({string.Join(", ", capArgs)})";
    }

    private static string FormatPolicyArg(
        ShardType capType,
        ISymbolTable symbols,
        ITypeMapper typeMapper,
        Queue<string> pendingKeys)
    {
        if (capType is ShardType.NamedType { Name: var capName, TypeArgs: [ShardType innerArg] }
            && ModulePathHelper.ShortName(capName) is "Eq" or "Hash"
            && innerArg.IsNullableType
            && innerArg.AsNonNullable() is ShardType.NamedType innerNamed)
        {
            string baseKey = $"{capName}<{innerNamed.AsReadOnly().ToCapabilityKey()}>";
            pendingKeys.Enqueue(baseKey);
            string nonNullCs = typeMapper.MapShardType(innerNamed, symbols);
            string adapterPrefix = ModulePathHelper.ShortName(capName) == "Eq" ? "__NullableEq" : "__NullableHash";
            string adapter = CSharpOptionHelper.IsValueType(innerNamed)
                ? $"{adapterPrefix}Val"
                : $"{adapterPrefix}Ref";
            return $"new {adapter}<{nonNullCs}>({AmbientCapabilities.DefaultSingletonClassName(baseKey)}.Instance)";
        }

        string capKey = capType.ToCapabilityKey();
        pendingKeys.Enqueue(capKey);
        return $"{AmbientCapabilities.DefaultSingletonClassName(capKey)}.Instance";
    }

    private static ShardType ResolveDataFieldType(
        FieldDecl field,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        ISymbolTable symbols)
    {
        var fieldType = ShardType.FromTypeRef(field.Type, symbols).AsReadOnly();
        if (typeMap is { Count: > 0 })
            fieldType = GenericTypeSubstitution.Substitute(fieldType, typeMap);
        return fieldType;
    }

    private static string FormatDataFieldReadExpr(
        string rawAccess,
        FieldDecl field,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        ISymbolTable symbols)
    {
        if (typeMap is { Count: > 0 }
            && CSharpOptionHelper.IsTypeParamNullableRef(field.Type, symbols)
            && typeMap.TryGetValue(field.Type.Name, out var boundType))
        {
            return CSharpOptionHelper.UnwrapFromOption(rawAccess, boundType);
        }
        return rawAccess;
    }

    private static string FormatDataFieldWriteExpr(
        string valExpr,
        FieldDecl field,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        ISymbolTable symbols)
    {
        if (typeMap is { Count: > 0 }
            && CSharpOptionHelper.IsTypeParamNullableRef(field.Type, symbols)
            && typeMap.TryGetValue(field.Type.Name, out var boundType))
        {
            return CSharpOptionHelper.WrapToOption(valExpr, boundType);
        }
        return valExpr;
    }

    private static string EnqueueCodecKey(string capName, ShardType type, Queue<string> pendingKeys)
    {
        string key = $"{capName}<{type.AsReadOnly().ToCapabilityKeyWithNullability()}>";
        pendingKeys.Enqueue(key);
        return key;
    }

    private static string GetMethodName(ISymbolTable symbols, ITypeMapper typeMapper, string? ifaceKey, string methodName)
    {
        if (ifaceKey is not null && symbols.FindMethod(ifaceKey, methodName) is { } fn)
            return typeMapper.GetEmittedMethodNameOrEscaped(fn, symbols);
        return typeMapper.EscapeIdentifier(methodName);
    }
}
