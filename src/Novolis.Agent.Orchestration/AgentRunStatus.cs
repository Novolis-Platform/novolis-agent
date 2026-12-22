namespace Novolis.Agent.Orchestration;

public enum AgentRunStatus
{
    Queued,
    Running,
    QualityGates,
    Succeeded,
    Failed,
    Cancelled,
}
