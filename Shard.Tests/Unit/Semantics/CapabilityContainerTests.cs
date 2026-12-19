using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Tests.Unit.Semantics;

public sealed class CapabilityContainerTests
{
    private static ISymbolTable CreateConsoleSymbols()
    {
        var tokens = new ShardLexer("""
            interface ConsoleInput { fun readLine() -> string }
            interface ConsoleOutput { fun writeLine(string s) -> void }
            interface Console : ConsoleInput, ConsoleOutput
            interface Clock { fun now() -> int }
            """, "caps.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("caps.shard");
        var table = new SymbolTable();
        table.Register(unit);
        return table;
    }

    [Fact]
    public void TryUse_CompositeProvidesParts_AndRejectsOverlappingUse()
    {
        var symbols = CreateConsoleSymbols();
        ICapabilityContainer container = new CapabilityContainer();
        var errors = new List<string>();
        var warnings = new List<string>();

        container.TryUse(symbols, "Console", errors.Add, warnings.Add);
        Assert.Empty(errors);
        Assert.NotNull(container.FindProvider("ConsoleOutput"));
        Assert.NotNull(container.FindProvider("ConsoleInput"));

        container.TryUse(symbols, "ConsoleOutput", errors.Add, warnings.Add);
        Assert.Single(errors);
        Assert.Contains("already provided by composite 'Console'", errors[0]);
    }

    [Fact]
    public void TryUse_ExactKeyInSameBlock_WarnsOnlyWhenUnread()
    {
        var symbols = CreateConsoleSymbols();
        ICapabilityContainer container = new CapabilityContainer();
        var errors = new List<string>();
        var warnings = new List<string>();

        container.TryUse(symbols, "Clock", errors.Add, warnings.Add);
        container.TryUse(symbols, "Clock", errors.Add, warnings.Add);
        Assert.Single(warnings);

        warnings.Clear();
        var clockProvider = container.FindProvider("Clock");
        Assert.NotNull(clockProvider);
        clockProvider.WasRead = true;
        container.TryUse(symbols, "Clock", errors.Add, warnings.Add);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Fork_IsolatesChildMutations_AndOuterReplacementsDoNotWarn()
    {
        var symbols = CreateConsoleSymbols();
        ICapabilityContainer parent = new CapabilityContainer();
        var errors = new List<string>();
        var warnings = new List<string>();

        parent.TryUse(symbols, "Clock", errors.Add, warnings.Add);
        var child = parent.Fork();

        child.TryUse(symbols, "Clock", errors.Add, warnings.Add);
        Assert.Empty(warnings);

        child.TryRevoke("Clock", errors.Add);
        Assert.Empty(errors);
        Assert.True(child.WasRevoked("Clock"));
        Assert.Null(child.FindProvider("Clock"));

        Assert.False(parent.WasRevoked("Clock"));
        Assert.NotNull(parent.FindProvider("Clock"));
    }

    [Fact]
    public void TryRevoke_RejectsSubPartOfComposite_AndMissingCapability()
    {
        var symbols = CreateConsoleSymbols();
        ICapabilityContainer container = new CapabilityContainer();
        var errors = new List<string>();

        container.TryRevoke("Clock", errors.Add);
        Assert.Single(errors);

        errors.Clear();
        container.TryUse(symbols, "Console", errors.Add, _ => { });
        container.TryRevoke("ConsoleOutput", errors.Add);
        Assert.Single(errors);
        Assert.Contains("part of composite 'Console'", errors[0]);
    }
}
