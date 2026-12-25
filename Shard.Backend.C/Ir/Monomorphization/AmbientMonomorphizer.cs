using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir.Monomorphization;

/// <summary>
/// Discovers and populates ambient capability default singletons (<c>Eq</c>, <c>Hash</c>,
/// <c>Ord</c>, <c>Display</c>, <c>Encode</c>, <c>Decode</c>, <c>Compiler</c>).
/// </summary>
internal sealed class AmbientMonomorphizer(MonomorphizerState state)
{
    private ISymbolTable Symbols => state.Symbols;
    private IrProgram Program => state.Program;

    public IrAmbientDecl? EnqueueAmbient(string capabilityKey, DepthNode depth)
    {
        if (Program.AmbientsByKey.TryGetValue(capabilityKey, out var existing))
            return existing;

        var (capName, capArgs) = SymbolTable.ParseGenericKey(capabilityKey);
        if (!Symbols.Interfaces.ContainsKey(capName))
            return null;

        string shortCap = ModulePathHelper.ShortName(capName);
        if (shortCap == "Compiler" && capArgs.Count == 0)
            return RegisterCompilerAmbient(capabilityKey, capName, depth);

        if (capArgs.Count != 1)
            return null;

        IrAmbientKind? kind = shortCap switch
        {
            "Eq" => IrAmbientKind.Eq,
            "Hash" => IrAmbientKind.Hash,
            "Ord" => IrAmbientKind.Ord,
            "Display" => IrAmbientKind.Display,
            "Encode" => IrAmbientKind.Encode,
            "Decode" => IrAmbientKind.Decode,
            _ => null
        };
        if (kind is null)
            return null;

        var targetShard = AmbientCapabilities.ParseSimpleTypeKey(capArgs[0], Symbols);
        if (targetShard is null || IrTypeConverter.ContainsUnboundTypeParam(targetShard, Symbols))
            return null;
        if (!state.CheckDepth($"amb:{capabilityKey}", depth, out var nextDepth))
            return null;

        var targetIr = IrTypeConverter.FromShardType(targetShard, null, Symbols, defaultFunctionScoped: false);
        var ifaceType = IrTypeConverter.MakeInterface(capName, [targetIr]);
        var amb = new IrAmbientDecl
        {
            CapabilityKey = capabilityKey,
            MangledName = IrMangler.MangleAmbientName(capabilityKey),
            Kind = kind.Value,
            InterfaceType = ifaceType,
            TargetType = targetIr
        };

        Program.AmbientsByKey[capabilityKey] = amb;
        Program.Ambients.Add(amb);
        state.RecordType(ifaceType, nextDepth);
        state.RecordType(targetIr, nextDepth);

        state.Worklist.Enqueue(() => PopulateAmbient(amb, capName, targetShard, nextDepth));
        return amb;
    }

    private IrAmbientDecl RegisterCompilerAmbient(string capabilityKey, string capName, DepthNode depth)
    {
        var compAmb = new IrAmbientDecl
        {
            CapabilityKey = capabilityKey,
            MangledName = IrMangler.MangleAmbientName(capabilityKey),
            Kind = IrAmbientKind.Compiler,
            InterfaceType = IrTypeConverter.MakeInterface(capName, [])
        };
        Program.AmbientsByKey[capabilityKey] = compAmb;
        Program.Ambients.Add(compAmb);
        state.Types.EnqueueInterface(capName, [], depth);
        return compAmb;
    }

    private void PopulateAmbient(IrAmbientDecl amb, string capName, ShardType targetShard, DepthNode depth)
    {
        switch (amb.Kind)
        {
            case IrAmbientKind.Eq:
            case IrAmbientKind.Hash:
            case IrAmbientKind.Ord:
                if (targetShard.IsNullableType)
                    AddAmbientDep(amb, $"{capName}<{targetShard.AsNonNullable().AsReadOnly().ToCapabilityKey()}>", depth);
                break;
            case IrAmbientKind.Display:
                PopulateDisplayAmbient(amb, capName, targetShard, depth);
                break;
            case IrAmbientKind.Encode:
                PopulateCodecAmbient(amb, capName, targetShard, isDecode: false, depth);
                break;
            case IrAmbientKind.Decode:
                PopulateCodecAmbient(amb, capName, targetShard, isDecode: true, depth);
                break;
        }
    }

    private void PopulateDisplayAmbient(IrAmbientDecl amb, string displayCapName, ShardType targetShard, DepthNode depth)
    {
        string targetKey = targetShard.AsReadOnly().ToCapabilityKeyWithNullability();
        if (!AmbientCapabilities.TryResolveCollectionDisplayKind(targetKey, Symbols, out var colKind, out var keyOrElem, out var mapVal)
            || keyOrElem is null)
        {
            return;
        }

        var irElem = IrTypeConverter.FromShardType(keyOrElem, null, Symbols, defaultFunctionScoped: false);
        var irVal = mapVal is not null ? IrTypeConverter.FromShardType(mapVal, null, Symbols, defaultFunctionScoped: false) : null;
        state.RecordType(irElem, depth);
        if (irVal is not null)
            state.RecordType(irVal, depth);

        var displayKind = colKind switch
        {
            AmbientCapabilities.CollectionDisplayKind.List => IrCollectionDisplayKind.List,
            AmbientCapabilities.CollectionDisplayKind.Map => IrCollectionDisplayKind.Map,
            AmbientCapabilities.CollectionDisplayKind.Iterable => IrCollectionDisplayKind.Iterable,
            _ => IrCollectionDisplayKind.None
        };

        amb = ReplaceAmbient(amb, new IrAmbientDecl
        {
            CapabilityKey = amb.CapabilityKey,
            MangledName = amb.MangledName,
            Kind = amb.Kind,
            InterfaceType = amb.InterfaceType,
            TargetType = amb.TargetType,
            CollectionDisplayKind = displayKind,
            ElementOrKeyType = irElem,
            ValueType = irVal
        });

        EnqueueDisplayDep(amb, displayCapName, keyOrElem, depth);
        if (mapVal is not null)
            EnqueueDisplayDep(amb, displayCapName, mapVal, depth);

        if (Symbols.FindBuiltinInterfaceKey("Iterable") is { } iterKey)
        {
            var iterElem = colKind == AmbientCapabilities.CollectionDisplayKind.Map && mapVal is not null
                ? IrTypeConverter.MakeData(state.FindMapEntryKey(), [irElem, irVal!])
                : irElem;
            state.Types.EnqueueInterface(iterKey, [iterElem], depth);
            if (Symbols.FindBuiltinInterfaceKey("Iterator") is { } itKey)
                state.Types.EnqueueInterface(itKey, [iterElem], depth);
        }
    }

    private void EnqueueDisplayDep(IrAmbientDecl amb, string displayCapName, ShardType elemType, DepthNode depth)
    {
        if (elemType.AsNonNullable().AsReadOnly() is not ShardType.NamedType named)
            return;
        string elemKey = named.ToCapabilityKey();
        if (Symbols.DataTypes.ContainsKey(named.Name)
            || Symbols.Enums.ContainsKey(named.Name)
            || Symbols.Unions.ContainsKey(named.Name)
            || Symbols.Errors.ContainsKey(named.Name)
            || AmbientCapabilities.TryResolveCollectionDisplayKind(elemKey, Symbols, out _, out _, out _))
        {
            AddAmbientDep(amb, $"{displayCapName}<{elemKey}>", depth);
        }
    }

    private void PopulateCodecAmbient(IrAmbientDecl amb, string codecCapName, ShardType targetShard, bool isDecode, DepthNode depth)
    {
        var info = CodecSynthesizability.ResolveTarget(targetShard, isDecode, Symbols);
        if (info is null)
            return;

        if (isDecode && CodecSynthesizability.FindBuiltinErrorKey(Symbols, "DecodeError") is { } errKey)
            state.Types.EnqueueError(errKey, depth);

        string codecIfaceKey = Symbols.FindBuiltinInterfaceKey(isDecode ? "Decoder" : "Encoder")!;
        state.Types.EnqueueInterface(codecIfaceKey, [], depth);

        var elemIr = info.InnerOrKeyType is not null
            ? IrTypeConverter.FromShardType(info.InnerOrKeyType, null, Symbols, defaultFunctionScoped: false)
            : null;
        var valIr = info.ValueType is not null
            ? IrTypeConverter.FromShardType(info.ValueType, null, Symbols, defaultFunctionScoped: false)
            : null;
        string? defaultImplKey = ResolveDefaultCollectionImplKey(info, isDecode);

        amb = ReplaceAmbient(amb, new IrAmbientDecl
        {
            CapabilityKey = amb.CapabilityKey,
            MangledName = amb.MangledName,
            Kind = amb.Kind,
            InterfaceType = amb.InterfaceType,
            TargetType = amb.TargetType,
            CodecKind = MapCodecKind(info.Kind),
            ElementOrKeyType = elemIr,
            ValueType = valIr,
            DefaultCollectionImplKey = defaultImplKey
        });

        EnqueueCodecDependencies(amb, codecCapName, info, elemIr, valIr, defaultImplKey, isDecode, depth);
    }

    private static IrCodecKind MapCodecKind(CodecTargetKind kind) => kind switch
    {
        CodecTargetKind.Primitive => IrCodecKind.Primitive,
        CodecTargetKind.Enum => IrCodecKind.Enum,
        CodecTargetKind.Union => IrCodecKind.Union,
        CodecTargetKind.Nullable => IrCodecKind.Nullable,
        CodecTargetKind.Data => IrCodecKind.Data,
        CodecTargetKind.List => IrCodecKind.List,
        CodecTargetKind.Set => IrCodecKind.Set,
        CodecTargetKind.Map => IrCodecKind.Map,
        CodecTargetKind.Iterable => IrCodecKind.Iterable,
        _ => IrCodecKind.None
    };

    private string? ResolveDefaultCollectionImplKey(CodecTargetInfo info, bool isDecode)
    {
        if (!isDecode || info.Kind is not (CodecTargetKind.List or CodecTargetKind.Set or CodecTargetKind.Map))
            return null;
        string ifaceShort = info.Kind switch
        {
            CodecTargetKind.List => "List",
            CodecTargetKind.Set => "Set",
            _ => "Map"
        };
        if (Symbols.FindBuiltinInterfaceKey(ifaceShort) is { } colIfaceKey
            && CodecSynthesizability.FindDefaultCollectionImpl(colIfaceKey, Symbols) is { } colImpl)
        {
            return Symbols.GetCanonicalKey(colImpl);
        }
        return null;
    }

    private void EnqueueCodecDependencies(
        IrAmbientDecl amb,
        string codecCapName,
        CodecTargetInfo info,
        IrType? elemIr,
        IrType? valIr,
        string? defaultImplKey,
        bool isDecode,
        DepthNode depth)
    {
        switch (info.Kind)
        {
            case CodecTargetKind.Nullable when info.InnerOrKeyType is not null:
                AddAmbientDep(amb, $"{codecCapName}<{info.InnerOrKeyType.AsReadOnly().ToCapabilityKeyWithNullability()}>", depth);
                break;
            case CodecTargetKind.Union when info.UnionDecl is not null:
                EnqueueUnionCodecDeps(amb, codecCapName, info, isDecode, depth);
                break;
            case CodecTargetKind.Data when info.DataDecl is not null:
                EnqueueDataCodecDeps(amb, codecCapName, info, isDecode, depth);
                break;
            case CodecTargetKind.List or CodecTargetKind.Set or CodecTargetKind.Iterable when info.InnerOrKeyType is not null:
                EnqueueSeqCodecDeps(amb, codecCapName, info.InnerOrKeyType, elemIr, defaultImplKey, isDecode, depth);
                break;
            case CodecTargetKind.Map when info.InnerOrKeyType is not null && info.ValueType is not null:
                EnqueueMapCodecDeps(amb, codecCapName, info.InnerOrKeyType, info.ValueType, elemIr, valIr, defaultImplKey, isDecode, depth);
                break;
        }
    }

    private void EnqueueUnionCodecDeps(IrAmbientDecl amb, string codecCapName, CodecTargetInfo info, bool isDecode, DepthNode depth)
    {
        var (structIfaceKey, fieldMethod) = PrepareStructCodecInterface(isDecode, depth);
        if (fieldMethod is not null)
            state.Impls.AddGenericInterfaceSlot(structIfaceKey, fieldMethod, [IrType.String], depth);
        EnqueueAmbient($"{codecCapName}<string>", depth);
        foreach (var variant in info.UnionDecl!.Variants)
            EnqueueCodecFieldTypes(amb, codecCapName, variant.Fields.Select(f => f.Type), info.DataTypeMap, structIfaceKey, fieldMethod, depth);
    }

    private void EnqueueDataCodecDeps(IrAmbientDecl amb, string codecCapName, CodecTargetInfo info, bool isDecode, DepthNode depth)
    {
        var (structIfaceKey, fieldMethod) = PrepareStructCodecInterface(isDecode, depth);
        EnqueueCodecFieldTypes(amb, codecCapName, info.DataDecl!.Fields.Select(f => f.Type), info.DataTypeMap, structIfaceKey, fieldMethod, depth);
    }

    private (string StructIfaceKey, FunctionDecl? FieldMethod) PrepareStructCodecInterface(bool isDecode, DepthNode depth)
    {
        string structIfaceKey = Symbols.FindBuiltinInterfaceKey(isDecode ? "StructDecoder" : "StructEncoder")!;
        state.Types.EnqueueInterface(structIfaceKey, [], depth);
        return (structIfaceKey, Symbols.FindMethod(structIfaceKey, "field"));
    }

    private void EnqueueCodecFieldTypes(
        IrAmbientDecl amb,
        string codecCapName,
        IEnumerable<TypeRef> fieldTypeRefs,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        string structIfaceKey,
        FunctionDecl? fieldMethod,
        DepthNode depth)
    {
        foreach (var typeRef in fieldTypeRefs)
        {
            var fieldShard = ShardType.FromTypeRef(typeRef, Symbols).AsReadOnly();
            if (typeMap is { Count: > 0 })
                fieldShard = GenericTypeSubstitution.Substitute(fieldShard, typeMap);
            var fieldIr = IrTypeConverter.FromShardType(fieldShard, null, Symbols, defaultFunctionScoped: false);
            state.RecordType(fieldIr, depth);
            if (fieldMethod is not null)
                state.Impls.AddGenericInterfaceSlot(structIfaceKey, fieldMethod, [fieldIr], depth);
            AddAmbientDep(amb, $"{codecCapName}<{fieldShard.ToCapabilityKeyWithNullability()}>", depth);
        }
    }

    private void EnqueueSeqCodecDeps(
        IrAmbientDecl amb,
        string codecCapName,
        ShardType elemShard,
        IrType? elemIr,
        string? defaultImplKey,
        bool isDecode,
        DepthNode depth)
    {
        string seqIfaceKey = Symbols.FindBuiltinInterfaceKey(isDecode ? "SeqDecoder" : "SeqEncoder")!;
        state.Types.EnqueueInterface(seqIfaceKey, [], depth);
        var seqMethod = Symbols.FindMethod(seqIfaceKey, isDecode ? "next" : "item");
        if (elemIr is not null)
        {
            state.RecordType(elemIr, depth);
            if (seqMethod is not null)
                state.Impls.AddGenericInterfaceSlot(seqIfaceKey, seqMethod, [elemIr], depth);
        }
        AddAmbientDep(amb, $"{codecCapName}<{elemShard.AsReadOnly().ToCapabilityKeyWithNullability()}>", depth);

        if (isDecode && defaultImplKey is not null && elemIr is not null)
        {
            var colImpl = state.Impls.EnqueueNamedImpl(defaultImplKey, [elemIr], depth);
            if (colImpl is not null)
                EnqueueCollectionPolicyDeps(amb, colImpl, elemShard, null, depth);
        }
    }

    private void EnqueueMapCodecDeps(
        IrAmbientDecl amb,
        string codecCapName,
        ShardType keyShard,
        ShardType valShard,
        IrType? elemIr,
        IrType? valIr,
        string? defaultImplKey,
        bool isDecode,
        DepthNode depth)
    {
        string mapIfaceKey = Symbols.FindBuiltinInterfaceKey(isDecode ? "MapDecoder" : "MapEncoder")!;
        state.Types.EnqueueInterface(mapIfaceKey, [], depth);
        if (elemIr is not null && valIr is not null)
        {
            state.RecordType(elemIr, depth);
            state.RecordType(valIr, depth);
            if (isDecode)
            {
                if (Symbols.FindMethod(mapIfaceKey, "nextKey") is { } nextKey)
                    state.Impls.AddGenericInterfaceSlot(mapIfaceKey, nextKey, [elemIr], depth);
                if (Symbols.FindMethod(mapIfaceKey, "nextValue") is { } nextVal)
                    state.Impls.AddGenericInterfaceSlot(mapIfaceKey, nextVal, [valIr], depth);
            }
            else if (Symbols.FindMethod(mapIfaceKey, "entry") is { } entryMethod)
            {
                state.Impls.AddGenericInterfaceSlot(mapIfaceKey, entryMethod, [elemIr, valIr], depth);
            }
        }
        AddAmbientDep(amb, $"{codecCapName}<{keyShard.AsReadOnly().ToCapabilityKeyWithNullability()}>", depth);
        AddAmbientDep(amb, $"{codecCapName}<{valShard.AsReadOnly().ToCapabilityKeyWithNullability()}>", depth);

        if (isDecode && defaultImplKey is not null && elemIr is not null && valIr is not null)
        {
            var colImpl = state.Impls.EnqueueNamedImpl(defaultImplKey, [elemIr, valIr], depth);
            if (colImpl is not null)
                EnqueueCollectionPolicyDeps(amb, colImpl, keyShard, valShard, depth);
        }
    }

    private void EnqueueCollectionPolicyDeps(IrAmbientDecl amb, IrImplDecl colImpl, ShardType keyType, ShardType? valType, DepthNode depth)
    {
        if (colImpl.SourceDecl is not { UsesDependencies.Count: > 0 } srcDecl)
            return;

        var shardArgs = valType is not null ? new[] { keyType, valType } : new[] { keyType };
        var typeMap = srcDecl.TypeParams is { Count: > 0 }
            ? GenericTypeSubstitution.BuildTypeMap(srcDecl.TypeParams, shardArgs)
            : new Dictionary<string, ShardType>();

        foreach (var dep in srcDecl.UsesDependencies)
        {
            var depShard = ShardType.FromTypeRef(dep.Type, Symbols).AsReadOnly().AsNonNullable();
            if (typeMap.Count > 0)
                depShard = GenericTypeSubstitution.Substitute(depShard, typeMap);
            AddAmbientDep(amb, depShard.ToCapabilityKey(), depth);
        }
    }

    private void AddAmbientDep(IrAmbientDecl amb, string depKey, DepthNode depth)
    {
        amb.Dependencies.Add(depKey);
        EnqueueAmbient(depKey, depth);
    }

    private IrAmbientDecl ReplaceAmbient(IrAmbientDecl oldAmb, IrAmbientDecl newAmb)
    {
        foreach (var d in oldAmb.Dependencies)
            newAmb.Dependencies.Add(d);
        Program.AmbientsByKey[oldAmb.CapabilityKey] = newAmb;
        int idx = Program.Ambients.IndexOf(oldAmb);
        if (idx >= 0)
            Program.Ambients[idx] = newAmb;
        return newAmb;
    }
}
