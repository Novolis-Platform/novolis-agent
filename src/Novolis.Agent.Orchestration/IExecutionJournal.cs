namespace Novolis.Agent.Orchestration;

public interface IExecutionJournal
{
    Task AppendAsync(string taskId, object entry, CancellationToken cancellationToken = default);
}
