using System.Collections.Concurrent;
using Newtonsoft.Json.Linq;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Securities;

namespace QuantConnect.Brokerages.OKX;

internal sealed record OpenOrder(Instrument Instrument, string Side, decimal Quantity, decimal Price, DateTime Time,
    Execution Previous, bool ReduceOnly);
internal sealed record Execution(string Id, string State, decimal Quantity, decimal Average, decimal Fee, string Currency,
    DateTime Time, DateTime? FillTime = null);

public sealed partial class OKXBrokerage
{
    // Keep the accepted order separate from LEAN's mutable order. On restart only its outstanding size is imported.
    private sealed record Tracked(Order Order, Instrument Instrument, Execution Previous, decimal FilledBeforeImport = 0,
        bool CancelPending = false);

    private readonly ConcurrentDictionary<string, Tracked> _tracked = new();
    private readonly object _orderActionLock = new();
    private string _unresolvedClientId;

    public override List<CashAmount> GetCashBalance() => _client.Balances();
    public override List<Holding> GetAccountHoldings() => _client.Positions(Find).ToList();

    public override List<Order> GetOpenOrders()
    {
        lock (_orderActionLock)
        {
            // Complete the entire query before publishing any new tracking state.
            var imports = new Dictionary<string, Tracked>();
            foreach (var item in _client.Pending(Find))
            {
                var remaining = item.Quantity - item.Previous.Quantity;
                if (remaining <= 0) continue;
                var side = item.Side switch
                {
                    "buy" => 1,
                    "sell" => -1,
                    _ => throw new InvalidDataException("Invalid OKX order side")
                };
                var properties = new OKXOrderProperties { ReduceOnly = item.ReduceOnly };
                var order = new LimitOrder(item.Instrument.Symbol, side * remaining, item.Price, item.Time, properties: properties)
                {
                    Status = OrderStatus.Submitted
                };
                order.BrokerId.Add(item.Previous.Id);
                imports.TryAdd(item.Previous.Id, new Tracked(order, item.Instrument, item.Previous, item.Previous.Quantity));
            }

            foreach (var (id, tracked) in imports)
                _tracked.TryAdd(id, tracked with { Order = tracked.Order.Clone() });
            return imports.Values.Select(item => item.Order).ToList();
        }
    }

    private static bool ValidSizeAndPrice(Instrument instrument, Order order, decimal quantity)
    {
        if (quantity < instrument.Minimum || quantity % instrument.Step != 0) return false;
        return order is not LimitOrder limit || limit.LimitPrice > 0 && limit.LimitPrice % instrument.Tick == 0 &&
            quantity * limit.LimitPrice >= instrument.MinValue;
    }

    public override bool PlaceOrder(Order order)
    {
        lock (_orderActionLock)
        {
            if (!IsConnected || !_client.Authenticated || order.BrokerId.Count != 0 || order.Status.IsClosed()) return false;
            if (_unresolvedClientId != null)
            {
                Warn($"Reconcile OKX client ID {_unresolvedClientId} before restarting trading.");
                return false;
            }
            var error = OKXBrokerageModel.Validate(order);
            if (error != null) { Warn(error); return false; }
            if (!_instruments.Value.TryGetValue(order.Symbol, out var instrument) ||
                !ValidSizeAndPrice(instrument, order, order.AbsoluteQuantity))
            {
                Warn($"Check the OKX instrument, price and size for {order.Symbol}.");
                return false;
            }

            var clientId = Guid.NewGuid().ToString("N");
            string id;
            JObject recovered = null;
            try
            {
                id = _client.Place(instrument, order, clientId);
            }
            catch (OKXRequestException ex)
            {
                OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, ex.Code, ex.Message));
                return false;
            }
            catch (Exception ex)
            {
                // A lost acknowledgement is ambiguous. Only query the original client ID.
                try
                {
                    recovered = _client.ResolvePlacement(instrument, clientId);
                    id = recovered.Required("ordId");
                }
                catch (Exception)
                {
                    _unresolvedClientId = clientId;
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Error, "PlacementUnknown",
                        $"OKX order outcome unknown ({ex.GetType().Name}). Reconcile client ID {clientId} before restarting."));
                    return false;
                }
            }

            order.BrokerId.Add(id);
            var initial = new Execution(id, "new", 0, 0, 0, "", DateTime.MinValue);
            _tracked.TryAdd(id, new Tracked(order.Clone(), instrument, initial));
            OnOrderEvent(new OrderEvent(order, DateTime.UtcNow, OrderFee.Zero) { Status = OrderStatus.Submitted });
            if (recovered != null)
            {
                try { ProcessOrderUpdate(recovered); }
                catch (Exception ex) { Warn($"OKX order {id} recovered. Retrying reconciliation: {ex.Message}"); }
            }
            return true;
        }
    }

    public override bool UpdateOrder(Order order)
    {
        lock (_orderActionLock)
        {
            if (order is not LimitOrder limit || order.BrokerId.Count != 1) return false;
            var id = order.BrokerId[0];
            if (!_tracked.TryGetValue(id, out var tracked) || tracked.Order is not LimitOrder accepted ||
                order.Symbol != tracked.Instrument.Symbol) return false;

            var total = order.AbsoluteQuantity + tracked.FilledBeforeImport;
            if (!IsConnected || !_client.Authenticated || order.Status.IsClosed() || tracked.CancelPending ||
                OKXBrokerageModel.Validate(order) != null || order.Direction != accepted.Direction ||
                total <= tracked.Previous.Quantity || !ValidSizeAndPrice(tracked.Instrument, limit, total))
                return RejectUpdate(limit, accepted, "Invalid OKX order amendment. Check side, remaining size and price.");

            string nextId;
            try
            {
                nextId = _client.Amend(tracked.Instrument, limit, id, tracked.FilledBeforeImport);
            }
            catch (Exception ex)
            {
                return RejectUpdate(limit, accepted, $"OKX order update failed: {ex.Message}");
            }

            if (nextId != id)
            {
                _tracked.TryRemove(id, out _);
                order.BrokerId[0] = nextId;
                tracked = tracked with { Previous = tracked.Previous with { Id = nextId } };
            }
            _tracked[nextId] = tracked with { Order = order.Clone() };
            if (nextId != id)
                OnOrderIdChangedEvent(new BrokerageOrderIdChangedEvent { OrderId = order.Id, BrokerId = order.BrokerId });
            OnOrderEvent(new OrderEvent(order, DateTime.UtcNow, OrderFee.Zero) { Status = OrderStatus.UpdateSubmitted });
            return true;
        }
    }

    private bool RejectUpdate(LimitOrder order, LimitOrder accepted, string message)
    {
        // BrokerageTransactionHandler mutates the order before calling UpdateOrder.
        order.ApplyUpdateOrderRequest(new UpdateOrderRequest(DateTime.UtcNow, order.Id,
            new UpdateOrderFields { Quantity = accepted.Quantity, LimitPrice = accepted.LimitPrice }));
        Warn(message);
        return false;
    }

    public override bool CancelOrder(Order order)
    {
        lock (_orderActionLock)
        {
            if (!IsConnected || !_client.Authenticated || order.BrokerId.Count != 1 || order.Status.IsClosed()) return false;
            var id = order.BrokerId[0];
            if (!_tracked.TryGetValue(id, out var tracked) || tracked.Instrument.Symbol != order.Symbol) return false;
            if (tracked.CancelPending) return true;
            try
            {
                if (!_client.Cancel(tracked.Instrument, id)) return false;
                // An acknowledgement can race a final fill. Wait for the exchange's terminal state.
                _tracked[id] = tracked with { CancelPending = true };
                return true;
            }
            catch (Exception ex)
            {
                Warn($"OKX cancel failed: {ex.Message}");
                return false;
            }
        }
    }

    private async Task MonitorOrdersAsync(CancellationToken token)
    {
        long nextCheck = 0;
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(750, token);
            if (_orderStreamReady && Environment.TickCount64 < nextCheck) continue;
            // The orders channel sends no initial snapshot. Keep checking for missed fills while connected.
            nextCheck = _orderStreamReady ? Environment.TickCount64 + 5000 : 0;
            foreach (var (id, tracked) in _tracked)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var row = _client.Detail(tracked.Instrument, id, token: token);
                    ProcessOrderUpdate(row);
                }
                catch (Exception) when (token.IsCancellationRequested) { return; }
                catch (Exception ex) { Warn($"OKX order {id} reconciliation failed: {ex.Message}"); }
            }
        }
    }

    internal void ProcessOrderUpdate(JToken row, bool fromStream = false)
    {
        lock (_orderActionLock)
        {
            var id = row.Required("ordId");
            if (!_tracked.TryGetValue(id, out var tracked)) return;
            if (row.Text("instId") is { Length: > 0 } instrumentId && instrumentId != tracked.Instrument.Id)
                throw new InvalidDataException("OKX order update returned a different instrument.");
            // LEAN assigns its own ID after GetOpenOrders returns. REST will reconcile any earlier push.
            var order = _orders == null ? tracked.Order : _orders.GetOrdersByBrokerageId(id)?.SingleOrDefault();
            if (order == null) return;
            var next = ExchangeClient.Snapshot(row, tracked.Instrument);
            var previous = tracked.Previous;
            if (next.Time < previous.Time || next.Time == previous.Time && next.Quantity < previous.Quantity) return;
            var events = Changes(order, previous, next);
            if (events.LastOrDefault()?.Status.IsClosed() == true)
                _tracked.TryRemove(id, out _);
            else
                _tracked[id] = tracked with { Previous = next };

            if (events.Count == 0) return;
            foreach (var item in events) item.Message = fromStream ? "OKX orders channel" : "OKX REST reconciliation";
            OnOrderEvents(events);
        }
    }

    internal static List<OrderEvent> Changes(Order order, Execution previous, Execution next)
    {
        var events = new List<OrderEvent>();
        var delta = next.Quantity - previous.Quantity;
        if (next.Id != previous.Id || delta < 0 || next.Quantity > 0 && next.Average <= 0 ||
            next.State is not ("new" or "live" or "partially_filled" or "filled" or "canceled" or "cancelled" or "mmp_canceled" or "rejected"))
            throw new InvalidDataException("Invalid cumulative OKX execution");
        if (delta > 0)
        {
            var fee = next.Fee - previous.Fee;
            var price = (next.Quantity * next.Average - previous.Quantity * previous.Average) / delta;
            if (price <= 0 || fee != 0 && string.IsNullOrWhiteSpace(next.Currency) ||
                previous.Fee != 0 && next.Currency != previous.Currency)
                throw new InvalidDataException("Invalid OKX fill price or fee currency.");
            events.Add(new OrderEvent(order, next.FillTime ?? next.Time, fee == 0 ? OrderFee.Zero : new OrderFee(new CashAmount(fee, next.Currency)))
            {
                Status = next.State == "filled" ? OrderStatus.Filled : OrderStatus.PartiallyFilled,
                FillQuantity = Math.Sign(order.Quantity) * delta, FillPrice = price, FillPriceCurrency = "USDT"
            });
        }
        if (next.State == "filled" && delta == 0 && previous.State != "filled")
        {
            if (next.Quantity == 0) throw new InvalidDataException("OKX reported a filled order without any execution.");
            events.Add(new OrderEvent(order, next.Time, OrderFee.Zero) { Status = OrderStatus.Filled });
        }
        if (next.State is "canceled" or "cancelled" or "mmp_canceled" or "rejected")
            events.Add(new OrderEvent(order, next.Time, OrderFee.Zero) { Status = next.State == "rejected" ? OrderStatus.Invalid : OrderStatus.Canceled });
        return events;
    }
}
