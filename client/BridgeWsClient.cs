using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace VoiceBridge.Client;

internal sealed record ConnectionState(string State, string Url, int? RttMs = null, string? Error = null);

internal sealed class BridgeWsClient : IDisposable
{
    private sealed class Connection : IDisposable
    {
        public readonly CancellationTokenSource Stop = new();
        public Channel<byte[]>? Outgoing;
        public long SessionId;
        public void Dispose() => Stop.Dispose();
    }

    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan
    };
    private readonly object lifecycle = new();
    private Connection? current;
    private long sessionSequence;
    private ConnectionState state = new("disconnected", "");
    public ConnectionState State => Volatile.Read(ref state);
    public long SessionId
    {
        get { lock (lifecycle) return current?.SessionId ?? 0; }
    }
    public event Action<ConnectionState>? StateChanged;
    public event Action<JsonElement>? MessageReceived;

    public void Reconnect(ClientConfig config)
    {
        var next = config.ServerWsUrl.Length == 0 ? null : new Connection();
        lock (lifecycle)
        {
            Interlocked.Exchange(ref current, next)?.Stop.Cancel();
            var nextState = next is null
                ? new ConnectionState("disconnected", "") : new ConnectionState("connecting", config.ServerWsUrl);
            Volatile.Write(ref state, nextState);
            StateChanged?.Invoke(nextState);
            if (next is not null) _ = Task.Run(() => RunAsync(next, config));
        }
    }

    public bool TrySend(object message, long sessionId = 0, bool streamCancel = false)
    {
        lock (lifecycle)
        {
            var connection = current;
            if (State.State != "connected" || connection?.Outgoing is not { } outgoing
                || (sessionId != 0 && connection.SessionId != sessionId)) return false;
            // Leave two slots for cancelling in-flight listen and speak streams when congested.
            if (!streamCancel && outgoing.Reader.Count >= 16) return false;
            return outgoing.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(message, BridgeJson.Options));
        }
    }

    private async Task RunAsync(Connection connection, ClientConfig config)
    {
        var delay = 1;
        try
        {
            while (!connection.Stop.IsCancellationRequested)
            {
                var token = connection.Stop.Token;
                using var socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                try
                {
                    SetState(connection, new ConnectionState("connecting", config.ServerWsUrl));
                    using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        handshake.CancelAfter(TimeSpan.FromSeconds(8));
                        await socket.ConnectAsync(ConnectionAddress.ForSocket(config), handshake.Token);
                    }
                    var outgoing = Channel.CreateBounded<byte[]>(18);
                    lock (lifecycle)
                    {
                        if (!ReferenceEquals(current, connection)) return;
                        connection.Outgoing = outgoing;
                        connection.SessionId = ++sessionSequence;
                        SetState(connection, new ConnectionState("connected", config.ServerWsUrl));
                    }
                    delay = 1;
                    using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var receive = ReceiveAsync(socket, connection, config.ServerWsUrl, session.Token);
                    var send = SendAsync(socket, outgoing.Reader, session.Token);
                    var done = await Task.WhenAny(receive, send);
                    ClearSession(connection);
                    session.Cancel();
                    try { await done; }
                    finally
                    {
                        try { await Task.WhenAll(receive, send); }
                        catch (Exception) when (session.IsCancellationRequested) { }
                    }
                    throw new WebSocketException("服务器已断开连接。");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    ClearSession(connection);
                    if (token.IsCancellationRequested) break;
                    var unauthorized = IsAuthorizationError(ex) || await IsUnauthorizedAsync(config, token);
                    SetState(connection, new ConnectionState(unauthorized ? "auth_failed" : "disconnected",
                        config.ServerWsUrl, Error: unauthorized ? "鉴权失败，请检查服务器 Token。" :
                        ex is OperationCanceledException ? "服务器连接超时。" : SafeError(ex, config)));
                }
                await Task.Delay(TimeSpan.FromSeconds(delay), token);
                delay = Math.Min(delay * 2, 10);
            }
        }
        catch (OperationCanceledException) when (connection.Stop.IsCancellationRequested) { }
        finally
        {
            lock (lifecycle)
            {
                ClearSession(connection);
                connection.Dispose();
            }
        }
    }

    private void ClearSession(Connection connection)
    {
        lock (lifecycle)
        {
            connection.Outgoing = null;
            connection.SessionId = 0;
        }
    }

    private async Task ReceiveAsync(ClientWebSocket socket, Connection connection, string url, CancellationToken token)
    {
        var bytes = new byte[32 * 1024];
        using var message = new MemoryStream();
        while (!token.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(bytes), timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (result.CloseStatus is WebSocketCloseStatus.PolicyViolation
                    || (int?)result.CloseStatus is 4001 or 4003 or 4401 or 4403)
                    throw new UnauthorizedAccessException();
                return;
            }
            if (result.MessageType != WebSocketMessageType.Text)
                throw new InvalidDataException("服务器发送了非文本 WebSocket 消息。");
            message.Write(bytes, 0, result.Count);
            if (message.Length > 24 * 1024 * 1024)
                throw new InvalidDataException("服务器消息超过 24 MiB。");
            if (!result.EndOfMessage) continue;
            try
            {
                using var json = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                var root = json.RootElement;
                if (root.String("type") == "pong" && root.Property("ts") is { ValueKind: JsonValueKind.Number } ts
                    && ts.TryGetInt64(out var sent))
                {
                    var rtt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sent;
                    if (rtt is >= 0 and <= 60_000)
                        SetState(connection, new ConnectionState("connected", url, (int)rtt));
                }
                else if (ReferenceEquals(Volatile.Read(ref current), connection))
                {
                    MessageReceived?.Invoke(root.Clone());
                }
            }
            finally { message.SetLength(0); }
        }
    }

    private static async Task SendAsync(ClientWebSocket socket, ChannelReader<byte[]> outgoing, CancellationToken token)
    {
        using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var tick = heartbeat.WaitForNextTickAsync(token).AsTask();
        var ready = outgoing.WaitToReadAsync(token).AsTask();
        while (!token.IsCancellationRequested)
        {
            await Task.WhenAny(tick, ready);
            if (tick.IsCompleted)
            {
                if (!await tick) return;
                var ping = JsonSerializer.SerializeToUtf8Bytes(new { type = "ping", ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                await socket.SendAsync(new ArraySegment<byte>(ping), WebSocketMessageType.Text, true, token);
                tick = heartbeat.WaitForNextTickAsync(token).AsTask();
            }
            if (ready.IsCompleted)
            {
                if (!await ready) return;
                if (outgoing.TryRead(out var packet))
                    await socket.SendAsync(new ArraySegment<byte>(packet), WebSocketMessageType.Text, true, token);
                ready = outgoing.WaitToReadAsync(token).AsTask();
            }
        }
    }

    public Task<JsonElement> GetJsonAsync(ClientConfig config, string path, CancellationToken token) =>
        RequestJsonAsync(config, HttpMethod.Get, path, null, token);

    public Task<JsonElement> PutJsonAsync(ClientConfig config, string path, object body, CancellationToken token) =>
        RequestJsonAsync(config, HttpMethod.Put, path, body, token);

    public Task<JsonElement> PatchJsonAsync(ClientConfig config, string path, object body, CancellationToken token) =>
        RequestJsonAsync(config, HttpMethod.Patch, path, body, token);

    public Task<JsonElement> PostJsonAsync(
        ClientConfig config, string path, object body, CancellationToken token, TimeSpan? timeout = null) =>
        RequestJsonAsync(config, HttpMethod.Post, path, body, token, timeout);

    public async Task DeleteAsync(ClientConfig config, string path, CancellationToken token)
    {
        using var response = await RequestAsync(config, HttpMethod.Delete, path, null, token);
    }

    private async Task<JsonElement> RequestJsonAsync(ClientConfig config, HttpMethod method, string path,
        object? body, CancellationToken token, TimeSpan? timeout = null)
    {
        using var response = await RequestAsync(config, method, path, body, token, timeout);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        return json.RootElement.Clone();
    }

    public async Task<byte[]> TestTtsAsync(ClientConfig config, object body, CancellationToken token)
    {
        using var response = await RequestAsync(config, HttpMethod.Post, "/api/v1/tts/test", body, token);
        using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            if (output.Length + count > 16 * 1024 * 1024) throw new InvalidDataException("试音 WAV 超过 16 MiB。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public async Task RestartAsync(ClientConfig config, string engine, CancellationToken token)
    {
        using var response = await RequestAsync(config, HttpMethod.Post, "/api/v1/engines/restart", new { engine }, token);
        using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        if (data.RootElement.Bool("ok") == false)
            throw new InvalidOperationException("服务端未能重启全部请求的引擎，请检查引擎状态。");
    }

    private async Task<HttpResponseMessage> RequestAsync(ClientConfig config, HttpMethod method, string path,
        object? body, CancellationToken token, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(25));
        using var request = new HttpRequestMessage(method, ConnectionAddress.ForRest(config.ServerWsUrl, path));
        var auth = ConnectionAddress.ReadToken(config);
        if (auth.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth);
        if (body is not null) request.Content = JsonContent.Create(body, options: BridgeJson.Options);
        var response = await http.SendAsync(request, deadline.Token);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new UnauthorizedAccessException("服务端拒绝了 Token。");
            throw new HttpRequestException($"服务器请求失败（HTTP {(int)response.StatusCode}）。");
        }
    }

    private async Task<bool> IsUnauthorizedAsync(ClientConfig config, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await GetJsonAsync(config, "/api/v1/health", timeout.Token);
        }
        catch (UnauthorizedAccessException) { return true; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
            or ObjectDisposedException or FormatException) { }
        return false;
    }

    private static bool IsAuthorizationError(Exception ex) =>
        ex is UnauthorizedAccessException || ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
        || ex.InnerException is not null && IsAuthorizationError(ex.InnerException)
        || ex is WebSocketException && (ex.Message.Contains("'401'") || ex.Message.Contains("'403'"));

    private static string SafeError(Exception error, ClientConfig config)
    {
        var auth = ConnectionAddress.ReadToken(config);
        return auth.Length == 0 ? error.Message : error.Message.Replace(auth, "〔Token〕", StringComparison.Ordinal);
    }

    private void SetState(Connection connection, ConnectionState next)
    {
        lock (lifecycle)
        {
            if (!ReferenceEquals(current, connection)) return;
            Volatile.Write(ref state, next);
            StateChanged?.Invoke(next);
        }
    }

    public void Dispose()
    {
        lock (lifecycle) Interlocked.Exchange(ref current, null)?.Stop.Cancel();
        http.Dispose();
    }
}
