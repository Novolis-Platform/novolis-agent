using Novolis.Agent.Core;

namespace Novolis.Agent.Surface;

/// <summary>
/// One-shot attach for all agent transports so every host process shares the same surface.
/// Local-IPC (MessagePack) + HTTP REST/SSE/WebSocket (default) + optional TCP JSONL / JSON-RPC / stdio / MCP-stdio.
/// </summary>
public sealed class AgentSurface : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _hosts = new();

    private AgentSurface()
    {
    }

    public AgentSurfaceDefinition Definition { get; private set; } = null!;

    public AgentLocalIpcTransport? LocalIpc { get; private set; }

    public AgentHttpHost? Http { get; private set; }

    public AgentTcpJsonlHost? Tcp { get; private set; }

    public AgentJsonRpcHost? Rpc { get; private set; }

    public AgentMcpStdioTransport? Mcp { get; private set; }

    public AgentStdioHost? Stdio { get; private set; }

    public AgentEventBroker? Broker { get; private set; }

    public string? HttpBaseUrl => Http?.BaseUrl;

    public string? WebSocketUrl => Http?.WebSocketUrl;

    public int? TcpPort => Tcp?.Port;

    public int? RpcPort => Rpc?.Port;

    /// <summary>
    /// Attach transports gated by environment variables (<c>NOVOLIS_AGENT*</c> by default, or the surface's own
    /// <see cref="AgentSurfaceDefinition.EnableEnv"/> prefix). Returns <c>null</c> when nothing is enabled.
    /// </summary>
    public static AgentSurface? TryAttachFromEnvironment(
        IAgentHost host,
        AgentSurfaceDefinition definition,
        string? preferredIpcAddress = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(definition);

        var surface = Create(host, definition);
        var any =
            AttachEnvTransport(surface, definition.IsIpcEnabledByEnvironment(), () => AttachIpc(surface, host, definition, preferredIpcAddress))
            | AttachEnvTransport(surface, definition.IsHttpEnabledByEnvironment(), () => AttachHttp(surface, host, definition, httpPort: null))
            | AttachEnvTransport(surface, definition.IsTcpEnabledByEnvironment(), () => AttachTcp(surface, host, definition, tcpPort: null))
            | AttachEnvTransport(surface, definition.IsRpcEnabledByEnvironment(), () => AttachRpc(surface, host, definition, rpcPort: null))
            | AttachEnvTransport(surface, definition.IsMcpEnabledByEnvironment(), () => AttachMcp(surface, host, definition))
            | AttachEnvTransport(surface, definition.IsStdioEnabledByEnvironment(), () => AttachStdio(surface, host));

        return Finish(surface, any);
    }

    /// <summary>
    /// Attach transports unconditionally per <paramref name="options"/> (no env gating), so the same EXE can be
    /// controlled mid-run by any agent transport. Per-transport bind failures are swallowed.
    /// </summary>
    public static AgentSurface? AttachAll(IAgentHost host, AgentSurfaceDefinition definition, AgentAttachOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(definition);
        options ??= new AgentAttachOptions();

        var surface = Create(host, definition);
        var any =
            TryAttachTransport(options.EnableIpc, () => AttachIpc(surface, host, definition, options.IpcAddress))
            | TryAttachTransport(options.EnableHttp, () => AttachHttp(surface, host, definition, options.HttpPort))
            | TryAttachTransport(options.EnableTcp, () => AttachTcp(surface, host, definition, options.TcpPort))
            | TryAttachTransport(options.EnableRpc, () => AttachRpc(surface, host, definition, options.RpcPort))
            | TryAttachTransport(options.EnableMcpStdio, () => AttachMcp(surface, host, definition))
            | TryAttachTransport(options.EnableStdio, () => AttachStdio(surface, host));

        return Finish(surface, any);
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = _hosts.Count - 1; i >= 0; i--)
        {
            try { await _hosts[i].DisposeAsync().ConfigureAwait(false); }
            catch { /* ignore */ }
        }

        _hosts.Clear();
        Broker?.Dispose();
        Broker = null;
    }

    private static AgentSurface Create(IAgentHost host, AgentSurfaceDefinition definition) =>
        new() { Definition = definition, Broker = new AgentEventBroker(host) };

    private static AgentSurface? Finish(AgentSurface surface, bool any)
    {
        if (any)
            return surface;

        surface.Broker?.Dispose();
        surface.Broker = null;
        return null;
    }

    private static bool AttachEnvTransport(AgentSurface surface, bool enabled, Action attach)
    {
        _ = surface;
        // A busy localhost port must not take down the host. AttachAll already skips those failures.
        return TryAttachTransport(enabled, attach);
    }

    private static bool TryAttachTransport(bool enabled, Action attach)
    {
        if (!enabled)
            return false;

        try
        {
            attach();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void AttachIpc(
        AgentSurface surface,
        IAgentHost host,
        AgentSurfaceDefinition definition,
        string? ipcAddress)
    {
        var ipc = AgentLocalIpcTransport.Attach(host, definition, ipcAddress, surface.Broker);
        surface.LocalIpc = ipc;
        surface._hosts.Add(ipc);
    }

    private static void AttachHttp(
        AgentSurface surface,
        IAgentHost host,
        AgentSurfaceDefinition definition,
        int? httpPort)
    {
        var http = AgentHttpHost.Attach(host, definition, httpPort, surface.Broker);
        surface.Http = http;
        surface._hosts.Add(http);
    }

    private static void AttachTcp(
        AgentSurface surface,
        IAgentHost host,
        AgentSurfaceDefinition definition,
        int? tcpPort)
    {
        var tcp = AgentTcpJsonlHost.Attach(host, definition, tcpPort, surface.Broker);
        surface.Tcp = tcp;
        surface._hosts.Add(tcp);
    }

    private static void AttachRpc(
        AgentSurface surface,
        IAgentHost host,
        AgentSurfaceDefinition definition,
        int? rpcPort)
    {
        var rpc = AgentJsonRpcHost.Attach(host, definition, rpcPort, surface.Broker);
        surface.Rpc = rpc;
        surface._hosts.Add(rpc);
    }

    private static void AttachMcp(AgentSurface surface, IAgentHost host, AgentSurfaceDefinition definition)
    {
        var mcp = new AgentMcpStdioTransport(host, definition, broker: surface.Broker);
        _ = mcp.StartAsync();
        surface.Mcp = mcp;
        surface._hosts.Add(mcp);
    }

    private static void AttachStdio(AgentSurface surface, IAgentHost host)
    {
        var stdio = new AgentStdioHost(host, broker: surface.Broker);
        _ = stdio.StartAsync();
        surface.Stdio = stdio;
        surface._hosts.Add(stdio);
    }
}
