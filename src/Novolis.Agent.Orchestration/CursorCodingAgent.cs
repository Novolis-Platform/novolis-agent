using System.Runtime.CompilerServices;

namespace Novolis.Agent.Orchestration;

public sealed class CursorCodingAgent : ICodingAgent
{
    private readonly ICommandExecutor _executor;
    private readonly CursorCodingAgentOptions _options;

    public CursorCodingAgent(
        ICommandExecutor executor,
        CursorCodingAgentOptions? options = null)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _options = options ?? new CursorCodingAgentOptions();
    }

    public string ProviderId => "cursor";

    public async IAsyncEnumerable<AgentEvent> ExecuteAsync(
        AgentTask task,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);

        var workingDirectory = task.WorkingDirectory ?? task.RepositoryPath;
        var arguments = BuildArguments(task);
        var command = new CommandSpec
        {
            FileName = _options.Executable,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            Environment = task.Environment,
        };

        yield return NewEvent(task, AgentEventKind.Started, $"Started Cursor in {workingDirectory}.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (task.Timeout > TimeSpan.Zero && task.Timeout != Timeout.InfiniteTimeSpan)
            timeout.CancelAfter(task.Timeout);

        var exitCode = 127;
        var failedToStart = false;
        await foreach (var output in _executor.ExecuteAsync(command, timeout.Token).ConfigureAwait(false))
        {
            if (output.Kind == CommandOutputKind.Exited)
            {
                exitCode = output.ExitCode ?? 127;
                continue;
            }

            if (output.Kind == CommandOutputKind.Failed)
            {
                failedToStart = true;
                yield return NewEvent(task, AgentEventKind.Failed, output.Text, isError: true, raw: output.Text);
                continue;
            }

            if (output.Kind == CommandOutputKind.StandardError)
            {
                yield return NewEvent(task, AgentEventKind.Output, output.Text, isError: true, raw: output.Text);
                continue;
            }

            var parsed = CursorOutputParser.Parse(output.Text ?? "");
            yield return NewEvent(
                task,
                AgentEventKind.Output,
                parsed.Text ?? parsed.Raw,
                raw: parsed.Raw);
        }

        var succeeded = !failedToStart && exitCode == 0;
        yield return NewEvent(
            task,
            succeeded ? AgentEventKind.Completed : AgentEventKind.Failed,
            succeeded ? "Cursor completed." : $"Cursor exited with code {exitCode}.",
            succeeded: succeeded,
            isError: !succeeded,
            exitCode: exitCode);
    }

    private IReadOnlyList<string> BuildArguments(AgentTask task)
    {
        var arguments = new List<string>(_options.PrefixArguments);
        if (_options.UsePrintFlag)
        {
            arguments.Add("--print");
            arguments.Add("--output-format");
            arguments.Add(_options.OutputFormat);
        }

        if (!string.IsNullOrWhiteSpace(task.Model))
        {
            arguments.Add("--model");
            arguments.Add(task.Model);
        }

        if (task.AutoApprove)
        {
            if (!string.IsNullOrWhiteSpace(_options.TrustArgument))
                arguments.Add(_options.TrustArgument);
            if (!string.IsNullOrWhiteSpace(_options.AutoApproveArgument))
                arguments.Add(_options.AutoApproveArgument);
        }

        arguments.Add(task.Prompt);
        return arguments;
    }

    private static AgentEvent NewEvent(
        AgentTask task,
        AgentEventKind kind,
        string? text,
        bool isError = false,
        bool succeeded = false,
        int? exitCode = null,
        string? raw = null) => new()
    {
        TaskId = task.Id,
        Provider = "cursor",
        Kind = kind,
        Text = text,
        IsError = isError,
        Succeeded = succeeded,
        ExitCode = exitCode,
        Raw = raw,
    };
}
