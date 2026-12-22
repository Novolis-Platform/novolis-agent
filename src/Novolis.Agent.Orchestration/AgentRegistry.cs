namespace Novolis.Agent.Orchestration;

public sealed class AgentRegistry
{
    private readonly Dictionary<string, ICodingAgent> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    public void Register(ICodingAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (string.IsNullOrWhiteSpace(agent.ProviderId))
            throw new ArgumentException("The provider id cannot be empty.", nameof(agent));

        lock (_sync)
            _agents[agent.ProviderId] = agent;
    }

    public ICodingAgent GetRequired(string provider)
    {
        lock (_sync)
        {
            if (_agents.TryGetValue(provider, out var agent))
                return agent;
        }

        throw new InvalidOperationException(
            $"No coding agent is registered for provider '{provider}'. Registered providers: {string.Join(", ", Providers)}.");
    }

    public IReadOnlyList<string> Providers
    {
        get
        {
            lock (_sync)
                return _agents.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }
}
