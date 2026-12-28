namespace DocuMind.Domain.Entities;

public sealed class Developer
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public required string OwnerTokenHash { get; init; }
}

public sealed class DeveloperKey
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid DeveloperId { get; init; }
    public required string Name { get; init; }
    public required string TokenHash { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime? RevokedAtUtc { get; set; }
}

public sealed class DailyUsage
{
    public Guid DeveloperId { get; init; }
    public DateOnly Day { get; init; }
    public int Requests { get; init; }
}

public sealed class SignupCount
{
    public DateOnly Day { get; init; }
    public required string ClientHash { get; init; }
    public int Count { get; set; }
}
