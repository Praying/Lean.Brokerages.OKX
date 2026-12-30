using System.Collections.Concurrent;
using System.Net;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Orders;

namespace QuantConnect.Brokerages.OKX.Tests;

public sealed partial class OKXBrokerageTests
{
    private const string Canceled = """[{"ordId":"77","state":"canceled","accFillSz":"0","avgPx":"","fee":"0","feeCcy":"USDT","uTime":"1700000000002"}]""";
    private const string Amended = """[{"ordId":"77","state":"live","sz":"2","px":"61000","accFillSz":"0","avgPx":"","fee":"0","feeCcy":"USDT","uTime":"1700000000001"}]""";

    [Test]
    public void PrivateCatalogAndReadRetriesUseFreshSignatures()
    {
        var handler = new Handler(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("unavailable")
        }, SpotList, SwapList);
        using var client = new ExchangeClient(Demo, handler);
        Assert.That(client.Instruments(_mapper).Count(), Is.EqualTo(2));
        Assert.That(handler.Requests, Has.Count.EqualTo(3));
        foreach (var request in handler.Requests)
        {
            Assert.That(request.Path, Does.StartWith("/api/v5/account/instruments?instType="));
            Assert.That(request.Headers[DemoHeader], Is.EqualTo("1"));
        }
        Assert.That(handler.Requests[1].Headers[Prefix + "SIGN"], Is.Not.EqualTo(handler.Requests[0].Headers[Prefix + "SIGN"]));
    }

    [Test]
    public void EmptyPlacementResponseResolvesByClientIdWithoutReposting()
    {
        var handler = new Handler(Account, SpotList, SwapList, "[]", Filled, Filled);
        using var brokerage = new OKXBrokerage(new ExchangeClient(Demo, handler));
        brokerage.Connect();
        var order = new MarketOrder(Future, .02m, DateTime.UtcNow);
        Assert.That(brokerage.PlaceOrder(order), Is.True);
        Assert.That(order.BrokerId.Single(), Is.EqualTo("77"));
        Assert.That(handler.Requests.Count(r => r.Method == "POST"), Is.EqualTo(1));
        Assert.That(handler.Requests[4].Path, Does.Contain("clOrdId="));
    }

    [Test]
    public void TimeoutsReconcileAmendAndCancelWithoutReposting()
    {
        var handler = new Handler(Account, SpotList, SwapList, Accepted, new TaskCanceledException(), Amended,
            new TaskCanceledException(), Canceled, Canceled);
        using var brokerage = new OKXBrokerage(new ExchangeClient(Demo, handler));
        var events = new ConcurrentQueue<OrderStatus>();
        brokerage.OrdersStatusChanged += (_, batch) => { foreach (var evt in batch) events.Enqueue(evt.Status); };
        brokerage.Connect();
        var order = new LimitOrder(Future, .02m, 60000m, DateTime.UtcNow);
        Assert.That(brokerage.PlaceOrder(order), Is.True);
        order.ApplyUpdateOrderRequest(new UpdateOrderRequest(DateTime.UtcNow, order.Id, new UpdateOrderFields { LimitPrice = 61000m }));
        Assert.That(brokerage.UpdateOrder(order), Is.True);
        Assert.That(brokerage.CancelOrder(order), Is.True);
        Assert.That(SpinWait.SpinUntil(() => events.Contains(OrderStatus.Canceled), 5000), Is.True);
        brokerage.Disconnect();
        Assert.That(handler.Requests.Count(r => r.Method == "POST"), Is.EqualTo(3));
        Assert.That(events, Is.EqualTo(new[] { OrderStatus.Submitted, OrderStatus.UpdateSubmitted, OrderStatus.Canceled }));
    }

    [Test]
    public void RejectedAmendRestoresAcceptedLimitAndQuantity()
    {
        var rejected = """[{"ordId":"77","sCode":"51503","sMsg":"Cannot amend order"}]""";
        var handler = new Handler(Account, SpotList, SwapList, Accepted, rejected);
        using var brokerage = new OKXBrokerage(new ExchangeClient(Demo, handler));
        brokerage.Connect();
        var order = new LimitOrder(Future, .02m, 60000m, DateTime.UtcNow);
        Assert.That(brokerage.PlaceOrder(order), Is.True);
        order.ApplyUpdateOrderRequest(new UpdateOrderRequest(DateTime.UtcNow, order.Id,
            new UpdateOrderFields { LimitPrice = 61000m, Quantity = .03m }));
        Assert.That(brokerage.UpdateOrder(order), Is.False);
        Assert.That(order.LimitPrice, Is.EqualTo(60000m));
        Assert.That(order.Quantity, Is.EqualTo(.02m));
        Assert.That(handler.Requests, Has.Count.EqualTo(5));
    }

    [Test]
    public void CannotAmendAnOrderAcrossZero()
    {
        var handler = new Handler(Account, SpotList, SwapList, Pending, Accepted);
        using var brokerage = new OKXBrokerage(new ExchangeClient(Demo, handler));
        brokerage.Connect();
        var order = brokerage.GetOpenOrders().Single();
        var request = new UpdateOrderRequest(DateTime.UtcNow, order.Id, new UpdateOrderFields { Quantity = .02m });
        Assert.That(new OKXBrokerageModel().CanUpdateOrder(null, order, request, out _), Is.False);
        order.ApplyUpdateOrderRequest(request);
        Assert.That(brokerage.UpdateOrder(order), Is.False);
        Assert.That(order.Quantity, Is.EqualTo(-.02m));
        Assert.That(handler.Requests.All(r => r.Method == "GET"), Is.True);
    }

    [Test]
    public void SpotMarketBuyUsesActualFillEvenWhenTheLastPushHasZeroFillSize()
    {
        var handler = new Handler(Account, SpotList, SwapList, Accepted);
        using var brokerage = new OKXBrokerage(new ExchangeClient(Demo, handler));
        var events = new ConcurrentQueue<OrderEvent>();
        brokerage.OrdersStatusChanged += (_, batch) => { foreach (var item in batch) events.Enqueue(item); };
        brokerage.Connect();
        var order = new MarketOrder(Spot, .00004m, DateTime.UtcNow);
        Assert.That(brokerage.PlaceOrder(order), Is.True);
        var row = JObject.Parse("""
            {"ordId":"77","instId":"BTC-USDT","state":"filled","sz":"0.00004","accFillSz":"0.00003999",
             "avgPx":"48716.7","fillSz":"0","fee":"-0.00000003999","feeCcy":"BTC",
             "uTime":"1700000000002","fillTime":"1700000000001"}
            """);
        brokerage.ProcessOrderUpdate(row, fromStream: true);
        brokerage.ProcessOrderUpdate(row);
        var fill = events.Single(e => e.Status == OrderStatus.Filled);
        Assert.That(fill.FillQuantity, Is.EqualTo(.00003999m));
        Assert.That(fill.OrderFee.Value.Currency, Is.EqualTo("BTC"));
        Assert.That(fill.FillQuantity - fill.OrderFee.Value.Amount, Is.EqualTo(.00003995001m));
        Assert.That(fill.UtcTime, Is.EqualTo(row["fillTime"].Utc()));
    }

    [Test]
    public void InterleavedStreamAndRestOnlyApplyNewFillsAfterImport()
    {
        using var brokerage = new OKXBrokerage(new ExchangeClient(Demo, new Handler(Pending, SpotList, SwapList)));
        var events = new ConcurrentQueue<OrderEvent>();
        brokerage.OrdersStatusChanged += (_, batch) => { foreach (var item in batch) events.Enqueue(item); };
        var imported = brokerage.GetOpenOrders().Single();
        var partial = JArray.Parse(Filled).One();
        partial["state"] = "partially_filled";
        partial["uTime"] = "1700000000001";
        var final = (JObject)partial.DeepClone();
        final["state"] = "filled";
        final["accFillSz"] = "3";
        final["avgPx"] = "59999";
        final["fee"] = "-0.6";
        final["uTime"] = "1700000000002";
        brokerage.ProcessOrderUpdate(partial, fromStream: true);
        brokerage.ProcessOrderUpdate(JArray.Parse(Pending).One());
        brokerage.ProcessOrderUpdate(partial);
        Parallel.Invoke(() => brokerage.ProcessOrderUpdate(final), () => brokerage.ProcessOrderUpdate(final, fromStream: true));
        Assert.That(events.Select(e => e.Status), Is.EqualTo(new[] { OrderStatus.PartiallyFilled, OrderStatus.Filled }));
        Assert.That(events.Sum(e => e.FillQuantity), Is.EqualTo(imported.Quantity));
        Assert.That(events.Sum(e => e.OrderFee.Value.Amount), Is.EqualTo(.5m));
        Assert.That(events.Select(e => e.FillPrice), Is.EqualTo(new[] { 59999m, 59997m }));
    }

    [Test]
    public void DuplicateRequestsForSameOrderReachExchangeOnce()
    {
        var handler = new Handler(Account, SpotList, SwapList, Accepted, CancelAck, Canceled);
        using var brokerage = new OKXBrokerage(new ExchangeClient(Demo, handler));
        brokerage.Connect();
        var order = new LimitOrder(Future, .02m, 60000m, DateTime.UtcNow);
        var placed = new bool[2];
        Parallel.For(0, 2, i => placed[i] = brokerage.PlaceOrder(order));
        Assert.That(placed.Count(result => result), Is.EqualTo(1));
        Assert.That(brokerage.CancelOrder(order), Is.True);
        Assert.That(brokerage.CancelOrder(order), Is.True);
        Assert.That(handler.Requests.Count(r => r.Method == "POST"), Is.EqualTo(2));
    }

    [Test]
    public void UnknownPlacementStopsNewSubmissionsUntilReconciled()
    {
        var handler = new Handler(Account, SpotList, SwapList, null, "[]");
        using var brokerage = new OKXBrokerage(new ExchangeClient(Demo, handler));
        var messages = new List<BrokerageMessageEvent>();
        brokerage.Message += (_, message) => messages.Add(message);
        brokerage.Connect();
        var order = new MarketOrder(Future, .02m, DateTime.UtcNow);
        Assert.That(brokerage.PlaceOrder(order), Is.False);
        Assert.That(brokerage.PlaceOrder(order), Is.False);
        var clientId = JObject.Parse(handler.Requests.Single(r => r.Method == "POST").Body).Required("clOrdId");
        Assert.That(messages.Single(m => m.Type == BrokerageMessageType.Error).Message, Does.Contain(clientId));
        Assert.That(order.BrokerId, Is.Empty);
    }

    [Test]
    public void LoginUsesSecondsAndDemoOrderSocket()
    {
        using var client = new ExchangeClient(Demo);
        var login = client.Login(DateTimeOffset.FromUnixTimeMilliseconds(1700000000500));
        Assert.That(client.PrivateSocketUrl.AbsoluteUri, Is.EqualTo("wss://wspap.okx.com/ws/v5/private"));
        Assert.That(login.Required("op"), Is.EqualTo("login"));
        var arg = login["args"].Single();
        Assert.That(arg.Required("timestamp"), Is.EqualTo("1700000000"));
        Assert.That(arg.Required("apiKey"), Is.EqualTo(Demo.Key));
        Assert.That(arg.Required("passphrase"), Is.EqualTo(Demo.Passphrase));
        var signature = System.Security.Cryptography.HMACSHA256.HashData("test-secret"u8,
            "1700000000GET/users/self/verify"u8);
        Assert.That(arg.Required("sign"), Is.EqualTo(Convert.ToBase64String(signature)));
    }

    [Test]
    public void RetryAfterFailedCatalogInitializationUsesFreshAccountData()
    {
        var handler = new Handler(Account, "[]", "[]", Account, SpotList, SwapList);
        using var brokerage = new OKXBrokerage(new ExchangeClient(Demo, handler));
        Assert.Throws<InvalidDataException>(() => brokerage.Connect());
        brokerage.Connect();
        Assert.That(brokerage.IsConnected, Is.True);
        Assert.That(brokerage.LookupSymbols(Future, false).Single().ID, Is.EqualTo(Future.ID));
    }

    [Test]
    public void OrderCallbackCanDisconnectWithoutWaitingOnItsOwnWorker()
    {
        var handler = new Handler(Account, SpotList, SwapList, Accepted, Filled);
        var brokerage = new OKXBrokerage(new ExchangeClient(Demo, handler));
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        brokerage.OrdersStatusChanged += (_, batch) =>
        {
            if (batch.Any(e => e.Status == OrderStatus.Filled))
            {
                brokerage.Disconnect();
                disconnected.TrySetResult();
            }
        };
        brokerage.Connect();
        Assert.That(brokerage.PlaceOrder(new MarketOrder(Future, .02m, DateTime.UtcNow)), Is.True);
        Assert.That(disconnected.Task.Wait(TimeSpan.FromSeconds(4)), Is.True);
        Assert.That(brokerage.IsConnected, Is.False);
        brokerage.Dispose();
    }
}
