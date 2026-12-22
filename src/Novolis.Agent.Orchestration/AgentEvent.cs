namespace Novolis.Agent.Orchestration;

/// <summary>Provider-neutral progress emitted by a coding-agent process.</summary>
public sealed record AgentEvent
{
    public required string TaskId { get; init; }

    public required string Provider { get; init; }

    public required AgentEventKind Kind { get; init; }

    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    public string? Text { get; init; }

    public string? Raw { get; init; }

    public bool IsError { get; init; }

    public bool Succeeded { get; init; }

    public int? ExitCode { get; init; }
}
