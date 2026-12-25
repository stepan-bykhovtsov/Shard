using System.Text;
using Shard.Backend.CSharp.Types;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.CSharp;

public sealed class CSharpRuntimeSupportEmitter(ITypeMapper typeMapper) : IRuntimeSupportEmitter
{
    internal const string RuntimeHelperClass = "__ShardRuntime";

    public void Emit(StringBuilder output, ISymbolTable symbols, CompileMode mode = CompileMode.Run)
    {
        EmitErrorAndPanicSupport(output, symbols, typeMapper);

        if (symbols.FindBuiltinInterfaceKey("Eq") is { } eqKey)
            EmitNullableEqAdapters(output, typeMapper.MapTypeName(eqKey, symbols));

        if (symbols.FindBuiltinInterfaceKey("Hash") is { } hashKey)
            EmitNullableHashAdapters(output, typeMapper.MapTypeName(hashKey, symbols));

        if (symbols.FindBuiltinInterfaceKey("Display") is { } displayKey)
            EmitNullableDisplayAdapters(output, typeMapper.MapTypeName(displayKey, symbols));

        if (symbols.FindBuiltinInterfaceKey("Console") is { } consoleKey)
            EmitConsoleShim(output, typeMapper.MapTypeName(consoleKey, symbols));

        if (symbols.FindBuiltinInterfaceKey("Clock") is { } clockKey)
            EmitClockShim(output, typeMapper.MapTypeName(clockKey, symbols));

        if (symbols.FindBuiltinInterfaceKey("System") is { } systemKey)
            EmitSystemShim(output, systemKey, symbols);

        CSharpAmbientDefaultsEmitter.Emit(output, symbols, typeMapper);

        if (mode == CompileMode.Test)
            EmitTestRuntime(output, symbols);
    }

    private static void EmitErrorAndPanicSupport(StringBuilder output, ISymbolTable symbols, ITypeMapper typeMapper)
    {
        bool includeCompilerSupport = symbols.UsedAmbientKeys.Any(k => ModulePathHelper.ShortName(k) == "Compiler");
        string compilerHelpers = includeCompilerSupport
            ? """

                                  [global::System.ThreadStatic]
                                  private static global::System.Collections.Generic.Stack<(string[] Names, string[] Exprs)>? __callArgStack;

                                  public static T __WithCallArgs<T>(string[] names, string[] exprs, global::System.Func<T> call)
                                  {
                                      var stack = __callArgStack ??= new global::System.Collections.Generic.Stack<(string[] Names, string[] Exprs)>();
                                      stack.Push((names, exprs));
                                      try
                                      {
                                          return call();
                                      }
                                      finally
                                      {
                                          stack.Pop();
                                      }
                                  }

                                  public static void __WithCallArgsVoid(string[] names, string[] exprs, global::System.Action call)
                                  {
                                      var stack = __callArgStack ??= new global::System.Collections.Generic.Stack<(string[] Names, string[] Exprs)>();
                                      stack.Push((names, exprs));
                                      try
                                      {
                                          call();
                                      }
                                      finally
                                      {
                                          stack.Pop();
                                      }
                                  }

                                  public static string __GetCompilerArgName(int index)
                                  {
                                      if (__callArgStack is { Count: > 0 } stack)
                                      {
                                          var names = stack.Peek().Names;
                                          if (index >= 0 && index < names.Length)
                                              return names[index];
                                      }
                                      return "";
                                  }

                                  public static string __GetCompilerArgExpr(int index)
                                  {
                                      if (__callArgStack is { Count: > 0 } stack)
                                      {
                                          var exprs = stack.Peek().Exprs;
                                          if (index >= 0 && index < exprs.Length)
                                              return exprs[index];
                                      }
                                      return "";
                                  }

                                  public static string __GetTypeName(global::System.Type type)
                                  {
                                      if (type == typeof(int)) return "int";
                                      if (type == typeof(sbyte)) return "int8";
                                      if (type == typeof(short)) return "int16";
                                      if (type == typeof(byte)) return "uint8";
                                      if (type == typeof(ushort)) return "uint16";
                                      if (type == typeof(uint)) return "uint32";
                                      if (type == typeof(ulong)) return "uint64";
                                      if (type == typeof(double)) return "double";
                                      if (type == typeof(bool)) return "bool";
                                      if (type == typeof(char)) return "char";
                                      if (type == typeof(string)) return "string";
                                      if (type == typeof(ShardUnit)) return "void";

                                      var nullableInner = global::System.Nullable.GetUnderlyingType(type);
                                      if (nullableInner is not null)
                                          return __GetTypeName(nullableInner) + "?";

                                      if (type.IsArray)
                                          return $"RawArray<{__GetTypeName(type.GetElementType()!)}>";

                                      if (type.IsGenericType)
                                      {
                                          var def = type.GetGenericTypeDefinition();
                                          var args = type.GetGenericArguments();
                                          if (def == typeof(ShardOption<>))
                                              return __GetTypeName(args[0]) + "?";
                                          if (def == typeof(ShardResult<,>))
                                              return $"{__GetTypeName(args[0])} or {__GetTypeName(args[1])}";
                                          string baseName = __ShardTypeNames.Names.TryGetValue(def, out var mappedGen) ? mappedGen : type.Name;
                                          return $"{baseName}<{string.Join(", ", global::System.Linq.Enumerable.Select(args, __GetTypeName))}>";
                                      }

                                      return __ShardTypeNames.Names.TryGetValue(type, out var mapped) ? mapped : type.Name;
                                  }
              """
            : "";

        output.AppendLine($$"""
                          public readonly struct ShardUnit
                          {
                              public static readonly ShardUnit Value = default;
                          }

                          public readonly struct ShardOption<T>
                          {
                              public bool HasValue { get; }
                              public T Value { get; }

                              private ShardOption(bool hasValue, T value)
                              {
                                  HasValue = hasValue;
                                  Value = value;
                              }

                              public static ShardOption<T> None => default;
                              public static ShardOption<T> Some(T value) => new(true, value);
                              public static implicit operator ShardOption<T>(T value) => Some(value);
                          }

                          public readonly struct ShardResult<T, E>
                          {
                              public bool IsOk { get; }
                              public T Value { get; }
                              public E Error { get; }

                              private ShardResult(bool isOk, T value, E error)
                              {
                                  IsOk = isOk;
                                  Value = value;
                                  Error = error;
                              }

                              public static ShardResult<T, E> Ok(T value) => new(true, value, default!);
                              public static ShardResult<T, E> Err(E error) => new(false, default!, error);
                          }

                          public sealed class ShardPanicException(string message) : global::System.Exception(message);

                          internal static class {{RuntimeHelperClass}}
                          {
                              public static T __ShardPanic<T>(object? message) =>
                                  throw new ShardPanicException(message?.ToString() ?? "panic");

                              public static int? __FloorToInt(double x) { double t = global::System.Math.Floor(x); return double.IsFinite(t) && t >= int.MinValue && t <= int.MaxValue ? (int)t : null; }
                              public static int? __CeilToInt(double x) { double t = global::System.Math.Ceiling(x); return double.IsFinite(t) && t >= int.MinValue && t <= int.MaxValue ? (int)t : null; }
                              public static int? __RoundToInt(double x) { double t = global::System.Math.Round(x, global::System.MidpointRounding.AwayFromZero); return double.IsFinite(t) && t >= int.MinValue && t <= int.MaxValue ? (int)t : null; }
                              public static int? __TruncToInt(double x) { double t = global::System.Math.Truncate(x); return double.IsFinite(t) && t >= int.MinValue && t <= int.MaxValue ? (int)t : null; }
                              public static ulong __DoubleToUInt64Wrap(double x)
                              {
                                  if (!double.IsFinite(x)) return 0UL;
                                  double t = global::System.Math.Truncate(x);
                                  if (t >= 0.0 && t < 18446744073709551616.0) return (ulong)t;
                                  if (t >= -9223372036854775808.0 && t < 0.0) return unchecked((ulong)(long)t);
                                  double m = t % 18446744073709551616.0;
                                  if (m < 0.0) return m >= -9223372036854775808.0 ? unchecked((ulong)(long)m) : (ulong)(m + 18446744073709551616.0);
                                  return m >= 18446744073709551616.0 ? 0UL : (ulong)m;
                              }
                              public static sbyte? __IntToint8(long v) => v >= sbyte.MinValue && v <= sbyte.MaxValue ? (sbyte)v : null;
                              public static short? __IntToint16(long v) => v >= short.MinValue && v <= short.MaxValue ? (short)v : null;
                              public static int? __IntToint32(long v) => v >= int.MinValue && v <= int.MaxValue ? (int)v : null;
                              public static int? __IntToint(long v) => v >= int.MinValue && v <= int.MaxValue ? (int)v : null;
                              public static byte? __IntTouint8(long v) => v >= 0 && v <= byte.MaxValue ? (byte)v : null;
                              public static ushort? __IntTouint16(long v) => v >= 0 && v <= ushort.MaxValue ? (ushort)v : null;
                              public static uint? __IntTouint32(long v) => v >= 0 && v <= uint.MaxValue ? (uint)v : null;
                              public static ulong? __IntTouint64(long v) => v >= 0 ? (ulong)v : null;
                              public static sbyte? __IntToint8(ulong v) => v <= (ulong)sbyte.MaxValue ? (sbyte)v : null;
                              public static short? __IntToint16(ulong v) => v <= (ulong)short.MaxValue ? (short)v : null;
                              public static int? __IntToint32(ulong v) => v <= (ulong)int.MaxValue ? (int)v : null;
                              public static int? __IntToint(ulong v) => v <= (ulong)int.MaxValue ? (int)v : null;
                              public static byte? __IntTouint8(ulong v) => v <= byte.MaxValue ? (byte)v : null;
                              public static ushort? __IntTouint16(ulong v) => v <= ushort.MaxValue ? (ushort)v : null;
                              public static uint? __IntTouint32(ulong v) => v <= uint.MaxValue ? (uint)v : null;
                              public static sbyte? __DoubleToint8(double x) { double t = global::System.Math.Truncate(x); return double.IsFinite(t) && t >= -128.0 && t <= 127.0 ? (sbyte)t : null; }
                              public static short? __DoubleToint16(double x) { double t = global::System.Math.Truncate(x); return double.IsFinite(t) && t >= -32768.0 && t <= 32767.0 ? (short)t : null; }
                              public static int? __DoubleToint32(double x) { double t = global::System.Math.Truncate(x); return double.IsFinite(t) && t >= -2147483648.0 && t <= 2147483647.0 ? (int)t : null; }
                              public static int? __DoubleToint(double x) => __TruncToInt(x);
                              public static byte? __DoubleTouint8(double x) { double t = global::System.Math.Truncate(x); return double.IsFinite(t) && t >= 0.0 && t <= 255.0 ? (byte)t : null; }
                              public static ushort? __DoubleTouint16(double x) { double t = global::System.Math.Truncate(x); return double.IsFinite(t) && t >= 0.0 && t <= 65535.0 ? (ushort)t : null; }
                              public static uint? __DoubleTouint32(double x) { double t = global::System.Math.Truncate(x); return double.IsFinite(t) && t >= 0.0 && t <= 4294967295.0 ? (uint)t : null; }
                              public static ulong? __DoubleTouint64(double x) { double t = global::System.Math.Truncate(x); return double.IsFinite(t) && t >= 0.0 && t < 18446744073709551616.0 ? (ulong)t : null; }

                              public static T[] __FillArray<T>(int size, T value)
                              {
                                  var arr = new T[size];
                                  global::System.Array.Fill(arr, value);
                                  return arr;
                              }

                              public static T? __UnwrapOptionVal<T>(ShardOption<T> opt) where T : struct =>
                                  opt.HasValue ? opt.Value : null;

                              public static T? __UnwrapOptionRef<T>(ShardOption<T> opt) where T : class =>
                                  opt.HasValue ? opt.Value : null;

                              public static T __UnwrapOptionIdentity<T>(ShardOption<T> opt) =>
                                  opt.HasValue ? opt.Value : default!;

                              public static ShardResult<T?, E> __UnwrapOptionResultVal<T, E>(ShardResult<ShardOption<T>, E> res) where T : struct =>
                                  res.IsOk ? ShardResult<T?, E>.Ok(__UnwrapOptionVal(res.Value)) : ShardResult<T?, E>.Err(res.Error);

                              public static ShardResult<T?, E> __UnwrapOptionResultRef<T, E>(ShardResult<ShardOption<T>, E> res) where T : class =>
                                  res.IsOk ? ShardResult<T?, E>.Ok(__UnwrapOptionRef(res.Value)) : ShardResult<T?, E>.Err(res.Error);

                              public static ShardOption<T> __ToOptionVal<T>(T? value) where T : struct =>
                                  value.HasValue ? ShardOption<T>.Some(value.Value) : ShardOption<T>.None;

                              public static ShardOption<T> __ToOptionRef<T>(T? value) where T : class =>
                                  value is not null ? ShardOption<T>.Some(value) : ShardOption<T>.None;

                              public static ShardOption<T> __ToOptionIdentity<T>(T value) =>
                                  ShardOption<T>.Some(value);

                              public static bool __EqNullableVal<T>(T? a, T? b, global::System.Func<T, T, bool> eq) where T : struct =>
                                  !a.HasValue && !b.HasValue || (a.HasValue && b.HasValue && eq(a.Value, b.Value));

                              public static bool __EqNullableRef<T>(T? a, T? b, global::System.Func<T, T, bool> eq) where T : class =>
                                  global::System.Object.ReferenceEquals(a, b) || (a is not null && b is not null && eq(a, b));

                              public static bool __EqNullableOption<T>(ShardOption<T> a, ShardOption<T> b, global::System.Func<T, T, bool> eq) =>
                                  (!a.HasValue && !b.HasValue) || (a.HasValue && b.HasValue && eq(a.Value, b.Value));

                              public static T __UnwrapNotNullVal<T>(T? value) where T : struct =>
                                  value ?? throw new ShardPanicException("unexpected null");

                              public static T __UnwrapNotNullRef<T>(T? value) where T : class =>
                                  value ?? throw new ShardPanicException("unexpected null");

                              public static T __UnwrapNotNullOption<T>(ShardOption<T> opt) =>
                                  opt.HasValue ? opt.Value : throw new ShardPanicException("unexpected null");

                              public static string __FormatBool(bool? value) =>
                                  value.HasValue ? (value.Value ? "true" : "false") : "";

                              public static TList __MakeList<TList, T>(global::System.Func<TList> factory, global::System.Action<TList, T> add, T[] items)
                              {
                                  var list = factory();
                                  foreach (var item in items)
                                      add(list, item);
                                  return list;
                              }

                              public static T[] __ListToArray<TList, T>(TList list, global::System.Func<TList, int> size, global::System.Func<TList, int, T> get)
                              {
                                  int n = size(list);
                                  var arr = new T[n];
                                  for (int i = 0; i < n; i++)
                                      arr[i] = get(list, i);
                                  return arr;
                              }{{compilerHelpers}}
                          }

                          """);
    }

    private static void EmitNullableEqAdapters(StringBuilder output, string eqType) =>
        output.AppendLine($$"""
                          internal sealed class __NullableEqVal<T>({{eqType}}<T> inner) : {{eqType}}<T?> where T : struct
                          {
                              public bool eq(T? a, T? b) => __ShardRuntime.__EqNullableVal(a, b, inner.eq);
                          }

                          internal sealed class __NullableEqRef<T>({{eqType}}<T> inner) : {{eqType}}<T?> where T : class
                          {
                              public bool eq(T? a, T? b) => __ShardRuntime.__EqNullableRef(a, b, inner.eq);
                          }

                          internal sealed class __NullableEqOption<T>({{eqType}}<T> inner) : {{eqType}}<ShardOption<T>>
                          {
                              public bool eq(ShardOption<T> a, ShardOption<T> b) => __ShardRuntime.__EqNullableOption(a, b, inner.eq);
                          }

                          """);

    private static void EmitNullableHashAdapters(StringBuilder output, string hashType) =>
        output.AppendLine($$"""
                          internal sealed class __NullableHashVal<T>({{hashType}}<T> inner) : {{hashType}}<T?> where T : struct
                          {
                              public int hash(T? value) => value.HasValue ? inner.hash(value.Value) : 0;
                          }

                          internal sealed class __NullableHashRef<T>({{hashType}}<T> inner) : {{hashType}}<T?> where T : class
                          {
                              public int hash(T? value) => value is not null ? inner.hash(value) : 0;
                          }

                          internal sealed class __NullableHashOption<T>({{hashType}}<T> inner) : {{hashType}}<ShardOption<T>>
                          {
                              public int hash(ShardOption<T> value) => value.HasValue ? inner.hash(value.Value) : 0;
                          }

                          """);

    private static void EmitNullableDisplayAdapters(StringBuilder output, string displayType) =>
        output.AppendLine($$"""
                          internal sealed class __NullableDisplayVal<T>({{displayType}}<T> inner) : {{displayType}}<T?> where T : struct
                          {
                              public string display(T? value) => value.HasValue ? inner.display(value.Value) : "null";
                          }

                          internal sealed class __NullableDisplayRef<T>({{displayType}}<T> inner) : {{displayType}}<T?> where T : class
                          {
                              public string display(T? value) => value is not null ? inner.display(value) : "null";
                          }

                          internal sealed class __NullableDisplayOption<T>({{displayType}}<T> inner) : {{displayType}}<ShardOption<T>>
                          {
                              public string display(ShardOption<T> value) => value.HasValue ? inner.display(value.Value) : "null";
                          }

                          """);

    private static void EmitConsoleShim(StringBuilder output, string consoleType) =>
        output.AppendLine($$"""
                          internal sealed class __RuntimeConsole : {{consoleType}}
                          {
                              public string readLine() => global::System.Console.ReadLine() ?? "";
                              public void writeLine(string str) => global::System.Console.WriteLine(str);
                          }

                          """);

    private static void EmitClockShim(StringBuilder output, string clockType) =>
        output.AppendLine($$"""
                          internal sealed class __RuntimeClock : {{clockType}}
                          {
                              public int now() => unchecked((int)global::System.DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                          }

                          """);

    private void EmitSystemShim(StringBuilder output, string systemKey, ISymbolTable symbols)
    {
        output.AppendLine($"internal sealed class __RuntimeSystem : {typeMapper.MapTypeName(systemKey, symbols)}");
        output.AppendLine("{");
        foreach (var f in symbols.GetAllInterfaceFields(systemKey))
        {
            if (CSharpAmbientDefaultsEmitter.IsC11OnlyStdSymbol(symbols.ResolveTypeRefName(f.Type)))
                continue;
            string shortType = ModulePathHelper.ShortName(symbols.ResolveTypeRefName(f.Type));
            string? ctorExpr = shortType switch
            {
                "Console" => "new __RuntimeConsole()",
                "Clock" => "new __RuntimeClock()",
                "Async" => "null!",
                "Threads" => "null!",
                "Cancellation" => "null!",
                "Env" => "null!",
                "Net" => "null!",
                _ => null
            };
            if (ctorExpr is not null)
                output.AppendLine($"    public {typeMapper.MapType(f.Type, symbols)} {typeMapper.EscapeIdentifier(f.Name)} {{ get; }} = {ctorExpr};");
        }
        output.AppendLine("}");
        output.AppendLine();
    }

    private void EmitTestRuntime(StringBuilder output, ISymbolTable symbols)
    {
        string testRunnerImpl = "";
        if (symbols.FindBuiltinInterfaceKey("TestRunner") is { } testRunnerKey)
        {
            string csTestRunnerType = typeMapper.MapTypeName(testRunnerKey, symbols);
            testRunnerImpl = $$"""
                                  private sealed class RuntimeTestRunner : {{csTestRunnerType}}
                                  {
                                      public void assert(string statement, string message, bool pass)
                                      {
                                          if (pass)
                                              return;

                                          string error = !string.IsNullOrWhiteSpace(statement) && !string.IsNullOrWhiteSpace(message)
                                              ? $"assertion failed: {statement} ({message})"
                                              : !string.IsNullOrWhiteSpace(message)
                                                  ? $"assertion failed: {message}"
                                                  : !string.IsNullOrWhiteSpace(statement)
                                                      ? $"assertion failed: {statement}"
                                                      : "assertion failed";
                                          throw new ShardTestAssertionException(error);
                                      }
                                      public void fail(string message)
                                      {
                                          string error = !string.IsNullOrWhiteSpace(message)
                                              ? $"assertion failed: {message}"
                                              : "assertion failed";
                                          throw new ShardTestAssertionException(error);
                                      }

                                      public string? runCatchingPanic(global::System.Action action)
                                      {
                                          try
                                          {
                                              action();
                                              return null;
                                          }
                                          catch (ShardTestAssertionException)
                                          {
                                              throw;
                                          }
                                          catch (ShardPanicException ex)
                                          {
                                              return ex.Message;
                                          }
                                          catch (global::System.Exception ex)
                                          {
                                              return ex.GetType().Name + ": " + ex.Message;
                                          }
                                      }
                                  }

                                  public static readonly {{csTestRunnerType}} Runner = new RuntimeTestRunner();

                              """;
        }

        output.AppendLine($$"""
                          internal static class __ShardTests
                          {
                              private sealed class ShardTestAssertionException(string message) : global::System.Exception(message);

                          {{testRunnerImpl}}    private sealed class Node(string name, string location)
                              {
                                  public string Name { get; } = name;
                                  public string Location { get; } = location;
                                  public string? OwnError { get; set; }
                                  public global::System.Collections.Generic.List<Node> Children { get; } = new();
                                  public bool HasFailedChild => Children.Exists(c => c.IsFailed);
                                  public bool IsFailed => OwnError is not null || HasFailedChild;
                              }

                              private static readonly global::System.Collections.Generic.List<Node> _roots = new();
                              private static readonly global::System.Collections.Generic.Stack<Node> _stack = new();

                              public static void Run(string name, string location, global::System.Action body)
                              {
                                  var node = new Node(name, location);
                                  if (_stack.Count > 0)
                                      _stack.Peek().Children.Add(node);
                                  else
                                      _roots.Add(node);

                                  _stack.Push(node);
                                  try
                                  {
                                      body();
                                  }
                                  catch (ShardTestAssertionException ex)
                                  {
                                      node.OwnError = ex.Message;
                                  }
                                  catch (ShardPanicException ex)
                                  {
                                      node.OwnError = "panic: " + ex.Message;
                                  }
                                  catch (global::System.Exception ex)
                                  {
                                      node.OwnError = ex.GetType().Name + ": " + ex.Message;
                                  }
                                  finally
                                  {
                                      _stack.Pop();
                                  }
                              }

                              public static int Report()
                              {
                                  int passed = 0;
                                  int failed = 0;
                                  foreach (var root in _roots)
                                      PrintNode(root, 0, ref passed, ref failed);
                                  global::System.Console.WriteLine($"{passed} passed, {failed} failed");
                                  return failed == 0 ? 0 : 1;
                              }

                              private static void PrintNode(Node node, int depth, ref int passed, ref int failed)
                              {
                                  string indent = new string(' ', depth * 2);
                                  string mark = node.IsFailed ? "✗" : "✓";
                                  if (node.Children.Count == 0 || node.OwnError is not null)
                                  {
                                      if (node.IsFailed) failed++;
                                      else passed++;
                                  }

                                  if (node.OwnError is not null)
                                      global::System.Console.WriteLine($"{indent}{mark} {node.Name}   {node.OwnError}  ({node.Location})");
                                  else
                                      global::System.Console.WriteLine($"{indent}{mark} {node.Name}");

                                  foreach (var child in node.Children)
                                      PrintNode(child, depth + 1, ref passed, ref failed);
                              }
                          }

                          """);
    }
}
