namespace Novolis.Agent.Orchestration;

public sealed record CursorOutput
{
    public string? EventType { get; init; }

    public string? Text { get; init; }

    public bool IsFinal { get; init; }

    public string Raw { get; init; } = "";
}
