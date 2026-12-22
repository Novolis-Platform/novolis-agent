using System.Text.Json;
using Novolis.Agent.Core;
using Novolis.Agent.Surface;

namespace Novolis.Agent.Orchestration;

/// <summary>Agent Surface host that exposes the orchestrator as MCP tools and agent commands.</summary>
public sealed class OrchestratorAgentHost : IOrchestratorAgentSurface
{
    private readonly AgentOrchestrator _orchestrator;
    private readonly AgentSurfaceDefinition _definition;
    private long _sequence;

    public OrchestratorAgentHost(AgentOrchestrator orchestrator)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _definition = AgentSurfaceDefinition.From<IOrchestratorAgentSurface>();
    }

    public AgentSurfaceDefinition Definition => _definition;

    public AgentHello Hello() => _definition.BuildHello(
        appId: "novolis-orchestrator",
        appTitle: "Novolis Agent Orchestrator");

    public AgentSnapshot Snapshot()
    {
        var runs = _orchestrator.List();
        var counts = runs
            .GroupBy(run => run.Status)
            .ToDictionary(
                group => group.Key.ToString().ToLowerInvariant(),
                group => group.Count().ToString(),
                StringComparer.Ordinal);
        var status = new Dictionary<string, string>(counts, StringComparer.Ordinal)
        {
            ["providers"] = "cursor",
            ["total"] = runs.Count.ToString(),
        };

        return new AgentSnapshot
        {
            Sequence = Interlocked.Read(ref _sequence),
            PauseReason = "Running",
            StatusLines = status,
            Actions = Actions().Actions,
            StateRevision = Interlocked.Read(ref _sequence),
            MetadataVersion = AgentMetadata.Version,
        };
    }

    public AgentActionsResponse Actions() => _definition.BuildActions();

    public AgentCommandResult Execute(AgentCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        AgentCommandResult result;
        try
        {
            result = command.ActionId switch
            {
                "list_pending_tasks" => ListPending(command),
                "dispatch_task" => Dispatch(command),
                "get_agent_status" => GetStatus(command),
                "inspect_changes" => InspectChanges(command),
                "run_quality_gates" => RunQualityGates(command),
                "cancel_task" => Cancel(command),
                _ => Failure(command, $"Unknown orchestrator action '{command.ActionId}'."),
            };
        }
        catch (Exception ex)
        {
            result = Failure(command, ex.Message);
        }

        ActionResult?.Invoke(new AgentActionResultEvent
        {
            Sequence = result.Sequence,
            ActionId = result.ActionId,
            Ok = result.Ok,
            Message = result.Message,
            ErrorCode = result.ErrorCode,
            CorrelationId = result.CorrelationId,
            Snapshot = Snapshot(),
            ResourceId = result.ActionId,
            Severity = result.Ok ? AgentSeverity.Info : AgentSeverity.Warning,
        });
        Changed?.Invoke(new AgentChangedEvent
        {
            Sequence = result.Sequence,
            Reason = result.Ok ? result.ActionId : $"{result.ActionId}:failed",
            Snapshot = Snapshot(),
            Severity = result.Ok ? AgentSeverity.Info : AgentSeverity.Warning,
            ResourceId = result.ActionId,
        });
        return result;
    }

    public AgentCommandResult Continue() => Success(
        new AgentCommand { ActionId = AgentActionIds.Continue },
        new { ok = true, message = "No decision gate is configured for the orchestrator." });

    public void Subscribe()
    {
    }

#pragma warning disable CS0067
    public event Action<AgentDecisionEvent>? Decision;
#pragma warning restore CS0067

    public event Action<AgentChangedEvent>? Changed;

    public event Action<AgentActionResultEvent>? ActionResult;

    private AgentCommandResult ListPending(AgentCommand command)
    {
        var pending = _orchestrator.List()
            .Where(run => run.Status is AgentRunStatus.Queued or AgentRunStatus.Running or AgentRunStatus.QualityGates)
            .ToArray();
        return Success(command, pending);
    }

    private AgentCommandResult Dispatch(AgentCommand command)
    {
        var prompt = Required(command, "prompt");
        var repositoryPath = Required(command, "repositoryPath");
        var task = new AgentTask
        {
            Id = Optional(command, "taskId") ?? $"cursor-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..30],
            Prompt = prompt,
            RepositoryPath = repositoryPath,
            Provider = Optional(command, "provider") ?? "cursor",
            Model = Optional(command, "model"),
            WorktreeRoot = Optional(command, "worktreeRoot"),
            UseWorktree = OptionalBool(command, "useWorktree") ?? true,
            IncludeDirtyChanges = OptionalBool(command, "includeDirtyChanges") ?? false,
            KeepWorktree = OptionalBool(command, "keepWorktree") ?? true,
            AutoApprove = OptionalBool(command, "autoApprove") ?? false,
            Timeout = TimeSpan.FromSeconds(OptionalInt(command, "timeoutSeconds") ?? 1800),
            QualityGates = ParseQualityGates(Optional(command, "qualityGatesJson")),
        };
        return Success(command, _orchestrator.Dispatch(task));
    }

    private AgentCommandResult GetStatus(AgentCommand command)
    {
        var taskId = Optional(command, "taskId");
        return taskId is null
            ? Success(command, _orchestrator.List())
            : _orchestrator.Get(taskId) is { } run
                ? Success(command, run)
                : Failure(command, $"No run exists for task id '{taskId}'.");
    }

    private AgentCommandResult InspectChanges(AgentCommand command)
    {
        var taskId = Required(command, "taskId");
        return Success(command, _orchestrator.InspectChangesAsync(taskId).GetAwaiter().GetResult());
    }

    private AgentCommandResult RunQualityGates(AgentCommand command)
    {
        var taskId = Required(command, "taskId");
        return Success(command, _orchestrator.RunQualityGatesAsync(taskId).GetAwaiter().GetResult());
    }

    private AgentCommandResult Cancel(AgentCommand command)
    {
        var taskId = Required(command, "taskId");
        return _orchestrator.Cancel(taskId)
            ? Success(command, new { taskId, cancelled = true })
            : Failure(command, $"No run exists for task id '{taskId}'.");
    }

    private AgentCommandResult Success(AgentCommand command, object payload) => new()
    {
        Sequence = Interlocked.Increment(ref _sequence),
        Ok = true,
        ActionId = command.ActionId,
        Message = JsonSerializer.Serialize(payload, AgentJson.Options),
        CorrelationId = command.CorrelationId,
        Snapshot = Snapshot(),
    };

    private AgentCommandResult Failure(AgentCommand command, string message) => new()
    {
        Sequence = Interlocked.Increment(ref _sequence),
        Ok = false,
        ActionId = command.ActionId,
        Message = message,
        ErrorCode = "orchestrator.error",
        CorrelationId = command.CorrelationId,
        Snapshot = Snapshot(),
    };

    private static string Required(AgentCommand command, string key) =>
        Optional(command, key) is { Length: > 0 } value
            ? value
            : throw new ArgumentException($"Missing required parameter '{key}'.");

    private static string? Optional(AgentCommand command, string key) =>
        command.Params.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static bool? OptionalBool(AgentCommand command, string key)
    {
        var value = Optional(command, key);
        return value is not null && bool.TryParse(value, out var parsed) ? parsed : null;
    }

    private static int? OptionalInt(AgentCommand command, string key)
    {
        var value = Optional(command, key);
        return value is not null && int.TryParse(value, out var parsed) ? parsed : null;
    }

    private static IReadOnlyList<QualityGate> ParseQualityGates(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var gates = JsonSerializer.Deserialize<QualityGate[]>(raw, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        });
        return gates ?? [];
    }
}
