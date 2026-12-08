using KrakenReact.Server.Data;
using KrakenReact.Server.DTOs;
using KrakenReact.Server.Services;
using Kraken.Net.Enums;
using Microsoft.AspNetCore.Mvc;

namespace KrakenReact.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class TradesController : ControllerBase
{
    private readonly DbMethods _db;
    private readonly TradingStateService _state;

    public TradesController(DbMethods db, TradingStateService state)
    {
        _db = db;
        _state = state;
    }

    /// <summary>
    /// Sets an ETag for the current trade/ledger data and reports whether the caller already has it. When true the
    /// action can return 304 immediately — skipping both the rebuild and the large response body. Trades only change
    /// when a fill is synced, but the pages ask for them again on every update notification.
    /// </summary>
    private bool NotModified(string variant = "")
    {
        var http = HttpContext;
        if (http == null) return false; // not running inside a request (unit tests)
        var etag = variant.Length == 0 ? _db.TransactionEtag : _db.TransactionEtag.TrimEnd('"') + "-" + variant + "\"";
        http.Response.Headers.ETag = etag;
        http.Response.Headers.CacheControl = "no-cache"; // cacheable, but must revalidate every time
        return http.Request.Headers.IfNoneMatch.ToString() == etag;
    }

    [HttpGet]
    public async Task<ActionResult<List<TradeDto>>> GetAll()
    {
        if (NotModified()) return StatusCode(StatusCodes.Status304NotModified);
        var trades = await _db.GetTradesAsync();
        var ledgers = await _db.GetLedgersAsync();
        var ledgersByRef = ledgers.ToLookup(l => l.ReferenceId);

        return Ok(trades.Select(t =>
        {
            var linkedLedgers = ledgersByRef[t.Id];
            return new TradeDto
            {
                Id = t.Id, OrderId = t.OrderId, Symbol = t.Symbol,
                Timestamp = t.Timestamp, Side = t.Side.ToString(), Type = t.Type.ToString(),
                Price = t.Price, Quantity = t.Quantity, QuoteQuantity = t.QuoteQuantity,
                Fee = t.Fee, Margin = t.Margin,
                NettTotal = t.Side == OrderSide.Buy ? t.QuoteQuantity + t.Fee : t.QuoteQuantity - t.Fee,
                PositionStatus = t.PositionStatus,
                ClosedQuantity = t.ClosedQuantity, ClosedProfitLoss = t.ClosedProfitLoss,
                ClosedAveragePrice = t.ClosedAveragePrice, ClosedCost = t.ClosedCost,
                ClosedFee = t.ClosedFee, ClosedMargin = t.ClosedMargin,
                LedgerItems = linkedLedgers.Select(l => new LedgerDto
                {
                    Id = l.Id, ReferenceId = l.ReferenceId, Timestamp = l.Timestamp,
                    Type = l.Type.ToString(), SubType = l.SubType, Asset = l.Asset,
                    Quantity = l.Quantity, Fee = l.Fee, BalanceAfter = l.BalanceAfter,
                    FeePercentage = LedgerController.FeePct(l.Quantity, l.Fee),
                    AssetClass = l.AssetClass
                }).ToList()
            };
        }).ToList());
    }

    [HttpGet("grouped")]
    public async Task<ActionResult<List<TradeDto>>> GetGrouped([FromQuery] string? symbol = null)
    {
        if (NotModified("g" + (symbol ?? "").GetHashCode().ToString("x"))) return StatusCode(StatusCodes.Status304NotModified);
        var trades = await _db.GetTradesAsync();
        var ledgers = await _db.GetLedgersAsync();
        var ledgersByRef = ledgers.ToLookup(l => l.ReferenceId);

        // Filter by base asset if symbol provided, using server-side normalization
        // that correctly handles Kraken legacy pair names (XETHZUSD → ETH, XXBTZUSD → BTC)
        if (!string.IsNullOrEmpty(symbol))
        {
            var filterBase = _state.NormalizeOrderSymbolBase(symbol);
            if (!string.IsNullOrEmpty(filterBase))
            {
                // Resolve each DISTINCT symbol once — parsing scans the whole symbol table, and thousands of trades
                // share a few dozen symbols.
                var matches = trades.Select(t => t.Symbol ?? "").Distinct()
                    .Where(s => _state.NormalizeOrderSymbolBase(s) == filterBase)
                    .ToHashSet();
                trades = trades.Where(t => matches.Contains(t.Symbol ?? "")).ToList();
            }
        }

        var grouped = trades.GroupBy(t => t.OrderId).Select(g =>
        {
            var first = g.First();
            var totalQty = g.Sum(x => x.Quantity);
            return new TradeDto
            {
                Id = g.Key, OrderId = g.Key, Symbol = first.Symbol,
                Timestamp = first.Timestamp, Side = first.Side.ToString(), Type = first.Type.ToString(),
                Price = totalQty == 0 ? 0 : g.Sum(o => o.Quantity * o.Price) / totalQty,
                Quantity = totalQty, QuoteQuantity = g.Sum(x => x.QuoteQuantity),
                Fee = g.Sum(o => o.Fee), Margin = g.Sum(o => o.Margin),
                NettTotal = first.Side == OrderSide.Buy ? g.Sum(x => x.QuoteQuantity) + g.Sum(o => o.Fee) : g.Sum(x => x.QuoteQuantity) - g.Sum(o => o.Fee),
                PositionStatus = first.PositionStatus,
                ClosedQuantity = g.Sum(x => x.ClosedQuantity),
                ClosedProfitLoss = g.Sum(x => x.ClosedProfitLoss),
                // Weighted by the quantity that was closed. This used to repeat the Price formula (weighted by traded
                // quantity), so the two columns always showed the same number.
                ClosedAveragePrice = g.Sum(x => x.ClosedQuantity) == 0 ? 0 : g.Sum(x => x.ClosedAveragePrice * x.ClosedQuantity) / g.Sum(x => x.ClosedQuantity),
                ClosedCost = g.Sum(x => x.ClosedCost),
                ClosedFee = g.Sum(x => x.ClosedFee),
                ClosedMargin = g.Sum(x => x.ClosedMargin),
                // Include constituent trades for drill-down
                ConstituentTrades = g.Select(t => {
                    var linkedLedgers = ledgersByRef[t.Id];
                    return new TradeDto
                    {
                        Id = t.Id, OrderId = t.OrderId, Symbol = t.Symbol,
                        Timestamp = t.Timestamp, Side = t.Side.ToString(), Type = t.Type.ToString(),
                        Price = t.Price, Quantity = t.Quantity, QuoteQuantity = t.QuoteQuantity,
                        Fee = t.Fee, Margin = t.Margin,
                        NettTotal = t.Side == OrderSide.Buy ? t.QuoteQuantity + t.Fee : t.QuoteQuantity - t.Fee,
                        ClosedProfitLoss = t.ClosedProfitLoss,
                        LedgerItems = linkedLedgers.Select(l => new LedgerDto
                        {
                            Id = l.Id, ReferenceId = l.ReferenceId, Timestamp = l.Timestamp,
                            Type = l.Type.ToString(), SubType = l.SubType, Asset = l.Asset,
                            Quantity = l.Quantity, Fee = l.Fee, BalanceAfter = l.BalanceAfter,
                            FeePercentage = LedgerController.FeePct(l.Quantity, l.Fee),
                        }).ToList()
                    };
                }).ToList()
            };
        }).ToList();
        return Ok(grouped);
    }

    /// <summary>GET /api/trades/pnl — per-sell realised P&amp;L using running average cost basis</summary>
    [HttpGet("pnl")]
    public async Task<IActionResult> GetPnl()
    {
        var trades = (await _db.GetTradesAsync())
            .OrderBy(t => t.Timestamp)
            .ToList();

        // Running state per base asset
        var totalQty = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var avgCost  = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var cumPnl   = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        // Assets bought at least once in a quote currency with no USD value: their cost basis is unknown
        var unpriced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // P&L is in USD: an ETH/XBT price is in BTC and an ETH/GBP one in pounds, and averaging those with ETH/USD
        // prices as raw numbers produced nonsense (a sale for 0.05 XBT read as a ~$3,000 loss). Current rates.
        var usdPerUnit = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        var results = new List<object>();

        foreach (var t in trades)
        {
            var sym = t.Symbol ?? "";
            // Normalized either way: "XBT/USD" and "XXBTZUSD" are the same BTC position
            var asset = TradingStateService.NormalizeAsset(sym.Contains('/') ? sym.Split('/')[0] : _state.NormalizeOrderSymbolBase(sym));

            if (!totalQty.ContainsKey(asset)) { totalQty[asset] = 0m; avgCost[asset] = 0m; cumPnl[asset] = 0m; }

            if (!usdPerUnit.TryGetValue(sym, out var rate))
                usdPerUnit[sym] = rate = _state.UsdPerQuoteUnit(_state.NormalizeOrderSymbolQuote(sym));

            var qty   = t.Quantity;
            var price = t.Price * rate;

            if (t.Side == OrderSide.Buy)
            {
                if (rate <= 0m) unpriced.Add(asset);
                var oldQty = totalQty[asset];
                var oldAvg = avgCost[asset];
                var newQty = oldQty + qty;
                avgCost[asset]  = newQty > 0 ? (oldQty * oldAvg + qty * price) / newQty : 0m;
                totalQty[asset] = newQty;
            }
            else // Sell
            {
                var known    = rate > 0m && !unpriced.Contains(asset);
                var basis    = avgCost[asset];
                var pnl      = qty * (price - basis);
                var pnlPct   = basis > 0 ? pnl / (qty * basis) * 100m : 0m;
                if (known) cumPnl[asset] += pnl;

                results.Add(new
                {
                    id             = t.Id,
                    orderId        = t.OrderId,
                    symbol         = t.Symbol,
                    asset,
                    timestamp      = t.Timestamp,
                    side           = t.Side.ToString(),
                    price          = Math.Round(price, 9),
                    quantity       = Math.Round(qty, 9),
                    quoteQuantity  = Math.Round(t.QuoteQuantity, 9),
                    fee            = Math.Round(t.Fee, 9),
                    avgCostBasis   = known ? Math.Round(basis, 9) : (decimal?)null,
                    pnl            = known ? Math.Round(pnl, 4) : (decimal?)null,
                    pnlPct         = known ? Math.Round(pnlPct, 4) : (decimal?)null,
                    cumulativePnl  = Math.Round(cumPnl[asset], 4),
                });

                // Reduce held quantity after a sell
                totalQty[asset] = Math.Max(0m, totalQty[asset] - qty);
            }
        }

        return Ok(results.Cast<dynamic>().OrderByDescending(r => (DateTime)r.timestamp).ToList());
    }

    /// <summary>
    /// GET /api/trades/summary — totals and realised P/L per base asset, in USD.
    /// Realised P/L is each sell's proceeds less the running average cost of what was sold (the same replay as /pnl).
    /// It used to sum Kraken's ClosedProfitLoss, which is only filled in for margin positions, so on spot it was always 0;
    /// and costs/proceeds added GBP, EUR and BTC amounts to USD ones as raw numbers.
    /// </summary>
    [HttpGet("summary")]
    public async Task<IActionResult> GetSummary()
    {
        var trades = (await _db.GetTradesAsync()).OrderBy(t => t.Timestamp).ToList();

        var assetOf = new Dictionary<string, string>();
        var usdPerUnit = new Dictionary<string, decimal>();
        var rows = new Dictionary<string, SummaryRow>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in trades)
        {
            var sym = t.Symbol ?? "";
            if (!assetOf.TryGetValue(sym, out var asset))
                assetOf[sym] = asset = TradingStateService.NormalizeAsset(sym.Contains('/') ? sym.Split('/')[0] : _state.NormalizeOrderSymbolBase(sym));
            if (!usdPerUnit.TryGetValue(sym, out var rate))
                usdPerUnit[sym] = rate = _state.UsdPerQuoteUnit(_state.NormalizeOrderSymbolQuote(sym));

            if (!rows.TryGetValue(asset, out var row)) rows[asset] = row = new SummaryRow();
            row.TradeCount++;
            if (t.Timestamp > row.LastTrade) row.LastTrade = t.Timestamp;
            if (rate <= 0m) row.Unpriced = true;

            var valueUsd = (t.QuoteQuantity > 0 ? t.QuoteQuantity : t.Price * t.Quantity) * rate;
            row.FeesUsd += t.Fee * rate;

            if (t.Side == OrderSide.Buy)
            {
                row.BoughtQty += t.Quantity;
                row.CostUsd += valueUsd;
                row.PoolCost += valueUsd;
                row.PoolQty += t.Quantity;
            }
            else
            {
                row.SoldQty += t.Quantity;
                row.ProceedsUsd += valueUsd;
                var take = Math.Min(t.Quantity, row.PoolQty);
                var costOfSold = row.PoolQty > 0 ? row.PoolCost / row.PoolQty * take : 0m;
                // Coins sold beyond what the history shows being bought (deposits, staking) have no known cost: their
                // proceeds are left out rather than counted as pure profit
                var proceedsOfKnown = t.Quantity > 0 ? valueUsd * take / t.Quantity : 0m;
                row.RealisedUsd += proceedsOfKnown - costOfSold;
                row.PoolCost -= costOfSold;
                row.PoolQty -= take;
            }
        }

        var result = rows.Select(kv =>
        {
            var r = kv.Value;
            return new
            {
                asset = kv.Key,
                tradeCount = r.TradeCount,
                totalBoughtQty = Math.Round(r.BoughtQty, 6),
                totalSoldQty = Math.Round(r.SoldQty, 6),
                netQty = Math.Round(r.BoughtQty - r.SoldQty, 6),
                totalCost = Math.Round(r.CostUsd, 2),
                totalProceeds = Math.Round(r.ProceedsUsd, 2),
                totalFees = Math.Round(r.FeesUsd, 4),
                avgCostPerUnit = r.BoughtQty > 0 ? Math.Round(r.CostUsd / r.BoughtQty, 6) : 0m,
                // Unknown rather than wrong when a trade was in a currency that can't be valued in USD
                realisedPl = r.Unpriced ? (decimal?)null : Math.Round(r.RealisedUsd, 2),
                lastTrade = r.LastTrade,
            };
        })
        .OrderByDescending(s => s.lastTrade)
        .ToList();

        return Ok(result);
    }

    private sealed class SummaryRow
    {
        public int TradeCount;
        public DateTime LastTrade;
        public bool Unpriced;
        public decimal BoughtQty, SoldQty, CostUsd, ProceedsUsd, FeesUsd, RealisedUsd, PoolQty, PoolCost;
    }
}
