using Hangfire;
using Kraken.Net.Enums;
using KrakenReact.Server.Data;
using KrakenReact.Server.DTOs;
using KrakenReact.Server.Hubs;
using KrakenReact.Server.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace KrakenReact.Server.Services;

public class SmartRepriceJob
{
    private readonly IDbContextFactory<KrakenDbContext> _dbFactory;
    private readonly IOrderGateway _kraken;
    private readonly TradingStateService _state;
    private readonly INotifier _notify;
    private readonly IHubContext<TradingHub> _hub;
    private readonly ILogger<SmartRepriceJob> _logger;
    private readonly SqlTimeoutDiagnostics _sqlDiag;

    public SmartRepriceJob(
        IDbContextFactory<KrakenDbContext> dbFactory,
        IOrderGateway kraken,
        TradingStateService state,
        INotifier notify,
        IHubContext<TradingHub> hub,
        ILogger<SmartRepriceJob> logger,
        SqlTimeoutDiagnostics sqlDiag)
    {
        _dbFactory = dbFactory;
        _kraken = kraken;
        _state = state;
        _notify = notify;
        _hub = hub;
        _logger = logger;
        _sqlDiag = sqlDiag;
    }

    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 10)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (_sqlDiag.RecentTimeout(SqlTimeoutDiagnostics.RecentTimeoutBackoff))
        {
            _logger.LogWarning("[SmartReprice] Skipping tick — recent SQL timeout elsewhere, backing off");
            return;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        List<AutoRepriceRule> rules;
        try
        {
            rules = await db.AutoRepriceRules.Where(r => r.Active).ToListAsync(ct);
        }
        catch (Exception ex)
        {
            _sqlDiag.CaptureIfTimeout("SmartRepriceJob.LoadRules", ex);
            throw;
        }
        if (rules.Count == 0) return;

        // A MicroTrade sell or a bracket's take-profit is waiting at its price on purpose; repricing it towards the market
        // would cancel the order its owner is tracking (which then writes the position off) and leave the new one untracked
        var managed = await ManagedOrders.LoadIdsAsync(db, ct);

        foreach (var rule in rules)
        {
            try { await ProcessRule(rule, managed); }
            catch (Exception ex)
            {
                rule.LastResult = $"Error: {ex.Message}";
                rule.LastRunAt = DateTime.UtcNow;
                _logger.LogError(ex, "[SmartReprice] Error on rule {Id} ({Symbol})", rule.Id, rule.Symbol);
            }
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Quantity for the replacement order. A BUY keeps its total spend, so the quantity scales with the price change
    /// (floored, so the new order never costs more than the old one). A SELL keeps its quantity: it is a fixed
    /// amount of coins, and scaling it by price would sell more than the order held (or more than is owned) when the
    /// price has fallen.
    /// </summary>
    internal static decimal ComputeRepriceQuantity(bool isBuy, decimal remainingQty, decimal oldPrice, decimal newPrice, int lotDecimals)
    {
        if (!isBuy || oldPrice <= 0 || newPrice <= 0)
            return KrakenReact.Server.Utils.DecimalMath.FloorToDecimals(remainingQty, lotDecimals);
        return KrakenReact.Server.Utils.DecimalMath.FloorToDecimals(remainingQty * oldPrice / newPrice, lotDecimals);
    }

    private static bool IsOpenStatus(string status) =>
        status.Equals("Open", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("new", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("pending_new", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("partially_filled", StringComparison.OrdinalIgnoreCase);

    private async Task ProcessRule(AutoRepriceRule rule, HashSet<string> managed)
    {
        // Cancelling and re-placing orders around a stale price could move them the wrong way
        if (!_state.IsPriceFeedAlive())
        {
            rule.LastResult = "Skipped — live price feed is not delivering";
            rule.LastRunAt = DateTime.UtcNow;
            return;
        }

        if (!rule.RepriceBuys && !rule.RepriceSells)
        {
            rule.LastResult = "Skipped — neither buys nor sells enabled";
            rule.LastRunAt = DateTime.UtcNow;
            return;
        }

        // The pair's own price — the orders are priced in its quote currency, not necessarily USD
        var currentPrice = _state.PairPrice(rule.Symbol);
        if (currentPrice <= 0)
        {
            rule.LastResult = $"No price data for '{rule.Symbol}'";
            rule.LastRunAt = DateTime.UtcNow;
            return;
        }
        var symKey = rule.Symbol.Replace("/", "");
        var minAgeCutoff = DateTime.UtcNow.AddMinutes(-rule.MinAgeMinutes);
        var maxAgeCutoff = rule.MaxAgeMinutes > 0
            ? DateTime.UtcNow.AddMinutes(-rule.MaxAgeMinutes)
            : DateTime.MinValue;

        // Gather all orders for this symbol to diagnose filter rejections
        var symbolOrders = _state.Orders.Values
            .Where(o => o.Symbol.Replace("/", "").Equals(symKey, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (symbolOrders.Count == 0)
        {
            var allSymbols = _state.Orders.Values.Select(o => o.Symbol).Distinct().OrderBy(s => s).ToList();
            rule.LastResult = $"No orders found for '{symKey}'. All order symbols: {string.Join(", ", allSymbols)}";
            rule.LastRunAt = DateTime.UtcNow;
            return;
        }

        var candidates = symbolOrders
            .Where(o =>
                IsOpenStatus(o.Status) &&
                !managed.Contains(o.Id) &&
                o.Price > 0 &&
                o.CreateTime < minAgeCutoff &&
                (rule.MaxAgeMinutes == 0 || o.CreateTime > maxAgeCutoff) &&
                (o.Side.Equals("Buy", StringComparison.OrdinalIgnoreCase) ? rule.RepriceBuys : rule.RepriceSells))
            .ToList();

        if (candidates.Count == 0)
        {
            // Only detail the open/new orders; summarise closed/cancelled ones as a count
            var openOrders = symbolOrders.Where(o => IsOpenStatus(o.Status)).ToList();
            var closedCount = symbolOrders.Count - openOrders.Count;
            var reasons = openOrders.Select(o =>
            {
                var parts = new List<string>();
                if (o.Price <= 0) parts.Add("price=0");
                if (o.CreateTime >= minAgeCutoff) parts.Add($"too new ({(DateTime.UtcNow - o.CreateTime).TotalMinutes:F0}min < {rule.MinAgeMinutes}min)");
                if (rule.MaxAgeMinutes > 0 && o.CreateTime <= maxAgeCutoff) parts.Add("too old");
                var rightSide = o.Side.Equals("Buy", StringComparison.OrdinalIgnoreCase) ? rule.RepriceBuys : rule.RepriceSells;
                if (!rightSide) parts.Add($"side={o.Side} not enabled");
                return $"{o.Side}@{o.Price}" + (parts.Any() ? $"({string.Join(",", parts)})" : "(ok-but-in-range)");
            });
            var detail = openOrders.Any() ? string.Join("; ", reasons) : "no open orders";
            rule.LastResult = $"0 open candidates · mkt={currentPrice:0.########}" +
                              (closedCount > 0 ? $" · {closedCount} closed/cancelled ignored" : "") +
                              $" · {detail}";
            rule.LastRunAt = DateTime.UtcNow;
            return;
        }

        // Resolve price and lot decimals for this symbol so new prices and quantities are rounded correctly
        var wsName = rule.Symbol.Contains('/')
            ? rule.Symbol
            : _state.Symbols.Keys.FirstOrDefault(k => k.Replace("/", "") == symKey) ?? rule.Symbol;
        var priceDecimals = _state.Symbols.TryGetValue(wsName, out var symMeta) && symMeta.PriceDecimals > 0
            ? symMeta.PriceDecimals : 2;
        var lotDecimals = symMeta?.LotDecimals > 0 ? symMeta.LotDecimals : 8;

        var repriced = 0;
        var placeFailed = new List<string>();
        var skipped = new List<string>();
        foreach (var order in candidates)
        {
            // For buys: reprice only when market moved UP past the order (order is below market)
            // For sells: reprice only when market moved DOWN past the order (order is above market)
            var isBuy = order.Side.Equals("Buy", StringComparison.OrdinalIgnoreCase);
            var drift = isBuy ? currentPrice - order.Price : order.Price - currentPrice;
            var deviation = drift / currentPrice * 100m;
            if (deviation < rule.MaxDeviationPct)
            {
                skipped.Add($"{order.Side}@{order.Price} drift={deviation:F2}%<{rule.MaxDeviationPct}%");
                continue;
            }

            var side = isBuy ? OrderSide.Buy : OrderSide.Sell;

            decimal newPrice;
            if (rule.NewPriceOffsetPct > 0)
            {
                var offsetFactor = rule.NewPriceOffsetPct / 100m;
                newPrice = side == OrderSide.Buy
                    ? Math.Round(currentPrice * (1m - offsetFactor), priceDecimals)
                    : Math.Round(currentPrice * (1m + offsetFactor), priceDecimals);
            }
            else
            {
                newPrice = side == OrderSide.Buy
                    ? Math.Round(currentPrice * 0.999m, priceDecimals)
                    : Math.Round(currentPrice * 1.001m, priceDecimals);
            }

            // Adjust quantity so the total order value (price × qty) stays the same as the original.
            // This prevents "Insufficient funds" when the price has risen for a buy order.
            var remainingQty = order.Quantity - order.QuantityFilled;
            var newQty = ComputeRepriceQuantity(isBuy, remainingQty, order.Price, newPrice, lotDecimals);

            _logger.LogInformation("[SmartReprice] {Symbol} {Side} order {Id} deviates {Dev:F2}% — repricing {Old}×{OldQty} → {New}×{NewQty}",
                rule.Symbol, order.Side, order.Id, deviation, order.Price, remainingQty, newPrice, newQty);

            if (!await _kraken.CancelOrderAsync(order.Id))
            {
                _logger.LogWarning("[SmartReprice] Could not cancel {Id}", order.Id);
                skipped.Add($"{order.Side}@{order.Price} cancel-failed");
                continue;
            }

            // Mark old order cancelled in state immediately so balance calculations are correct
            if (_state.Orders.TryGetValue(order.Id, out var existingOrder))
                existingOrder.Status = "Cancelled";

            // The order may have filled further between the cached read and the cancel. Re-placing the stale remainder
            // would buy more than was asked for, or — for a sell — ask for coins already sold, be rejected, and leave
            // nothing on the book. Kraken's final fill decides what is left to re-place.
            var finalInfo = await _kraken.GetOrderInfoAsync(order.Id);
            if (finalInfo != null && finalInfo.QuantityFilled > order.QuantityFilled)
            {
                var stillOpen = Math.Max(order.Quantity - finalInfo.QuantityFilled, 0m);
                newQty = ComputeRepriceQuantity(isBuy, stillOpen, order.Price, newPrice, lotDecimals);
                if (newQty <= 0)
                {
                    skipped.Add($"{order.Side}@{order.Price} filled completely while being repriced");
                    continue;
                }
            }

            var safeId = order.Id.Length > 8 ? order.Id[..8] : order.Id;
            // With recovery: the old order is already cancelled, so an ambiguous failure here must be looked up (the new order
            // is often accepted even when the reply is lost) before it is reported as "cancelled and not re-placed"
            var result = await _kraken.PlaceOrderWithRecoveryAsync(symKey, side, OrderType.Limit, newQty, newPrice,
                $"repr-{safeId}-{DateTime.UtcNow:HHmm}");

            if (result.Success)
            {
                repriced++;
                // Add new order to state so balance calculations reflect it immediately
                foreach (var newId in new[] { result.OrderId }.Where(id => !string.IsNullOrEmpty(id)).Select(id => id!))
                {
                    var dto = new OrderDto
                    {
                        Id = newId,
                        Symbol = order.Symbol,
                        Side = order.Side,
                        Type = "Limit",
                        Status = "New",
                        Price = newPrice,
                        Quantity = newQty,
                        CreateTime = DateTime.UtcNow,
                    };
                    _state.RecalculateOrderFields(dto);
                    _state.Orders[newId] = dto;
                }
            }
            else
            {
                var err = result.Unknown
                    ? $"UNCONFIRMED — Kraken may or may not have accepted it ({result.Error}); check open orders"
                    : result.Error ?? "unknown error";
                _logger.LogError("[SmartReprice] Re-place failed for {Id} ({Side} {Qty}@{Price}): {Err}",
                    order.Id, order.Side, newQty, newPrice, err);
                placeFailed.Add($"{order.Side} {newQty}@{newPrice} — {err}");
                // Send immediate alert: order was cancelled but could not be re-placed
                await _notify.Pushover(
                    $"⚠ Reprice FAILED — {rule.Symbol}",
                    $"{order.Side} {order.Quantity} {rule.Symbol} was cancelled but re-place at {newPrice} failed: {err}");
            }
        }

        if (repriced > 0)
        {
            _state.RecalculateBalanceCoveredAmounts();
            var usdGbpRate = _state.GetUsdGbpRate();
            try { await _hub.BroadcastBalancesAsync(_state); }
            catch (Exception ex) { _logger.LogWarning(ex, "[SmartReprice] BalanceUpdate broadcast failed"); }
        }

        rule.LastResult = placeFailed.Any()
            ? $"ERROR — cancelled but re-place failed: {string.Join("; ", placeFailed)}" +
              (repriced > 0 ? $" · {repriced} succeeded" : "")
            : repriced > 0
                ? $"Repriced {repriced}/{candidates.Count} · mkt={currentPrice:0.########}"
                : $"Checked {candidates.Count}, in range · mkt={currentPrice:0.########}" +
                  (skipped.Any() ? $" · skipped: {string.Join("; ", skipped)}" : "");
        rule.LastRunAt = DateTime.UtcNow;

        if (repriced > 0 && !placeFailed.Any())
            await _notify.Pushover($"Smart Reprice — {rule.Symbol}", rule.LastResult);
    }
}
