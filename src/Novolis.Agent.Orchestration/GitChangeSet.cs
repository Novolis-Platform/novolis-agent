namespace Novolis.Agent.Orchestration;

public sealed record GitChangeSet
{
    public required string WorktreePath { get; init; }

    public string Branch { get; init; } = "";

    public string Status { get; init; } = "";

    public string DiffStat { get; init; } = "";

    public IReadOnlyList<string> Files { get; init; } = [];

    public bool HasChanges => Files.Count > 0;
}
