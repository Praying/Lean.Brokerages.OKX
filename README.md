# Lean.Brokerages.OKX

[![Build and test](https://github.com/Praying/Lean.Brokerages.OKX/actions/workflows/test.yml/badge.svg?branch=dev)](https://github.com/Praying/Lean.Brokerages.OKX/actions/workflows/test.yml)

Independent .NET 10 plugin for running [LEAN](https://github.com/Praying/Lean) locally with [OKX API v5](https://www.okx.com/docs-v5/en/). Based on the [brokerage template](https://github.com/Praying/Lean.Brokerages.Template). No changes to LEAN's source trees or data files are required. This is not a hosted QuantConnect integration.

**Validation status:** the OKX demo suite uses the live API v5 demo endpoints and LEAN's transaction handler. It covers private authentication, balances, spot and perpetual orders, priced and sized amendments, fills, fees, and recovery after a missed private update. Funded production trading requires a separate acceptance run.

## Coverage

| Feature | Supported |
| --- | --- |
| Products | USDT spot (`Crypto`) and USDT linear perpetuals (`CryptoFuture`). Active alphanumeric tickers only. |
| Account | Net mode. Cash spot and cross-margin swaps. Uses the global `openapi.okx.com` endpoint; regional API hosts are not selected automatically. |
| Orders | GTC limit and market buys/sells on both products, including GTC limit price and quantity amendments. Use `new OKXOrderProperties { ReduceOnly = true }` for perpetual closes. Spot market orders use `tgtCcy=base_ccy` and `banAmend=true`. A spot market buy can complete below its requested size. |
| Live prices | Public WebSocket trades and best bid/ask with sizes. LEAN's aggregator builds higher resolutions. Heartbeat and automatic resubscription. |
| History | Completed trade bars at Minute, Hour and Daily (UTC); inclusive start, exclusive end. No historical quotes, ticks or order books. |
| State | Wallet balances, perpetual positions, startup import of working limit orders, and private order updates with REST reconciliation. |

LEAN quantities and volumes are in **base units**, e.g. `0.01` BTC. The adapter converts swap contracts with `ctVal × ctMult` before reporting fills, quotes, positions and volume. The plugin reads instrument constraints at connection time, checks lot and tick multiples, and registers market `okx` (fallback ID `851`), 24/7 UTC sessions and symbol properties in memory. Restart after listing or precision changes. Account currency is USDT. Spot assets are represented in the cash book, not imported as perpetual holdings. LEAN sizes with 1× buying power and a 0.1% fee estimate; this does not change the exchange's leverage or fee schedule.

## Build and verify

Keep `Lean` and `Lean.Brokerages.OKX` as siblings. For a new workspace:

```bash
git clone https://github.com/Praying/Lean.git Lean
git -C Lean checkout ae2f7e1d9e381c3b77f0506757271d1f6d4bcaaf
git clone -b dev https://github.com/Praying/Lean.Brokerages.OKX.git
cd Lean.Brokerages.OKX
dotnet build -c Release
dotnet test -c Release --no-build
# Optional: real public API, both products, pagination and trade/quote ticks. No order submission.
dotnet test -c Release --no-build --filter FullyQualifiedName~PublicMarketData
```

### Verify private API and demo trading

Set `OKX_DEMO_ENV_FILE` to the path of an ignored local file with `OKX_API_KEY`, `OKX_API_SECRET`, and `OKX_PASSPHRASE` entries in `KEY=value` format. Use demo credentials with read and trade permissions. The read-only case checks the account and private orders subscription. The full suite submits small simulated BTC-USDT spot and perpetual orders on a dedicated demo account with no working orders or perpetual positions. It cancels its test orders, closes its own perpetual positions, and reconciles the spot balance within one lot.

```bash
OKX_DEMO_ENV_FILE="$PWD/.env" dotnet test -c Release --no-build --filter FullyQualifiedName~DemoPrivateAccount
OKX_DEMO_ENV_FILE="$PWD/.env" dotnet test -c Release --no-build --filter FullyQualifiedName~OKXDemoTradingTests
```

### Download bars without an API key

The ToolBox project exposes `OKXBrokerageDownloader : IDataDownloader` and a command-line client. Pass the **exchange** symbol, security type and UTC range as shown below. Output is CSV without a header: `startUTC,open,high,low,close,baseVolume`.

```bash
dotnet run -c Release --no-build --project QuantConnect.OKXBrokerage.ToolBox -- \
  Crypto BTC-USDT Minute 2026-01-01T00:00Z 2026-01-01T02:00Z > spot.csv
dotnet run -c Release --no-build --project QuantConnect.OKXBrokerage.ToolBox -- \
  CryptoFuture BTC-USDT-SWAP Hour 2026-01-01 2026-01-03 > perpetual.csv
```

## Configure local LEAN

1. Copy only `QuantConnect.OKXBrokerage/bin/Release/QuantConnect.Brokerages.OKX.dll` to the directory set by LEAN's `plugin-directory`, or alongside the launcher DLL. Use the same LEAN revision and configuration for both builds. Set `data-folder` to the LEAN `Data` directory.
2. In the launcher's local config, duplicate the `live-bybit` environment as `live-okx`. Retain its setup, transaction, feed, result and history handlers. Replace `live-mode-brokerage` and `data-queue-handler` in the new environment, and supply the following settings locally. Do not commit credentials.

```json
{
  "environment": "live-okx",
  "okx-api-key": "",
  "okx-api-secret": "",
  "okx-passphrase": "",
  "okx-demo": true,
  "environments": {
    "live-okx": {
      "live-mode": true,
      "live-mode-brokerage": "OKXBrokerage",
      "data-queue-handler": ["OKXBrokerage"],
      "setup-handler": "QuantConnect.Lean.Engine.Setup.BrokerageSetupHandler",
      "result-handler": "QuantConnect.Lean.Engine.Results.LiveTradingResultHandler",
      "data-feed-handler": "QuantConnect.Lean.Engine.DataFeeds.LiveTradingDataFeed",
      "real-time-handler": "QuantConnect.Lean.Engine.RealTime.LiveTradingRealTimeHandler",
      "transaction-handler": "QuantConnect.Lean.Engine.TransactionHandlers.BrokerageTransactionHandler",
      "history-provider": ["BrokerageHistoryProvider", "SubscriptionDataReaderHistoryProvider"]
    }
  }
}
```

3. Leave `okx-demo` set to `true` (the default) for demo keys. The trading factory requires all three credentials. Setting it to `false` selects production endpoints and **can submit real orders**. The parameterless public data client always uses the production public feed and cannot trade.
4. In your C# algorithm's `Initialize`, rely on the brokerage model supplied by the factory. Use LEAN tickers, not native instrument IDs:

```csharp
var spot = AddCrypto("BTCUSDT", Resolution.Minute, "okx").Symbol;
var perpetual = AddCryptoFuture("BTCUSDT", Resolution.Minute, "okx").Symbol;
```

## Operational limits

- Use a dedicated account with only supported products and orders. No hedge mode, options, dated contracts, spot borrowing, stops, contingent orders or automated leverage changes. Only GTC limit price and quantity amendments are supported. Cancel and wait for a terminal event before replacing other orders. No exchange-specific `BrokerageName` enum, built-in CLI onboarding or offline backtest data installation is included.
- The private orders WebSocket delivers order updates. Signed REST reconciles tracked orders about every five seconds while the stream is ready and every 750 ms between passes while it is unavailable. Requests are spaced by at least 125 ms per instance. Orders created externally after startup are not automatically imported.
- Fills recovered from cumulative snapshots are reported at their incremental weighted-average price. Use a single fee currency per order. LEAN imports only the remaining quantity and adds back prior fills when sending an amended total to OKX. If placement loses its acknowledgment, the plugin queries the original client ID. When the result remains unknown, it blocks new placements for that instance. Reconcile the client ID with OKX before restarting.
- Realized funding is reflected through wallet synchronization, not modeled as a dedicated historical series. Streaming reconnects do not backfill missed ticks. Use the venue's documented network region and keep the system clock synchronized.

Apache-2.0. See [LICENSE](LICENSE).
