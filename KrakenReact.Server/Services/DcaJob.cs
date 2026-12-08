using System.Text.Json;
using Hangfire;
using Kraken.Net.Enums;
using KrakenReact.Server.Data;
using KrakenReact.Server.Models;
using Microsoft.EntityFrameworkCore;

namespace KrakenReact.Server.Services;

public class DcaJob
{
    private readonly IDbContextFactory<KrakenDbContext> _dbFactory;
    private readonly IOrderGateway _kraken;
    private readonly TradingStateService _state;
    private readonly INotifier _notify;
    private readonly ILogger<DcaJob> _logger;

    // Fear & Greed cache — shared across transient instances, refreshed every 4 hours
    private static (int value, DateTime fetchedAt) _fgCache = (50, DateTime.MinValue);
    private static readonly SemaphoreSlim _fgLock = new(1, 1);
    private static readonly HttpClient _fgHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    public DcaJob(IDbContextFactory<KrakenDbContext> dbFactory, IOrderGateway kraken, TradingStateService state, INotifier notify, ILogger<DcaJob> logger)
    {
        _dbFactory = dbFactory;
        _kraken = kraken;
        _state = state;
        _notify = notify;
        _logger = logger;
    }

    private async Task<int> GetFearGreedIndexAsync()
    {
        if ((DateTime.UtcNow - _fgCache.fetchedAt).TotalHours < 4) return _fgCache.value;

        await _fgLock.WaitAsync();
        try
        {
            if ((DateTime.UtcNow - _fgCache.fetchedAt).TotalHours < 4) return _fgCache.value;
            var json = await _fgHttp.GetStringAsync("https://api.alternative.me/fng/?limit=1");
            using var doc = JsonDocument.Parse(json);
            var valStr = doc.RootElement.GetProperty("data")[0].GetProperty("value").GetString();
            if (int.TryParse(valStr, out var idx))
            {
                _fgCache = (idx, DateTime.UtcNow);
                return idx;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DCA] Could not fetch Fear & Greed — treating as neutral (50)");
        }
        finally
        {
            _fgLock.Release();
        }
        return 50;
    }

    private static decimal ComputeAtr(IList<DerivedKline> klines, int period = 14)
    {
        if (klines.Count < period + 1) return 0;
        var sorted = klines.OrderBy(k => k.OpenTime).ToList();
        var trs = new List<decimal>(sorted.Count);
        for (int i = 1; i < sorted.Count; i++)
        {
            var h = sorted[i].High;
            var l = sorted[i].Low;
            var pc = sorted[i - 1].Close;
            trs.Add(Math.Max(h - l, Math.Max(Math.Abs(h - pc), Math.Abs(l - pc))));
        }
        return trs.TakeLast(period).Average();
    }

    // No automatic retry: the order is placed before the result is saved, so a retry after a failed final save
    // would buy a second time.
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(int ruleId, CancellationToken ct)
    {
        // One run per rule at a time: the scheduled run and a manual "trigger" could otherwise overlap and both buy.
        // Per rule rather than Hangfire's DisableConcurrentExecution, which locks the whole method and would make one
        // of two different rules scheduled for the same minute wait — and fail on its timeout.
        var gate = RuleLocks.GetOrAdd(ruleId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(TimeSpan.Zero, ct))
        {
            _logger.LogWarning("[DCA] Rule {Id} skipped — a run for it is already in progress", ruleId);
            return;
        }
        try { await RunAsync(ruleId, ct); }
        finally { gate.Release(); }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> RuleLocks = new();

    private async Task RunAsync(int ruleId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rule = await db.DcaRules.FindAsync([ruleId], ct);
        if (rule == null || !rule.Active) return;

        // The buy is priced off the latest price; with the feed down that is a stale number and the order could be far from market
        if (!_state.IsPriceFeedAlive())
        {
            rule.LastRunResult = "Skipped — live price feed is not delivering, so the current price is unknown";
            rule.LastRunAt = DateTime.UtcNow;
            _logger.LogWarning("[DCA] Rule {Id} skipped: price feed stale ({Age})", ruleId, _state.FeedAge);
            await db.SaveChangesAsync(ct);
            return;
        }

        _logger.LogInformation("[DCA] Executing rule {Id}: buy {Amt} USD of {Symbol}", ruleId, rule.AmountUsd, rule.Symbol);

        try
        {
            // The pair's own price: a DCA into SOL/GBP must be priced in pounds, not at SOL's USD price
            var marketPrice = _state.PairPrice(rule.Symbol);
            if (marketPrice <= 0)
            {
                rule.LastRunResult = "No price available";
                rule.LastRunAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return;
            }

            // Price uses the pair's own precision (a fixed 2 decimals mispriced anything under a few dollars);
            // quantity is floored so the buy can never exceed the configured amount.
            var pairMeta = _state.Symbols.Values.FirstOrDefault(s => s.WebsocketName.Equals(rule.Symbol, StringComparison.OrdinalIgnoreCase));
            var price = Math.Round(marketPrice * 1.002m, pairMeta?.PriceDecimals > 0 ? pairMeta.PriceDecimals : 8);
            var lotDecimals = pairMeta?.LotDecimals > 0 ? pairMeta.LotDecimals : 8;
            var qty = KrakenReact.Server.Utils.DecimalMath.FloorToDecimals(rule.AmountUsd / price, lotDecimals);

            // Feature: ATR-adjusted position sizing
            if (rule.AtrSizingEnabled && rule.AtrRiskUsd > 0)
            {
                if (_state.Prices.TryGetValue(_state.ResolveSymbolKey(rule.Symbol), out var atrPriceItem))
                {
                    var klines = atrPriceItem.GetKlineSnapshot()
                        .Where(k => k.Interval == "OneDay" && k.Close > 0 && k.High > 0 && k.Low > 0)
                        .ToList();
                    var atr = ComputeAtr(klines);
                    if (atr > 0)
                    {
                        qty = KrakenReact.Server.Utils.DecimalMath.FloorToDecimals(rule.AtrRiskUsd / atr, lotDecimals);
                        _logger.LogInformation("[DCA] ATR sizing: ATR={Atr:F4}, RiskUsd={Risk}, qty={Qty}",
                            atr, rule.AtrRiskUsd, qty);
                    }
                    else
                    {
                        _logger.LogWarning("[DCA] ATR sizing: insufficient kline data — falling back to fixed amount");
                    }
                }
                else
                {
                    _logger.LogWarning("[DCA] ATR sizing: no price data for {Symbol} — falling back to fixed amount", rule.Symbol);
                }
            }

            var sym = pairMeta;

            var minQty = sym?.OrderMin ?? 0.0001m;
            if (qty < minQty)
            {
                rule.LastRunResult = $"Qty {qty} below min {minQty}";
                rule.LastRunAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return;
            }

            var minValue = sym?.MinValue ?? 0m;
            if (minValue > 0 && qty * price < minValue)
            {
                rule.LastRunResult = $"Order value {qty * price:F2} below min value {minValue}";
                rule.LastRunAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return;
            }

            // Feature: MA conditional filter
            if (rule.ConditionalEnabled && rule.ConditionalMaPeriod > 0)
            {
                if (!_state.Prices.TryGetValue(_state.ResolveSymbolKey(rule.Symbol), out var priceItem))
                {
                    rule.LastRunResult = "Conditional skip — price data not available";
                    rule.LastRunAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                    return;
                }
                var klines = priceItem.GetKlineSnapshot()
                    .Where(k => k.Interval == "OneDay" && k.Close > 0)
                    .OrderByDescending(k => k.OpenTime)
                    .Take(rule.ConditionalMaPeriod)
                    .ToList();
                if (klines.Count >= rule.ConditionalMaPeriod)
                {
                    var ma = klines.Average(k => k.Close);
                    if (price > ma)
                    {
                        rule.LastRunResult = $"Conditional skip — price {price:F4} above {rule.ConditionalMaPeriod}-day MA {ma:F4}";
                        rule.LastRunAt = DateTime.UtcNow;
                        await db.SaveChangesAsync(ct);
                        return;
                    }
                }
            }

            // Feature: Fear & Greed index gate
            if (rule.FearGreedEnabled)
            {
                var fgIndex = await GetFearGreedIndexAsync();
                _logger.LogInformation("[DCA] Fear & Greed index: {Index} (max allowed: {Max})", fgIndex, rule.FearGreedMaxIndex);
                if (fgIndex > rule.FearGreedMaxIndex)
                {
                    rule.LastRunResult = $"Fear & Greed skip — index {fgIndex} > max {rule.FearGreedMaxIndex} (market too greedy)";
                    rule.LastRunAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                    return;
                }
            }

            if (_state.DryRunJobs)
            {
                rule.LastRunResult = $"DRY RUN — would buy {qty} @ {price} ({OrderCostText(rule.Symbol, qty, price)})";
                _logger.LogInformation("[DCA] DRY RUN — would place buy: {Symbol} {Qty} @ {Price}", rule.Symbol, qty, price);
                await _notify.Pushover($"DRY RUN — DCA {rule.Symbol}", $"Would buy {qty} {rule.Symbol.Split('/')[0]} @ {price} ({OrderCostText(rule.Symbol, qty, price)})");
                rule.LastRunAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return;
            }

            var clientId = KrakenReact.Server.Utils.ClientOrderId.GenerateTimestampWithPrefix($"dca-{ruleId}-");
            // The buy is priced 0.2% above market so it fills promptly — that crosses the book, so it must not be post-only
            var result = await _kraken.PlaceOrderWithRecoveryAsync(rule.Symbol, OrderSide.Buy, OrderType.Limit, qty, price, clientId, postOnly: false);

            if (result.Success)
            {
                rule.LastRunResult = $"OK — {qty} @ {price} (orderId={result.OrderId})";
                await _notify.Pushover($"DCA Buy {rule.Symbol}", $"Placed buy of {qty} {rule.Symbol.Split('/')[0]} @ {price} ({OrderCostText(rule.Symbol, qty, price)})");
            }
            else if (result.Unknown)
            {
                rule.LastRunResult = $"UNCONFIRMED — {result.Error}; check Kraken before assuming it did not buy";
                _logger.LogError("[DCA] Order placement unconfirmed for rule {Id}: {Error}", ruleId, result.Error);
                await _notify.Pushover($"DCA Unconfirmed {rule.Symbol}", rule.LastRunResult);
            }
            else
            {
                rule.LastRunResult = $"Error: {result.Error}";
                _logger.LogError("[DCA] Order failed for rule {Id}: {Error}", ruleId, result.Error);
                // A scheduled buy that silently fails (e.g. insufficient funds) would otherwise go unnoticed run after run
                await _notify.Pushover($"DCA Failed {rule.Symbol}", rule.LastRunResult);
            }
        }
        catch (Exception ex)
        {
            rule.LastRunResult = $"Exception: {ex.Message}";
            _logger.LogError(ex, "[DCA] Exception executing rule {Id}", ruleId);
        }

        rule.LastRunAt = DateTime.UtcNow;
        // A failure here must not throw: the buy may already be on Kraken and nothing may re-run it
        try { await db.SaveChangesAsync(ct); }
        catch (Exception ex) { _logger.LogCritical(ex, "[DCA] Could not record the result of rule {Id}: {Result}", ruleId, rule.LastRunResult); }
    }

    /// <summary>What the order actually costs, in the pair's quote currency. Not the rule's AmountUsd: ATR sizing changes
    /// the quantity, and the price is shown at the pair's own precision (a fixed 2 decimals read "@ 0.00" for small coins).</summary>
    internal static string OrderCostText(string symbol, decimal qty, decimal price)
    {
        var parts = symbol.Split('/');
        var quote = parts.Length == 2 ? TradingStateService.NormalizeAsset(parts[1]) : "";
        return $"{qty * price:F2} {quote}".TrimEnd();
    }
}
