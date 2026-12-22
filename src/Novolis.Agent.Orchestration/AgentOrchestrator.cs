using System.Collections.Concurrent;

namespace Novolis.Agent.Orchestration;

/// <summary>Schedules isolated coding-agent runs and applies deterministic verification gates.</summary>
public sealed class AgentOrchestrator : IAsyncDisposable
{
    private readonly AgentRegistry _registry;
    private readonly IWorktreeManager _worktrees;
    private readonly IGitChangeInspector _changes;
    private readonly IQualityGateRunner _qualityGates;
    private readonly IExecutionJournal _journal;
    private readonly IAsyncDisposable? _journalDisposable;
    private readonly SemaphoreSlim _slots;
    private readonly ConcurrentDictionary<string, AgentRunInfo> _runs = new(StringComparer.OrdinalIgnoreCase);

    public AgentOrchestrator(
        AgentRegistry registry,
        IWorktreeManager? worktrees = null,
        IGitChangeInspector? changes = null,
        IQualityGateRunner? qualityGates = null,
        IExecutionJournal? journal = null,
        OrchestratorOptions? options = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        options ??= new OrchestratorOptions();
        if (options.MaxConcurrentRuns <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.MaxConcurrentRuns));

        var processExecutor = new ProcessCommandExecutor();
        _worktrees = worktrees ?? new GitWorktreeManager(processExecutor);
        _changes = changes ?? new GitChangeInspector(processExecutor);
        _qualityGates = qualityGates ?? new QualityGateRunner(processExecutor);
        _journal = journal ?? new JsonlExecutionJournal(options.StateDirectory);
        _journalDisposable = _journal as IAsyncDisposable;
        _slots = new SemaphoreSlim(options.MaxConcurrentRuns, options.MaxConcurrentRuns);
    }

    public AgentRunSnapshot Dispatch(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (string.IsNullOrWhiteSpace(task.Id))
            throw new ArgumentException("A task id is required.", nameof(task));
        if (string.IsNullOrWhiteSpace(task.Prompt))
            throw new ArgumentException("A task prompt is required.", nameof(task));
        if (string.IsNullOrWhiteSpace(task.RepositoryPath))
            throw new ArgumentException("A repository path is required.", nameof(task));
        if (task.Timeout <= TimeSpan.Zero && task.Timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(task), "The task timeout must be positive or infinite.");

        _registry.GetRequired(task.Provider);
        var run = new AgentRunInfo(task);
        if (!_runs.TryAdd(task.Id, run))
            throw new InvalidOperationException($"A run with task id '{task.Id}' already exists.");

        run.Execution = Task.Run(() => ExecuteCoreAsync(run));
        return run.ToSnapshot();
    }

    public AgentRunSnapshot? Get(string taskId) =>
        _runs.TryGetValue(taskId, out var run) ? run.ToSnapshot() : null;

    public IReadOnlyList<AgentRunSnapshot> List() =>
        _runs.Values
            .OrderByDescending(run => run.CreatedAt)
            .Select(run => run.ToSnapshot())
            .ToArray();

    public bool Cancel(string taskId)
    {
        if (!_runs.TryGetValue(taskId, out var run))
            return false;

        try
        {
            run.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A completed run is already cancelled from the scheduler's perspective.
        }
        return true;
    }

    public async Task<AgentRunSnapshot> WaitAsync(
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var run = GetRequired(taskId);
        if (run.Execution is not null)
            await run.Execution.WaitAsync(cancellationToken).ConfigureAwait(false);
        return run.ToSnapshot();
    }

    public async Task<GitChangeSet> InspectChangesAsync(
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var run = GetRequired(taskId);
        var path = run.ToSnapshot().WorktreePath
                   ?? throw new InvalidOperationException($"Run '{taskId}' has no worktree yet.");
        var changes = await _changes.InspectAsync(path, cancellationToken).ConfigureAwait(false);
        lock (run.Sync)
            run.Changes = changes;
        return changes;
    }

    public async Task<IReadOnlyList<QualityGateResult>> RunQualityGatesAsync(
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var run = GetRequired(taskId);
        var snapshot = run.ToSnapshot();
        if (snapshot.Status is AgentRunStatus.Queued or AgentRunStatus.Running)
            throw new InvalidOperationException($"Run '{taskId}' has not finished its agent phase.");
        if (snapshot.WorktreePath is null)
            throw new InvalidOperationException($"Run '{taskId}' has no worktree.");

        var results = await ExecuteQualityGatesAsync(run, snapshot.WorktreePath, cancellationToken).ConfigureAwait(false);
        await TryJournalAsync(run.TaskId, results).ConfigureAwait(false);
        var allPassed = results.Count == run.Definition.QualityGates.Count && results.All(result => result.Succeeded);
        lock (run.Sync)
        {
            run.Status = allPassed && run.AgentExitCode == 0
                ? AgentRunStatus.Succeeded
                : AgentRunStatus.Failed;
            if (!allPassed)
                run.Error = "One or more quality gates failed.";
        }
        return results;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var run in _runs.Values)
        {
            try
            {
                run.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A caller may have already disposed a completed run's token.
            }
        }

        var executions = _runs.Values
            .Select(run => run.Execution)
            .Where(task => task is not null)
            .Cast<Task>()
            .ToArray();
        try
        {
            await Task.WhenAll(executions).ConfigureAwait(false);
        }
        catch
        {
            // Individual run state contains the failure or cancellation.
        }

        foreach (var run in _runs.Values)
            run.Cancellation.Dispose();

        _slots.Dispose();
        if (_journalDisposable is not null)
            await _journalDisposable.DisposeAsync().ConfigureAwait(false);
    }

    private async Task ExecuteCoreAsync(AgentRunInfo run)
    {
        var task = run.Definition;
        WorktreeHandle? worktree = null;
        var slotAcquired = false;
        try
        {
            await _slots.WaitAsync(run.Cancellation.Token).ConfigureAwait(false);
            slotAcquired = true;
            SetStatus(run, AgentRunStatus.Running, started: DateTimeOffset.UtcNow);
            await TryJournalAsync(run.TaskId, new { status = AgentRunStatus.Running }).ConfigureAwait(false);

            worktree = await _worktrees.CreateAsync(task, run.Cancellation.Token).ConfigureAwait(false);
            lock (run.Sync)
                run.WorktreePath = worktree.Path;

            var effectiveTask = task with { WorkingDirectory = worktree.Path };
            var agent = _registry.GetRequired(task.Provider);
            var agentSucceeded = false;
            await foreach (var evt in agent.ExecuteAsync(effectiveTask, run.Cancellation.Token).ConfigureAwait(false))
            {
                Apply(run, evt);
                await TryJournalAsync(run.TaskId, evt).ConfigureAwait(false);
                if (evt.Kind == AgentEventKind.Completed)
                    agentSucceeded = evt.Succeeded;
            }

            if (!agentSucceeded)
            {
                SetFailure(run, "The coding agent did not complete successfully.");
                return;
            }

            var gates = await ExecuteQualityGatesAsync(run, worktree.Path, run.Cancellation.Token).ConfigureAwait(false);
            var allGatesPassed = gates.All(gate => gate.Succeeded);
            if (!allGatesPassed)
            {
                SetFailure(run, "One or more quality gates failed.");
                return;
            }

            var changes = await _changes.InspectAsync(worktree.Path, run.Cancellation.Token).ConfigureAwait(false);
            lock (run.Sync)
            {
                run.Changes = changes;
                run.Status = AgentRunStatus.Succeeded;
            }
            await TryJournalAsync(run.TaskId, new { status = AgentRunStatus.Succeeded, changes }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
        {
            SetFailure(run, "The run was cancelled.", AgentRunStatus.Cancelled);
        }
        catch (Exception ex)
        {
            SetFailure(run, ex.Message);
            await TryJournalAsync(run.TaskId, new { status = AgentRunStatus.Failed, error = ex.ToString() }).ConfigureAwait(false);
        }
        finally
        {
            if (worktree is not null && worktree.IsManaged && !worktree.Keep)
            {
                try
                {
                    await _worktrees.RemoveAsync(worktree, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    SetFailure(run, $"Worktree cleanup failed: {ex.Message}");
                }
            }

            lock (run.Sync)
                run.CompletedAt = DateTimeOffset.UtcNow;
            if (slotAcquired)
                _slots.Release();
        }
    }

    private async Task<IReadOnlyList<QualityGateResult>> ExecuteQualityGatesAsync(
        AgentRunInfo run,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        var gates = run.Definition.QualityGates;
        if (gates.Count == 0)
            return [];

        lock (run.Sync)
            run.Status = AgentRunStatus.QualityGates;

        var results = new List<QualityGateResult>(gates.Count);
        foreach (var gate in gates)
        {
            var result = await _qualityGates.RunAsync(gate, worktreePath, cancellationToken).ConfigureAwait(false);
            lock (run.Sync)
                run.QualityGates.Add(result);
            results.Add(result);
            await TryJournalAsync(run.TaskId, result).ConfigureAwait(false);
            if (!result.Succeeded)
                break;
        }

        return results;
    }

    private static void Apply(AgentRunInfo run, AgentEvent evt)
    {
        run.AppendOutput(evt.Text);
        lock (run.Sync)
        {
            if (evt.ExitCode is not null)
                run.AgentExitCode = evt.ExitCode;
            if (evt.Kind == AgentEventKind.Failed && !string.IsNullOrWhiteSpace(evt.Text))
                run.Error = evt.Text;
        }
    }

    private async Task TryJournalAsync(string taskId, object entry)
    {
        try
        {
            await _journal.AppendAsync(taskId, entry).ConfigureAwait(false);
        }
        catch
        {
            // Journal failure must not destroy the authoritative run state.
        }
    }

    private AgentRunInfo GetRequired(string taskId) =>
        _runs.TryGetValue(taskId, out var run)
            ? run
            : throw new KeyNotFoundException($"No run exists for task id '{taskId}'.");

    private static void SetStatus(AgentRunInfo run, AgentRunStatus status, DateTimeOffset? started = null)
    {
        lock (run.Sync)
        {
            run.Status = status;
            if (started is not null)
                run.StartedAt = started;
        }
    }

    private static void SetFailure(
        AgentRunInfo run,
        string message,
        AgentRunStatus status = AgentRunStatus.Failed)
    {
        lock (run.Sync)
        {
            run.Status = status;
            run.Error = message;
        }
    }
}
