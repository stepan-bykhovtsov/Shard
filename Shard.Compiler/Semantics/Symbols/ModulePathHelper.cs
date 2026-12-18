namespace Shard.Compiler.Semantics.Symbols;

/// <summary>
/// Normalizes project-relative source file paths into module paths, directory namespaces,
/// and canonical symbol identifiers.
/// </summary>
internal static class ModulePathHelper
{
    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        string normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];

        normalized = normalized.Trim('/');
        return normalized;
    }

    public static string GetFileModulePath(string filePath)
    {
        string normalized = NormalizePath(filePath);
        if (normalized.EndsWith(".shard", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^6];

        return normalized;
    }

    public static string GetNamespace(string filePath)
    {
        string modulePath = GetFileModulePath(filePath);
        int lastSlash = modulePath.LastIndexOf('/');
        return lastSlash > 0 ? modulePath[..lastSlash] : string.Empty;
    }

    public static string CanonicalName(string ns, string shortName) =>
        string.IsNullOrEmpty(ns) ? shortName : $"{ns}#{shortName}";

    public static (string Namespace, string ShortName) SplitCanonicalName(string canonicalName)
    {
        int hash = canonicalName.IndexOf('#');
        return hash >= 0
            ? (canonicalName[..hash], canonicalName[(hash + 1)..])
            : (string.Empty, canonicalName);
    }

    public static string ShortName(string canonicalName) =>
        SplitCanonicalName(canonicalName).ShortName;
}
