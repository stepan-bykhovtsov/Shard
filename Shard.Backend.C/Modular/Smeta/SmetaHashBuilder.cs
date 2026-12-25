using System.Security.Cryptography;
using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;

namespace Shard.Backend.C.Modular.Smeta;

/// <summary>
/// Computes deterministic SHA-256 hashes for module caching:
/// <list type="bullet">
/// <item><description><c>source_hash</c>: hashes all source file paths and contents.</description></item>
/// <item><description><c>api_hash</c>: hashes ONLY the public API/ABI (stripped AST declarations,
/// generic templates, symbol ABI metadata, and strong-reference type graph). Changes solely inside
/// non-generic function/method bodies leave <c>api_hash</c> unchanged, enabling early cutoff.</description></item>
/// </list>
/// </summary>
public static class SmetaHashBuilder
{
    public static byte[] ComputeSourceHash(IReadOnlyList<SourceFile> sources)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var src in sources.OrderBy(s => s.FilePath.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase))
        {
            WriteString(hasher, src.FilePath.Replace('\\', '/'));
            WriteString(hasher, src.Content);
        }
        return hasher.GetHashAndReset();
    }

    public static byte[] ComputeApiHash(
        IReadOnlyList<CompilationUnit> strippedUnits,
        IReadOnlyList<SmetaSymbolEntry> symbols,
        SmetaTypeGraph typeGraph)
    {
        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            var orderedUnits = strippedUnits
                .OrderBy(u => u.FilePath.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase)
                .ToList();
            writer.Write(orderedUnits.Count);
            foreach (var unit in orderedUnits)
                SmetaAstCodec.WriteUnit(writer, unit);

            var orderedSymbols = symbols
                .OrderBy(s => s.CanonicalKey, StringComparer.Ordinal)
                .ThenBy(s => s.Kind, StringComparer.Ordinal)
                .ThenBy(s => s.MangledName, StringComparer.Ordinal)
                .ToList();
            writer.Write(orderedSymbols.Count);
            foreach (var s in orderedSymbols)
            {
                writer.Write(s.CanonicalKey);
                writer.Write(s.Kind);
                writer.Write(s.MangledName);
                writer.Write(s.IsGeneric);
                writer.Write(s.UsesCompiler);
                writer.Write(s.IsInner);
            }

            var orderedNodes = typeGraph.Nodes
                .OrderBy(n => n.MangledName, StringComparer.Ordinal)
                .ToList();
            writer.Write(orderedNodes.Count);
            foreach (var n in orderedNodes)
            {
                writer.Write(n.MangledName);
                writer.Write(n.CanonicalKey);
                writer.Write(n.LocallyGreen);
                writer.Write(n.IsHeap);
                var edges = n.StrongEdges.OrderBy(e => e, StringComparer.Ordinal).ToList();
                writer.Write(edges.Count);
                foreach (var e in edges)
                    writer.Write(e);
            }

            var orderedImplEdges = typeGraph.ImplEdges
                .OrderBy(e => e.ImplMangledName, StringComparer.Ordinal)
                .ThenBy(e => e.InterfaceCanonicalKey, StringComparer.Ordinal)
                .ToList();
            writer.Write(orderedImplEdges.Count);
            foreach (var e in orderedImplEdges)
            {
                writer.Write(e.ImplMangledName);
                writer.Write(e.InterfaceCanonicalKey);
                writer.Write(e.IsScoped);
            }
        }

        return SHA256.HashData(ms.ToArray());
    }

    public static bool HashesEqual(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        a.SequenceEqual(b);

    public static string ToHex(ReadOnlySpan<byte> hash) =>
        Convert.ToHexString(hash).ToLowerInvariant();

    private static void WriteString(IncrementalHash hasher, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> lenBuf = stackalloc byte[4];
        BitConverter.TryWriteBytes(lenBuf, bytes.Length);
        hasher.AppendData(lenBuf);
        hasher.AppendData(bytes);
    }
}
