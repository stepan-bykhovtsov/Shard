using System.Text;
using Shard.Compiler.Semantics;

namespace Shard.Compiler.CodeGen;

public sealed class CSharpRuntimeSupportEmitter(ITypeMapper typeMapper) : IRuntimeSupportEmitter
{
    internal const string RuntimeHelperClass = "__ShardRuntime";

    public void Emit(StringBuilder output, ISymbolTable symbols)
    {
        EmitErrorAndPanicSupport(output);

        if (symbols.FindBuiltinInterfaceKey("Eq") is { } eqKey)
            EmitNullableEqAdapters(output, typeMapper.MapTypeName(eqKey, symbols));

        if (symbols.FindBuiltinInterfaceKey("Console") is { } consoleKey)
            EmitConsoleShim(output, typeMapper.MapTypeName(consoleKey, symbols));

        if (symbols.FindBuiltinInterfaceKey("Clock") is { } clockKey)
            EmitClockShim(output, typeMapper.MapTypeName(clockKey, symbols));

        if (symbols.FindBuiltinInterfaceKey("System") is { } systemKey)
            EmitSystemShim(output, systemKey, symbols);

        CSharpAmbientDefaultsEmitter.Emit(output, symbols, typeMapper);
    }

    private static void EmitErrorAndPanicSupport(StringBuilder output) =>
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

                              public static T __UnwrapOk<T, E>(ShardResult<T, E> result) =>
                                  result.IsOk ? result.Value : throw new ShardPanicException("unexpected error");
                          }

                          """);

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
            string shortType = ModulePathHelper.ShortName(symbols.ResolveTypeRefName(f.Type));
            string? ctorExpr = shortType switch
            {
                "Console" => "new __RuntimeConsole()",
                "Clock" => "new __RuntimeClock()",
                _ => null
            };
            if (ctorExpr is not null)
                output.AppendLine($"    public {typeMapper.MapType(f.Type, symbols)} {typeMapper.EscapeIdentifier(f.Name)} {{ get; }} = {ctorExpr};");
        }
        output.AppendLine("}");
        output.AppendLine();
    }
}
