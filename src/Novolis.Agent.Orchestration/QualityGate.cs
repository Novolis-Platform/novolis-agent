namespace Novolis.Agent.Orchestration;

/// <summary>A deterministic command that must pass after an agent run.</summary>
public sealed record QualityGate
{
    public required string Name { get; init; }

    public required string Command { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}
