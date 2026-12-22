namespace Novolis.Agent.Orchestration;

/// <summary>Provider-neutral contract implemented by Cursor, Codex, Claude, or another coding agent.</summary>
public interface ICodingAgent
{
    string ProviderId { get; }

    IAsyncEnumerable<AgentEvent> ExecuteAsync(
        AgentTask task,
        CancellationToken cancellationToken = default);
}
