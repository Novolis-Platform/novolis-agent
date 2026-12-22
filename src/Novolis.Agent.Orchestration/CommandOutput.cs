namespace Novolis.Agent.Orchestration;

public sealed record CommandOutput
{
    public required CommandOutputKind Kind { get; init; }

    public string? Text { get; init; }

    public int? ExitCode { get; init; }

    public bool IsError => Kind is CommandOutputKind.StandardError or CommandOutputKind.Failed;
}
