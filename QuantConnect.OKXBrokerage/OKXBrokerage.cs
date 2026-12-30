using NodaTime;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Packets;
using QuantConnect.Securities;

namespace QuantConnect.Brokerages.OKX;

[BrokerageFactory(typeof(OKXBrokerageFactory))]
public sealed partial class OKXBrokerage : Brokerage, IDataQueueHandler, IDataQueueUniverseProvider
{
    private readonly OKXSymbolMapper _mapper = new();
    private readonly ExchangeClient _client;
    private readonly IOrderProvider _orders;
    private readonly object _lifecycle = new();
    private IDataAggregator _aggregator;
    private CancellationTokenSource _stop;
    private Task _workers = Task.CompletedTask;
    private readonly AsyncLocal<bool> _insideWorker = new();
    private readonly Lazy<Dictionary<Symbol, Instrument>> _instruments;
    private readonly Lazy<Dictionary<(string Id, bool Spot), Instrument>> _byId;
    public override bool IsConnected => _stop is { IsCancellationRequested: false } && _workers is { IsCompleted: false };
    public override bool ConcurrencyEnabled => true;

    // Public data consumers must not accidentally acquire trading permissions from local config.
    public OKXBrokerage() : this(new ExchangeClient(new Settings("", "", "", false))) { }

    internal OKXBrokerage(ExchangeClient client, IDataAggregator aggregator = null, IOrderProvider orders = null)
        : base(nameof(OKXBrokerage))
    {
        AccountBaseCurrency = "USDT";
        _client = client;
        _orders = orders;
        _aggregator = aggregator;
        // A transient catalog failure must not poison the next connection attempt.
        _instruments = new(() =>
        {
            var instruments = _client.Instruments(_mapper).ToDictionary(i => i.Symbol);
            if (instruments.Count == 0) throw new InvalidDataException("No supported OKX instruments.");
            return instruments;
        }, LazyThreadSafetyMode.PublicationOnly);
        _byId = new(() => _instruments.Value.Values.ToDictionary(i => (i.Id, i.Spot)), LazyThreadSafetyMode.PublicationOnly);
    }

    internal Instrument Find(string id, bool spot) => _byId.Value.TryGetValue((id, spot), out var instrument)
        ? instrument : throw new NotSupportedException($"Unsupported OKX instrument: {id}");

    public override void Connect()
    {
        lock (_lifecycle)
        {
            if (IsConnected) return;
            if (_client.Authenticated) _client.CheckAccount();
            var symbols = SymbolPropertiesDatabase.FromDataFolder();
            var hours = MarketHoursDatabase.FromDataFolder();
            var instruments = _instruments.Value;
            foreach (var type in new[] { SecurityType.Crypto, SecurityType.CryptoFuture })
                hours.SetEntryAlwaysOpen("okx", null, type, DateTimeZone.Utc);
            foreach (var instrument in instruments.Values)
                symbols.SetEntry("okx", instrument.Symbol.Value, instrument.Symbol.SecurityType, instrument.Properties);
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            var previous = _workers;
            _workers = Task.Run(async () =>
            {
                _insideWorker.Value = true;
                await previous;
                await Task.WhenAll(StreamAsync(token),
                    _client.PrivateSocketUrl != null ? StreamAsync(token, orders: true) : Task.CompletedTask,
                    _client.Authenticated ? MonitorOrdersAsync(token) : Task.CompletedTask);
            });
        }
    }

    public void SetJob(LiveNodePacket job)
    {
        _aggregator ??= OKXBrokerageFactory.Aggregator();
        Connect();
    }

    public override void Disconnect()
    {
        Task shutdown;
        lock (_lifecycle)
        {
            if (_stop != null)
            {
                var stop = _stop;
                _stop = null;
                stop.Cancel();
                _workers = FinishShutdownAsync(_workers, stop);
            }
            shutdown = _workers;
        }
        // A fill, quote or brokerage callback can request shutdown from the worker that is being stopped.
        if (!_insideWorker.Value && !Monitor.IsEntered(_orderActionLock) && !Monitor.IsEntered(_feedLock))
            shutdown.GetAwaiter().GetResult();
    }

    private static async Task FinishShutdownAsync(Task workers, CancellationTokenSource stop)
    {
        try { await workers.ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Dispose(); }
    }

    public override void Dispose()
    {
        Disconnect();
        _client.Dispose();
        base.Dispose();
    }

    public bool CanPerformSelection() => IsConnected;
    public IEnumerable<Symbol> LookupSymbols(Symbol symbol, bool includeExpired, string securityCurrency = null) =>
        _instruments.Value.Keys.Where(s => s.ID.Market == symbol.ID.Market && s.SecurityType == symbol.SecurityType &&
            (securityCurrency == null || securityCurrency == "USDT") && s.Value.StartsWith(symbol.Value, StringComparison.Ordinal));

    public override IEnumerable<BaseData> GetHistory(Data.HistoryRequest request) => request.TickType == TickType.Trade &&
        request.DataType.IsAssignableFrom(typeof(TradeBar)) ? GetBars(request.Symbol, request.Resolution, request.StartTimeUtc, request.EndTimeUtc) : null;

    public IEnumerable<TradeBar> GetBars(Symbol symbol, Resolution resolution, DateTime startUtc, DateTime endUtc)
    {
        if (!OKXSymbolMapper.Supports(symbol) || resolution is not (Resolution.Minute or Resolution.Hour or Resolution.Daily))
            yield break;
        if (endUtc > DateTime.UtcNow) endUtc = DateTime.UtcNow;
        if (startUtc >= endUtc || !_instruments.Value.TryGetValue(symbol, out var instrument)) yield break;
        var period = resolution.ToTimeSpan();
        var start = startUtc.RoundUp(period);
        var end = endUtc.RoundDown(period);
        // Both venues page backwards from an exclusive end. Bounded windows let LEAN stream oldest first.
        while (start < end)
        {
            var until = start.AddTicks(Math.Min(100 * period.Ticks, (end - start).Ticks));
            var ms = new DateTimeOffset(until, TimeSpan.Zero).ToUnixTimeMilliseconds();
            foreach (var bar in _client.Candles(instrument, resolution, ms)
                .Where(b => b.Time >= start && b.EndTime <= until).DistinctBy(b => b.Time).OrderBy(b => b.Time))
                yield return bar;
            start = until;
        }
    }

    private void Warn(string message) => OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, -1, message));
}
