using QuantConnect.Benchmarks;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.TimeInForces;
using QuantConnect.Packets;
using QuantConnect.Securities;
using QuantConnect.Util;

namespace QuantConnect.Brokerages.OKX;

/// <summary>OKX flags for net-mode perpetual orders.</summary>
public sealed class OKXOrderProperties : OrderProperties
{
    /// <summary>Prevent a closing order from increasing or reversing the position.</summary>
    public bool ReduceOnly { get; set; }
}

public sealed class OKXBrokerageFactory : BrokerageFactory
{
    public OKXBrokerageFactory() : base(typeof(OKXBrokerage)) { }
    public override Dictionary<string, string> BrokerageData => Settings.Configuration;
    public override IBrokerageModel GetBrokerageModel(IOrderProvider orderProvider) => new OKXBrokerageModel();

    public override IBrokerage CreateBrokerage(LiveNodePacket job, IAlgorithm algorithm)
    {
        var settings = Settings.Read(job.BrokerageData);
        if (!settings.Authenticated) throw new ArgumentException("OKX trading requires API key, secret and passphrase.");
        var brokerage = new OKXBrokerage(new ExchangeClient(settings), Aggregator(), algorithm.Transactions);
        Composer.Instance.AddPart<IDataQueueHandler>(brokerage);
        return brokerage;
    }

    internal static IDataAggregator Aggregator() => Composer.Instance.GetExportedValueByTypeName<IDataAggregator>(
        Config.Get("data-aggregator", "QuantConnect.Lean.Engine.DataFeeds.AggregationManager"), forceTypeNameOnExisting: false);
    public override void Dispose() { }
}

public sealed class OKXBrokerageModel : DefaultBrokerageModel
{
    public OKXBrokerageModel() : base(AccountType.Margin) { _ = new OKXSymbolMapper(); }
    public override IReadOnlyDictionary<SecurityType, string> DefaultMarkets { get; } = new Dictionary<SecurityType, string>(DefaultMarketMap)
    {
        [SecurityType.Crypto] = "okx", [SecurityType.CryptoFuture] = "okx"
    };
    public override decimal GetLeverage(Security security) => 1m;
    public override IBuyingPowerModel GetBuyingPowerModel(Security security) => security.Type == SecurityType.Crypto
        ? new CashBuyingPowerModel() : base.GetBuyingPowerModel(security);
    public override IBenchmark GetBenchmark(SecurityManager securities) => SecurityBenchmark.CreateInstance(securities,
        Symbol.Create("BTCUSDT", SecurityType.Crypto, "okx"));
    // Conservative sizing estimate, independent of any particular account tier. Live events use actual fees.
    public override IFeeModel GetFeeModel(Security security) => new EstimatedFeeModel();

    private sealed class EstimatedFeeModel : FeeModel
    {
        public override OrderFee GetOrderFee(OrderFeeParameters parameters)
        {
            var order = parameters.Order;
            var price = parameters.FillPrice ?? (order as LimitOrder)?.LimitPrice ?? parameters.Security.Price;
            return new OrderFee(new CashAmount(order.AbsoluteQuantity * price * 0.001m, "USDT"));
        }
    }

    internal static string Validate(Order order)
    {
        if (!OKXSymbolMapper.Supports(order.Symbol) || order is not (LimitOrder or MarketOrder) || order.Quantity == 0 ||
            order.TimeInForce is not GoodTilCanceledTimeInForce || order.Contingency != null || order.GroupOrderManager != null)
            return "OKX supports standalone market and GTC limit orders on USDT spot and perpetuals only.";
        if (order.SecurityType == SecurityType.Crypto && order.Properties is OKXOrderProperties { ReduceOnly: true })
            return "OKX reduce-only orders require a perpetual contract.";
        if (order is LimitOrder { LimitPrice: <= 0 }) return "OKX requires a positive limit price.";
        return null;
    }

    public override bool CanSubmitOrder(Security security, Order order, out BrokerageMessageEvent message)
    {
        var error = Validate(order);
        message = error == null ? null : new BrokerageMessageEvent(BrokerageMessageType.Warning, -1, error);
        return error == null;
    }

    public override bool CanUpdateOrder(Security security, Order order, UpdateOrderRequest request, out BrokerageMessageEvent message)
    {
        var supported = order is LimitOrder && Validate(order) == null && !order.Status.IsClosed() &&
            (request.Quantity.HasValue || request.LimitPrice.HasValue) && request.LimitPrice is not <= 0 &&
            request.StopPrice == null && request.TriggerPrice == null && request.TrailingAmount == null &&
            (!request.Quantity.HasValue || Math.Sign(request.Quantity.Value) == Math.Sign(order.Quantity));
        message = supported ? null : new BrokerageMessageEvent(BrokerageMessageType.Warning, -1,
            "OKX supports updating only GTC limit price and quantity. Cancel and replace other orders.");
        return supported;
    }
}
