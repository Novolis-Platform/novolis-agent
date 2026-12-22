using Novolis.Agent.Core;
using Novolis.Agent.Surface;

namespace Novolis.Agent.Orchestration;

[AgentSurface(
    "novolis-orchestrator",
    Description = "Provider-agnostic coding-agent orchestration, worktrees, and quality gates.")]
[AgentAction(
    "list_pending_tasks",
    Summary = "List queued and active orchestration runs",
    SafetyClass = AgentSafetyClass.Read,
    Capability = "orchestration.read")]
[AgentAction(
    "dispatch_task",
    Summary = "Dispatch a scoped implementation task to a coding agent",
    Params = "prompt;repositoryPath;taskId?;provider?;model?;worktreeRoot?;useWorktree?;includeDirtyChanges?;keepWorktree?;autoApprove?;timeoutSeconds?;qualityGatesJson?",
    SafetyClass = AgentSafetyClass.Mutate,
    Capability = "orchestration.dispatch",
    ApprovalRequired = true,
    EffectPreview = "Creates an isolated Git worktree and allows the selected coding agent to edit it.")]
[AgentAction(
    "get_agent_status",
    Summary = "Get one run or all orchestration run statuses",
    Params = "taskId?",
    SafetyClass = AgentSafetyClass.Read,
    Capability = "orchestration.read")]
[AgentAction(
    "inspect_changes",
    Summary = "Inspect Git status and diff statistics for a run",
    Params = "taskId",
    SafetyClass = AgentSafetyClass.Read,
    Capability = "orchestration.inspect")]
[AgentAction(
    "run_quality_gates",
    Summary = "Run the configured deterministic quality gates for a completed run",
    Params = "taskId",
    SafetyClass = AgentSafetyClass.Mutate,
    Capability = "orchestration.verify",
    ApprovalRequired = true,
    EffectPreview = "Runs the configured commands in the run's worktree.")]
[AgentAction(
    "cancel_task",
    Summary = "Cancel a queued or running orchestration task",
    Params = "taskId",
    SafetyClass = AgentSafetyClass.Mutate,
    Capability = "orchestration.cancel",
    ApprovalRequired = true,
    EffectPreview = "Stops the provider process; the worktree is preserved for inspection.")]
public interface IOrchestratorAgentSurface : IAgentHost;
