namespace Novolis.Agent.Orchestration;

public interface ICommandExecutor
{
    IAsyncEnumerable<CommandOutput> ExecuteAsync(
        CommandSpec command,
        CancellationToken cancellationToken = default);
}
