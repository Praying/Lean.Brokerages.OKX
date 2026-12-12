using QuantConnect.Securities;

namespace QuantConnect.Brokerages.OKX;

/// <summary>USDT spot and linear perpetual symbols share a ticker but not a security ID.</summary>
public sealed class OKXSymbolMapper : ISymbolMapper
{
    public const string MarketName = "okx";

    static OKXSymbolMapper()
    {
        lock (typeof(Market))
        {
            if (!Market.Encode(MarketName).HasValue) Market.Add(MarketName, 851);
        }
    }

    internal static bool Supports(Symbol symbol) => symbol.ID.Market == MarketName &&
        symbol.SecurityType is SecurityType.Crypto or SecurityType.CryptoFuture &&
        symbol.Value.EndsWith("USDT", StringComparison.Ordinal) && symbol.Value.Length > 4 &&
        symbol.Value.All(char.IsAsciiLetterOrDigit) &&
        (symbol.SecurityType != SecurityType.CryptoFuture || symbol.ID.Date == SecurityIdentifier.DefaultDate);

    public string GetBrokerageSymbol(Symbol symbol)
    {
        if (!Supports(symbol)) throw new ArgumentException($"Unsupported OKX symbol: {symbol}");
        return symbol.Value[..^4] + "-USDT" + (symbol.SecurityType == SecurityType.CryptoFuture ? "-SWAP" : "");
    }

    public Symbol GetLeanSymbol(string brokerageSymbol, SecurityType securityType, string market,
        DateTime expirationDate = default, decimal strike = 0, OptionRight optionRight = 0)
    {
        if (market != MarketName || securityType is not (SecurityType.Crypto or SecurityType.CryptoFuture) ||
            expirationDate != default || string.IsNullOrEmpty(brokerageSymbol)) throw new ArgumentException("Invalid OKX instrument");
        var ticker = brokerageSymbol.Replace("-SWAP", "").Replace("-", "");
        var symbol = Symbol.Create(ticker, securityType, MarketName);
        if (GetBrokerageSymbol(symbol) != brokerageSymbol) throw new ArgumentException("Invalid OKX ticker or product");
        return symbol;
    }
}

// All LEAN sizes, volumes and holdings use base units, never contract counts.
internal sealed record Instrument(Symbol Symbol, string Id, decimal Unit, decimal Tick, decimal Step, decimal Minimum, decimal MinValue = 0)
{
    internal bool Spot => Symbol.SecurityType == SecurityType.Crypto;
    internal SymbolProperties Properties => new(Id, "USDT", 1m, Tick, Step, Id, Minimum);
}
