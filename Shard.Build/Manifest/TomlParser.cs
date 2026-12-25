using System.Globalization;
using System.Text;

namespace Shard.Build.Manifest;

public sealed class TomlTable
{
    public Dictionary<string, object> Entries { get; } = new(StringComparer.Ordinal);

    public bool TryGetString(string key, out string value)
    {
        if (Entries.TryGetValue(key, out var raw) && raw is string s)
        {
            value = s;
            return true;
        }
        value = string.Empty;
        return false;
    }

    public bool TryGetBool(string key, out bool value)
    {
        if (Entries.TryGetValue(key, out var raw) && raw is bool b)
        {
            value = b;
            return true;
        }
        value = false;
        return false;
    }

    public bool TryGetLong(string key, out long value)
    {
        if (Entries.TryGetValue(key, out var raw) && raw is long l)
        {
            value = l;
            return true;
        }
        value = 0;
        return false;
    }

    public bool TryGetStringList(string key, out List<string> values)
    {
        values = [];
        if (!Entries.TryGetValue(key, out var raw) || raw is not List<object> list)
            return false;
        foreach (var item in list)
        {
            if (item is not string s)
                throw new FormatException($"Expected string element in TOML array '{key}'.");
            values.Add(s);
        }
        return true;
    }

    public TomlTable? GetSection(string dottedKey)
    {
        var cur = this;
        foreach (string part in dottedKey.Split('.'))
        {
            if (!cur.Entries.TryGetValue(part, out var next) || next is not TomlTable sub)
                return null;
            cur = sub;
        }
        return cur;
    }

    public TomlTable GetOrCreateSection(string dottedKey)
    {
        var cur = this;
        foreach (string part in dottedKey.Split('.'))
        {
            if (!cur.Entries.TryGetValue(part, out var existing))
            {
                var created = new TomlTable();
                cur.Entries[part] = created;
                cur = created;
                continue;
            }
            if (existing is not TomlTable sub)
                throw new FormatException($"TOML key '{part}' is already defined as a non-table value.");
            cur = sub;
        }
        return cur;
    }
}

/// <summary>
/// Lightweight zero-dependency parser for the strict TOML subset used by <c>shard.toml</c>
/// and <c>shard-pkg.toml</c>: sections, strings, numbers, booleans, arrays, inline tables, and comments.
/// </summary>
public static class TomlParser
{
    public static TomlTable Parse(string content, string? filePath = null)
    {
        var root = new TomlTable();
        var current = root;
        int pos = 0;
        int line = 1;

        while (pos < content.Length)
        {
            SkipWhitespaceAndComments(content, ref pos, ref line, stopAtNewline: false);
            if (pos >= content.Length)
                break;

            if (content[pos] == '[')
            {
                pos++;
                SkipWhitespaceAndComments(content, ref pos, ref line, stopAtNewline: true);
                string header = ParseDottedKey(content, ref pos, ref line, filePath);
                SkipWhitespaceAndComments(content, ref pos, ref line, stopAtNewline: true);
                if (pos >= content.Length || content[pos] != ']')
                    throw Error(filePath, line, "Expected ']' closing TOML section header.");
                pos++;
                SkipToEndOfLine(content, ref pos, ref line, filePath);
                current = root.GetOrCreateSection(header);
                continue;
            }

            string key = ParseKey(content, ref pos, ref line, filePath);
            SkipWhitespaceAndComments(content, ref pos, ref line, stopAtNewline: true);
            if (pos >= content.Length || content[pos] != '=')
                throw Error(filePath, line, $"Expected '=' after TOML key '{key}'.");
            pos++;
            SkipWhitespaceAndComments(content, ref pos, ref line, stopAtNewline: true);
            object value = ParseValue(content, ref pos, ref line, filePath);
            current.Entries[key] = value;
            SkipToEndOfLine(content, ref pos, ref line, filePath);
        }

        return root;
    }

    private static string ParseDottedKey(string s, ref int pos, ref int line, string? filePath)
    {
        var parts = new List<string>();
        while (true)
        {
            parts.Add(ParseKey(s, ref pos, ref line, filePath));
            SkipWhitespaceAndComments(s, ref pos, ref line, stopAtNewline: true);
            if (pos < s.Length && s[pos] == '.')
            {
                pos++;
                SkipWhitespaceAndComments(s, ref pos, ref line, stopAtNewline: true);
                continue;
            }
            break;
        }
        return string.Join('.', parts);
    }

    private static string ParseKey(string s, ref int pos, ref int line, string? filePath)
    {
        if (pos >= s.Length)
            throw Error(filePath, line, "Unexpected end of file while reading TOML key.");
        if (s[pos] == '"')
            return ParseBasicString(s, ref pos, ref line, filePath);

        int start = pos;
        while (pos < s.Length && (char.IsAsciiLetterOrDigit(s[pos]) || s[pos] is '_' or '-'))
            pos++;
        if (pos == start)
            throw Error(filePath, line, $"Invalid TOML key character '{s[pos]}'.");
        return s[start..pos];
    }

    private static object ParseValue(string s, ref int pos, ref int line, string? filePath)
    {
        if (pos >= s.Length)
            throw Error(filePath, line, "Unexpected end of file while reading TOML value.");

        char c = s[pos];
        if (c == '"')
            return ParseBasicString(s, ref pos, ref line, filePath);
        if (c == '[')
            return ParseArray(s, ref pos, ref line, filePath);
        if (c == '{')
            return ParseInlineTable(s, ref pos, ref line, filePath);

        int start = pos;
        while (pos < s.Length && !char.IsWhiteSpace(s[pos]) && s[pos] is not ',' and not ']' and not '}' and not '#')
            pos++;
        string token = s[start..pos];
        if (token == "true") return true;
        if (token == "false") return false;
        if (long.TryParse(token.Replace("_", string.Empty, StringComparison.Ordinal), NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
            return l;
        throw Error(filePath, line, $"Unsupported TOML value '{token}'.");
    }

    private static string ParseBasicString(string s, ref int pos, ref int line, string? filePath)
    {
        pos++; // skip opening quote
        var sb = new StringBuilder();
        while (pos < s.Length)
        {
            char c = s[pos++];
            if (c == '"')
                return sb.ToString();
            if (c == '\n' || c == '\r')
                throw Error(filePath, line, "Unterminated TOML string literal.");
            if (c == '\\')
            {
                if (pos >= s.Length)
                    throw Error(filePath, line, "Unterminated escape sequence in TOML string.");
                char esc = s[pos++];
                sb.Append(esc switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '"' => '"',
                    '\\' => '\\',
                    _ => throw Error(filePath, line, $"Unsupported TOML escape sequence '\\{esc}'.")
                });
                continue;
            }
            sb.Append(c);
        }
        throw Error(filePath, line, "Unterminated TOML string literal.");
    }

    private static List<object> ParseArray(string s, ref int pos, ref int line, string? filePath)
    {
        pos++; // '['
        var list = new List<object>();
        while (true)
        {
            SkipWhitespaceAndComments(s, ref pos, ref line, stopAtNewline: false);
            if (pos >= s.Length)
                throw Error(filePath, line, "Unterminated TOML array.");
            if (s[pos] == ']')
            {
                pos++;
                return list;
            }
            list.Add(ParseValue(s, ref pos, ref line, filePath));
            SkipWhitespaceAndComments(s, ref pos, ref line, stopAtNewline: false);
            if (pos < s.Length && s[pos] == ',')
            {
                pos++;
                continue;
            }
            if (pos < s.Length && s[pos] == ']')
            {
                pos++;
                return list;
            }
            throw Error(filePath, line, "Expected ',' or ']' in TOML array.");
        }
    }

    private static TomlTable ParseInlineTable(string s, ref int pos, ref int line, string? filePath)
    {
        pos++; // '{'
        var table = new TomlTable();
        while (true)
        {
            SkipWhitespaceAndComments(s, ref pos, ref line, stopAtNewline: true);
            if (pos >= s.Length)
                throw Error(filePath, line, "Unterminated TOML inline table.");
            if (s[pos] == '}')
            {
                pos++;
                return table;
            }
            string key = ParseKey(s, ref pos, ref line, filePath);
            SkipWhitespaceAndComments(s, ref pos, ref line, stopAtNewline: true);
            if (pos >= s.Length || s[pos] != '=')
                throw Error(filePath, line, $"Expected '=' after key '{key}' in inline table.");
            pos++;
            SkipWhitespaceAndComments(s, ref pos, ref line, stopAtNewline: true);
            table.Entries[key] = ParseValue(s, ref pos, ref line, filePath);
            SkipWhitespaceAndComments(s, ref pos, ref line, stopAtNewline: true);
            if (pos < s.Length && s[pos] == ',')
            {
                pos++;
                continue;
            }
            if (pos < s.Length && s[pos] == '}')
            {
                pos++;
                return table;
            }
            throw Error(filePath, line, "Expected ',' or '}' in TOML inline table.");
        }
    }

    private static void SkipWhitespaceAndComments(string s, ref int pos, ref int line, bool stopAtNewline)
    {
        while (pos < s.Length)
        {
            char c = s[pos];
            if (c is ' ' or '\t')
            {
                pos++;
                continue;
            }
            if (c == '#')
            {
                while (pos < s.Length && s[pos] != '\n')
                    pos++;
                continue;
            }
            if (!stopAtNewline && c is '\r' or '\n')
            {
                if (c == '\r' && pos + 1 < s.Length && s[pos + 1] == '\n')
                    pos++;
                pos++;
                line++;
                continue;
            }
            break;
        }
    }

    private static void SkipToEndOfLine(string s, ref int pos, ref int line, string? filePath)
    {
        SkipWhitespaceAndComments(s, ref pos, ref line, stopAtNewline: true);
        if (pos >= s.Length)
            return;
        if (s[pos] == '\r')
        {
            pos++;
            if (pos < s.Length && s[pos] == '\n')
                pos++;
            line++;
            return;
        }
        if (s[pos] == '\n')
        {
            pos++;
            line++;
            return;
        }
        throw Error(filePath, line, $"Unexpected trailing token starting at '{s[pos]}'.");
    }

    private static FormatException Error(string? filePath, int line, string message) =>
        new($"{(string.IsNullOrEmpty(filePath) ? "shard.toml" : filePath)}:{line}: {message}");
}
