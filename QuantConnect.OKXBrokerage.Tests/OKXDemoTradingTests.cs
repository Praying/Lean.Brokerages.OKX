using System.Collections.Concurrent;
using System.Diagnostics;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Algorithm;
using QuantConnect.Configuration;
using QuantConnect.Data.Market;
using QuantConnect.Lean.Engine.DataFeeds;
using QuantConnect.Lean.Engine.Results;
using QuantConnect.Lean.Engine.TransactionHandlers;
using QuantConnect.Orders;
using QuantConnect.Packets;
using QuantConnect.Securities;
using QuantConnect.Util;

namespace QuantConnect.Brokerages.OKX.Tests;

[TestFixture, NonParallelizable]
public sealed class OKXDemoTradingTests
{
    private LiveNodePacket _job;
    private QCAlgorithm _algorithm;
    private BrokerageTransactionHandler _transactions;
    private DefaultDataProvider _data;
    private ExchangeClient _client;
    private OKXBrokerage _brokerage;
    private readonly ConcurrentQueue<OrderEvent> _events = new();

    [SetUp]
    public void SetUp()
    {
        var path = Environment.GetEnvironmentVariable("OKX_DEMO_ENV_FILE");
        Assert.That(path, Is.Not.Null.And.Not.Empty, "Set OKX_DEMO_ENV_FILE to the local demo credential file.");
        var credentials = File.ReadLines(path).Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split('=', 2)).Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim().Trim('"', '\''));
        _job = new LiveNodePacket
        {
            BrokerageData = new()
            {
                ["okx-api-key"] = credentials["OKX_API_KEY"],
                ["okx-api-secret"] = credentials["OKX_API_SECRET"],
                ["okx-passphrase"] = credentials["OKX_PASSPHRASE"],
                ["okx-demo"] = "true"
            }
        };
        var settings = Settings.Read(_job.BrokerageData);
        Assert.That(settings.Demo && settings.Authenticated, Is.True);
        _client = new ExchangeClient(settings);
        Assert.That(_client.PrivateSocketUrl.AbsoluteUri, Is.EqualTo("wss://wspap.okx.com/ws/v5/private"));
        Config.Set("data-folder", Path.GetFullPath("../../../../Lean/Data", TestContext.CurrentContext.TestDirectory));
        Globals.Reset();
        _events.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        StopEngine();
        _client?.Dispose();
    }

    private void StopEngine()
    {
        _transactions?.Exit();
        _brokerage?.Dispose();
        _data?.Dispose();
        _transactions = null;
        _brokerage = null;
        _data = null;
        Composer.Instance.Reset();
    }

    private void Connect()
    {
        using var factory = new OKXBrokerageFactory();
        _algorithm = new QCAlgorithm();
        var hours = MarketHoursDatabase.FromDataFolder();
        var types = RegisteredSecurityDataTypesProvider.Null;
        var service = new SecurityService(_algorithm.Portfolio.CashBook, hours, SymbolPropertiesDatabase.FromDataFolder(),
            _algorithm, types, new SecurityCacheProvider(_algorithm.Portfolio), algorithm: _algorithm);
        _algorithm.Securities.SetSecurityService(service);
        _data = new DefaultDataProvider();
        var permissions = new DataPermissionManager();
        var selection = new UniverseSelection(_algorithm, service, permissions, _data);
        _algorithm.SubscriptionManager.SetDataManager(new DataManager(new NullDataFeed(), selection, _algorithm,
            new TimeKeeper(DateTime.UtcNow, TimeZones.Utc), hours, true, types, permissions));
        _algorithm.SetLiveMode(true);
        _algorithm.SetDateTime(DateTime.UtcNow);
        _brokerage = (OKXBrokerage)factory.CreateBrokerage(_job, _algorithm);
        // Capture exchange quantities before LEAN deducts spot buy fees paid in the base currency.
        _brokerage.OrdersStatusChanged += (_, batch) => { foreach (var item in batch) _events.Enqueue(item.Clone()); };
        _brokerage.Message += (_, message) => TestContext.Progress.WriteLine(message.ToString());
        _brokerage.Connect();
        _algorithm.SetAccountCurrency(_brokerage.AccountBaseCurrency);
        _algorithm.SetBrokerageModel(factory.GetBrokerageModel(_algorithm.Transactions));
        _transactions = new BrokerageTransactionHandler();
        _algorithm.Transactions.SetOrderProcessor(_transactions);
        _transactions.Initialize(_algorithm, _brokerage, new BacktestingResultHandler());
        WaitFor(() => _brokerage.OrderStreamReady, "private WebSocket login and orders subscription");
    }

    private void AddSecurity(Instrument instrument)
    {
        var bid = _client.BestBid(instrument);
        var wallet = Wallet();
        _algorithm.SetCash(wallet.Quote);
        _algorithm.SetCash("BTC", wallet.Base, bid);
        Security security = instrument.Spot
            ? _algorithm.AddCrypto("BTCUSDT", Resolution.Minute, OKXSymbolMapper.MarketName)
            : _algorithm.AddCryptoFuture("BTCUSDT", Resolution.Minute, OKXSymbolMapper.MarketName);
        Assert.That(security.Symbol, Is.EqualTo(instrument.Symbol));
        Assert.That(security.SymbolProperties.LotSize, Is.EqualTo(instrument.Step));
        security.SetMarketPrice(new Tick(DateTime.UtcNow, instrument.Symbol, "", "", instrument.Minimum, bid));
        _algorithm.SetFinishedWarmingUp();
    }

    [Test, Explicit("Read-only checks on the OKX demo account")]
    public void DemoPrivateAccount()
    {
        Connect();
        Assert.That(_brokerage.GetCashBalance().Any(cash => cash.Currency == "USDT"), Is.True);
        TestContext.Progress.WriteLine($"OKX demo private channel ready, open orders {_brokerage.GetOpenOrders().Count}, " +
            $"swap positions {_brokerage.GetAccountHoldings().Count}.");
    }

    private Instrument PrepareOrder(bool spot)
    {
        Connect();
        Assert.That(_brokerage.GetOpenOrders(), Is.Empty, "A dedicated demo account is required");
        Assert.That(_brokerage.GetAccountHoldings(), Is.Empty, "The demo account already has a swap position");
        Assert.That(_brokerage.GetCashBalance().Any(cash => cash.Currency == "USDT" && cash.Amount > 0), Is.True);
        var instrument = _brokerage.Find(spot ? "BTC-USDT" : "BTC-USDT-SWAP", spot);
        Assert.That(instrument.Minimum, Is.InRange(instrument.Step, .0002m));
        AddSecurity(instrument);
        return instrument;
    }

    [TestCase(true, false), TestCase(false, false), TestCase(false, true)]
    [Explicit("Creates, imports, amends and cancels one OKX demo order")]
    public void DemoTradingLifecycle(bool spot, bool missCancellation)
    {
        var instrument = PrepareOrder(spot);
        var price = decimal.Floor(_client.BestBid(instrument) * .85m / instrument.Tick) * instrument.Tick;
        var ticket = _algorithm.LimitOrder(instrument.Symbol, instrument.Minimum, price);
        string id = null;
        try
        {
            WaitFor(() => ticket.Status is OrderStatus.Submitted or OrderStatus.Invalid, "submitted limit order");
            Assert.That(ticket.Status, Is.EqualTo(OrderStatus.Submitted), ticket.GetMostRecentOrderResponse().ErrorMessage);
            id = _transactions.GetOrderById(ticket.OrderId).BrokerId.Single();
            var live = _client.Detail(instrument, id);
            Assert.That(live.Required("state"), Is.EqualTo("live"));
            Assert.That(_client.Detail(instrument, live.Required("clOrdId"), client: true).Required("ordId"), Is.EqualTo(id));

            // A new instance must recover the working order from the exchange alone.
            StopEngine();
            Connect();
            AddSecurity(instrument);
            var imported = (LimitOrder)_brokerage.GetOpenOrders().Single(o => o.BrokerId.Contains(id));
            _transactions.AddOpenOrder(imported, _algorithm);
            ticket = _transactions.GetOrderTicket(imported.Id);
            Assert.That(imported.Symbol, Is.EqualTo(instrument.Symbol));
            Assert.That(imported.Quantity, Is.EqualTo(instrument.Minimum));
            Assert.That(imported.LimitPrice, Is.EqualTo(price));
            var amendment = new UpdateOrderFields
            {
                LimitPrice = price + instrument.Tick,
                Quantity = instrument.Minimum * 2
            };
            Assert.That(ticket.Update(amendment).IsSuccess, Is.True);
            WaitFor(() => ticket.Status == OrderStatus.UpdateSubmitted, "LEAN limit update");
            var changed = _client.Detail(instrument, id);
            Assert.That(changed.Number("px"), Is.EqualTo(amendment.LimitPrice));
            Assert.That(changed.Number("sz") * instrument.Unit, Is.EqualTo(amendment.Quantity));
            if (missCancellation)
            {
                _brokerage.Disconnect();
                Assert.That(FinishOrder(instrument, id).Required("state"), Is.EqualTo("canceled"));
                _brokerage.Connect();
                WaitFor(() => _brokerage.OrderStreamReady, "private orders resubscription");
            }
            else
            {
                Assert.That(ticket.Cancel().IsSuccess, Is.True);
            }
            WaitFor(() => ticket.Status == OrderStatus.Canceled, "LEAN cancellation event");
            var final = _client.Detail(instrument, id);
            Assert.That(final.Required("state"), Is.EqualTo("canceled"));
            Assert.That(final.Number("accFillSz"), Is.Zero);
            Assert.That(_events.Select(e => e.Status),
                Is.EqualTo(new[] { OrderStatus.Submitted, OrderStatus.UpdateSubmitted, OrderStatus.Canceled }));
            if (missCancellation) Assert.That(_events.Last().Message, Is.EqualTo("OKX REST reconciliation"));
            TestContext.Progress.WriteLine($"{instrument.Id} imported after restart, amended price and size, canceled via {_events.Last().Message}.");
        }
        finally
        {
            id ??= _transactions?.GetOrderById(ticket.OrderId)?.BrokerId.SingleOrDefault();
            if (id != null) FinishOrder(instrument, id);
        }
        Assert.That(_brokerage.GetOpenOrders(), Is.Empty);
        Assert.That(_brokerage.GetAccountHoldings(), Is.Empty);
    }

    [Test, Explicit("Verifies OKX rejection of a reduce-only order on a flat demo account")]
    public void DemoRejectReduceOnlyWithoutPosition()
    {
        var instrument = PrepareOrder(false);
        var price = decimal.Ceiling(_client.BestBid(instrument) * 1.15m / instrument.Tick) * instrument.Tick;
        var messages = new ConcurrentQueue<BrokerageMessageEvent>();
        _brokerage.Message += (_, message) => messages.Enqueue(message);
        var ticket = _algorithm.LimitOrder(instrument.Symbol, -instrument.Minimum, price,
            orderProperties: new OKXOrderProperties { ReduceOnly = true });
        try
        {
            WaitFor(() => ticket.Status is OrderStatus.Submitted or OrderStatus.Invalid, "reduce-only rejection");
            Assert.That(ticket.Status, Is.EqualTo(OrderStatus.Invalid));
            Assert.That(ticket.OrderEvents.Count(e => e.Status == OrderStatus.Invalid), Is.EqualTo(1));
            Assert.That(messages.Any(m => m.Code == "51169"), Is.True);
        }
        finally
        {
            var id = _transactions.GetOrderById(ticket.OrderId)?.BrokerId.SingleOrDefault();
            if (id != null) FinishOrder(instrument, id);
        }
        Assert.That(_brokerage.GetOpenOrders(), Is.Empty);
        Assert.That(_brokerage.GetAccountHoldings(), Is.Empty);
    }

    [TestCase(true, 1), TestCase(false, 1), TestCase(false, -1)]
    [Explicit("Trades small BTC-USDT spot or linear swap orders on a dedicated OKX demo account")]
    public void DemoMarketRoundTrip(bool spot, int direction)
    {
        var instrument = PrepareOrder(spot);
        var before = Wallet();
        // Buy enough spot BTC for a valid closing sale after the base-currency fee.
        var quantity = spot ? 2 * instrument.Minimum : direction * instrument.Minimum;
        var openingTicket = _algorithm.MarketOrder(instrument.Symbol, quantity);
        Order opening = null;
        Order closing = null;
        try
        {
            WaitFor(() => openingTicket.Status.IsClosed(), "opening fill");
            Assert.That(openingTicket.Status, Is.EqualTo(OrderStatus.Filled), openingTicket.GetMostRecentOrderResponse().ErrorMessage);
            if (!spot)
                WaitFor(() => _brokerage.GetAccountHoldings().Any(h => h.Symbol == instrument.Symbol && h.Quantity == quantity),
                    "signed swap position");
        }
        finally
        {
            opening = _transactions.GetOrderById(openingTicket.OrderId);
            if (opening?.BrokerId.Count == 1)
                closing = CloseOwnFill(instrument, opening);
        }
        Assert.That(closing, Is.Not.Null);
        Assert.That(_brokerage.GetOpenOrders(), Is.Empty);
        Assert.That(_brokerage.GetAccountHoldings(), Is.Empty);
        var entry = CheckFills(instrument, opening);
        var exit = CheckFills(instrument, closing);
        var quoteChange = entry.Quote + exit.Quote;
        var baseChange = entry.Base + exit.Base;
        Assert.That(Math.Abs(baseChange), Is.LessThan(instrument.Step));
        WaitFor(() =>
        {
            var after = Wallet();
            return Math.Abs(after.Quote - before.Quote - quoteChange) <= .0000001m &&
                Math.Abs(after.Base - before.Base - baseChange) <= .000000000001m;
        }, $"wallet settlement (expected deltas {baseChange} BTC, {quoteChange} USDT)");
        Assert.That(_events.Count(e => e.Status == OrderStatus.Filled), Is.EqualTo(2));
        Assert.That(_algorithm.Portfolio.CashBook["BTC"].Amount - before.Base, Is.EqualTo(baseChange).Within(.000000000001m));
        Assert.That(_algorithm.Portfolio.CashBook["USDT"].Amount - before.Quote, Is.EqualTo(quoteChange).Within(.0000001m));
        Assert.That(_algorithm.Portfolio[instrument.Symbol].Quantity, Is.EqualTo(baseChange).Within(.000000000001m));
        Assert.That(_algorithm.RunTimeError, Is.Null);
        TestContext.Progress.WriteLine($"Reconciled {instrument.Id} round trip, wallet deltas {baseChange} BTC, {quoteChange} USDT.");
    }

    private (decimal Base, decimal Quote) Wallet()
    {
        var wallet = _brokerage.GetCashBalance().ToDictionary(cash => cash.Currency, cash => cash.Amount);
        return (wallet.GetValueOrDefault("BTC"), wallet["USDT"]);
    }

    private Order CloseOwnFill(Instrument instrument, Order opening)
    {
        var row = FinishOrder(instrument, opening.BrokerId.Single());
        var size = row.Number("accFillSz") * instrument.Unit;
        if (size == 0) return null;
        if (instrument.Spot && row.Text("feeCcy") == "BTC") size += row.Number("fee");
        size = decimal.Floor(size / instrument.Step) * instrument.Step;
        Assert.That(size, Is.InRange(instrument.Minimum, opening.AbsoluteQuantity));
        var ticket = _algorithm.MarketOrder(instrument.Symbol, -Math.Sign(opening.Quantity) * size,
            orderProperties: new OKXOrderProperties { ReduceOnly = !instrument.Spot });
        WaitFor(() => ticket.Status.IsClosed(), "closing fill");
        Assert.That(ticket.Status, Is.EqualTo(OrderStatus.Filled), ticket.GetMostRecentOrderResponse().ErrorMessage);
        if (!instrument.Spot)
            WaitFor(() => _brokerage.GetAccountHoldings().Count == 0, "swap position closed");
        return _transactions.GetOrderById(ticket.OrderId);
    }

    private (decimal Base, decimal Quote) CheckFills(Instrument instrument, Order order)
    {
        var id = order.BrokerId.Single();
        var detail = _client.Detail(instrument, id);
        Assert.That(detail.Required("state"), Is.EqualTo("filled"));
        if (instrument.Spot) Assert.That(detail.Required("tgtCcy"), Is.EqualTo("base_ccy"));
        if (order.Properties is OKXOrderProperties { ReduceOnly: true })
            Assert.That(detail.Required("reduceOnly"), Is.EqualTo("true"));
        JArray trades = null;
        WaitFor(() =>
        {
            trades = _client.Fills(instrument, id);
            return trades.Sum(t => t.Number("fillSz")) == detail.Number("accFillSz");
        }, "OKX trade history");
        Assert.That(trades.All(t => t.Required("ordId") == id && t.Required("instId") == instrument.Id), Is.True);
        var size = trades.Sum(t => t.Number("fillSz")) * instrument.Unit;
        var value = trades.Sum(t => t.Number("fillPx") * t.Number("fillSz")) * instrument.Unit;
        var fee = -trades.Sum(t => t.Number("fee"));
        var currency = trades.Select(t => t.Required("feeCcy")).Distinct().Single();
        var fills = _events.Where(e => e.OrderId == order.Id && e.Status.IsFill()).ToList();
        var sign = Math.Sign(order.Quantity);
        // A base-sized spot market buy can complete just below sz. The fills settle at accFillSz.
        Assert.That(detail.Number("sz") * instrument.Unit, Is.EqualTo(order.AbsoluteQuantity));
        Assert.That(size, Is.Positive);
        Assert.That(size, Is.EqualTo(detail.Number("accFillSz") * instrument.Unit));
        if (!instrument.Spot || sign < 0) Assert.That(size, Is.EqualTo(order.AbsoluteQuantity));
        Assert.That(fills.Sum(e => e.FillQuantity), Is.EqualTo(sign * size));
        Assert.That(fills.Sum(e => e.FillPrice * e.AbsoluteFillQuantity), Is.EqualTo(value).Within(.00000001m));
        Assert.That(fills.Sum(e => e.OrderFee.Value.Amount), Is.EqualTo(fee));
        Assert.That(fills.All(e => e.FillPriceCurrency == "USDT" && e.OrderFee.Value.Currency == currency), Is.True);
        var ticket = _transactions.GetOrderTicket(order.Id);
        var settled = sign * size - (currency == "BTC" ? fee : 0);
        Assert.That(ticket.QuantityFilled, Is.EqualTo(settled));
        Assert.That(ticket.AverageFillPrice, Is.EqualTo(value / size).Within(instrument.Tick));
        TestContext.Progress.WriteLine($"{instrument.Id} {order.Direction} {size} BTC at {value / size}, fee {fee} {currency} via {fills.Last().Message}.");
        return (settled, -sign * value - (currency == "USDT" ? fee : 0));
    }

    private JObject FinishOrder(Instrument instrument, string id)
    {
        // Clean up by this test's order ID even if a reconnect or assertion failed.
        var row = _client.Detail(instrument, id);
        if (row.Required("state") is "live" or "partially_filled")
        {
            _client.Cancel(instrument, id);
            WaitFor(() =>
            {
                row = _client.Detail(instrument, id);
                return row.Required("state") is "filled" or "canceled" or "mmp_canceled";
            }, "terminal order state");
        }
        return row;
    }

    private static void WaitFor(Func<bool> condition, string description)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            if (condition()) return;
            Thread.Sleep(250);
        }
        Assert.Fail($"Timed out waiting for {description}");
    }
}
