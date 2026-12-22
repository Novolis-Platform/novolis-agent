using System.Text.Json.Serialization;

namespace Novolis.Agent.Orchestration;

public sealed class AgentRunInfo
{
    private readonly object _sync = new();

    internal AgentRunInfo(AgentTask task)
    {
        Definition = task;
        TaskId = task.Id;
        Provider = task.Provider;
        RepositoryPath = task.RepositoryPath;
        CreatedAt = DateTimeOffset.UtcNow;
        Cancellation = new CancellationTokenSource();
    }

    public string TaskId { get; }

    [JsonIgnore]
    internal AgentTask Definition { get; }

    public string Provider { get; }

    public string RepositoryPath { get; }

    public AgentRunStatus Status { get; internal set; } = AgentRunStatus.Queued;

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset? StartedAt { get; internal set; }

    public DateTimeOffset? CompletedAt { get; internal set; }

    public string? WorktreePath { get; internal set; }

    public string? LastOutput { get; internal set; }

    public string? Error { get; internal set; }

    public int? AgentExitCode { get; internal set; }

    public GitChangeSet? Changes { get; internal set; }

    public List<QualityGateResult> QualityGates { get; } = [];

    [JsonIgnore]
    internal CancellationTokenSource Cancellation { get; }

    [JsonIgnore]
    internal Task? Execution { get; set; }

    internal object Sync => _sync;

    public AgentRunSnapshot ToSnapshot()
    {
        lock (_sync)
        {
            return new AgentRunSnapshot
            {
                TaskId = TaskId,
                Provider = Provider,
                RepositoryPath = RepositoryPath,
                Status = Status,
                CreatedAt = CreatedAt,
                StartedAt = StartedAt,
                CompletedAt = CompletedAt,
                WorktreePath = WorktreePath,
                LastOutput = LastOutput,
                Error = Error,
                AgentExitCode = AgentExitCode,
                Changes = Changes,
                QualityGates = QualityGates.ToArray(),
            };
        }
    }

    internal void AppendOutput(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        lock (_sync)
        {
            var combined = string.IsNullOrWhiteSpace(LastOutput)
                ? text
                : LastOutput + Environment.NewLine + text;
            LastOutput = combined.Length <= 8_000 ? combined : combined[^8_000..];
        }
    }
}
