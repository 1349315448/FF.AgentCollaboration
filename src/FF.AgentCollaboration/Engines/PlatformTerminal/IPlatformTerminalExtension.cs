namespace FF.AgentCollaboration.Engines;

internal interface IPlatformTerminalExtension
{
    Task<ITerminalBalance?> FetchBalance(string project,CancellationToken ct);
}

internal interface ITerminalBalance
{
    string Currency { get; }
    decimal Total { get; }
    bool Available { get; }
    string Summary { get; }
    string Money(decimal value);
}
