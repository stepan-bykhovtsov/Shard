using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Semantics.Capabilities;

/// <summary>
/// Represents an active capability binding inside a lexical <see cref="ICapabilityContainer"/>.
/// Tracks whether the binding was ever read in its defining block so redundant <c>use</c> directives can be warned.
/// </summary>
public sealed class CapabilityEntry(string key, IReadOnlySet<string> parts, bool isMutable = false, bool isImplicit = false)
{
    public string Key { get; } = key;
    public IReadOnlySet<string> Parts { get; } = parts;
    public bool IsMutable { get; } = isMutable;
    public bool IsImplicit { get; } = isImplicit;
    public bool WasRead { get; set; }
}

/// <summary>
/// Lexical DI capability container contract used during semantic analysis.
/// Enforces composite non-overlap invariants, lexical block isolation via <see cref="Fork"/>,
/// revocation tracking, and redundant-use detection.
/// </summary>
public interface ICapabilityContainer
{
    /// <summary>
    /// Creates a child lexical snapshot that inherits all currently active entries and revoked parts,
    /// marking inherited entries as declared in an outer block. Mutations to the child do not affect the parent.
    /// </summary>
    ICapabilityContainer Fork();

    /// <summary>
    /// Creates a child snapshot across an immutable boundary (such as a <c>test</c> block)
    /// where all inherited capabilities are projected to read-only.
    /// </summary>
    ICapabilityContainer ForkReadOnly() => Fork();

    /// <summary>
    /// Searches active entries for one whose interface closure contains <paramref name="interfaceName"/>.
    /// </summary>
    CapabilityEntry? FindProvider(string interfaceName);

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="interfaceName"/> was revoked in this scope (or inherited as revoked)
    /// and has not been re-introduced via <see cref="TryUse"/>.
    /// </summary>
    bool WasRevoked(string interfaceName);

    /// <summary>
    /// Activates <paramref name="keyInterface"/> (and all interfaces in its closure) in the container.
    /// <list type="bullet">
    /// <item>If <paramref name="keyInterface"/> is already active by exact key, replaces it and invokes <paramref name="warn"/>
    /// if the previous entry was declared in the same block and never read.</item>
    /// <item>If its closure overlaps a different active composite or part entry, invokes <paramref name="error"/> and leaves state unchanged.</item>
    /// <item>Otherwise adds the entry and clears its parts from the revoked set.</item>
    /// </list>
    /// </summary>
    void TryUse(ISymbolTable symbols, string keyInterface, Action<string> error, Action<string> warn) =>
        TryUse(symbols, keyInterface, isMutable: false, error, warn);

    void TryUse(ISymbolTable symbols, string keyInterface, bool isMutable, Action<string> error, Action<string> warn);

    /// <summary>
    /// Seeds a built-in ambient capability in the root scope without marking it as declared in the current block.
    /// </summary>
    void SeedAmbient(ISymbolTable symbols, string keyInterface) { }

    /// <summary>
    /// Seeds the built-in mutable <c>TestRunner</c> capability inside a <c>test</c> scope
    /// unless an explicit user implementation or revocation already covers it.
    /// </summary>
    void SeedTestRunner(ISymbolTable symbols) { }

    /// <summary>
    /// Revokes <paramref name="keyInterface"/> from the container and records its closure parts as revoked.
    /// Invokes <paramref name="error"/> if <paramref name="keyInterface"/> is only part of an active composite
    /// or is not present in the container at all.
    /// </summary>
    void TryRevoke(string keyInterface, Action<string> error);
}
