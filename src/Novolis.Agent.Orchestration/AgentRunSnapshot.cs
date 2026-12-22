namespace Novolis.Agent.Orchestration;

public sealed record AgentRunSnapshot
{
    public required string TaskId { get; init; }

    public required string Provider { get; init; }

    public required string RepositoryPath { get; init; }

    public AgentRunStatus Status { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public string? WorktreePath { get; init; }

    public string? LastOutput { get; init; }

    public string? Error { get; init; }

    public int? AgentExitCode { get; init; }

    public GitChangeSet? Changes { get; init; }

    public IReadOnlyList<QualityGateResult> QualityGates { get; init; } = [];
}
