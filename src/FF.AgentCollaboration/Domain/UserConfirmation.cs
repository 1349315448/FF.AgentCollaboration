namespace FF.AgentCollaboration.Domain;

internal sealed record UserConfirmationRequest(string? Kind, string? Title, string? Summary,
    string? Details = null, string? ConfirmLabel = null, string? RejectLabel = null,
    string? Command = null, string? WorkingDirectory = null, string? RiskNote = null,
    string? PayloadPath = null, string? ExpectedSha256 = null, string? Version = null,
    string? KeyName = null, string? PublicKeyPath = null, string? TrustAnchorSha256 = null);

internal sealed record UserConfirmation(string Id, string Topic, string Requester, string Name, string Project,
    UserConfirmationRequest Request, string Status, UserConfirmationResult? Result, bool CanDecide = false);

internal sealed record UserConfirmationResult(string Summary, int? ExitCode = null, string? Output = null,
    string? ManifestPath = null, string? ManifestSha256 = null);

internal sealed record UserConfirmationDecision(string? Decision);
