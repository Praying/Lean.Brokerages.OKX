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

    internal JObject Login(DateTimeOffset now)
    {
        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var credentials = new JObject
        {
            ["apiKey"] = _settings.Key,
            ["passphrase"] = _settings.Passphrase,
            ["timestamp"] = timestamp,
            ["sign"] = Sign(timestamp + "GET/users/self/verify")
        };
        return new JObject { ["op"] = "login", ["args"] = new JArray(credentials) };
    }

    internal void CheckAccount()
    {
        var config = Request("/api/v5/account/config", true).One();
        if (config.Required("posMode") != "net_mode") throw new NotSupportedException("OKX requires net position mode.");
    }

    internal IEnumerable<Instrument> Instruments(OKXSymbolMapper mapper)
    {
        var scope = Authenticated ? "account" : "public";
        foreach (var kind in new[] { "SPOT", "SWAP" })
        {
            var spot = kind == "SPOT";
            foreach (var row in Request($"/api/v5/{scope}/instruments?instType={kind}", Authenticated))
            {
                if (row.Text("state") != "live" || row.Text(spot ? "quoteCcy" : "settleCcy") != "USDT") continue;
                if (spot && row["tradeQuoteCcyList"] is JArray { Count: > 0 } quotes && !quotes.Values<string>().Contains("USDT")) continue;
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

    internal decimal BestBid(Instrument instrument) =>
        Request($"/api/v5/market/ticker?instId={instrument.Id}").One().Number("bidPx");

    internal JArray Fills(Instrument instrument, string id) =>
        Request($"/api/v5/trade/fills?instId={instrument.Id}&ordId={Uri.EscapeDataString(id)}", true);

    internal List<CashAmount> Balances() => Request("/api/v5/account/balance", true).One()["details"]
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
        if (instrument.Spot) body["tradeQuoteCcy"] = "USDT";
        else if (order.Properties is OKXOrderProperties { ReduceOnly: true }) body["reduceOnly"] = true;
        if (order is LimitOrder limit) body["px"] = limit.LimitPrice.Wire();
        else if (instrument.Spot)
        {
            body["tgtCcy"] = "base_ccy";
            body["banAmend"] = true;
        }
        return Accepted(Request("/api/v5/trade/order", true, body).One());
    }

    private static string Accepted(JToken row)
    {
        var code = row.Required("sCode");
        if (code == "0") return row.Required("ordId");
        if (IsAmbiguous(code)) throw new HttpRequestException($"OKX {code}: {row["sMsg"]}");
        throw new OKXRequestException(code, row.Text("sMsg"));
    }

    internal bool Cancel(Instrument instrument, string id)
    {
        var body = new JObject { ["instId"] = instrument.Id, ["ordId"] = id };
        try
        {
            var accepted = Accepted(Request("/api/v5/trade/cancel-order", true, body).One());
            if (accepted == id) return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException
            or OKXRequestException { Code: "51400" or "51401" })
        {
            // The response may have been lost or the order may already be closed.
        }
        return Detail(instrument, id).Required("state") is "canceled" or "mmp_canceled";
    }

    internal string Amend(Instrument instrument, LimitOrder order, string id, decimal filledBeforeImport = 0)
    {
        var size = (order.AbsoluteQuantity + filledBeforeImport) / instrument.Unit;
        var body = new JObject
        {
            ["instId"] = instrument.Id,
            ["ordId"] = id,
            ["newSz"] = size.Wire(),
            ["newPx"] = order.LimitPrice.Wire()
        };
        var acceptedId = id;
        try
        {
            acceptedId = Accepted(Request("/api/v5/trade/amend-order", true, body).One());
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            // The original order ID still identifies the amendment if its response was lost.
        }
        // OKX sCode=0 acknowledges receipt. Only the order itself confirms a successful amendment.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var row = Detail(instrument, acceptedId);
            if (row.Number("sz") == size && row.Number("px") == order.LimitPrice) return acceptedId;
            if (row.Text("state") is "canceled" or "mmp_canceled" or "filled") break;
        }
        throw new InvalidDataException($"OKX could not confirm the requested amendment for {id}.");
    }

    internal JObject Detail(Instrument instrument, string id, bool client = false, CancellationToken token = default)
    {
        var key = client ? "clOrdId" : "ordId";
        var path = $"/api/v5/trade/order?instId={instrument.Id}&{key}={Uri.EscapeDataString(id)}";
        var row = Request(path, true, token: token).One();
        if (row.Text("instId") is { Length: > 0 } symbol && symbol != instrument.Id ||
            row.Text(key) is { Length: > 0 } returnedId && returnedId != id)
            throw new InvalidDataException("OKX order details do not match the requested order.");
        return row;
    }

    internal JObject ResolvePlacement(Instrument instrument, string clientId)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return Detail(instrument, clientId, client: true); }
            catch (OKXRequestException ex) when (ex.Code == "51603" && attempt < 3)
            {
                // A new order can take time to become visible to the order query endpoint.
                Thread.Sleep(250 * attempt);
            }
        }
    }

    internal IEnumerable<OpenOrder> Pending(Func<string, bool, Instrument> find)
    {
        string after = "";
        while (true)
        {
            var page = Request("/api/v5/trade/orders-pending?limit=100" + after, true);
            foreach (var row in page)
            {
                var type = row.Required("instType");
                var spot = type == "SPOT";
                if (type is not ("SPOT" or "SWAP") || row.Required("ordType") != "limit" ||
                    row.Required("tdMode") != (spot ? "cash" : "cross") || !spot && row.Text("posSide") is not ("" or "net"))
                    throw new NotSupportedException("Only working cash spot and cross perpetual limit orders can be imported.");
                var instrument = find(row.Required("instId"), spot);
                yield return new OpenOrder(instrument, row.Required("side"), row.Number("sz") * instrument.Unit,
                    row.Number("px"), row["cTime"].Utc(), Snapshot(row, instrument), row.Text("reduceOnly") == "true");
            }
            if (page.Count < 100) yield break;
            var next = "&after=" + Uri.EscapeDataString(page.Last.Required("ordId"));
            if (after == next) throw new InvalidDataException("Repeated OKX order cursor");
            after = next;
        }
    }

    internal static Execution Snapshot(JToken row, Instrument instrument) => new(row.Required("ordId"),
        row.Required("state"), row.Number("accFillSz") * instrument.Unit, row.Optional("avgPx"),
        -row.Optional("fee"), row.Text("feeCcy"), row["uTime"].Utc(),
        row.Text("fillTime") is "" or "0" ? null : row["fillTime"].Utc());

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
