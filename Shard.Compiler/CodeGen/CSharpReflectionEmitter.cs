using System.Text;
using Shard.Compiler.CodeGen.Types;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.CodeGen;

internal static class CSharpReflectionEmitter
{
    private sealed record ReflectionKeys(
        string TypeKey,
        string DataTypeKey,
        string InterfaceTypeKey,
        string ImplementationTypeKey,
        string DataPropertyKey,
        string ParameterKey,
        string PropertyValueProviderKey,
        string ParameterValueProviderKey);

    public static bool CanEmit(ISymbolTable symbols) => TryResolveKeys(symbols) is not null;

    public static bool ShouldEmit(ISymbolTable symbols) =>
        symbols.UsedAmbientKeys.Any(k => ModulePathHelper.ShortName(k) == "Compiler")
        && CanEmit(symbols);

    public static string? GetTypeInterfaceCsName(ISymbolTable symbols, ITypeMapper typeMapper) =>
        TryResolveKeys(symbols) is { } keys
            ? typeMapper.MapTypeName(keys.TypeKey, symbols)
            : null;

    public static void EmitRuntimeMembers(StringBuilder sb, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        if (!ShouldEmit(symbols) || TryResolveKeys(symbols) is not { } keys)
            return;

        string csType = typeMapper.MapTypeName(keys.TypeKey, symbols);
        sb.AppendLine($$"""

                              private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<global::System.Type, __ReflectType> __reflectTypeCache = new();

                              public static {{csType}} __GetType(global::System.Type clrType) =>
                                  __reflectTypeCache.GetOrAdd(clrType, __CreateReflectType);

                              public static object? __InvokeReflectProvider(
                                  global::System.Reflection.MethodInfo method,
                                  object target,
                                  global::System.Type typeArg,
                                  object arg)
                              {
                                  try
                                  {
                                      return method.MakeGenericMethod(typeArg).Invoke(target, new object?[] { arg });
                                  }
                                  catch (global::System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
                                  {
                                      global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                                      throw;
                                  }
                              }

                              private static __ReflectType __CreateReflectType(global::System.Type clrType)
                              {
                                  var lookupKey = clrType.IsGenericType ? clrType.GetGenericTypeDefinition() : clrType;
                                  __ReflectDataType? dataType = __ReflectRegistry.DataProps.TryGetValue(lookupKey, out var props)
                                      ? new __ReflectDataType(clrType, props)
                                      : null;
                                  __ReflectInterfaceType? ifaceType = __ReflectRegistry.Interfaces.Contains(lookupKey)
                                      ? __ReflectInterfaceType.Instance
                                      : null;
                                  __ReflectImplementationType? implType = __ReflectRegistry.ImplMeta.TryGetValue(lookupKey, out var meta)
                                      ? new __ReflectImplementationType(clrType, meta.Name, meta.Params, meta.UsesCount)
                                      : null;
                                  return new __ReflectType(clrType, dataType, ifaceType, implType);
                              }
                          """);
    }

    public static void EmitTypes(StringBuilder sb, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        if (!ShouldEmit(symbols) || TryResolveKeys(symbols) is not { } keys)
            return;

        string csType = typeMapper.MapTypeName(keys.TypeKey, symbols);
        string csDataType = typeMapper.MapTypeName(keys.DataTypeKey, symbols);
        string csIfaceType = typeMapper.MapTypeName(keys.InterfaceTypeKey, symbols);
        string csImplType = typeMapper.MapTypeName(keys.ImplementationTypeKey, symbols);
        string csDataProp = typeMapper.MapTypeName(keys.DataPropertyKey, symbols);
        string csParam = typeMapper.MapTypeName(keys.ParameterKey, symbols);
        string csPropProvider = typeMapper.MapTypeName(keys.PropertyValueProviderKey, symbols);
        string csParamProvider = typeMapper.MapTypeName(keys.ParameterValueProviderKey, symbols);

        string providePropMethod = GetMethodCsName(symbols, typeMapper, keys.PropertyValueProviderKey, "provideValue");
        string provideParamMethod = GetMethodCsName(symbols, typeMapper, keys.ParameterValueProviderKey, "provideValue");

        EmitReflectionClasses(
            sb,
            csType,
            csDataType,
            csIfaceType,
            csImplType,
            csDataProp,
            csParam,
            csPropProvider,
            csParamProvider,
            providePropMethod,
            provideParamMethod);
        EmitRegistry(sb, symbols, typeMapper);
    }

    private static void EmitReflectionClasses(
        StringBuilder sb,
        string csType,
        string csDataType,
        string csIfaceType,
        string csImplType,
        string csDataProp,
        string csParam,
        string csPropProvider,
        string csParamProvider,
        string providePropMethod,
        string provideParamMethod)
    {
        sb.AppendLine($$"""
                          internal readonly record struct __ReflectPropMeta(string Name, string CsName, bool IsMutable, bool IsRefConst);

                          internal readonly record struct __ReflectParamMeta(string Name, bool IsMutable, bool IsRefConst);

                          internal readonly record struct __ReflectImplMeta(string Name, __ReflectParamMeta[] Params, int UsesCount);

                          internal sealed class __ReflectDataProperty(string _name, {{csType}} _type, bool _isMutable, bool _isRefConst) : {{csDataProp}}
                          {
                              public string name() => _name;
                              public {{csType}} type() => _type;
                              public bool isMutable() => _isMutable;
                              public bool isReferenceConst() => _isRefConst;
                          }

                          internal sealed class __ReflectParameter(string _name, {{csType}} _type, bool _isMutable, bool _isRefConst) : {{csParam}}
                          {
                              public string name() => _name;
                              public {{csType}} type() => _type;
                              public bool isMutable() => _isMutable;
                              public bool isReferenceConst() => _isRefConst;
                          }

                          internal sealed class __ReflectDataType(global::System.Type _targetType, __ReflectPropMeta[] _props) : {{csDataType}}
                          {
                              public T instantiate<T>({{csPropProvider}} valueProvider)
                              {
                                  if (typeof(T) != _targetType)
                                      throw new ShardPanicException($"Type mismatch in DataType.instantiate: expected {_targetType.Name}, got {typeof(T).Name}.");

                                  var instance = global::System.Activator.CreateInstance(_targetType)
                                      ?? throw new ShardPanicException($"Cannot instantiate data type '{_targetType.Name}'.");
                                  var provideMethod = typeof({{csPropProvider}}).GetMethod("{{providePropMethod}}")
                                      ?? throw new ShardPanicException("Method '{{providePropMethod}}' not found on PropertyValueProvider.");

                                  foreach (var meta in _props)
                                  {
                                      var propInfo = _targetType.GetProperty(
                                          meta.CsName,
                                          global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.Instance)
                                          ?? throw new ShardPanicException($"Property '{meta.Name}' not found on '{_targetType.Name}'.");
                                      var propObj = new __ReflectDataProperty(
                                          meta.Name,
                                          {{CSharpRuntimeSupportEmitter.RuntimeHelperClass}}.__GetType(propInfo.PropertyType),
                                          meta.IsMutable,
                                          meta.IsRefConst);
                                      object? value = {{CSharpRuntimeSupportEmitter.RuntimeHelperClass}}.__InvokeReflectProvider(
                                          provideMethod,
                                          valueProvider,
                                          propInfo.PropertyType,
                                          propObj);
                                      propInfo.SetValue(instance, value);
                                  }

                                  return (T)instance;
                              }
                          }

                          internal sealed class __ReflectInterfaceType : {{csIfaceType}}
                          {
                              public static readonly __ReflectInterfaceType Instance = new();
                          }

                          internal sealed class __ReflectImplementationType(
                              global::System.Type _targetType,
                              string _implName,
                              __ReflectParamMeta[] _ctorParams,
                              int _usesCount) : {{csImplType}}
                          {
                              public T instantiate<T>({{csParamProvider}} valueProvider)
                              {
                                  if (!typeof(T).IsAssignableFrom(_targetType))
                                      throw new ShardPanicException($"Type mismatch in ImplementationType.instantiate: cannot assign '{_targetType.Name}' to '{typeof(T).Name}'.");

                                  if (_usesCount > 0)
                                      throw new ShardPanicException($"Cannot instantiate implementation '{_implName}' with 'uses' dependencies via reflection.");

                                  if (_ctorParams.Length == 0)
                                  {
                                      var emptyInstance = global::System.Activator.CreateInstance(_targetType)
                                          ?? throw new ShardPanicException($"Cannot instantiate implementation '{_implName}'.");
                                      return (T)emptyInstance;
                                  }

                                  var ctor = global::System.Linq.Enumerable.FirstOrDefault(
                                      _targetType.GetConstructors(global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.Instance),
                                      c => c.GetParameters().Length == _ctorParams.Length)
                                      ?? throw new ShardPanicException($"Constructor not found for implementation '{_implName}'.");

                                  var clrParams = ctor.GetParameters();
                                  var args = new object?[_ctorParams.Length];
                                  var provideMethod = typeof({{csParamProvider}}).GetMethod("{{provideParamMethod}}")
                                      ?? throw new ShardPanicException("Method '{{provideParamMethod}}' not found on ParameterValueProvider.");

                                  for (int i = 0; i < _ctorParams.Length; i++)
                                  {
                                      var meta = _ctorParams[i];
                                      var paramObj = new __ReflectParameter(
                                          meta.Name,
                                          {{CSharpRuntimeSupportEmitter.RuntimeHelperClass}}.__GetType(clrParams[i].ParameterType),
                                          meta.IsMutable,
                                          meta.IsRefConst);
                                      args[i] = {{CSharpRuntimeSupportEmitter.RuntimeHelperClass}}.__InvokeReflectProvider(
                                          provideMethod,
                                          valueProvider,
                                          clrParams[i].ParameterType,
                                          paramObj);
                                  }

                                  return (T)ctor.Invoke(args);
                              }
                          }

                          internal sealed class __ReflectType(
                              global::System.Type _targetType,
                              __ReflectDataType? _dataType,
                              __ReflectInterfaceType? _ifaceType,
                              __ReflectImplementationType? _implType) : {{csType}}
                          {
                              public bool isDataType() => _dataType is not null;
                              public bool isInterfaceType() => _ifaceType is not null;
                              public bool isImplementationType() => _implType is not null;
                              public {{csDataType}} asDataType() =>
                                  _dataType ?? throw new ShardPanicException($"Type '{_targetType.Name}' is not a data type.");
                              public {{csIfaceType}} asInterfaceType() =>
                                  _ifaceType ?? throw new ShardPanicException($"Type '{_targetType.Name}' is not an interface type.");
                              public {{csImplType}} asImplementationType() =>
                                  _implType ?? throw new ShardPanicException($"Type '{_targetType.Name}' is not an implementation type.");
                          }

                          """);
    }

    private static void EmitRegistry(StringBuilder sb, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        sb.AppendLine("internal static class __ReflectRegistry");
        sb.AppendLine("{");

        sb.AppendLine("    public static readonly global::System.Collections.Generic.Dictionary<global::System.Type, __ReflectPropMeta[]> DataProps = new()");
        sb.AppendLine("    {");
        foreach (var data in symbols.DataTypes.Values)
        {
            string canonical = symbols.GetCanonicalKey(data);
            string typeOfExpr = FormatTypeOf(typeMapper.MapTypeName(canonical, symbols), data.TypeParams?.Count ?? 0);
            var propEntries = data.Fields.Select(f =>
                $"new __ReflectPropMeta(\"{typeMapper.EscapeStringLiteral(f.Name)}\", \"{typeMapper.EscapeStringLiteral(typeMapper.EscapeIdentifier(f.Name))}\", {(f.Type.IsMutable ? "true" : "false")}, {(!f.IsVar ? "true" : "false")})");
            sb.AppendLine($"        [{typeOfExpr}] = new __ReflectPropMeta[] {{ {string.Join(", ", propEntries)} }},");
        }
        sb.AppendLine("    };");

        sb.AppendLine("    public static readonly global::System.Collections.Generic.HashSet<global::System.Type> Interfaces = new()");
        sb.AppendLine("    {");
        foreach (var iface in symbols.Interfaces.Values)
        {
            string canonical = symbols.GetCanonicalKey(iface);
            if (symbols.IsRawArrayName(canonical) || symbols.IsRawArraysName(canonical))
                continue;
            string typeOfExpr = FormatTypeOf(typeMapper.MapTypeName(canonical, symbols), iface.TypeParams?.Count ?? 0);
            sb.AppendLine($"        {typeOfExpr},");
        }
        sb.AppendLine("    };");

        sb.AppendLine("    public static readonly global::System.Collections.Generic.Dictionary<global::System.Type, __ReflectImplMeta> ImplMeta = new()");
        sb.AppendLine("    {");
        foreach (var impl in symbols.Implementations.Values)
        {
            string canonical = symbols.GetCanonicalKey(impl);
            string className = SymbolTable.TryParseImplKey(canonical, out var k)
                ? typeMapper.GetImplClassName(k.ImplName, k.IfaceName)
                : typeMapper.GetImplClassName(impl.Name, symbols.ResolveTypeRefName(impl.InterfaceType));
            string typeOfExpr = FormatTypeOf(className, impl.TypeParams?.Count ?? 0);
            var paramEntries = impl.ConstructorParams.Select((p, idx) =>
                $"new __ReflectParamMeta(\"{typeMapper.EscapeStringLiteral(CSharpTypeMapper.GetParameterName(p, idx))}\", {(p.Type.IsMutable ? "true" : "false")}, true)");
            sb.AppendLine($"        [{typeOfExpr}] = new __ReflectImplMeta(\"{typeMapper.EscapeStringLiteral(canonical)}\", new __ReflectParamMeta[] {{ {string.Join(", ", paramEntries)} }}, {impl.UsesDependencies.Count}),");
        }
        sb.AppendLine("    };");

        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static string FormatTypeOf(string csTypeName, int typeParamCount) =>
        typeParamCount > 0
            ? $"typeof({csTypeName}<{new string(',', typeParamCount - 1)}>)"
            : $"typeof({csTypeName})";

    private static string GetMethodCsName(ISymbolTable symbols, ITypeMapper typeMapper, string ifaceKey, string methodName) =>
        symbols.FindMethod(ifaceKey, methodName) is { } fn
            ? typeMapper.GetEmittedMethodNameOrEscaped(fn, symbols)
            : typeMapper.EscapeIdentifier(methodName);

    private static ReflectionKeys? TryResolveKeys(ISymbolTable symbols)
    {
        if (symbols.FindBuiltinInterfaceKey("Type") is not { } typeKey) return null;
        if (symbols.FindBuiltinInterfaceKey("DataType") is not { } dataTypeKey) return null;
        if (symbols.FindBuiltinInterfaceKey("InterfaceType") is not { } ifaceTypeKey) return null;
        if (symbols.FindBuiltinInterfaceKey("ImplementationType") is not { } implTypeKey) return null;
        if (symbols.FindBuiltinInterfaceKey("DataProperty") is not { } dataPropKey) return null;
        if (symbols.FindBuiltinInterfaceKey("Parameter") is not { } paramKey) return null;
        if (symbols.FindBuiltinInterfaceKey("PropertyValueProvider") is not { } propProviderKey) return null;
        if (symbols.FindBuiltinInterfaceKey("ParameterValueProvider") is not { } paramProviderKey) return null;

        return new ReflectionKeys(
            typeKey,
            dataTypeKey,
            ifaceTypeKey,
            implTypeKey,
            dataPropKey,
            paramKey,
            propProviderKey,
            paramProviderKey);
    }
}
