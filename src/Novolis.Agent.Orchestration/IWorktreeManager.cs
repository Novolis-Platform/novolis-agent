namespace Novolis.Agent.Orchestration;

public interface IWorktreeManager
{
    Task<WorktreeHandle> CreateAsync(AgentTask task, CancellationToken cancellationToken = default);

    Task RemoveAsync(WorktreeHandle worktree, CancellationToken cancellationToken = default);
}
