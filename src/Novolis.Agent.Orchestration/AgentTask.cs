namespace Novolis.Agent.Orchestration;

/// <summary>A provider-neutral implementation task executed in an isolated repository directory.</summary>
public sealed record AgentTask
{
    public required string Id { get; init; }

    public required string Prompt { get; init; }

    public required string RepositoryPath { get; init; }

    public string Provider { get; init; } = "cursor";

    public string? Model { get; init; }

    /// <summary>Set by the orchestrator after worktree creation; providers should use it as their cwd.</summary>
    public string? WorkingDirectory { get; init; }

    public bool UseWorktree { get; init; } = true;

    /// <summary>Overlay tracked and non-ignored untracked changes from the repository into the generated worktree.</summary>
    public bool IncludeDirtyChanges { get; init; }

    /// <summary>Keep the generated worktree so a reviewer can inspect or promote its changes.</summary>
    public bool KeepWorktree { get; init; } = true;

    /// <summary>Opt in to provider flags that automatically approve tool execution.</summary>
    public bool AutoApprove { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);

    public string? WorktreeRoot { get; init; }

    public IReadOnlyList<QualityGate> QualityGates { get; init; } = [];

    public IReadOnlyDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
