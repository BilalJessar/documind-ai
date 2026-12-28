namespace DocuMind.Domain.Entities;

public sealed class BrowserSession
{
    public required string IdHash { get; init; }
    public required Guid DeveloperId { get; init; }
    public required string Role { get; init; }
    public required string CredentialHash { get; init; }
    public required DateTime ExpiresAtUtc { get; set; }
}
