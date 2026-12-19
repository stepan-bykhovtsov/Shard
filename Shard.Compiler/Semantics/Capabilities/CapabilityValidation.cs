using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Semantics.Capabilities;

/// <summary>
/// Shared boundary validation for capability interface targets across <c>use</c>, <c>revoke</c>,
/// <c>with</c>, and <c>uses</c> clauses.
/// </summary>
internal static class CapabilityValidation
{
    public static bool TryValidateInterface(
        ISymbolTable symbols,
        string interfaceName,
        string libraryError,
        string unknownError,
        IDiagnosticSink diagnostics)
    {
        if (symbols.Interfaces.TryGetValue(interfaceName, out var iface))
        {
            if (iface.IsLibrary)
            {
                diagnostics.Error(libraryError);
                return false;
            }
            return true;
        }

        if (symbols.IsLibrary(interfaceName))
        {
            diagnostics.Error(libraryError);
            return false;
        }

        diagnostics.Error(unknownError);
        return false;
    }
}
