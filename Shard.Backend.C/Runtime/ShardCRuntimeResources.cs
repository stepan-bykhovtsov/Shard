using System.Reflection;
using System.Text;

namespace Shard.Backend.C.Runtime;

public static class ShardCRuntimeResources
{
    private const string ResourcePrefix = "Shard.Backend.C.Runtime.";
    private const string HeaderFileName = "shard_rt.h";
    private const string MinicoroHeaderRelativePath = "ThirdParty/minicoro.h";
    private const string MinicoroHeaderResourceName = "Shard.Backend.C.Runtime.ThirdParty.minicoro.h";
    private const string MinicoroImplFileName = "shard_minicoro_impl.c";

    private static readonly (string FileName, string ResourceName)[] ImplementationEntries =
    [
        ("shard_rt_mem.c", "Shard.Backend.C.Runtime.shard_rt_mem.c"),
        ("shard_rt_unicode.c", "Shard.Backend.C.Runtime.Unicode.shard_rt_unicode.c"),
        ("shard_rt_str.c", "Shard.Backend.C.Runtime.shard_rt_str.c"),
        ("shard_rt_bytes.c", "Shard.Backend.C.Runtime.shard_rt_bytes.c"),
        ("shard_rt_io.c", "Shard.Backend.C.Runtime.shard_rt_io.c"),
        ("shard_rt_num.c", "Shard.Backend.C.Runtime.shard_rt_num.c"),
        (MinicoroImplFileName, "Shard.Backend.C.Runtime.ThirdParty.shard_minicoro_impl.c"),
        ("shard_rt_fiber.c", "Shard.Backend.C.Runtime.shard_rt_fiber.c"),
        ("shard_rt_conc.c", "Shard.Backend.C.Runtime.shard_rt_conc.c"),
        ("shard_rt_net.c", "Shard.Backend.C.Runtime.shard_rt_net.c")
    ];

    private static readonly Lazy<string> LazyHeader = new(() => LoadResource(ResourcePrefix + HeaderFileName));
    private static readonly Lazy<string> LazyMinicoroHeader = new(() => LoadResource(MinicoroHeaderResourceName));
    private static readonly Lazy<IReadOnlyList<(string FileName, string Source)>> LazyImplementations =
        new(() => ImplementationEntries.Select(e => (e.FileName, LoadResource(e.ResourceName))).ToArray());
    private static readonly Lazy<string> LazyBundled = new(BuildBundledSource);

    public static string HeaderSource => LazyHeader.Value;

    public static IReadOnlyList<(string RelativePath, string Source)> GetExtraHeaders() =>
        [(MinicoroHeaderRelativePath, LazyMinicoroHeader.Value)];

    public static bool IsThirdPartyImplementation(string fileName) =>
        string.Equals(fileName, MinicoroImplFileName, StringComparison.Ordinal);

    public static IReadOnlyList<(string FileName, string Source)> GetImplementationSources() =>
        LazyImplementations.Value;

    public static string GetBundledSource() => LazyBundled.Value;

    private static string LoadResource(string resourceName)
    {
        Assembly assembly = typeof(ShardCRuntimeResources).Assembly;
        using Stream stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded C runtime resource not found: '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string BuildBundledSource()
    {
        var seenSystemIncludes = new HashSet<string>(StringComparer.Ordinal);
        var includeLines = new List<string>();
        var sections = new List<(string Label, string Body)>();

        sections.Add((HeaderFileName, ExtractTopLevelIncludes(HeaderSource, seenSystemIncludes, includeLines, isHeader: true)));
        foreach (var (fileName, source) in LazyImplementations.Value)
        {
            string body = ExtractTopLevelIncludes(source, seenSystemIncludes, includeLines, isHeader: false);
            if (string.Equals(fileName, MinicoroImplFileName, StringComparison.Ordinal))
                body = body.Replace($"#include \"{MinicoroHeaderRelativePath}\"", LazyMinicoroHeader.Value, StringComparison.Ordinal);
            else if (string.Equals(fileName, "shard_rt_fiber.c", StringComparison.Ordinal))
                body = body.Replace($"#include \"{MinicoroHeaderRelativePath}\"", string.Empty, StringComparison.Ordinal);
            sections.Add((fileName, body));
        }

        var sb = new StringBuilder(64 * 1024);
        sb.AppendLine("/* Bundled Shard C11 runtime (libshard_rt) */");
        sb.AppendLine("#ifdef _WIN32");
        sb.AppendLine("#ifndef _WIN32_WINNT");
        sb.AppendLine("#define _WIN32_WINNT 0x0601");
        sb.AppendLine("#endif");
        sb.AppendLine("#ifndef WIN32_LEAN_AND_MEAN");
        sb.AppendLine("#define WIN32_LEAN_AND_MEAN");
        sb.AppendLine("#endif");
        sb.AppendLine("#else");
        sb.AppendLine("#ifndef _GNU_SOURCE");
        sb.AppendLine("#define _GNU_SOURCE");
        sb.AppendLine("#endif");
        sb.AppendLine("#endif");
        foreach (string inc in includeLines)
            sb.AppendLine(inc);
        sb.AppendLine();

        foreach (var (label, body) in sections)
        {
            sb.AppendLine($"/* --- {label} --- */");
            sb.Append(body.Trim('\r', '\n'));
            sb.AppendLine();
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string ExtractTopLevelIncludes(
        string source,
        HashSet<string> seenSystemIncludes,
        List<string> includeLines,
        bool isHeader)
    {
        var body = new StringBuilder(source.Length);
        int ifDepth = 0;
        bool insideHeaderGuard = false;

        using var reader = new StringReader(source);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();

            if (isHeader && ifDepth == 0 && !insideHeaderGuard && trimmed == "#ifndef SHARD_RT_H")
            {
                insideHeaderGuard = true;
                body.AppendLine(line);
                continue;
            }

            if (IsPreprocessorIf(trimmed))
            {
                ifDepth++;
                body.AppendLine(line);
                continue;
            }

            if (trimmed.StartsWith("#endif", StringComparison.Ordinal))
            {
                if (ifDepth > 0)
                    ifDepth--;
                else if (insideHeaderGuard)
                    insideHeaderGuard = false;
                body.AppendLine(line);
                continue;
            }

            if (trimmed == "#include \"shard_rt.h\"")
                continue;

            if (ifDepth == 0 && IsSystemInclude(trimmed))
            {
                if (seenSystemIncludes.Add(trimmed))
                    includeLines.Add(trimmed);
                continue;
            }

            body.AppendLine(line);
        }

        return body.ToString();
    }

    private static bool IsPreprocessorIf(string trimmed) =>
        trimmed.StartsWith("#if ", StringComparison.Ordinal) ||
        trimmed.StartsWith("#if(", StringComparison.Ordinal) ||
        trimmed.StartsWith("#ifdef ", StringComparison.Ordinal) ||
        trimmed.StartsWith("#ifndef ", StringComparison.Ordinal);

    private static bool IsSystemInclude(string trimmed) =>
        trimmed.StartsWith("#include <", StringComparison.Ordinal) &&
        trimmed.EndsWith(">", StringComparison.Ordinal);
}
