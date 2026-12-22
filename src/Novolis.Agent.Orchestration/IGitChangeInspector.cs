namespace Novolis.Agent.Orchestration;

public interface IGitChangeInspector
{
    Task<GitChangeSet> InspectAsync(string worktreePath, CancellationToken cancellationToken = default);
}
