using System.Net.WebSockets;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QuantConnect.Data;

namespace QuantConnect.Brokerages.OKX;

public sealed partial class OKXBrokerage
{
    private readonly object _feedLock = new();
    private readonly HashSet<SubscriptionDataConfig> _subscriptions = new();
    private volatile bool _orderStreamReady;
    internal bool OrderStreamReady => _orderStreamReady;

    public IEnumerator<BaseData> Subscribe(SubscriptionDataConfig dataConfig, EventHandler newDataAvailableHandler)
    {
        if (!OKXSymbolMapper.Supports(dataConfig.Symbol) || dataConfig.TickType is not (TickType.Trade or TickType.Quote) ||
            !_instruments.Value.ContainsKey(dataConfig.Symbol)) return null;
        lock (_feedLock)
        {
            var enumerator = _aggregator.Add(dataConfig, newDataAvailableHandler);
            _subscriptions.Add(dataConfig);
            return enumerator;
        }
    }

    public void Unsubscribe(SubscriptionDataConfig dataConfig)
    {
        lock (_feedLock)
        {
            if (_subscriptions.Remove(dataConfig)) _aggregator.Remove(dataConfig);
        }
    }

    private HashSet<string> Topics()
    {
        lock (_feedLock)
            return _subscriptions.Select(c => ExchangeClient.Topic(_instruments.Value[c.Symbol], c.TickType).ToString(Formatting.None)).ToHashSet();
    }

    private async Task StreamAsync(CancellationToken token, bool orders = false)
    {
        var uri = orders ? _client.PrivateSocketUrl : _client.SocketUrl;
        var retry = 1;
        while (!token.IsCancellationRequested)
        {
            if (!orders && Topics().Count == 0) { await Task.Delay(250, token); continue; }
            using var socket = new ClientWebSocket();
            using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                session.CancelAfter(TimeSpan.FromSeconds(15));
                await socket.ConnectAsync(uri, session.Token);
                var buffer = new byte[16384];
                using var frame = new MemoryStream();
                if (orders)
                {
                    await SendAsync(socket, _client.Login(DateTimeOffset.UtcNow), session.Token);
                    var login = await ReadMessageAsync(socket, buffer, frame, session.Token);
                    if (login.Text("event") != "login" || login.Text("code") != "0")
                        throw new InvalidDataException($"OKX order stream login failed ({login.Text("code")}).");
                    var topic = new JObject { ["channel"] = "orders", ["instType"] = "ANY" };
                    await SendAsync(socket, new JObject { ["op"] = "subscribe", ["args"] = new JArray(topic) }, session.Token);
                    var subscribed = await ReadMessageAsync(socket, buffer, frame, session.Token);
                    if (subscribed.Text("event") != "subscribe" || subscribed["arg"]?.Text("channel") != "orders")
                        throw new InvalidDataException($"OKX order channel subscription failed ({subscribed.Text("code")}).");
                    _orderStreamReady = true;
                }
                session.CancelAfter(Timeout.Infinite);
                var receive = ReceiveAsync(socket, buffer, frame, orders, session.Token);
                try
                {
                    var active = new HashSet<string>();
                    var lastPing = Environment.TickCount64;
                    while (!receive.IsCompleted)
                    {
                        if (!orders)
                        {
                            var desired = Topics();
                            if (desired.Count == 0) break;
                            await SendTopics(socket, "unsubscribe", active.Except(desired), session.Token);
                            await SendTopics(socket, "subscribe", desired.Except(active), session.Token);
                            active = desired;
                        }
                        if (Environment.TickCount64 - lastPing >= 15000)
                        {
                            await socket.SendAsync("ping"u8.ToArray(), WebSocketMessageType.Text, true, session.Token);
                            lastPing = Environment.TickCount64;
                            retry = 1;
                        }
                        await Task.Delay(500, session.Token);
                    }
                }
                finally
                {
                    if (orders) _orderStreamReady = false;
                    var stopped = receive.IsCompleted;
                    session.Cancel();
                    try { await receive; }
                    catch (OperationCanceledException) when (!stopped || token.IsCancellationRequested) { }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                var source = orders ? "order stream disconnected, using REST" : "public feed disconnected";
                Warn($"OKX {source}: {ex.Message}. Retrying in {retry}s.");
                await Task.Delay(TimeSpan.FromSeconds(retry), token);
                retry = Math.Min(30, retry * 2);
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
        }
    }

    private static async Task<JObject> ReadMessageAsync(ClientWebSocket socket, byte[] buffer, MemoryStream frame, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        frame.SetLength(0);
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close) throw new WebSocketException("Peer closed the feed");
            frame.Write(buffer, 0, result.Count);
            if (frame.Length > 1024 * 1024) throw new InvalidDataException("Oversize feed message");
        } while (!result.EndOfMessage);
        var text = Encoding.UTF8.GetString(frame.GetBuffer(), 0, (int)frame.Length);
        return text == "pong" ? null : JObject.Parse(text);
    }

    private async Task ReceiveAsync(ClientWebSocket socket, byte[] buffer, MemoryStream frame, bool orders, CancellationToken ct)
    {
        while (true)
        {
            var message = await ReadMessageAsync(socket, buffer, frame, ct);
            if (message == null) continue;
            if (message.Text("event") is "error" or "notice")
                throw new InvalidDataException($"OKX WebSocket event {message.Text("code")}");
            if (message["data"] == null) continue;
            if (orders)
            {
                if (message["arg"]?.Text("channel") != "orders") continue;
                foreach (var row in message["data"]) ProcessOrderUpdate(row, fromStream: true);
                continue;
            }
            foreach (var tick in ExchangeClient.Ticks(message, Find))
                lock (_feedLock) _aggregator.Update(tick);
        }
    }

    private static Task SendAsync(ClientWebSocket socket, JObject message, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message.ToString(Formatting.None)), WebSocketMessageType.Text, true, ct);

    private static async Task SendTopics(ClientWebSocket socket, string op, IEnumerable<string> topics, CancellationToken ct)
    {
        foreach (var batch in topics.Chunk(20))
        {
            var message = new JObject { ["op"] = op, ["args"] = new JArray(batch.Select(JObject.Parse)) };
            await SendAsync(socket, message, ct);
            await Task.Delay(200, ct);
        }
    }
}
