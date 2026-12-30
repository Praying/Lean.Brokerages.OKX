using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Orders;

namespace QuantConnect.Brokerages.OKX.Tests;

public sealed partial class OKXBrokerageTests
{
    private const string Prefix = "OK-ACCESS-", DemoHeader = "x-simulated-trading", Code = "0", QuantityKey = "sz", WireSize = "2";
    private const string ClientIdKey = "clOrdId";
    private const string HedgeMode = """[{"posMode":"long_short_mode"}]""";
    private const string Account = """[{"posMode":"net_mode"}]""";
    private const string SpotList = """[{"state":"live","baseCcy":"BTC","quoteCcy":"USDT","instId":"BTC-USDT","tickSz":"0.1","lotSz":"0.00000001","minSz":"0.00002"}]""";
    private const string SwapList = """[{"state":"live","ctValCcy":"BTC","settleCcy":"USDT","instId":"BTC-USDT-SWAP","ctType":"linear","tickSz":"0.1","lotSz":"0.01","minSz":"0.01","ctVal":"0.01","ctMult":"1"}]""";
    private const string Accepted = """[{"ordId":"77","sCode":"0"}]""";
    private const string CancelAck = Accepted;
    private const string Filled = """[{"ordId":"77","state":"filled","accFillSz":"2","avgPx":"60000","fee":"-0.5","feeCcy":"USDT","uTime":"1700000000000"}]""";
    private const string Pending = """[{"ordId":"77","instId":"BTC-USDT-SWAP","instType":"SWAP","tdMode":"cross","ordType":"limit","side":"sell","state":"partially_filled","sz":"3","accFillSz":"1","px":"60000","avgPx":"60001","fee":"-0.1","feeCcy":"USDT","cTime":"1699999999000","uTime":"1700000000000"}]""";
    private const string Balance = """[{"details":[{"ccy":"USDT","cashBal":"125","eq":"126"}]}]""";
    private const string Position = """[{"instId":"BTC-USDT-SWAP","pos":"-2","posSide":"net","mgnMode":"cross","markPx":"60000","avgPx":"60001"}]""";

    [Test]
    public void SpotMarketBuyUsesBaseUnits()
    {
        var handler = new Handler(Accepted);
        using var client = new ExchangeClient(Demo, handler);
        client.Place(new Instrument(Spot, "BTC-USDT", 1, .1m, .00001m, .0001m), new MarketOrder(Spot, .01m, DateTime.UtcNow), "test");
        var body = JObject.Parse(handler.Requests.Single().Body);
        Assert.That(body.Required("tgtCcy"), Is.EqualTo("base_ccy"));
        Assert.That(body.Required("sz"), Is.EqualTo("0.01"));
        Assert.That((bool)body["banAmend"], Is.True);
    }
}
