namespace FF.AgentCollaboration.Domain;

internal sealed record WorkbenchPaths(string? Archive_root = null, string? Handoffs = null, string? Data_dir = null);
internal sealed record InitializeWorkbench(string? Archive_root = null, string? Handoffs = null, string? Data_dir = null, string? NodeName = null);
