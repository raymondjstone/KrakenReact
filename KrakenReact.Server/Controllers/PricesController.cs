using Kraken.Net.Enums;
using KrakenReact.Server.Data;
using KrakenReact.Server.DTOs;
using KrakenReact.Server.Models;
using KrakenReact.Server.Services;
using Microsoft.AspNetCore.Mvc;

namespace KrakenReact.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PricesController : ControllerBase
{
    private readonly TradingStateService _state;
    private readonly KrakenRestService _kraken;
    private readonly PriceChangeService _priceChange;
    private readonly DbMethods _db;
    private readonly ILogger<PricesController> _logger;

    public PricesController(TradingStateService state, KrakenRestService kraken, PriceChangeService priceChange, DbMethods db, ILogger<PricesController>? logger = null)
    {
        _state = state;
        _kraken = kraken;
        _priceChange = priceChange;
        _db = db;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PricesController>.Instance;
    }

    /// <summary>% price change over every supported window (1h/4h/6h/12h/24h) for one pair, keyed by hours.</summary>
    [HttpGet("{symbol}/changes")]
    public async Task<ActionResult<Dictionary<int, decimal?>>> GetChanges(string symbol)
    {
        symbol = Uri.UnescapeDataString(symbol);
        var changes = await _priceChange.GetChangesAsync(symbol);
        return Ok(changes);
    }

    /// <summary>Price N hours ago for every supported window, keyed by hours — the base each % change is measured from.</summary>
    [HttpGet("{symbol}/references")]
    public async Task<ActionResult<Dictionary<int, decimal?>>> GetReferences(string symbol)
    {
        symbol = Uri.UnescapeDataString(symbol);
        return Ok(await _priceChange.GetReferencePricesAsync(symbol));
    }

    /// <summary>
    /// Price, % changes and reference prices for many symbols in one call (comma-separated <c>symbols</c>,
    /// e.g. <c>XBT/USD,ETH/USD</c>). Replaces three requests per symbol from the Micro Trade page's poll.
    /// Result is keyed by the upper-cased symbol as requested; symbols with no data are omitted.
    /// </summary>
    [HttpGet("market")]
    public async Task<ActionResult> GetMarket([FromQuery] string symbols)
    {
        var list = (symbols ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();

        var entries = await Task.WhenAll(list.Select(async sym =>
        {
            var priceItem = TryResolvePrice(sym, out _);
            var price = priceItem?.BestKline?.Close ?? 0m;
            var changes = await _priceChange.GetChangesAsync(sym);
            var references = await _priceChange.GetReferencePricesAsync(sym);
            return (Key: sym.ToUpperInvariant(), Price: price > 0 ? price : (decimal?)null, Changes: changes, References: references);
        }));

        return Ok(entries.ToDictionary(e => e.Key, e => new { price = e.Price, changes = e.Changes, references = e.References }));
    }

    private PriceDataItem? TryResolvePrice(string pair, out string key)
    {
        key = _state.ResolveSymbolKey(pair);
        if (_state.Prices.TryGetValue(key, out var p)) return p;

        // Price keys are upper-case; tolerate a rule or caller that stored the symbol in another case
        var upper = pair.ToUpperInvariant();
        if (upper != pair)
        {
            key = _state.ResolveSymbolKey(upper);
            if (_state.Prices.TryGetValue(key, out p)) return p;
        }

        // Handles no-slash input like "SOLUSD" — extract base/quote then re-resolve
        var noPunctuation = pair.Replace("/", "");
        var baseAsset = _state.NormalizeOrderSymbolBase(noPunctuation);
        var quoteAsset = _state.NormalizeOrderSymbolQuote(noPunctuation);
        if (!string.IsNullOrEmpty(baseAsset) && !string.IsNullOrEmpty(quoteAsset))
            key = _state.ResolveSymbolKey($"{baseAsset}/{quoteAsset}");
        return _state.Prices.TryGetValue(key, out p) ? p : null;
    }

    [HttpGet("quote/{pair}")]
    public ActionResult<object> GetQuote(string pair)
    {
        pair = Uri.UnescapeDataString(pair).Replace("-", "/");
        var p = TryResolvePrice(pair, out var key);
        if (p == null)
            return NotFound(new { error = $"Pair '{pair}' not found" });

        var price = p.BestKline?.Close ?? 0m;
        if (price <= 0)
            return NotFound(new { error = $"No price data for '{pair}'" });

        return Ok(new
        {
            pair = key,
            price,
            change24hPct = p.TickerData?.ChangePct24h,
            change24h = p.TickerData?.Change24h
        });
    }

    [HttpGet]
    public ActionResult<List<PriceDto>> GetAll()
    {

        // Average buy price per pair, worked out once for the whole request. This used to scan EVERY order in state for EVERY
        // pair with a culture-sensitive StartsWith (which also let "XBTUSD" match "XBTUSDT" orders). Each distinct order symbol
        // is resolved once and matched exactly, and the base is normalized so Kraken's XBT orders line up with the BTC price row.
        var pairOfSymbol = new Dictionary<string, string>();
        string PairKey(string symbol)
        {
            if (!pairOfSymbol.TryGetValue(symbol, out var key))
                pairOfSymbol[symbol] = key = _state.NormalizeOrderSymbolBase(symbol) + _state.NormalizeOrderSymbolQuote(symbol);
            return key;
        }
        // Weighted by the quantity each buy filled: a plain mean of order prices let a tiny buy count as much as a large one,
        // and orders with no average price (0) dragged it down
        var avgBuyPriceByPair = _state.Orders.Values
            .Where(o => o.Status == "Closed" && o.Side == "Buy" && o.AveragePrice > 0)
            .Select(o => (Pair: PairKey(o.Symbol), o.AveragePrice, Weight: o.QuantityFilled > 0 ? o.QuantityFilled : o.Quantity))
            .GroupBy(o => o.Pair)
            .ToDictionary(g => g.Key, g => g.Sum(o => o.Weight) > 0
                ? Math.Round(g.Sum(o => o.AveragePrice * o.Weight) / g.Sum(o => o.Weight), 9)
                : Math.Round(g.Average(o => o.AveragePrice), 9));

        var prices = _state.GetPriceSnapshot().Select(p =>
        {
            var k = p.GetKlineSnapshot(); // one copy of the kline list per pair, shared by everything below
            var latest = k.LastOrDefault();
            var currentPrice = p.BestKline?.Close ?? latest?.Close ?? 0m;
            var avgBuyPrice = avgBuyPriceByPair.GetValueOrDefault(p.SymbolNoSlash, 0m);

            var normalizedBase = TradingStateService.NormalizeAsset(p.Base);
            var normalizedCcy = TradingStateService.NormalizeAsset(p.CCY);

            // 24h change: prefer V2 WebSocket real-time data (change_pct from Kraken), fall back to kline history
            decimal? movement1d;
            decimal? diff1d;
            if (p.TickerData?.ChangePct24h.HasValue == true)
            {
                movement1d = p.TickerData.ChangePct24h.Value;
                diff1d = p.TickerData.Change24h;
            }
            else
            {
                diff1d = p.ClosePriceDiff(1, k);
                movement1d = p.CloseMovementDiff(1, k);
            }

            return new PriceDto
            {
                Symbol = p.Symbol,
                DisplaySymbol = normalizedBase + "/" + normalizedCcy,
                Base = normalizedBase,
                CCY = normalizedCcy,
                CoinType = p.CoinType,
                ClosePrice = latest?.Close,
                OpenPrice = latest?.Open,
                HighPrice = latest?.High,
                LowPrice = latest?.Low,
                Volume = latest?.Volume,
                VolumeWeightedAveragePrice = latest?.VolumeWeightedAveragePrice,
                TradeCount = latest?.TradeCount,
                OpenTime = latest?.OpenTime,
                Age = p.AgeFrom(k),
                KrakenNewPricesLoaded = p.KrakenNewPricesLoaded,
                ClosePriceMovement = movement1d ?? 0m,
                ClosePriceMovementWeek = p.CloseMovementDiff(7, k),
                ClosePriceMovementMonth = p.CloseMovementDiff(31, k),
                ClosePriceDifference = diff1d,
                ClosePriceDifferenceWeek = p.ClosePriceDiff(7, k),
                ClosePriceDifferenceMonth = p.ClosePriceDiff(31, k),
                AvgPriceDay = p.ClosePriceAverage(1, k),
                AvgPriceWeek = p.ClosePriceAverage(7, k),
                AvgPriceMonth = p.ClosePriceAverage(31, k),
                AvgPriceYear = p.ClosePriceAverage(365, k),
                WeightedPrice = p.WeightedPriceFrom(k),
                WeightedPricePercentage = p.WeightedPricePercentageFrom(k),
                AverageBuyPrice = avgBuyPrice,
                PriceLowerThanBuy = avgBuyPrice > 0 && avgBuyPrice >= (latest?.Close ?? 0) && p.KrakenNewPricesLoadedEver,
                BestBid = p.TickerData?.BestBidPrice,
                BestAsk = p.TickerData?.BestAskPrice,
                PriceOutdated = p.PriceOutdated,
            };
        }).ToList();
        return Ok(prices);
    }

    internal static readonly KlineResponseCache<List<KlineDto>> ChartCache = new();

    [HttpGet("{symbol}/klines")]
    public async Task<ActionResult<List<KlineDto>>> GetKlines(string symbol, [FromQuery] string? interval = null)
    {
        // symbol comes URL-encoded, e.g. "SOL%2FUSD" -> "SOL/USD"
        symbol = Uri.UnescapeDataString(symbol);

        // Resolve normalized names (e.g. "BTC/USD") back to Kraken keys (e.g. "XBT/USD")
        var resolvedSymbol = _state.ResolveSymbolKey(symbol);
        var cleanSymbol = resolvedSymbol.Replace(".F/", "/").Replace(".B/", "/");
        _logger.LogInformation("Klines request: symbol={Symbol}, resolved={Resolved}, clean={Clean}, interval={Interval}",
            symbol, resolvedSymbol, cleanSymbol, interval);

        // Always try to fetch from Kraken API first for all intervals (including 1D)
        var krakenInterval = ParseInterval(interval);
        if (krakenInterval != null)
        {
            // The same chart is asked for repeatedly within seconds (open, tab switch, auto-refresh): serve it from a short cache
            var cacheKey = KlineResponseCache<List<KlineDto>>.Key(cleanSymbol, krakenInterval.Value.ToString());
            if (ChartCache.TryGet(cacheKey, out var cachedChart))
                return Ok(cachedChart);

            var since = GetSinceForInterval(krakenInterval.Value);
            var result = await _kraken.GetKlinesAsync(cleanSymbol, krakenInterval.Value, since);
            _logger.LogInformation("Klines API result for {Clean}: {Count} candles", cleanSymbol, result.Count());
            if (result.Any())
            {
                var chart = result.Select(k => new KlineDto
                {
                    OpenTime = k.OpenTime, Open = k.OpenPrice, High = k.HighPrice,
                    Low = k.LowPrice, Close = k.ClosePrice, Volume = k.Volume
                }).ToList();
                ChartCache.Set(cacheKey, chart);
                return Ok(chart);
            }
        }

        // Fallback to in-memory (if available)
        if (_state.Prices.TryGetValue(resolvedSymbol, out var priceItem))
        {
            var snapshot = priceItem.GetKlineSnapshot();
            _logger.LogInformation("Klines in-memory for {Resolved}: {Count} candles", resolvedSymbol, snapshot.Count);
            if (snapshot.Any())
            {
                return Ok(snapshot.Select(k => new KlineDto
                {
                    OpenTime = k.OpenTime, Open = k.Open, High = k.High,
                    Low = k.Low, Close = k.Close, Volume = k.Volume
                }).ToList());
            }
        }
        else
        {
            _logger.LogWarning("Klines: {Resolved} not found in Prices dictionary. Available keys sample: {Keys}",
                resolvedSymbol, string.Join(", ", _state.Prices.Keys.Take(10)));
        }

        // Fallback to DB (try both resolved and original symbol)
        var dbInterval = (krakenInterval ?? KlineInterval.OneDay).ToString();
        var klines = await _db.GetKlineAsync(resolvedSymbol, dbInterval);
        _logger.LogInformation("Klines DB fallback for {Resolved}: {Count} rows", resolvedSymbol, klines.Count);
        if (!klines.Any() && resolvedSymbol != symbol)
        {
            klines = await _db.GetKlineAsync(symbol, dbInterval);
            _logger.LogInformation("Klines DB fallback for {Symbol}: {Count} rows", symbol, klines.Count);
        }
        if (klines.Any())
        {
            return Ok(klines.Select(k => new KlineDto
            {
                OpenTime = k.OpenTime, Open = k.Open, High = k.High,
                Low = k.Low, Close = k.Close, Volume = k.Volume
            }).ToList());
        }

        // If all else fails, return empty
        return Ok(new List<KlineDto>());
    }

    private static KlineInterval? ParseInterval(string? interval)
    {
        return interval switch
        {
            "1" => KlineInterval.OneMinute,
            "5" => KlineInterval.FiveMinutes,
            "15" => KlineInterval.FifteenMinutes,
            "30" => KlineInterval.ThirtyMinutes,
            "60" => KlineInterval.OneHour,
            "240" => KlineInterval.FourHour,
            "1D" or null => KlineInterval.OneDay,
            "1W" => KlineInterval.OneWeek,
            _ => KlineInterval.OneDay,
        };
    }

    [DevelopmentOnly]
    [HttpGet("{symbol}/klines-debug")]
    public async Task<ActionResult<object>> GetKlinesDebug(string symbol)
    {
        symbol = Uri.UnescapeDataString(symbol);
        var resolvedSymbol = _state.ResolveSymbolKey(symbol);
        var cleanSymbol = resolvedSymbol.Replace(".F/", "/").Replace(".B/", "/");
        var candidates = _state.GetApiPairCandidates(cleanSymbol);

        var pricesKey = _state.Prices.ContainsKey(resolvedSymbol);
        var snapshotCount = 0;
        if (_state.Prices.TryGetValue(resolvedSymbol, out var pi))
            snapshotCount = pi.GetKlineSnapshot().Count;

        var dbKlines = await _db.GetKlineAsync(resolvedSymbol);
        var dbKlinesOriginal = resolvedSymbol != symbol ? await _db.GetKlineAsync(symbol) : new List<DerivedKline>();

        // Try each candidate against Kraken API (just 1 candle to test)
        var apiResults = new Dictionary<string, int>();
        foreach (var c in candidates.Take(10))
        {
            try
            {
                var r = await _kraken.FetchKlinesInternalDirect(c, KlineInterval.OneDay, DateTime.UtcNow.AddDays(-3));
                apiResults[c] = r;
            }
            catch { apiResults[c] = -1; }
        }

        var cached = _state.ApiPairNameCache.TryGetValue(cleanSymbol, out var cachedVal) ? cachedVal : null;

        return Ok(new
        {
            inputSymbol = symbol,
            resolvedSymbol,
            cleanSymbol,
            pricesKeyExists = pricesKey,
            inMemoryKlines = snapshotCount,
            dbKlinesResolved = dbKlines.Count,
            dbKlinesOriginal = dbKlinesOriginal.Count,
            cachedApiName = cached,
            candidates,
            apiTestResults = apiResults,
            pricesKeysSample = _state.Prices.Keys.Take(15).ToList()
        });
    }

    private static DateTime GetSinceForInterval(KlineInterval interval)
    {
        return interval switch
        {
            KlineInterval.OneMinute => DateTime.UtcNow.AddHours(-12),
            KlineInterval.FiveMinutes => DateTime.UtcNow.AddDays(-3),
            KlineInterval.FifteenMinutes => DateTime.UtcNow.AddDays(-7),
            KlineInterval.ThirtyMinutes => DateTime.UtcNow.AddDays(-14),
            KlineInterval.OneHour => DateTime.UtcNow.AddDays(-30),
            KlineInterval.FourHour => DateTime.UtcNow.AddDays(-90),
            KlineInterval.OneWeek => DateTime.UtcNow.AddYears(-14),
            _ => DateTime.UtcNow.AddYears(-3),
        };
    }
}
