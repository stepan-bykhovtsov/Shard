namespace Shard.Compiler.CodeGen;

internal sealed class CSharpStringEmitter
{
    private int _tempCounter;

    private string NextTemp(string prefix) => $"__{prefix}{_tempCounter++}";

    public string EmitStaticCall(string methodName, List<string> args) => methodName switch
    {
        "empty" => "\"\"",
        "charRepeated" => $"new string({args[0]}, {args[1]})",
        "fromChar" => $"({args[0]}).ToString()",
        "fromChars" => $"new string(({args[0]}).ToArray())",
        "fromInt" => $"({args[0]}).ToString(global::System.Globalization.CultureInfo.InvariantCulture)",
        "fromDouble" => $"({args[0]}).ToString(global::System.Globalization.CultureInfo.InvariantCulture)",
        "fromBool" => $"({args[0]} ? \"true\" : \"false\")",
        "parseInt" => EmitTryParse("int", "global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, ", args[0]),
        "parseDouble" => EmitTryParse("double", "global::System.Globalization.NumberStyles.Float | global::System.Globalization.NumberStyles.AllowThousands, global::System.Globalization.CultureInfo.InvariantCulture, ", args[0]),
        "parseBool" => EmitTryParse("bool", "", args[0]),
        "join" => $"string.Join({args[0]}, {args[1]})",
        "concat" => $"string.Concat({args[0]})",
        "isNullOrEmpty" => $"string.IsNullOrEmpty({args[0]})",
        "isNullOrBlank" => $"string.IsNullOrWhiteSpace({args[0]})",
        "compare" => $"string.Compare({args[0]}, {args[1]}, global::System.StringComparison.Ordinal)",
        "equalsIgnoreCase" => $"string.Equals({args[0]}, {args[1]}, global::System.StringComparison.OrdinalIgnoreCase)",
        _ => throw new NotSupportedException($"Unsupported String::{methodName} method.")
    };

    public string EmitInstanceCall(string targetCs, string methodName, List<string> args) => methodName switch
    {
        "length" => $"({targetCs}).Length",
        "isEmpty" => $"(({targetCs}).Length == 0)",
        "isBlank" => $"string.IsNullOrWhiteSpace({targetCs})",
        "charAt" => $"({targetCs})[{args[0]}]",
        "charAtOrNull" => EmitCharAtOrNull(targetCs, args[0]),
        "toChars" => $"new global::System.Collections.Generic.List<char>({targetCs})",
        "contains" => $"({targetCs}).Contains({args[0]})",
        "startsWith" => $"({targetCs}).StartsWith({args[0]})",
        "endsWith" => $"({targetCs}).EndsWith({args[0]})",
        "indexOf" => EmitNullableIndex($"({targetCs}).IndexOf({args[0]}, global::System.StringComparison.Ordinal)"),
        "indexOfFrom" => EmitNullableIndex($"({targetCs}).IndexOf({args[0]}, {args[1]}, global::System.StringComparison.Ordinal)"),
        "lastIndexOf" => EmitNullableIndex($"({targetCs}).LastIndexOf({args[0]}, global::System.StringComparison.Ordinal)"),
        "substringFrom" => $"({targetCs}).Substring({args[0]})",
        "substring" => $"({targetCs}).Substring({args[0]}, {args[1]})",
        "toLower" => $"({targetCs}).ToLowerInvariant()",
        "toUpper" => $"({targetCs}).ToUpperInvariant()",
        "trim" => $"({targetCs}).Trim()",
        "trimStart" => $"({targetCs}).TrimStart()",
        "trimEnd" => $"({targetCs}).TrimEnd()",
        "padLeft" => $"({targetCs}).PadLeft({args[0]}, {args[1]})",
        "padRight" => $"({targetCs}).PadRight({args[0]}, {args[1]})",
        "replace" => $"({targetCs}).Replace({args[0]}, {args[1]})",
        "remove" => $"({targetCs}).Remove({args[0]}, {args[1]})",
        "insert" => $"({targetCs}).Insert({args[0]}, {args[1]})",
        "split" => $"new global::System.Collections.Generic.List<string>(({targetCs}).Split({args[0]}))",
        "splitChar" => $"new global::System.Collections.Generic.List<string>(({targetCs}).Split({args[0]}))",
        "splitLines" => $"new global::System.Collections.Generic.List<string>(({targetCs}).Split([\"\\r\\n\", \"\\n\", \"\\r\"], global::System.StringSplitOptions.None))",
        _ => throw new NotSupportedException($"Unsupported string.{methodName} method.")
    };

    private string EmitTryParse(string csType, string styleAndCulture, string argCs)
    {
        string temp = NextTemp("parsed");
        return $"({csType}.TryParse({argCs}, {styleAndCulture}out var {temp}) ? {temp} : ({csType}?)null)";
    }

    private string EmitCharAtOrNull(string targetCs, string indexCs)
    {
        string sVar = NextTemp("str");
        string iVar = NextTemp("idx");
        return $"(({targetCs}) is var {sVar} && ({indexCs}) is var {iVar} && (uint){iVar} < (uint){sVar}.Length ? {sVar}[{iVar}] : (char?)null)";
    }

    private string EmitNullableIndex(string indexCallCs)
    {
        string v = NextTemp("idx");
        return $"({indexCallCs} is var {v} && {v} >= 0 ? {v} : (int?)null)";
    }
}
