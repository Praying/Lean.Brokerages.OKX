using System.Globalization;
using Newtonsoft.Json.Linq;
using QuantConnect.Data.Market;
using QuantConnect.Orders;
using QuantConnect.Securities;

namespace QuantConnect.Brokerages.OKX;

internal sealed partial class ExchangeClient
{
    private const string RestUrl = "https://openapi.okx.com";
    private const string HeaderPrefix = "OK-ACCESS-";
    private const string DemoHeader = "x-simulated-trading";
    private static bool IsAmbiguous(string code) => code is "50004" or "50026" or "50013";
    private const string Success = "0";
    internal Uri SocketUrl => new(_settings.Demo ? "wss://wspap.okx.com/ws/v5/public" : "wss://ws.okx.com/ws/v5/public");
    private static string Timestamp(DateTimeOffset now) => now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    internal void CheckAccount()
    {
        var config = Request("/api/v5/account/config", true).Single();
        if (config.Required("posMode") != "net_mode") throw new NotSupportedException("OKX requires net position mode.");
    }

    internal IEnumerable<Instrument> Instruments(OKXSymbolMapper mapper)
    {
        foreach (var kind in new[] { "SPOT", "SWAP" })
        {
            var spot = kind == "SPOT";
            foreach (var row in Request($"/api/v5/public/instruments?instType={kind}"))
            {
                if (row.Text("state") != "live" || row.Text(spot ? "quoteCcy" : "settleCcy") != "USDT") continue;
                var asset = row.Required(spot ? "baseCcy" : "ctValCcy");
                var id = row.Required("instId");
                if (!asset.All(char.IsAsciiLetterOrDigit) || id != asset + (spot ? "-USDT" : "-USDT-SWAP")) continue;
                if (!spot && row.Text("ctType") != "linear") continue;
                var unit = spot ? 1m : row.Number("ctVal") * row.Number("ctMult");
                var symbol = mapper.GetLeanSymbol(id, spot ? SecurityType.Crypto : SecurityType.CryptoFuture, "okx");
                yield return new Instrument(symbol, id, unit, row.Number("tickSz"), unit * row.Number("lotSz"), unit * row.Number("minSz"));
            }
        }
    }

    internal IEnumerable<TradeBar> Candles(Instrument instrument, Resolution resolution, long end)
    {
        var bar = resolution switch { Resolution.Minute => "1m", Resolution.Hour => "1H", _ => "1Dutc" };
        foreach (var row in Request($"/api/v5/market/history-candles?instId={instrument.Id}&bar={bar}&after={end}&limit=100"))
        {
            if ((string)row[8] != "1") continue;
            yield return new TradeBar(row[0].Utc(), instrument.Symbol, (decimal)row[1], (decimal)row[2],
                (decimal)row[3], (decimal)row[4], (decimal)row[5] * instrument.Unit, resolution.ToTimeSpan());
        }
    }

    internal List<CashAmount> Balances() => Request("/api/v5/account/balance", true).Single()["details"]
        .Select(r => new CashAmount(r.Number("cashBal"), r.Required("ccy"))).ToList();

    internal IEnumerable<Holding> Positions(Func<string, bool, Instrument> find)
    {
        foreach (var row in Request("/api/v5/account/positions?instType=SWAP", true))
        {
            if (row.Number("pos") == 0) continue;
            if (row.Required("posSide") != "net" || row.Required("mgnMode") != "cross")
                throw new NotSupportedException("Use cross-margin net positions only.");
            var instrument = find(row.Required("instId"), false);
            var quantity = row.Number("pos") * instrument.Unit;
            yield return new Holding { Symbol = instrument.Symbol, Quantity = quantity, AveragePrice = row.Number("avgPx"),
                MarketPrice = row.Number("markPx"), MarketValue = quantity * row.Number("markPx"), UnrealizedPnL = row.Optional("upl") };
        }
    }

    internal string Place(Instrument instrument, Order order, string clientId)
    {
        var body = new JObject
        {
            ["instId"] = instrument.Id, ["clOrdId"] = clientId, ["tdMode"] = instrument.Spot ? "cash" : "cross",
            ["side"] = order.Quantity > 0 ? "buy" : "sell", ["ordType"] = order is LimitOrder ? "limit" : "market",
            ["sz"] = (order.AbsoluteQuantity / instrument.Unit).Wire()
        };
        if (order is LimitOrder limit) body["px"] = limit.LimitPrice.Wire();
        else if (instrument.Spot)
        {
            body["tgtCcy"] = "base_ccy";
            body["banAmend"] = true;
        }
        return Accepted(Request("/api/v5/trade/order", true, body).Single());
    }

    private static string Accepted(JToken row)
    {
        var code = row.Required("sCode");
        if (code == "0") return row.Required("ordId");
        var message = $"OKX {code}: {row["sMsg"]}";
        if (IsAmbiguous(code)) throw new HttpRequestException(message);
        throw new InvalidOperationException(message);
    }

    internal bool Cancel(Instrument instrument, string id) => Accepted(Request("/api/v5/trade/cancel-order", true,
        new JObject { ["instId"] = instrument.Id, ["ordId"] = id }).Single()) == id;

    internal JToken Detail(Instrument instrument, string id, bool client = false) =>
        Request($"/api/v5/trade/order?instId={instrument.Id}&{(client ? "clOrdId" : "ordId")}={Uri.EscapeDataString(id)}", true).Single();

    internal IEnumerable<OpenOrder> Pending(Func<string, bool, Instrument> find)
    {
        string after = "";
        while (true)
        {
            var page = (JArray)Request("/api/v5/trade/orders-pending?limit=100" + after, true);
            foreach (var row in page)
            {
                var spot = row.Required("instType") == "SPOT";
                if (row.Required("ordType") != "limit" || row.Required("tdMode") != (spot ? "cash" : "cross"))
                    throw new NotSupportedException("Only working cash spot and cross perpetual limit orders can be imported.");
                var instrument = find(row.Required("instId"), spot);
                yield return new OpenOrder(instrument, row.Required("side"), row.Number("sz") * instrument.Unit,
                    row.Number("px"), row["cTime"].Utc(), Snapshot(row, instrument));
            }
            if (page.Count < 100) yield break;
            var next = "&after=" + Uri.EscapeDataString(page.Last.Required("ordId"));
            if (after == next) throw new InvalidDataException("Repeated OKX order cursor");
            after = next;
        }
    }

    internal static Execution Snapshot(JToken row, Instrument instrument) => new(row.Required("ordId"),
        row.Required("state"), row.Number("accFillSz") * instrument.Unit, row.Optional("avgPx"),
        -row.Optional("fee"), row.Text("feeCcy"), row["uTime"].Utc());

    internal static JObject Topic(Instrument instrument, TickType type) => new()
    {
        ["channel"] = type == TickType.Trade ? "trades" : "tickers", ["instId"] = instrument.Id
    };

    internal static IEnumerable<Tick> Ticks(JObject message, Func<string, bool, Instrument> find)
    {
        var arg = message["arg"];
        var id = arg.Required("instId");
        var instrument = find(id, !id.EndsWith("-SWAP", StringComparison.Ordinal));
        foreach (var row in message["data"])
        {
            var time = row["ts"].Utc();
            if (arg.Text("channel") == "trades")
                yield return new Tick(time, instrument.Symbol, "", "", row.Number("sz") * instrument.Unit, row.Number("px"));
            else if (row.Optional("bidPx") > 0 && row.Optional("askPx") > 0)
                yield return new Tick(time, instrument.Symbol, row.Number("bidSz") * instrument.Unit, row.Number("bidPx"),
                    row.Number("askSz") * instrument.Unit, row.Number("askPx"));
        }
    }
}
