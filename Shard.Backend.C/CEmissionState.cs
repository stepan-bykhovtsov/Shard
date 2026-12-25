using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C;

internal readonly record struct CExprResult(string Code, IrType Type, bool IsOwned);

internal sealed record CLocalVar(
    string Name,
    string CName,
    IrType Type,
    bool IsVar,
    bool IsByRef,
    bool IsMutable);

internal sealed record CCapEntry(
    string CapabilityKey,
    string BaseName,
    IrInterfaceType InterfaceType,
    string? Alias,
    string CExpr,
    bool IsMutable);

internal sealed class CCleanupEntry
{
    public required string CExpr { get; init; }
    public required IrType Type { get; init; }
    public bool IsTemp { get; init; }
    public bool Moved { get; set; }
}

internal sealed record CStringLiteral(
    int Id,
    string CName,
    string Value,
    int ByteLen,
    int CharLen,
    bool IsAscii,
    string EscapedC);

internal sealed record CLocalFnEntry(
    string Name,
    string CName,
    IrFunctionDecl IrFn,
    string? EnvCName,
    IReadOnlyList<IrCapturedVar> Captures);

internal sealed class CEmitterScope
{
    public CEmitterScope? Parent { get; }
    public Dictionary<string, CLocalVar> Locals { get; } = new(StringComparer.Ordinal);
    public List<CCapEntry> Capabilities { get; } = [];
    public Dictionary<string, string> SelectedLibraries { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CLocalFnEntry> LocalFunctions { get; } = new(StringComparer.Ordinal);
    public Dictionary<Shard.Compiler.Ast.FunctionDecl, CLocalFnEntry> LocalFunctionsByDecl { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<string, IrType> NarrowedVars { get; } = new(StringComparer.Ordinal);

    public IrType? EnclosingThisType { get; set; }
    public string? EnclosingThisCExpr { get; set; }
    public IrImplDecl? EnclosingImpl { get; set; }
    public IrLibraryDecl? EnclosingLibrary { get; set; }
    public IReadOnlyDictionary<string, ShardType> TypeMap { get; set; }
    public int CleanupStartDepth { get; }

    public CEmitterScope(CEmitterScope? parent, int cleanupStartDepth)
    {
        Parent = parent;
        CleanupStartDepth = cleanupStartDepth;
        if (parent is not null)
        {
            EnclosingThisType = parent.EnclosingThisType;
            EnclosingThisCExpr = parent.EnclosingThisCExpr;
            EnclosingImpl = parent.EnclosingImpl;
            EnclosingLibrary = parent.EnclosingLibrary;
            TypeMap = parent.TypeMap;
        }
        else
        {
            TypeMap = new Dictionary<string, ShardType>(StringComparer.Ordinal);
        }
    }

    public CLocalVar? TryLookupLocal(string name)
    {
        for (var s = this; s is not null; s = s.Parent)
        {
            if (s.Locals.TryGetValue(name, out var v))
                return v;
        }
        return null;
    }

    public CCapEntry? TryLookupCapability(string capKeyOrAlias)
    {
        for (var s = this; s is not null; s = s.Parent)
        {
            for (int i = s.Capabilities.Count - 1; i >= 0; i--)
            {
                var c = s.Capabilities[i];
                if (c.CapabilityKey == capKeyOrAlias)
                    return c;
            }
            for (int i = s.Capabilities.Count - 1; i >= 0; i--)
            {
                var c = s.Capabilities[i];
                if (c.Alias == capKeyOrAlias || c.BaseName == capKeyOrAlias)
                    return c;
            }
        }
        return null;
    }

    public string? TryLookupSelectedLibrary(string interfaceKey)
    {
        for (var s = this; s is not null; s = s.Parent)
        {
            if (s.SelectedLibraries.TryGetValue(interfaceKey, out var libKey))
                return libKey;
            string shortKey = ModulePathHelper.ShortName(interfaceKey);
            foreach (var (k, v) in s.SelectedLibraries)
            {
                if (ModulePathHelper.ShortName(k) == shortKey)
                    return v;
            }
        }
        return null;
    }

    public CLocalFnEntry? TryLookupLocalFunction(string name)
    {
        for (var s = this; s is not null; s = s.Parent)
        {
            if (s.LocalFunctions.TryGetValue(name, out var lf))
                return lf;
        }
        return null;
    }

    public CLocalFnEntry? TryLookupLocalFunctionByDecl(Shard.Compiler.Ast.FunctionDecl? decl)
    {
        if (decl is null)
            return null;
        for (var s = this; s is not null; s = s.Parent)
        {
            if (s.LocalFunctionsByDecl.TryGetValue(decl, out var lf))
                return lf;
        }
        return null;
    }

    public IrType? TryLookupNarrowedType(string name)
    {
        for (var s = this; s is not null; s = s.Parent)
        {
            if (s.NarrowedVars.TryGetValue(name, out var t))
                return t;
        }
        return null;
    }

    public void AddCapability(CCapEntry entry)
    {
        Capabilities.Add(entry);
    }

    public void RevokeCapability(string capKey)
    {
        // Shadow with null marker is handled by emitting local removal in current scope;
        // also remove matching entries from current scope.
        Capabilities.RemoveAll(c => c.CapabilityKey == capKey || c.BaseName == ModulePathHelper.ShortName(capKey));
    }

    public bool IsShadowedByRevoke(string capKey)
    {
        for (var s = this; s is not null; s = s.Parent)
        {
            for (int i = s.Capabilities.Count - 1; i >= 0; i--)
            {
                var c = s.Capabilities[i];
                if (c.CapabilityKey == capKey || c.BaseName == ModulePathHelper.ShortName(capKey))
                    return c.CExpr == "__REVOKED__";
            }
        }
        return false;
    }
}

internal sealed class CFunctionState
{
    public List<CCleanupEntry> Cleanups { get; } = [];
    public int TempCounter { get; set; }
    public int LoopBreakDepth { get; set; } = -1;
    public int LoopContinueDepth { get; set; } = -1;
    public IrType CurrentReturnType { get; set; } = IrType.Void;
    public IrType? CurrentResultErrorType { get; set; }
    public bool UsesCompiler { get; set; }
    public bool UnwindEnabled { get; set; }
    public string? HiddenArgNamesVar { get; set; } = "sh_arg_names";
    public string? HiddenArgExprsVar { get; set; } = "sh_arg_exprs";
    public string? HiddenArgCountVar { get; set; } = "sh_arg_count";
    public bool IsStaticInit { get; set; }
    public bool IsAsyncScopeLambda { get; set; }
    public string? CurrentFunctionName { get; set; }

    public int NextTempId() => TempCounter++;

    public string NextTemp(string prefix) => $"sh_t_{prefix}_{TempCounter++}";

    public int PushCleanup(string cExpr, IrType type, bool isTemp = false)
    {
        int idx = Cleanups.Count;
        if (type.ContainsRef)
        {
            Cleanups.Add(new CCleanupEntry
            {
                CExpr = cExpr,
                Type = type,
                IsTemp = isTemp
            });
        }
        return idx;
    }

    public void MarkCleanupMoved(string cExpr)
    {
        for (int i = Cleanups.Count - 1; i >= 0; i--)
        {
            if (Cleanups[i].CExpr == cExpr && !Cleanups[i].Moved)
            {
                Cleanups[i].Moved = true;
                return;
            }
        }
    }

    public List<CCleanupEntry> SnapshotCleanupsFrom(int targetDepth)
    {
        var result = new List<CCleanupEntry>();
        for (int i = Cleanups.Count - 1; i >= targetDepth && i >= 0; i--)
        {
            if (!Cleanups[i].Moved)
                result.Add(Cleanups[i]);
        }
        return result;
    }
}

internal sealed class CEmissionState(IrProgram ir, ISymbolTable symbols)
{
    public IrProgram Ir { get; } = ir;
    public ISymbolTable Symbols { get; } = symbols;

    private readonly Dictionary<string, CStringLiteral> _stringLiterals = new(StringComparer.Ordinal);
    private readonly List<CStringLiteral> _orderedLiterals = [];
    private int _arrayCounter;
    private int _localFnCounter;

    public IReadOnlyList<CStringLiteral> StringLiterals => _orderedLiterals;

    public StringBuilder HoistedHelpers { get; } = new();
    public StringBuilder HoistedForwardDecls { get; } = new();

    public HashSet<string> EmittedLocalFnDecls { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> StaticFieldCNameByKey { get; } = new(StringComparer.Ordinal);

    public string InternString(string value)
    {
        if (_stringLiterals.TryGetValue(value, out var existing))
            return $"(&{existing.CName})";

        int id = _orderedLiterals.Count;
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        int charLen = 0;
        foreach (var _ in value.EnumerateRunes())
            charLen++;
        bool isAscii = true;
        foreach (byte b in utf8)
        {
            if (b >= 0x80)
            {
                isAscii = false;
                break;
            }
        }

        var lit = new CStringLiteral(
            Id: id,
            CName: $"sh_lit_{id}",
            Value: value,
            ByteLen: utf8.Length,
            CharLen: charLen,
            IsAscii: isAscii,
            EscapedC: IrMangler.EscapeCString(value));
        _stringLiterals[value] = lit;
        _orderedLiterals.Add(lit);
        return $"(&{lit.CName})";
    }

    public int NextArrayId() => _arrayCounter++;

    public int NextLocalFnId() => _localFnCounter++;

    public string GetStaticFieldCName(IrLibraryDecl lib, IrField field)
    {
        string key = $"{lib.CanonicalKey}::{field.Name}";
        if (StaticFieldCNameByKey.TryGetValue(key, out var existing))
            return existing;
        string cName = $"sh_libf_{IrMangler.MangleSegment(lib.CanonicalKey)}_{field.MangledName}";
        StaticFieldCNameByKey[key] = cName;
        return cName;
    }

    public string ResolveTypeNameConstant(IrType type) => InternString(type.DisplayName);

    public static void AppendIndent(StringBuilder sb, int indent)
    {
        for (int i = 0; i < indent; i++)
            sb.Append("    ");
    }

    public static void AppendLine(StringBuilder sb, int indent, string text)
    {
        AppendIndent(sb, indent);
        sb.AppendLine(text);
    }

    public static string FormatInt64Literal(long value)
    {
        if (value == long.MinValue)
            return "INT64_MIN";
        return $"INT64_C({value})";
    }

    public static string FormatDoubleLiteral(double value)
    {
        if (double.IsNaN(value))
            return "NAN";
        if (double.IsPositiveInfinity(value))
            return "INFINITY";
        if (double.IsNegativeInfinity(value))
            return "(-INFINITY)";
        string s = value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (!s.Contains('.') && !s.Contains('e') && !s.Contains('E'))
            s += ".0";
        return s;
    }

    public static string FormatCharLiteral(uint codePoint) => $"((uint32_t)0x{codePoint:x}u)";

    public string FormatCStringLiteral(string value) => $"\"{IrMangler.EscapeCString(value)}\"";
}
