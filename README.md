# Lean.Brokerages.OKX

[![Build and test](https://github.com/Praying/Lean.Brokerages.OKX/actions/workflows/test.yml/badge.svg?branch=dev)](https://github.com/Praying/Lean.Brokerages.OKX/actions/workflows/test.yml)

Independent .NET 10 plugin for running [LEAN](https://github.com/Praying/Lean) locally with [OKX API v5](https://www.okx.com/docs-v5/en/). Based on the [brokerage template](https://github.com/Praying/Lean.Brokerages.Template). No changes to LEAN's source trees or data files are required. This is not a hosted QuantConnect integration.

**Validation status:** public market data can be exercised without credentials. Private API coverage uses simulated HTTP responses, not a funded exchange account. Validate with dedicated demo credentials before considering live use. Do not grant withdrawal permissions.

## Coverage

| Feature | Supported |
| --- | --- |
| Products | USDT spot (`Crypto`) and USDT linear perpetuals (`CryptoFuture`). Active alphanumeric tickers only. |
| Account | Net mode. Cash spot and cross-margin swaps. Uses the global `openapi.okx.com` endpoint; regional API hosts are not selected automatically. |
| Orders | GTC limit and market buys/sells on both products. Spot market orders specify `tgtCcy=base_ccy` and `banAmend=true`. |
| Live prices | Public WebSocket trades and best bid/ask with sizes. LEAN's aggregator builds higher resolutions. Heartbeat and automatic resubscription. |
| History | Completed trade bars at Minute, Hour and Daily (UTC); inclusive start, exclusive end. No historical quotes, ticks or order books. |
| State | Wallet balances, perpetual positions, startup import of working limit orders, cancellation, partial fills and fees. |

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

- Use a dedicated account with only supported products and orders. No hedge mode, options, dated contracts, spot borrowing, stops, in-place amendments, contingent orders or automated leverage changes. Cancel and wait for a terminal event before replacing an order. No exchange-specific `BrokerageName` enum, built-in CLI onboarding or offline backtest data installation is included.
- Private updates poll each tracked order over signed REST, not a private WebSocket. The loop waits 750 ms between passes and REST starts are spaced by at least 125 ms per instance. Updates may be delayed under load. This is not a high-frequency adapter. Orders created externally after startup are not automatically imported.
- Fills between polls are aggregated at their incremental weighted average. Startup orders import only the remaining quantity. Use a single fee currency per order. If an order acknowledgment is lost, the plugin queries its client ID rather than reposting. On an unknown outcome, stop and reconcile directly with the venue before continuing.
- Realized funding is reflected through wallet synchronization, not modeled as a dedicated historical series. Streaming reconnects do not backfill missed ticks. Use the venue's documented network region and keep the system clock synchronized.

Apache-2.0. See [LICENSE](LICENSE).
