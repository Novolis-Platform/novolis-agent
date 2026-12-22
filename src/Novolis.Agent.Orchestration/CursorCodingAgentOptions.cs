namespace Novolis.Agent.Orchestration;

public sealed record CursorCodingAgentOptions
{
    public string Executable { get; init; } =
        Environment.GetEnvironmentVariable("NOVOLIS_CURSOR_AGENT") ?? "agent";

    /// <summary>Use this for an IDE installation that exposes the agent as <c>cursor agent</c>.</summary>
    public IReadOnlyList<string> PrefixArguments { get; init; } = [];

    public string OutputFormat { get; init; } = "stream-json";

    public bool UsePrintFlag { get; init; } = true;

    public string TrustArgument { get; init; } = "--trust";

    public string AutoApproveArgument { get; init; } = "--yolo";
}
