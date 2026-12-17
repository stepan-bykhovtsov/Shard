using System.Text;
using Shard.Compiler.Semantics;

namespace Shard.Compiler.CodeGen;

public sealed class CSharpRuntimeSupportEmitter(ITypeMapper typeMapper) : IRuntimeSupportEmitter
{
    internal const string RuntimeHelperClass = "__ShardRuntime";

    public void Emit(StringBuilder output, ISymbolTable symbols)
    {
        EmitErrorAndPanicSupport(output);

        if (symbols.Interfaces.ContainsKey("Console"))
            EmitConsoleShim(output);

        if (symbols.Interfaces.ContainsKey("Clock"))
            EmitClockShim(output);

        if (symbols.Interfaces.ContainsKey("System"))
            EmitSystemShim(output, symbols);
    }

    private static void EmitErrorAndPanicSupport(StringBuilder output) =>
        output.AppendLine($$"""
                          public readonly struct ShardUnit
                          {
                              public static readonly ShardUnit Value = default;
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
                          }

                          """);

    private static void EmitConsoleShim(StringBuilder output) =>
        output.AppendLine("""
                          internal sealed class __RuntimeConsole : Console
                          {
                              public string readLine() => global::System.Console.ReadLine() ?? "";
                              public void writeLine(string str) => global::System.Console.WriteLine(str);
                          }

                          """);

    private static void EmitClockShim(StringBuilder output) =>
        output.AppendLine("""
                          internal sealed class __RuntimeClock : Clock
                          {
                              public int now() => unchecked((int)global::System.DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                          }

                          """);

    private void EmitSystemShim(StringBuilder output, ISymbolTable symbols)
    {
        output.AppendLine("internal sealed class __RuntimeSystem : System");
        output.AppendLine("{");
        foreach (var f in symbols.GetAllInterfaceFields("System"))
        {
            string? ctorExpr = f.Type.Name switch
            {
                "Console" => "new __RuntimeConsole()",
                "Clock" => "new __RuntimeClock()",
                _ => null
            };
            if (ctorExpr is not null)
                output.AppendLine($"    public {f.Type.Name} {typeMapper.EscapeIdentifier(f.Name)} {{ get; }} = {ctorExpr};");
        }
        output.AppendLine("}");
        output.AppendLine();
    }
}
