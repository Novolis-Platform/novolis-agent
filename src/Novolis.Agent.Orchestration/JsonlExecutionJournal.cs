using System.Text.Json;

namespace Novolis.Agent.Orchestration;

public sealed class JsonlExecutionJournal : IExecutionJournal, IAsyncDisposable
{
    private readonly string _path;
    private readonly SemaphoreSlim _write = new(1, 1);

    public JsonlExecutionJournal(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        Directory.CreateDirectory(stateDirectory);
        _path = System.IO.Path.Combine(stateDirectory, "execution.jsonl");
    }

    public string Path => _path;

    public async Task AppendAsync(
        string taskId,
        object entry,
        CancellationToken cancellationToken = default)
    {
        var line = JsonSerializer.Serialize(
            new
            {
                timestamp = DateTimeOffset.UtcNow,
                taskId,
                entry,
            });

        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(_path, line + Environment.NewLine, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        _write.Dispose();
        return ValueTask.CompletedTask;
    }
}
