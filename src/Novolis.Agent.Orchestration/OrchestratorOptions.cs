namespace Novolis.Agent.Orchestration;

public sealed record OrchestratorOptions
{
    public int MaxConcurrentRuns { get; init; } = 2;

    public string StateDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Novolis",
        "Orchestrator");
}
