using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Novolis.Agent.Core;

namespace Novolis.Agent.Surface;

/// <summary>
/// Super-slim localhost HTTP surface for <c>agent.*</c> — no Kestrel. REST JSON, SSE events, and a JSON WebSocket
/// duplex channel at <c>/agent/ws</c>, so agents can talk to one EXE over one port.
/// </summary>
public sealed class AgentHttpHost : IAsyncDisposable, IAgentTransport
{
    private readonly IAgentHost _host;
    private readonly AgentSurfaceDefinition _definition;
    private readonly AgentSurfaceDocument _document;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly AgentEventBroker _broker;
    private readonly bool _ownsBroker;
    private readonly object _fanoutGate = new();
    private readonly List<StreamWriter> _sseClients = new();
    private readonly List<WebSocket> _wsClients = new();
    private readonly Action<AgentDecisionEvent> _onDecision;
    private readonly Action<AgentChangedEvent> _onChanged;
    private readonly Action<AgentActionResultEvent> _onActionResult;
    private readonly SemaphoreSlim _wsSend = new(1, 1);
    private long _eventSequence;

    private AgentHttpHost(IAgentHost host, AgentSurfaceDefinition definition, string prefix, int port, AgentEventBroker? broker)
    {
        _host = host;
        _definition = definition;
        _ownsBroker = broker is null;
        _broker = broker ?? new AgentEventBroker(host);
        _document = AgentSurfaceDocument.From(definition, port, definition.ResolveTcpPort(), definition.ResolveRpcPort());
        BaseUrl = prefix.TrimEnd('/');
        var listenPrefix = prefix.EndsWith('/') ? prefix : prefix + "/";
        _listener = new HttpListener();
        _listener.Prefixes.Add(listenPrefix);
        _onDecision = e => Broadcast(AgentMethodNames.Decision, e);
        _onChanged = e => Broadcast(AgentMethodNames.Changed, e);
        _onActionResult = e => Broadcast(AgentMethodNames.ActionResult, e);
        _host.Decision += _onDecision;
        _host.Changed += _onChanged;
        _host.ActionResult += _onActionResult;
        try
        {
            _listener.Start();
        }
        catch
        {
            _host.Decision -= _onDecision;
            _host.Changed -= _onChanged;
            _host.ActionResult -= _onActionResult;
            try { _listener.Close(); } catch { /* ignore */ }
            if (_ownsBroker)
                _broker.Dispose();
            throw;
        }

        _loop = Task.Run(() => ListenAsync(_cts.Token));
        WriteMarkers();
    }

    public string Kind => "http";

    public string BaseUrl { get; }

    public string WebSocketUrl =>
        (BaseUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase) ? "wss" + BaseUrl[5..] : "ws" + BaseUrl[4..])
        + "/agent/ws";

    public static AgentHttpHost Attach(IAgentHost host, AgentSurfaceDefinition definition, int? port = null, AgentEventBroker? broker = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(definition);
        var p = port ?? definition.ResolveHttpPort();
        return new AgentHttpHost(host, definition, $"http://127.0.0.1:{p}/", p, broker);
    }

    public static AgentHttpHost? TryAttachFromEnvironment(IAgentHost host, AgentSurfaceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.IsHttpEnabledByEnvironment() ? Attach(host, definition) : null;
    }

    public ValueTask StartAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public async ValueTask StopAsync(CancellationToken cancellationToken = default) =>
        await DisposeAsync().ConfigureAwait(false);

    private void WriteMarkers()
    {
        try
        {
            File.WriteAllText(_definition.HttpMarkerPath, $"{Environment.ProcessId}\n{BaseUrl}\n");
        }
        catch
        {
            // ignore marker failures
        }

        try
        {
            File.WriteAllText(_definition.WsMarkerPath, $"{Environment.ProcessId}\n{WebSocketUrl}\n");
        }
        catch
        {
            // ignore marker failures
        }
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var context = await _listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                _ = Task.Run(() => HandleAsync(context, cancellationToken), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
        {
            // shutting down
        }
        catch (ObjectDisposedException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            try
            {
                await File.WriteAllTextAsync(_definition.HttpMarkerPath + ".error", ex.ToString(), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        try
        {
            var req = context.Request;
            var rawPath = GetRequestPath(req);

            if (await TryHandleOptionsOrHealthAsync(context, req, rawPath, cancellationToken).ConfigureAwait(false))
                return;

            var path = NormalizePath(rawPath);

            if (await TryHandleDedicatedTransportsAsync(context, req, path, cancellationToken).ConfigureAwait(false))
                return;

            if (await TryHandlePostBodyRoutesAsync(context, req, path, cancellationToken).ConfigureAwait(false))
                return;

            if (!TryResolveGetResult(path, req.HttpMethod, out var result))
            {
                await WriteJsonAsync(context.Response, 404, new { ok = false, error = $"not found {rawPath}" }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(context.Response, 200, new { ok = true, result }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteHandleErrorAsync(context.Response, ex, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string GetRequestPath(HttpListenerRequest req)
    {
        var rawPath = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
        return rawPath.Length == 0 ? "/" : rawPath;
    }

    private async Task<bool> TryHandleOptionsOrHealthAsync(
        HttpListenerContext context,
        HttpListenerRequest req,
        string rawPath,
        CancellationToken cancellationToken)
    {
        if (req.HttpMethod == "OPTIONS")
        {
            WriteCors(context.Response);
            context.Response.StatusCode = 204;
            context.Response.Close();
            return true;
        }

        if (rawPath is not ("/health" or "/agent/health" or "/session/health"))
            return false;

        await WriteJsonAsync(
                context.Response,
                200,
                new { ok = true, transport = Kind, baseUrl = BaseUrl, surfaceId = _definition.SurfaceId },
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private async Task<bool> TryHandleDedicatedTransportsAsync(
        HttpListenerContext context,
        HttpListenerRequest req,
        string path,
        CancellationToken cancellationToken)
    {
        if (path == "/agent/ws" && req.IsWebSocketRequest)
        {
            await HandleWebSocketAsync(context, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (path == "/agent/events" && req.HttpMethod == "GET")
        {
            await HandleSseAsync(context, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (path == "/agent/watch" && req.HttpMethod == "GET")
        {
            await HandleWatchSseAsync(context, cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private async Task<bool> TryHandlePostBodyRoutesAsync(
        HttpListenerContext context,
        HttpListenerRequest req,
        string path,
        CancellationToken cancellationToken)
    {
        return path switch
        {
            "/agent/watch" when req.HttpMethod == "POST" => await HandleWatchPostAsync(context, req, cancellationToken)
                .ConfigureAwait(false),
            "/agent/watch/next" when req.HttpMethod == "POST" => await HandleWatchNextPostAsync(context, req, cancellationToken)
                .ConfigureAwait(false),
            "/agent/unwatch" when req.HttpMethod == "POST" => await HandleUnwatchPostAsync(context, req, cancellationToken)
                .ConfigureAwait(false),
            "/agent/command" when req.HttpMethod == "POST" => await HandleCommandPostAsync(context, req, cancellationToken)
                .ConfigureAwait(false),
            "/agent/rpc" when req.HttpMethod == "POST" => await HandleRpcPostAsync(context, req, cancellationToken)
                .ConfigureAwait(false),
            _ => false,
        };
    }

    private async Task<bool> HandleWatchPostAsync(HttpListenerContext context, HttpListenerRequest req, CancellationToken cancellationToken)
    {
        using var watchDoc = await ReadJsonAsync(req, cancellationToken).ConfigureAwait(false);
        await WriteJsonAsync(
                context.Response,
                200,
                new { ok = true, result = _broker.OpenPoll(AgentJsonDispatcher.ParseWatch(watchDoc.RootElement)) },
                cancellationToken,
                cors: false)
            .ConfigureAwait(false);
        return true;
    }

    private async Task<bool> HandleWatchNextPostAsync(HttpListenerContext context, HttpListenerRequest req, CancellationToken cancellationToken)
    {
        using var nextDoc = await ReadJsonAsync(req, cancellationToken).ConfigureAwait(false);
        var watchId = nextDoc.RootElement.TryGetProperty("watchId", out var watchIdEl) ? watchIdEl.GetString() ?? "" : "";
        var max = nextDoc.RootElement.TryGetProperty("maxEvents", out var maxEl) && maxEl.TryGetInt32(out var parsed) ? parsed : 16;
        var polled = await _broker.PollAsync(watchId, max, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        await WriteJsonAsync(context.Response, 200, new { ok = true, result = polled }, cancellationToken, cors: false)
            .ConfigureAwait(false);
        return true;
    }

    private async Task<bool> HandleUnwatchPostAsync(HttpListenerContext context, HttpListenerRequest req, CancellationToken cancellationToken)
    {
        using var closeDoc = await ReadJsonAsync(req, cancellationToken).ConfigureAwait(false);
        var watchId = closeDoc.RootElement.TryGetProperty("watchId", out var watchIdEl) ? watchIdEl.GetString() ?? "" : "";
        await WriteJsonAsync(context.Response, 200, new { ok = true, result = _broker.Close(watchId, sink: null) }, cancellationToken, cors: false)
            .ConfigureAwait(false);
        return true;
    }

    private async Task<bool> HandleCommandPostAsync(HttpListenerContext context, HttpListenerRequest req, CancellationToken cancellationToken)
    {
        using var doc = await ReadJsonAsync(req, cancellationToken).ConfigureAwait(false);
        var result = _host.Execute(AgentJsonDispatcher.ParseCommand(doc.RootElement));
        await WriteJsonAsync(context.Response, 200, new { ok = true, result }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> HandleRpcPostAsync(HttpListenerContext context, HttpListenerRequest req, CancellationToken cancellationToken)
    {
        using var doc = await ReadJsonAsync(req, cancellationToken).ConfigureAwait(false);
        var method = doc.RootElement.TryGetProperty("method", out var m) ? m.GetString() : null;
        var result = AgentJsonDispatcher.Dispatch(_host, method, doc.RootElement);
        await WriteJsonAsync(context.Response, 200, new { ok = true, result }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private bool TryResolveGetResult(string path, string httpMethod, out object result)
    {
        var resolved = ResolveSurfaceDocumentResult(path, httpMethod)
            ?? ResolveHostStateResult(path, httpMethod)
            ?? ResolveHostMutationWithoutBodyResult(path, httpMethod);
        if (resolved is null)
        {
            result = default!;
            return false;
        }

        result = resolved;
        return true;
    }

    private object? ResolveSurfaceDocumentResult(string path, string httpMethod) =>
        (path, httpMethod) switch
        {
            ("/agent/document", "GET") => JsonSerializer.Deserialize<object>(_document.ToJson(), AgentJson.Options)!,
            ("/agent/openapi", "GET") or ("/agent/openapi.json", "GET") =>
                JsonSerializer.Deserialize<object>(_document.ToOpenApiJson(), AgentJson.Options)!,
            ("/agent/mcp/tools", "GET") => _document.ToMcpTools(),
            ("/agent/rpc/methods", "GET") => _document.ToRpcMethods(),
            ("/agent/announce", "GET") => BuildAnnouncement(),
            _ => null,
        };

    private object? ResolveHostStateResult(string path, string httpMethod) =>
        (path, httpMethod) switch
        {
            ("/agent/hello", "GET") => _host.Hello(),
            ("/agent/snapshot", "GET") => _host.Snapshot(),
            ("/agent/actions", "GET") => _host.Actions(),
            _ => null,
        };

    private object? ResolveHostMutationWithoutBodyResult(string path, string httpMethod) =>
        (path, httpMethod) switch
        {
            ("/agent/continue", "POST") => _host.Continue(),
            ("/agent/subscribe", "POST") => SubscribeWithoutBody(),
            _ => null,
        };

    private AgentSubscribeResponse SubscribeWithoutBody()
    {
        _host.Subscribe();
        return new AgentSubscribeResponse { Ok = true };
    }

    private static async Task WriteHandleErrorAsync(HttpListenerResponse response, Exception ex, CancellationToken cancellationToken)
    {
        try
        {
            await WriteJsonAsync(response, 500, new { ok = false, error = ex.Message }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // connection dead
        }
    }

    private static string NormalizePath(string path)
    {
        if (path.StartsWith("/session/", StringComparison.Ordinal))
            return "/agent/" + path["/session/".Length..];
        return path == "/session" ? "/agent" : path;
    }

    private AgentAnnouncement BuildAnnouncement()
    {
        var hello = _host.Hello();
        return AgentAnnouncement.From(hello) with
        {
            HttpPort = _document.HttpPort,
            TcpPort = _document.TcpPort,
            DocumentUrl = BaseUrl + "/agent/document",
            WebSocketUrl = WebSocketUrl,
        };
    }

    private async Task HandleWebSocketAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        HttpListenerWebSocketContext wsContext;
        try
        {
            wsContext = await context.AcceptWebSocketAsync(null).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                context.Response.StatusCode = 500;
                context.Response.Close();
            }
            catch
            {
                // ignore
            }

            return;
        }

        var socket = wsContext.WebSocket;
        var sink = new AgentQueueSink(Guid.NewGuid().ToString("n"));
        using var socketCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pump = Task.Run(async () =>
        {
            while (!socketCts.IsCancellationRequested)
            {
                var batch = await sink.TakeAsync(8, TimeSpan.FromSeconds(15), socketCts.Token).ConfigureAwait(false);
                foreach (var evt in batch)
                {
                    await SendWsFrameAsync(socket, evt.EventSequence, AgentFrameKinds.Event, AgentMethodNames.Event, evt, socketCts.Token)
                        .ConfigureAwait(false);
                }
            }
        }, CancellationToken.None);
        lock (_fanoutGate)
        {
            _wsClients.Add(socket);
        }

        _host.Subscribe();

        var buffer = new byte[8192];
        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken).ConfigureAwait(false);
                    break;
                }

                if (result.MessageType != WebSocketMessageType.Text)
                    continue;

                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                await HandleWsMessageAsync(socket, sink, text, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (WebSocketException)
        {
            // client gone
        }
        finally
        {
            _broker.CloseConnection(sink);
            await socketCts.CancelAsync().ConfigureAwait(false);
            try { await pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { /* ignore */ }
            lock (_fanoutGate)
            {
                _wsClients.Remove(socket);
            }

            try
            {
                socket.Dispose();
            }
            catch
            {
                // ignore
            }
        }
    }

    private async Task HandleWsMessageAsync(WebSocket socket, AgentQueueSink sink, string text, CancellationToken cancellationToken)
    {
        long sequence = 0;
        var method = "";
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            sequence = root.TryGetProperty("sequence", out var s) && s.TryGetInt64(out var seq) ? seq : 0;
            method = root.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
            var payload = root.TryGetProperty("payload", out var p) ? p : default;
            var target = payload.ValueKind == JsonValueKind.Undefined ? root : payload;
            var result = AgentJsonDispatcher.Dispatch(_host, method, target, new AgentDispatchContext(_broker, sink));
            await SendWsFrameAsync(socket, sequence, AgentFrameKinds.Response, method, result, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendWsFrameAsync(socket, sequence, AgentFrameKinds.Fault, method, new { message = ex.Message }, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task SendWsFrameAsync(
        WebSocket socket,
        long sequence,
        string kind,
        string method,
        object? payload,
        CancellationToken cancellationToken)
    {
        if (socket.State != WebSocketState.Open)
            return;

        await _wsSend.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.Serialize(new { sequence, kind, method, payload }, AgentJson.Options);
            var bytes = Encoding.UTF8.GetBytes(json);
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // client gone
        }
        finally
        {
            _wsSend.Release();
        }
    }

    private async Task HandleWatchSseAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var response = context.Response;
        response.StatusCode = 200;
        response.ContentType = "text/event-stream";
        response.Headers["Cache-Control"] = "no-cache";
        response.SendChunked = true;
        var writer = new StreamWriter(response.OutputStream, new UTF8Encoding(false)) { AutoFlush = true };
        var sink = new AgentQueueSink(Guid.NewGuid().ToString("n"));
        var query = context.Request.QueryString;
        var names = (query["eventNames"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        long? after = long.TryParse(query["afterEventSequence"], out var afterValue) ? afterValue : null;
        if (context.Request.Headers["Last-Event-ID"] is string last && long.TryParse(last, out var lastValue))
        {
            after = lastValue;
        }

        var opened = _broker.Open(new AgentWatchRequest
        {
            EventNames = names,
            CallbackId = query["callbackId"],
            CorrelationId = query["correlationId"],
            ResourceId = query["resourceId"],
            MinSeverity = query["minSeverity"],
            AfterEventSequence = after,
        }, sink);
        try
        {
            var hello = JsonSerializer.Serialize(opened, AgentJson.Options);
            await writer.WriteAsync($"event: {AgentMethodNames.Watch}\ndata: {hello}\n\n").ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested && opened.Ok)
            {
                var batch = await sink.TakeAsync(8, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                foreach (var evt in batch)
                {
                    var data = JsonSerializer.Serialize(evt, AgentJson.Options);
                    await writer.WriteAsync($"id: {evt.EventSequence}\nevent: {AgentMethodNames.Event}\ndata: {data}\n\n").ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client or host shut down.
        }
        catch
        {
            // Client gone.
        }
        finally
        {
            if (opened.Ok)
            {
                _broker.Close(opened.WatchId, sink, "disconnect");
            }

            try { writer.Dispose(); } catch { /* ignore */ }
            try { response.Close(); } catch { /* ignore */ }
        }
    }

    private async Task HandleSseAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        _host.Subscribe();
        var response = context.Response;
        WriteCors(response);
        response.StatusCode = 200;
        response.ContentType = "text/event-stream";
        response.Headers["Cache-Control"] = "no-cache";
        response.Headers["Connection"] = "keep-alive";
        response.SendChunked = true;

        var writer = new StreamWriter(response.OutputStream, new UTF8Encoding(false)) { AutoFlush = true };
        lock (_fanoutGate)
        {
            _sseClients.Add(writer);
        }

        try
        {
            await writer.WriteAsync(": connected\n\n").ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(15000, cancellationToken).ConfigureAwait(false);
                await writer.WriteAsync(": ping\n\n").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
        catch
        {
            // client gone
        }
        finally
        {
            lock (_fanoutGate)
            {
                _sseClients.Remove(writer);
            }

            try { writer.Dispose(); } catch { /* ignore */ }
            try { response.Close(); } catch { /* ignore */ }
        }
    }

    private void Broadcast(string eventName, object payload)
    {
        var sequence = Interlocked.Increment(ref _eventSequence);
        BroadcastSse(eventName, payload);
        _ = BroadcastWsAsync(sequence, eventName, payload);
    }

    private void BroadcastSse(string eventName, object payload)
    {
        string data;
        try
        {
            data = JsonSerializer.Serialize(payload, AgentJson.Options);
        }
        catch
        {
            return;
        }

        var frame = $"event: {eventName}\ndata: {data}\n\n";
        List<StreamWriter> clients;
        lock (_fanoutGate)
        {
            clients = _sseClients.ToList();
        }

        foreach (var client in clients)
        {
            try
            {
                client.Write(frame);
            }
            catch
            {
                lock (_fanoutGate)
                {
                    _sseClients.Remove(client);
                }

                try { client.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    private async Task BroadcastWsAsync(long sequence, string eventName, object payload)
    {
        List<WebSocket> targets;
        lock (_fanoutGate)
        {
            targets = _wsClients.ToList();
        }

        foreach (var socket in targets)
        {
            try
            {
                if (socket.State == WebSocketState.Open)
                    await SendWsFrameAsync(socket, sequence, AgentFrameKinds.Event, eventName, payload, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                lock (_fanoutGate)
                {
                    _wsClients.Remove(socket);
                }
            }
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpListenerRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
        var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(text) ? JsonDocument.Parse("{}") : JsonDocument.Parse(text);
    }

    private static async Task WriteJsonAsync(
        HttpListenerResponse response,
        int status,
        object payload,
        CancellationToken cancellationToken,
        bool cors = true)
    {
        if (cors)
        {
            WriteCors(response);
        }
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, AgentJson.Options);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        response.Close();
    }

    private static void WriteCors(HttpListenerResponse response)
    {
        response.Headers["Access-Control-Allow-Origin"] = "*";
        response.Headers["Access-Control-Allow-Methods"] = "GET,POST,OPTIONS";
        response.Headers["Access-Control-Allow-Headers"] = "content-type";
    }

    public async ValueTask DisposeAsync()
    {
        _host.Decision -= _onDecision;
        _host.Changed -= _onChanged;
        _host.ActionResult -= _onActionResult;
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _listener.Stop(); } catch { /* ignore */ }
        try { _listener.Close(); } catch { /* ignore */ }

        lock (_fanoutGate)
        {
            foreach (var c in _sseClients)
            {
                try { c.Dispose(); } catch { /* ignore */ }
            }

            _sseClients.Clear();

            foreach (var s in _wsClients)
            {
                try { s.Dispose(); } catch { /* ignore */ }
            }

            _wsClients.Clear();
        }

        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { /* ignore */ }
        _cts.Dispose();
        if (_ownsBroker)
        {
            _broker.Dispose();
        }
        try { File.Delete(_definition.HttpMarkerPath); } catch { /* ignore */ }
        try { File.Delete(_definition.WsMarkerPath); } catch { /* ignore */ }
    }
}
