using System.Security.Cryptography;
using System.Text;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.CodeGen.Ir;

/// <summary>
/// Deterministic, collision-free C11 identifier and string-literal mangling.
/// Escapes C11 keywords, standard library names, and common Windows/POSIX macros.
/// </summary>
public static class IrMangler
{
    private const int MaxBaseLength = 180;

    private static readonly HashSet<string> ReservedIdentifiers = new(StringComparer.Ordinal)
    {
        // C11 keywords (ISO/IEC 9899:2011 6.4.1)
        "auto", "break", "case", "char", "const", "continue", "default", "do",
        "double", "else", "enum", "extern", "float", "for", "goto", "if",
        "inline", "int", "long", "register", "restrict", "return", "short",
        "signed", "sizeof", "static", "struct", "switch", "typedef", "union",
        "unsigned", "void", "volatile", "while",
        "_Alignas", "_Alignof", "_Atomic", "_Bool", "_Complex", "_Generic",
        "_Imaginary", "_Noreturn", "_Static_assert", "_Thread_local",

        // C23 / C++ interop safety & stdbool/stdalign/stdatomic aliases
        "alignas", "alignof", "bool", "complex", "false", "imaginary",
        "noreturn", "static_assert", "thread_local", "true", "nullptr",
        "class", "template", "typename", "namespace", "operator", "new",
        "delete", "this", "public", "private", "protected", "virtual",
        "override", "final", "using", "try", "catch", "throw", "typeof",

        // C stdlib macros & globals
        "EOF", "NULL", "stdin", "stdout", "stderr", "errno", "offsetof",
        "NAN", "INFINITY", "HUGE_VAL", "ERANGE", "EDOM", "EILSEQ",
        "EXIT_SUCCESS", "EXIT_FAILURE", "RAND_MAX", "BUFSIZ", "FILENAME_MAX",
        "SEEK_SET", "SEEK_CUR", "SEEK_END", "L_tmpnam", "TMP_MAX",
        "INT_MIN", "INT_MAX", "UINT_MAX", "LONG_MIN", "LONG_MAX",
        "INT64_MIN", "INT64_MAX", "UINT64_MAX", "SIZE_MAX", "PTRDIFF_MAX",
        "CHAR_BIT", "WCHAR_MIN", "WCHAR_MAX", "MB_CUR_MAX",
        "va_list", "va_start", "va_end", "va_arg", "va_copy",
        "assert", "main", "setjmp", "longjmp", "signal", "abort", "exit",
        "malloc", "calloc", "realloc", "free", "memcpy", "memmove", "memset",
        "strlen", "strcmp", "strncmp", "strcpy", "strncpy", "snprintf", "printf",

        // Common Windows / POSIX macros
        "min", "max", "interface", "small", "near", "far", "huge",
        "IN", "OUT", "OPTIONAL", "CONST", "VOID", "BOOL", "TRUE", "FALSE",
        "BYTE", "WORD", "DWORD", "QWORD", "CHAR", "SHORT", "INT", "LONG",
        "FLOAT", "DOUBLE", "HANDLE", "SOCKET", "STATUS", "DELETE", "ERROR",
        "IGNORE", "DOMAIN", "HYPER", "PURE", "ARRAY", "VALUE", "THIS",
        "ABSOLUTE", "RELATIVE", "TRANSPARENT", "OPAQUE", "CALLBACK", "WINAPI",
        "APIENTRY", "CDECL", "PASCAL", "STDCALL", "FASTCALL",
        "EACCES", "ENOENT", "EEXIST", "EINVAL", "ENOMEM", "EAGAIN",
        "WAIT_TIMEOUT", "INVALID_HANDLE_VALUE", "MAX_PATH",
        "unix", "linux", "i386", "sun", "vax"
    };

    /// <summary>
    /// Escapes a user-visible field, parameter, or local identifier so it is safe in C11
    /// across Clang, GCC, MSVC, and zig cc without colliding with keywords or headers.
    /// </summary>
    public static string EscapeIdentifier(string identifier)
    {
        if (string.IsNullOrEmpty(identifier))
            return "sh_empty";

        string encoded = MangleSegment(identifier);
        if (ReservedIdentifiers.Contains(identifier)
            || ReservedIdentifiers.Contains(encoded)
            || encoded.StartsWith("sh_", StringComparison.Ordinal)
            || encoded.StartsWith('_')
            || char.IsAsciiDigit(encoded[0]))
        {
            return BoundLength("sh_id_" + encoded);
        }

        return BoundLength(encoded);
    }

    /// <summary>
    /// Injective encoding of an arbitrary Shard canonical name or key into pure ASCII C identifier characters.
    /// </summary>
    public static string MangleSegment(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "empty";

        var sb = new StringBuilder(raw.Length + 8);
        foreach (char c in raw)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(c);
                continue;
            }

            switch (c)
            {
                case '_': sb.Append("_u"); break;
                case '/': sb.Append("_s"); break;
                case '#': sb.Append("_h"); break;
                case ':': sb.Append("_c"); break;
                case '<': sb.Append("_L"); break;
                case '>': sb.Append("_R"); break;
                case ',': sb.Append("_C"); break;
                case '?': sb.Append("_Q"); break;
                case '(': sb.Append("_p"); break;
                case ')': sb.Append("_q"); break;
                case '[': sb.Append("_B"); break;
                case ']': sb.Append("_b"); break;
                case ' ': sb.Append("_w"); break;
                case '-': sb.Append("_m"); break;
                case '.': sb.Append("_d"); break;
                case '$': sb.Append("_D"); break;
                case '!': sb.Append("_e"); break;
                default:
                    sb.Append("_x");
                    sb.Append(((int)c).ToString("x4"));
                    sb.Append('_');
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Builds a prefixed, collision-free C11 type identifier for a concrete declaration or composite type.
    /// </summary>
    public static string MangleTypeName(string prefix, string canonicalKey, IReadOnlyList<IrType>? typeArgs = null)
    {
        var sb = new StringBuilder();
        sb.Append("sh_");
        sb.Append(prefix);
        sb.Append('_');
        sb.Append(MangleSegment(canonicalKey));
        if (typeArgs is { Count: > 0 })
        {
            sb.Append("_A");
            sb.Append(typeArgs.Count);
            foreach (var arg in typeArgs)
            {
                sb.Append("__");
                sb.Append(MangleSegment(arg.CanonicalKey));
            }
        }
        return BoundLength(sb.ToString());
    }

    /// <summary>
    /// Builds a prefixed, collision-free C11 function identifier.
    /// </summary>
    public static string MangleFunctionName(
        string canonicalKey,
        FunctionMangleInfo? overloadInfo = null,
        IReadOnlyList<IrType>? typeArgs = null,
        string? ownerPrefix = null)
    {
        var sb = new StringBuilder();
        sb.Append("sh_fn_");
        if (!string.IsNullOrEmpty(ownerPrefix))
        {
            sb.Append(MangleSegment(ownerPrefix));
            sb.Append("__");
        }
        sb.Append(MangleSegment(canonicalKey));
        if (overloadInfo is not null)
        {
            if (overloadInfo.DisambiguatingOwner is { } owner)
            {
                sb.Append("_ow_");
                sb.Append(MangleSegment(owner));
            }
            sb.Append("_ov");
            sb.Append(overloadInfo.OverloadIndex);
        }
        if (typeArgs is { Count: > 0 })
        {
            sb.Append("_A");
            sb.Append(typeArgs.Count);
            foreach (var arg in typeArgs)
            {
                sb.Append("__");
                sb.Append(MangleSegment(arg.CanonicalKey));
            }
        }
        return BoundLength(sb.ToString());
    }

    /// <summary>
    /// Builds a deterministic C11 identifier for an ambient capability singleton.
    /// </summary>
    public static string MangleAmbientName(string capabilityKey) =>
        BoundLength("sh_amb_" + MangleSegment(capabilityKey));

    /// <summary>
    /// Builds a deterministic C11 identifier for a generic interface vtable slot.
    /// </summary>
    public static string MangleSlotName(string slotId) =>
        BoundLength("sh_slot_" + MangleSegment(slotId));

    /// <summary>
    /// Builds a deterministic C11 identifier for a field name on a struct.
    /// </summary>
    public static string MangleFieldName(string fieldName) =>
        EscapeIdentifier(fieldName);

    /// <summary>
    /// Escapes a UTF-8 string value as the interior of a C11 double-quoted string literal,
    /// avoiding trigraph sequences and unescaped control characters.
    /// </summary>
    public static string EscapeCString(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        int consecutiveQuestions = 0;
        bool lastWasHexEscape = false;
        foreach (byte b in Encoding.UTF8.GetBytes(value))
        {
            if (b == '?')
            {
                lastWasHexEscape = false;
                consecutiveQuestions++;
                if (consecutiveQuestions >= 2)
                {
                    sb.Append("\\?");
                    consecutiveQuestions = 0;
                }
                else
                {
                    sb.Append('?');
                }
                continue;
            }
            consecutiveQuestions = 0;

            switch (b)
            {
                case (byte)'\\': sb.Append("\\\\"); lastWasHexEscape = false; break;
                case (byte)'"': sb.Append("\\\""); lastWasHexEscape = false; break;
                case (byte)'\n': sb.Append("\\n"); lastWasHexEscape = false; break;
                case (byte)'\r': sb.Append("\\r"); lastWasHexEscape = false; break;
                case (byte)'\t': sb.Append("\\t"); lastWasHexEscape = false; break;
                case (byte)'\b': sb.Append("\\b"); lastWasHexEscape = false; break;
                case (byte)'\f': sb.Append("\\f"); lastWasHexEscape = false; break;
                case (byte)'\0': sb.Append("\\0"); lastWasHexEscape = false; break;
                default:
                    if (b >= 0x20 && b <= 0x7E)
                    {
                        if (lastWasHexEscape && IsAsciiHexDigit(b))
                            sb.Append("\"\"");
                        sb.Append((char)b);
                        lastWasHexEscape = false;
                    }
                    else
                    {
                        sb.Append($"\\x{b:x2}");
                        lastWasHexEscape = true;
                    }
                    break;
            }
        }
        return sb.ToString();
    }

    private static bool IsAsciiHexDigit(byte b) =>
        (b >= '0' && b <= '9') || (b >= 'a' && b <= 'f') || (b >= 'A' && b <= 'F');

    private static string BoundLength(string identifier)
    {
        if (identifier.Length <= MaxBaseLength)
            return identifier;

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(identifier));
        string hex = Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
        return $"{identifier[..(MaxBaseLength - 18)]}_{hex}";
    }
}
