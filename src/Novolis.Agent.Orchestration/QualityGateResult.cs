namespace Novolis.Agent.Orchestration;

public sealed record QualityGateResult
{
    public required string Name { get; init; }

    public bool Succeeded { get; init; }

    public int? ExitCode { get; init; }

    public string Output { get; init; } = "";

    public TimeSpan Duration { get; init; }
}
