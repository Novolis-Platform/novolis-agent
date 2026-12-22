using System.Runtime.CompilerServices;
using Novolis.Agent.Core;
using Novolis.Agent.Orchestration;

namespace Novolis.Agent.Unit;

public sealed class OrchestrationTests
{
    [Test]
    public async Task Cursor_output_parser_reads_assistant_text_and_result_events()
    {
        var assistant = CursorOutputParser.Parse(
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"implemented\"}]}}");
        var result = CursorOutputParser.Parse("{\"type\":\"result\",\"result\":\"done\"}");

        await Assert.That(assistant.Text).IsEqualTo("implemented");
        await Assert.That(assistant.IsFinal).IsFalse();
        await Assert.That(result.Text).IsEqualTo("done");
        await Assert.That(result.IsFinal).IsTrue();
    }

    [Test]
    public async Task Cursor_agent_emits_events_and_builds_argument_list_without_a_shell()
    {
        var executor = new RecordingExecutor(
            new CommandOutput
            {
                Kind = CommandOutputKind.StandardOutput,
                Text = "{\"type\":\"assistant\",\"text\":\"done\"}",
            },
            new CommandOutput { Kind = CommandOutputKind.Exited, ExitCode = 0 });
        var agent = new CursorCodingAgent(
            executor,
            new CursorCodingAgentOptions
            {
                Executable = "agent",
                PrefixArguments = ["--workspace-mode"],
            });
        var task = new AgentTask
        {
            Id = "cursor-test",
            Prompt = "Do the safe thing",
            RepositoryPath = "C:\\repo",
            WorkingDirectory = "C:\\worktree",
            Model = "composer-test",
            AutoApprove = true,
        };

        var events = new List<AgentEvent>();
        await foreach (var evt in agent.ExecuteAsync(task))
            events.Add(evt);

        await Assert.That(events.Any(evt => evt.Kind == AgentEventKind.Started)).IsTrue();
        await Assert.That(events.Any(evt => evt.Text == "done")).IsTrue();
        await Assert.That(events[^1].Kind).IsEqualTo(AgentEventKind.Completed);
        await Assert.That(events[^1].Succeeded).IsTrue();
        await Assert.That(executor.Commands.Count).IsEqualTo(1);
        await Assert.That(executor.Commands[0].Arguments).Contains("--print");
        await Assert.That(executor.Commands[0].Arguments).Contains("--output-format");
        await Assert.That(executor.Commands[0].Arguments).Contains("--model");
        await Assert.That(executor.Commands[0].Arguments[^1]).IsEqualTo(task.Prompt);
        await Assert.That(executor.Commands[0].WorkingDirectory).IsEqualTo(task.WorkingDirectory);
    }

    [Test]
    public async Task Orchestrator_runs_agent_quality_gate_and_preserves_change_snapshot()
    {
        var registry = new AgentRegistry();
        registry.Register(new FakeAgent());
        var changes = new FakeChanges();
        var gates = new FakeGates();
        var journal = new MemoryJournal();
        await using var orchestrator = new AgentOrchestrator(
            registry,
            new FakeWorktrees(),
            changes,
            gates,
            journal,
            new OrchestratorOptions { MaxConcurrentRuns = 1 });

        var queued = orchestrator.Dispatch(new AgentTask
        {
            Id = "run-1",
            Prompt = "Implement the task",
            RepositoryPath = "C:\\repo",
            Provider = "fake",
            QualityGates =
            [
                new QualityGate { Name = "tests", Command = "dotnet", Arguments = ["test"] },
            ],
        });
        var completed = await orchestrator.WaitAsync(queued.TaskId);

        await Assert.That(completed.Status).IsEqualTo(AgentRunStatus.Succeeded);
        await Assert.That(completed.QualityGates.Count).IsEqualTo(1);
        await Assert.That(completed.QualityGates[0].Succeeded).IsTrue();
        await Assert.That(completed.Changes?.Files).Contains("src/Changed.cs");
        await Assert.That(journal.Entries.Count).IsGreaterThan(0);
        await Assert.That(gates.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task Orchestrator_surface_exposes_typed_actions_and_dispatches()
    {
        var registry = new AgentRegistry();
        registry.Register(new FakeAgent());
        await using var orchestrator = new AgentOrchestrator(
            registry,
            new FakeWorktrees(),
            new FakeChanges(),
            new FakeGates(),
            new MemoryJournal());
        var host = new OrchestratorAgentHost(orchestrator);

        var actions = host.Actions().Actions;
        var dispatch = actions.Single(action => action.Id == "dispatch_task");
        var result = host.Execute(new AgentCommand
        {
            ActionId = "dispatch_task",
            Params = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["prompt"] = "Implement the task",
                ["repositoryPath"] = "C:\\repo",
                ["taskId"] = "surface-run",
                ["provider"] = "fake",
            },
        });

        var completed = await orchestrator.WaitAsync("surface-run");
        await Assert.That(dispatch.Schema).IsNotNull();
        await Assert.That(result.Ok).IsTrue();
        await Assert.That(completed.Status).IsEqualTo(AgentRunStatus.Succeeded);
    }

    private sealed class RecordingExecutor(params CommandOutput[] outputs) : ICommandExecutor
    {
        public List<CommandSpec> Commands { get; } = [];

        public async IAsyncEnumerable<CommandOutput> ExecuteAsync(
            CommandSpec command,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            await Task.Yield();
            foreach (var output in outputs)
                yield return output;
        }
    }

    private sealed class FakeAgent : ICodingAgent
    {
        public string ProviderId => "fake";

        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(
            AgentTask task,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new AgentEvent
            {
                TaskId = task.Id,
                Provider = ProviderId,
                Kind = AgentEventKind.Started,
                Text = "started",
            };
            yield return new AgentEvent
            {
                TaskId = task.Id,
                Provider = ProviderId,
                Kind = AgentEventKind.Completed,
                Succeeded = true,
                ExitCode = 0,
                Text = "complete",
            };
        }
    }

    private sealed class FakeWorktrees : IWorktreeManager
    {
        public Task<WorktreeHandle> CreateAsync(AgentTask task, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorktreeHandle
            {
                RepositoryPath = task.RepositoryPath,
                Path = task.RepositoryPath,
                IsManaged = false,
            });

        public Task RemoveAsync(WorktreeHandle worktree, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeChanges : IGitChangeInspector
    {
        public Task<GitChangeSet> InspectAsync(string worktreePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GitChangeSet
            {
                WorktreePath = worktreePath,
                Branch = "HEAD",
                Files = ["src/Changed.cs"],
            });
    }

    private sealed class FakeGates : IQualityGateRunner
    {
        public int Calls { get; private set; }

        public Task<QualityGateResult> RunAsync(
            QualityGate gate,
            string workingDirectory,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new QualityGateResult
            {
                Name = gate.Name,
                Succeeded = true,
                ExitCode = 0,
            });
        }
    }

    private sealed class MemoryJournal : IExecutionJournal
    {
        public List<object> Entries { get; } = [];

        public Task AppendAsync(string taskId, object entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(new { taskId, entry });
            return Task.CompletedTask;
        }
    }
}
