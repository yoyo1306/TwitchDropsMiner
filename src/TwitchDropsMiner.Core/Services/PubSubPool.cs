using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using TwitchDropsMiner.Core.Models;

namespace TwitchDropsMiner.Core.Services;

public sealed class PubSubTopic(string id, Func<JsonObject, Task> handler) : IEquatable<PubSubTopic>
{
    public string Id { get; } = id;
    public Func<JsonObject, Task> Handler { get; } = handler;

    public bool Equals(PubSubTopic? other) => other is not null && string.Equals(Id, other.Id, StringComparison.Ordinal);
    public override bool Equals(object? obj) => obj is PubSubTopic other && Equals(other);
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Id);
    public override string ToString() => Id;
}

public sealed class PubSubPool : IDisposable
{
    private readonly Func<string> _getAccessToken;
    private readonly Func<Uri?> _getProxyUri;
    private readonly List<PubSubSocket> _sockets = [];
    private readonly object _lock = new();
    private bool _running;

    public bool DebugWebSocket { get; set; }

    public event Action<WebSocketSlotState>? SlotChanged;
    public event Action<string, string>? LogMessage;

    public PubSubPool(Func<string> getAccessToken, Func<Uri?> getProxyUri)
    {
        _getAccessToken = getAccessToken;
        _getProxyUri = getProxyUri;
    }

    public IReadOnlyList<WebSocketSlotState> GetSnapshot()
    {
        lock (_lock)
        {
            var list = new List<WebSocketSlotState>(Constants.MaxWebSockets);
            for (int i = 0; i < Constants.MaxWebSockets; i++)
            {
                PubSubSocket? ws = _sockets.FirstOrDefault(s => s.Index == i);
                if (ws is null)
                {
                    list.Add(new WebSocketSlotState(i, "disconnected", 0, Constants.WsTopicsLimit, false));
                }
                else
                {
                    list.Add(ws.GetState());
                }
            }
            return list;
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            _running = true;
            foreach (PubSubSocket ws in _sockets)
            {
                ws.Start();
            }
        }
    }

    public async Task StopAsync(bool clearTopics = false)
    {
        List<PubSubSocket> toStop;
        lock (_lock)
        {
            _running = false;
            toStop = [.. _sockets];
            if (clearTopics)
            {
                _sockets.Clear();
            }
        }

        await Task.WhenAll(toStop.Select(ws => ws.StopAsync(clearTopics))).ConfigureAwait(false);
    }

    public void AddTopics(IEnumerable<PubSubTopic> topics)
    {
        lock (_lock)
        {
            var pending = new Queue<PubSubTopic>(
                topics.Distinct().Where(t => !_sockets.Any(ws => ws.HasTopic(t.Id))));
            if (pending.Count == 0) return;

            for (int idx = 0; idx < Constants.MaxWebSockets && pending.Count > 0; idx++)
            {
                PubSubSocket ws;
                if (idx < _sockets.Count)
                {
                    ws = _sockets[idx];
                }
                else
                {
                    ws = new PubSubSocket(idx, _getAccessToken, _getProxyUri, () => DebugWebSocket);
                    ws.SlotChanged += state => SlotChanged?.Invoke(state);
                    ws.LogMessage += (lvl, msg) => LogMessage?.Invoke(lvl, msg);
                    _sockets.Add(ws);
                    if (_running)
                    {
                        ws.Start();
                    }
                }

                ws.AddTopics(pending);
            }
        }
    }

    public void RemoveTopics(IEnumerable<string> topicIds)
    {
        var removeSet = new HashSet<string>(topicIds, StringComparer.Ordinal);
        if (removeSet.Count == 0) return;

        List<PubSubTopic> recycled = [];
        List<PubSubSocket> toStop = [];

        lock (_lock)
        {
            foreach (PubSubSocket ws in _sockets)
            {
                ws.RemoveTopics(removeSet);
            }

            while (_sockets.Count > 0)
            {
                int total = _sockets.Sum(ws => ws.TopicCount);
                if (total <= (_sockets.Count - 1) * Constants.WsTopicsLimit)
                {
                    PubSubSocket last = _sockets[^1];
                    _sockets.RemoveAt(_sockets.Count - 1);
                    recycled.AddRange(last.DrainTopics());
                    toStop.Add(last);
                }
                else
                {
                    break;
                }
            }
        }

        foreach (PubSubSocket ws in toStop)
        {
            _ = ws.StopAsync(remove: true);
        }

        if (recycled.Count > 0)
        {
            AddTopics(recycled);
        }
    }

    public void Dispose()
    {
        _ = StopAsync(clearTopics: true);
    }

    private sealed class PubSubSocket
    {
        private readonly Func<string> _getAccessToken;
        private readonly Func<Uri?> _getProxyUri;
        private readonly Func<bool> _isDebug;
        private readonly Dictionary<string, PubSubTopic> _topics = new(StringComparer.Ordinal);
        private readonly HashSet<string> _submitted = new(StringComparer.Ordinal);
        private readonly object _topicLock = new();
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        private CancellationTokenSource? _cts;
        private Task? _loopTask;
        private string _statusKey = "disconnected";
        private volatile bool _topicsDirty;
        private volatile bool _reconnectRequested;
        private long _nextPingTicks = DateTimeOffset.UtcNow.UtcTicks;
        private long _maxPongTicks = DateTimeOffset.UtcNow.Add(Constants.PingTimeout).UtcTicks;

        public int Index { get; }

        public event Action<WebSocketSlotState>? SlotChanged;
        public event Action<string, string>? LogMessage;

        public PubSubSocket(int index, Func<string> getAccessToken, Func<Uri?> getProxyUri, Func<bool> isDebug)
        {
            Index = index;
            _getAccessToken = getAccessToken;
            _getProxyUri = getProxyUri;
            _isDebug = isDebug;
            EmitState();
        }

        public int TopicCount
        {
            get { lock (_topicLock) return _topics.Count; }
        }

        public bool HasTopic(string id)
        {
            lock (_topicLock) return _topics.ContainsKey(id);
        }

        public WebSocketSlotState GetState()
        {
            lock (_topicLock)
            {
                return new WebSocketSlotState(Index, _statusKey, _topics.Count, Constants.WsTopicsLimit, true);
            }
        }

        public void AddTopics(Queue<PubSubTopic> pending)
        {
            bool changed = false;
            lock (_topicLock)
            {
                while (pending.Count > 0 && _topics.Count < Constants.WsTopicsLimit)
                {
                    PubSubTopic topic = pending.Dequeue();
                    _topics[topic.Id] = topic;
                    changed = true;
                }
            }
            if (changed)
            {
                _topicsDirty = true;
                EmitState();
            }
        }

        public void RemoveTopics(HashSet<string> removeSet)
        {
            bool changed = false;
            lock (_topicLock)
            {
                foreach (string id in removeSet)
                {
                    if (_topics.Remove(id))
                    {
                        changed = true;
                    }
                }
            }
            if (changed)
            {
                _topicsDirty = true;
                EmitState();
            }
        }

        public List<PubSubTopic> DrainTopics()
        {
            lock (_topicLock)
            {
                var copy = _topics.Values.ToList();
                _topics.Clear();
                return copy;
            }
        }

        public void Start()
        {
            if (_loopTask is not null && !_loopTask.IsCompleted) return;
            _cts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
        }

        public async Task StopAsync(bool remove)
        {
            if (_cts is not null)
            {
                SetStatus("disconnecting");
                try { _cts.Cancel(); } catch { }
            }

            if (_loopTask is not null)
            {
                try { await _loopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch { }
                _loopTask = null;
            }

            _cts?.Dispose();
            _cts = null;

            if (remove)
            {
                lock (_topicLock)
                {
                    _topics.Clear();
                    _submitted.Clear();
                }
                _statusKey = "disconnected";
                SlotChanged?.Invoke(new WebSocketSlotState(Index, "disconnected", 0, Constants.WsTopicsLimit, false));
            }
            else
            {
                SetStatus("disconnected");
            }
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            var backoff = new ExponentialBackoff(maximum: 180.0);

            while (!ct.IsCancellationRequested)
            {
                SetStatus("connecting");
                using var ws = new ClientWebSocket();
                Uri? proxyUri = _getProxyUri();
                if (proxyUri is not null)
                {
                    var proxy = new WebProxy(proxyUri);
                    if (!string.IsNullOrEmpty(proxyUri.UserInfo))
                    {
                        string[] parts = proxyUri.UserInfo.Split(':', 2);
                        proxy.Credentials = new NetworkCredential(
                            Uri.UnescapeDataString(parts[0]),
                            parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty);
                    }
                    ws.Options.Proxy = proxy;
                }

                try
                {
                    await ws.ConnectAsync(new Uri(Constants.PubSubEndpoint), ct).ConfigureAwait(false);
                    backoff.Reset();
                    _reconnectRequested = false;
                    _topicsDirty = true;
                    _submitted.Clear();
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    Interlocked.Exchange(ref _nextPingTicks, now.UtcTicks);
                    Interlocked.Exchange(ref _maxPongTicks, now.Add(Constants.PingTimeout).UtcTicks);
                    SetStatus("connected");

                    using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Task recvTask = ReceiveLoopAsync(ws, sessionCts.Token);

                    while (!ct.IsCancellationRequested && !_reconnectRequested && ws.State == WebSocketState.Open && !recvTask.IsCompleted)
                    {
                        await HandlePingAsync(ws, sessionCts.Token).ConfigureAwait(false);
                        await HandleTopicsAsync(ws, sessionCts.Token).ConfigureAwait(false);
                        await Task.Delay(300, sessionCts.Token).ConfigureAwait(false);
                    }

                    sessionCts.Cancel();
                    try { await recvTask.ConfigureAwait(false); } catch { }
                    if (ws.State == WebSocketState.Open)
                    {
                        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false); }
                        catch { }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_isDebug())
                    {
                        LogMessage?.Invoke("DEBUG", $"WebSocket[{Index}] erreur: {ex.Message}");
                    }
                }

                if (ct.IsCancellationRequested) break;
                SetStatus("reconnecting");
                double delay = backoff.NextSeconds();
                try { await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }

            SetStatus("disconnected");
        }

        private async Task HandlePingAsync(ClientWebSocket ws, CancellationToken ct)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            long nowTicks = now.UtcTicks;
            long nextPing = Interlocked.Read(ref _nextPingTicks);
            long maxPong = Interlocked.Read(ref _maxPongTicks);

            if (nowTicks >= nextPing)
            {
                Interlocked.Exchange(ref _nextPingTicks, now.Add(Constants.PingInterval).UtcTicks);
                Interlocked.Exchange(ref _maxPongTicks, now.Add(Constants.PingTimeout).UtcTicks);
                await SendJsonAsync(ws, new JsonObject { ["type"] = "PING" }, ct).ConfigureAwait(false);
            }
            else if (nowTicks >= maxPong)
            {
                LogMessage?.Invoke("WARN", $"WebSocket #{Index + 1} : pas de PONG reçu, reconnexion...");
                _reconnectRequested = true;
            }
        }

        private async Task HandleTopicsAsync(ClientWebSocket ws, CancellationToken ct)
        {
            if (!_topicsDirty) return;
            _topicsDirty = false;
            EmitState();

            List<string> currentIds;
            lock (_topicLock)
            {
                currentIds = [.. _topics.Keys];
            }

            string token = _getAccessToken();
            var removed = _submitted.Except(currentIds, StringComparer.Ordinal).ToList();
            if (removed.Count > 0)
            {
                foreach (string[] batch in removed.Chunk(20))
                {
                    await SendJsonAsync(ws, BuildTopicCommand("UNLISTEN", batch, token), ct).ConfigureAwait(false);
                }
                foreach (string id in removed) _submitted.Remove(id);
            }

            var added = currentIds.Except(_submitted, StringComparer.Ordinal).ToList();
            if (added.Count > 0)
            {
                foreach (string[] batch in added.Chunk(20))
                {
                    await SendJsonAsync(ws, BuildTopicCommand("LISTEN", batch, token), ct).ConfigureAwait(false);
                }
                foreach (string id in added) _submitted.Add(id);
            }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            byte[] buffer = new byte[8192];
            using var ms = new MemoryStream();

            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text) continue;
                string raw = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                if (_isDebug())
                {
                    LogMessage?.Invoke("DEBUG", $"WS[{Index}] recv: {raw}");
                }

                try
                {
                    if (JsonNode.Parse(raw) is not JsonObject msg) continue;
                    string? type = msg["type"]?.GetValue<string>();
                    switch (type)
                    {
                        case "PONG":
                            Interlocked.Exchange(ref _maxPongTicks, Interlocked.Read(ref _nextPingTicks));
                            break;
                        case "RECONNECT":
                            _reconnectRequested = true;
                            return;
                        case "MESSAGE":
                            DispatchMessage(msg);
                            break;
                        case "RESPONSE":
                            break;
                    }
                }
                catch
                {
                    // Ignore malformed frame
                }
            }
        }

        private void DispatchMessage(JsonObject envelope)
        {
            JsonObject? data = envelope["data"] as JsonObject;
            string? topicId = data?["topic"]?.GetValue<string>();
            string? innerRaw = data?["message"]?.GetValue<string>();
            if (string.IsNullOrEmpty(topicId) || string.IsNullOrEmpty(innerRaw)) return;

            PubSubTopic? topic;
            lock (_topicLock)
            {
                _topics.TryGetValue(topicId, out topic);
            }
            if (topic is null) return;

            if (JsonNode.Parse(innerRaw) is JsonObject innerJson)
            {
                _ = Task.Run(async () =>
                {
                    try { await topic.Handler(innerJson).ConfigureAwait(false); }
                    catch (Exception ex) { LogMessage?.Invoke("WARN", $"Erreur handler WS ({topicId}): {ex.Message}"); }
                });
            }
        }

        private async Task SendJsonAsync(ClientWebSocket ws, JsonObject payload, CancellationToken ct)
        {
            if (payload["type"]?.GetValue<string>() != "PING")
            {
                payload["nonce"] = CreateAsciiNonce(30);
            }
            string raw = payload.ToJsonString();
            if (_isDebug())
            {
                LogMessage?.Invoke("DEBUG", $"WS[{Index}] send: {raw}");
            }

            byte[] bytes = Encoding.UTF8.GetBytes(raw);
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private static JsonObject BuildTopicCommand(string type, string[] topics, string token)
        {
            var arr = new JsonArray();
            foreach (string t in topics) arr.Add(t);
            return new JsonObject
            {
                ["type"] = type,
                ["data"] = new JsonObject
                {
                    ["topics"] = arr,
                    ["auth_token"] = token,
                }
            };
        }

        private void SetStatus(string statusKey)
        {
            _statusKey = statusKey;
            EmitState();
        }

        private void EmitState() => SlotChanged?.Invoke(GetState());

        private static string CreateAsciiNonce(int length)
        {
            const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            return string.Create(length, chars, static (span, alphabet) =>
            {
                for (int i = 0; i < span.Length; i++)
                {
                    span[i] = alphabet[Random.Shared.Next(alphabet.Length)];
                }
            });
        }
    }
}
