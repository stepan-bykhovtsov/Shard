using System.Text;
using Shard.Compiler.Pipeline;

namespace Shard.Compiler.CodeGen;

/// <summary>
/// Per-emission mutable state for a single <see cref="ICodeEmitter.Emit"/> pass,
/// keeping emitter services themselves stateless and thread-safe.
/// </summary>
public sealed class EmissionContext(CompileMode mode = CompileMode.Run)
{
    private int _tempCounter;
    private int _anonCounter;

    public CompileMode Mode { get; } = mode;
    public StringBuilder AnonymousClasses { get; } = new();

    public string NextTempVar(string prefix) => $"__{prefix}_{_tempCounter++}";

    public string NextCapabilityVar() => NextTempVar("cap");

    public string NextAnonymousClassName() => $"__AnonImpl_{_anonCounter++}";
}
