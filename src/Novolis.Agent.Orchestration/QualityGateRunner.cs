using System.Diagnostics;
using System.Text;

namespace Novolis.Agent.Orchestration;

public sealed class QualityGateRunner : IQualityGateRunner
{
    private readonly ICommandExecutor _executor;

    public QualityGateRunner(ICommandExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public async Task<QualityGateResult> RunAsync(
        QualityGate gate,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gate);
        var stopwatch = Stopwatch.StartNew();
        var output = new StringBuilder();
        var exitCode = 127;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (gate.Timeout > TimeSpan.Zero && gate.Timeout != Timeout.InfiniteTimeSpan)
            timeout.CancelAfter(gate.Timeout);

        try
        {
            await foreach (var item in _executor.ExecuteAsync(
                               new CommandSpec
                               {
                                   FileName = gate.Command,
                                   Arguments = gate.Arguments,
                                   WorkingDirectory = workingDirectory,
                               },
                               timeout.Token)
                               .ConfigureAwait(false))
            {
                if (item.Text is not null)
                    output.AppendLine(item.Text);
                if (item.Kind == CommandOutputKind.Exited)
                    exitCode = item.ExitCode ?? 127;
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            output.AppendLine("Quality gate timed out or was cancelled.");
        }

        stopwatch.Stop();
        return new QualityGateResult
        {
            Name = gate.Name,
            Succeeded = exitCode == 0 && !timeout.IsCancellationRequested,
            ExitCode = exitCode,
            Output = output.ToString().Trim(),
            Duration = stopwatch.Elapsed,
        };
    }
}
