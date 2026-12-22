namespace Novolis.Agent.Orchestration;

public sealed record WorktreeHandle
{
    public required string RepositoryPath { get; init; }

    public required string Path { get; init; }

    public bool IsManaged { get; init; }

    public bool Keep { get; init; } = true;
}
