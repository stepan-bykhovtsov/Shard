namespace Shard.Compiler.Semantics;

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
        if (symbols.IsLibrary(interfaceName))
        {
            diagnostics.Error(libraryError);
            return false;
        }

        if (!symbols.Interfaces.ContainsKey(interfaceName))
        {
            diagnostics.Error(unknownError);
            return false;
        }

        return true;
    }
}
