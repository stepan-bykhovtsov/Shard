using System.Text;
using Shard.Compiler.Ast;

namespace Shard.Backend.C.Modular.Smeta;

/// <summary>
/// Binary reader/writer for versioned <c>.smeta</c> manifests.
/// </summary>
public static class SmetaSerializer
{
    public static void WriteToFile(string path, SmetaManifest manifest)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = path + ".tmp";
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
        {
            Write(bw, manifest);
        }
        File.Move(tempPath, path, overwrite: true);
    }

    public static byte[] Serialize(SmetaManifest manifest)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            Write(bw, manifest);
        return ms.ToArray();
    }

    public static SmetaManifest Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);
        return Read(br);
    }

    public static bool TryReadFromFile(
        string path,
        string expectedTargetTriple,
        SmetaBuildMode expectedBuildMode,
        out SmetaManifest? manifest,
        out string? mismatchReason)
    {
        manifest = null;
        mismatchReason = null;
        if (!File.Exists(path))
        {
            mismatchReason = $"Manifest '{path}' does not exist.";
            return false;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
            var parsed = Read(br);
            if (!ValidateCompatibility(parsed.Header, expectedTargetTriple, expectedBuildMode, out mismatchReason))
                return false;

            manifest = parsed;
            return true;
        }
        catch (Exception ex)
        {
            mismatchReason = $"Failed to read manifest '{path}': {ex.Message}";
            return false;
        }
    }

    public static bool ValidateCompatibility(
        SmetaHeader header,
        string expectedTargetTriple,
        SmetaBuildMode expectedBuildMode,
        out string? reason)
    {
        if (header.Magic != SmetaManifest.MagicBytes)
        {
            reason = $"Invalid .smeta magic '{header.Magic}'.";
            return false;
        }
        if (header.FormatVersion != SmetaManifest.CurrentFormatVersion)
        {
            reason = $"Incompatible .smeta format version {header.FormatVersion} (expected {SmetaManifest.CurrentFormatVersion}).";
            return false;
        }
        if (header.AbiVersion != SmetaManifest.CurrentAbiVersion)
        {
            reason = $"Incompatible Shard ABI version {header.AbiVersion} (expected {SmetaManifest.CurrentAbiVersion}).";
            return false;
        }
        if (!string.Equals(header.TargetTriple, expectedTargetTriple, StringComparison.Ordinal))
        {
            reason = $"Target mismatch '{header.TargetTriple}' (expected '{expectedTargetTriple}').";
            return false;
        }
        if (header.BuildMode != expectedBuildMode)
        {
            reason = $"Build mode mismatch '{header.BuildMode}' (expected '{expectedBuildMode}').";
            return false;
        }
        reason = null;
        return true;
    }

    private static void Write(BinaryWriter w, SmetaManifest manifest)
    {
        var h = manifest.Header;
        w.Write(Encoding.ASCII.GetBytes(SmetaManifest.MagicBytes));
        w.Write(h.FormatVersion);
        w.Write(h.CompilerVersion);
        w.Write(h.AbiVersion);
        w.Write(h.TargetTriple);
        w.Write((byte)h.BuildMode);
        w.Write(h.ModuleId);
        WriteHash(w, h.SourceHash);
        WriteHash(w, h.ApiHash);
        w.Write(h.Dependencies.Count);
        foreach (var dep in h.Dependencies)
        {
            w.Write(dep.ModuleId);
            WriteHash(w, dep.ExpectedApiHash);
        }

        // Section 1: Stripped AST units (non-generic bodies omitted, generic templates preserved)
        w.Write(manifest.StrippedUnits.Count);
        foreach (var unit in manifest.StrippedUnits)
            SmetaAstCodec.WriteUnit(w, unit);

        // Section 2: Symbol table metadata
        w.Write(manifest.Symbols.Count);
        foreach (var s in manifest.Symbols)
        {
            w.Write(s.CanonicalKey);
            w.Write(s.Kind);
            w.Write(s.MangledName);
            w.Write(s.IsGeneric);
            w.Write(s.UsesCompiler);
            w.Write(s.MayPanic);
            w.Write(s.IsInner);
        }

        // Section 3: Strong-reference & impl graph (for global GREEN / SCC)
        w.Write(manifest.TypeGraph.Nodes.Count);
        foreach (var node in manifest.TypeGraph.Nodes)
        {
            w.Write(node.MangledName);
            w.Write(node.CanonicalKey);
            w.Write(node.DisplayName);
            w.Write(node.LocallyGreen);
            w.Write(node.IsHeap);
            w.Write(node.StrongEdges.Count);
            foreach (var edge in node.StrongEdges)
                w.Write(edge);
        }

        w.Write(manifest.TypeGraph.ImplEdges.Count);
        foreach (var ie in manifest.TypeGraph.ImplEdges)
        {
            w.Write(ie.ImplMangledName);
            w.Write(ie.ImplCanonicalKey);
            w.Write(ie.InterfaceCanonicalKey);
            w.Write(ie.IsAnonymous);
            w.Write(ie.IsScoped);
        }

        // Section 4: Link metadata
        var lm = manifest.LinkMetadata;
        WriteStrings(w, lm.OwnedInterfaces);
        WriteStrings(w, lm.OwnedNonGenericImpls);
        w.Write(lm.LibraryInitSymbol is not null);
        if (lm.LibraryInitSymbol is not null)
            w.Write(lm.LibraryInitSymbol);
        w.Write(lm.GenericRequests.Count);
        foreach (var req in lm.GenericRequests)
        {
            w.Write(req.Kind);
            w.Write(req.CanonicalKey);
            WriteStrings(w, req.TypeArgKeys);
        }
        WriteStrings(w, lm.RequestedAmbients);
        w.Write(lm.RequiresRuntimeShims);
        w.Write(lm.HasMain);
        w.Write(lm.MainReturnsInt);
        var vtables = lm.OwnedVTables ?? [];
        w.Write(vtables.Count);
        foreach (var vt in vtables)
        {
            w.Write(vt.ImplMangledName);
            w.Write(vt.InterfaceCanonicalKey);
            w.Write(vt.VTableSymbolName);
            WriteStrings(w, vt.BaseVTableSymbols);
            w.Write(vt.FieldAndMethodSymbols.Count);
            foreach (var (slot, target, sig) in vt.FieldAndMethodSymbols)
            {
                w.Write(slot);
                w.Write(target is not null);
                if (target is not null)
                    w.Write(target);
                w.Write(sig is not null);
                if (sig is not null)
                    w.Write(sig);
            }
        }
        WriteStrings(w, lm.OwnedDropTypes ?? []);
        WriteStrings(w, lm.OwnedTraceTypes ?? []);
        WriteStrings(w, lm.OwnedLibraryFields ?? []);
        w.Write(lm.UsesConcurrency);
        w.Write(lm.UsesUnwind);

        var warnings = manifest.Warnings ?? [];
        w.Write(warnings.Count);
        foreach (var warn in warnings)
        {
            w.Write(warn.Message);
            w.Write(warn.RawMessage is not null);
            if (warn.RawMessage is not null) w.Write(warn.RawMessage);
            w.Write(warn.File is not null);
            if (warn.File is not null) w.Write(warn.File);
            w.Write(warn.Line);
            w.Write(warn.Column);
            w.Write(warn.Code is not null);
            if (warn.Code is not null) w.Write(warn.Code);
        }
    }

    private static SmetaManifest Read(BinaryReader r)
    {
        byte[] magicBytes = r.ReadBytes(4);
        if (magicBytes.Length != 4)
            throw new InvalidDataException("Truncated .smeta header.");
        string magic = Encoding.ASCII.GetString(magicBytes);
        uint fmt = r.ReadUInt32();
        string compVer = r.ReadString();
        uint abi = r.ReadUInt32();
        string target = r.ReadString();
        var mode = (SmetaBuildMode)r.ReadByte();
        string modId = r.ReadString();
        byte[] srcHash = ReadHash(r);
        byte[] apiHash = ReadHash(r);
        int depCount = r.ReadInt32();
        var deps = new List<SmetaDependency>(depCount);
        for (int i = 0; i < depCount; i++)
            deps.Add(new SmetaDependency(r.ReadString(), ReadHash(r)));
        var header = new SmetaHeader(magic, fmt, compVer, abi, target, mode, modId, srcHash, apiHash, deps);

        int unitCount = r.ReadInt32();
        var units = new List<CompilationUnit>(unitCount);
        for (int i = 0; i < unitCount; i++)
            units.Add(SmetaAstCodec.ReadUnit(r));

        int symCount = r.ReadInt32();
        var syms = new List<SmetaSymbolEntry>(symCount);
        for (int i = 0; i < symCount; i++)
            syms.Add(new SmetaSymbolEntry(
                r.ReadString(),
                r.ReadString(),
                r.ReadString(),
                r.ReadBoolean(),
                r.ReadBoolean(),
                r.ReadBoolean(),
                r.ReadBoolean()));

        int nodeCount = r.ReadInt32();
        var nodes = new List<SmetaTypeNode>(nodeCount);
        for (int i = 0; i < nodeCount; i++)
        {
            string mangled = r.ReadString();
            string canonical = r.ReadString();
            string display = r.ReadString();
            bool locallyGreen = r.ReadBoolean();
            bool isHeap = r.ReadBoolean();
            int edgeCount = r.ReadInt32();
            var edges = new List<string>(edgeCount);
            for (int j = 0; j < edgeCount; j++)
                edges.Add(r.ReadString());
            nodes.Add(new SmetaTypeNode(mangled, canonical, display, locallyGreen, isHeap, edges));
        }

        int implEdgeCount = r.ReadInt32();
        var implEdges = new List<SmetaImplEdge>(implEdgeCount);
        for (int i = 0; i < implEdgeCount; i++)
            implEdges.Add(new SmetaImplEdge(r.ReadString(), r.ReadString(), r.ReadString(), r.ReadBoolean(), r.ReadBoolean()));

        var ownedIfaces = ReadStrings(r);
        var ownedImpls = ReadStrings(r);
        string? initSym = r.ReadBoolean() ? r.ReadString() : null;
        int reqCount = r.ReadInt32();
        var reqs = new List<SmetaGenericRequest>(reqCount);
        for (int i = 0; i < reqCount; i++)
            reqs.Add(new SmetaGenericRequest(r.ReadString(), r.ReadString(), ReadStrings(r)));
        var ambients = ReadStrings(r);
        bool reqShims = r.ReadBoolean();
        bool hasMain = r.ReadBoolean();
        bool mainReturnsInt = r.ReadBoolean();
        int vtCount = r.ReadInt32();
        var vtables = new List<SmetaVTableEntry>(vtCount);
        for (int i = 0; i < vtCount; i++)
        {
            string implM = r.ReadString();
            string ifaceK = r.ReadString();
            string vtSym = r.ReadString();
            var bases = ReadStrings(r);
            int entryCount = r.ReadInt32();
            var entries = new List<(string, string?, string?)>(entryCount);
            for (int j = 0; j < entryCount; j++)
            {
                string slot = r.ReadString();
                string? tgt = r.ReadBoolean() ? r.ReadString() : null;
                string? sig = r.ReadBoolean() ? r.ReadString() : null;
                entries.Add((slot, tgt, sig));
            }
            vtables.Add(new SmetaVTableEntry(implM, ifaceK, vtSym, bases, entries));
        }
        var dropTypes = ReadStrings(r);
        var traceTypes = ReadStrings(r);
        var libFields = ReadStrings(r);
        bool usesConc = r.ReadBoolean();
        bool usesUnwind = r.ReadBoolean();
        int warnCount = r.ReadInt32();
        var warnings = new List<SmetaWarning>(warnCount);
        for (int i = 0; i < warnCount; i++)
        {
            string msg = r.ReadString();
            string? raw = r.ReadBoolean() ? r.ReadString() : null;
            string? file = r.ReadBoolean() ? r.ReadString() : null;
            int line = r.ReadInt32();
            int col = r.ReadInt32();
            string? code = r.ReadBoolean() ? r.ReadString() : null;
            warnings.Add(new SmetaWarning(msg, raw, file, line, col, code));
        }

        return new SmetaManifest(
            header,
            units,
            syms,
            new SmetaTypeGraph(nodes, implEdges),
            new SmetaLinkMetadata(ownedIfaces, ownedImpls, initSym, reqs, ambients, reqShims, hasMain, mainReturnsInt,
                vtables, dropTypes, traceTypes, libFields, usesConc, usesUnwind),
            warnings);
    }

    private static void WriteHash(BinaryWriter w, byte[] hash)
    {
        if (hash.Length != 32)
            throw new ArgumentException($"Expected 32-byte SHA-256 hash, got {hash.Length}.", nameof(hash));
        w.Write(hash);
    }

    private static byte[] ReadHash(BinaryReader r)
    {
        byte[] hash = r.ReadBytes(32);
        if (hash.Length != 32)
            throw new InvalidDataException("Truncated SHA-256 hash in .smeta.");
        return hash;
    }

    private static void WriteStrings(BinaryWriter w, IReadOnlyList<string> list)
    {
        w.Write(list.Count);
        foreach (var s in list)
            w.Write(s);
    }

    private static List<string> ReadStrings(BinaryReader r)
    {
        int count = r.ReadInt32();
        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
            list.Add(r.ReadString());
        return list;
    }
}
