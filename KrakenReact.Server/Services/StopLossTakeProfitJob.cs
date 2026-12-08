using System.Text.Json;
using Hangfire;
using Kraken.Net.Enums;
using KrakenReact.Server.Data;
using KrakenReact.Server.DTOs;
using KrakenReact.Server.Models;
using Microsoft.EntityFrameworkCore;

namespace KrakenReact.Server.Services;

public class StopLossTakeProfitJob
{
    /// <summary>AppSettings key: comma-separated assets the stop-loss / take-profit / trailing-stop checks must never sell
    /// (long-term holdings, staked coins…). Matched after asset-name normalization, e.g. "BTC,ETH".</summary>
    public const string ExcludedAssetsKey = "ProtectionExcludedAssets";

    /// <summary>AppSettings key holding the trailing-stop high-water marks as JSON, so a restart doesn't reset them.</summary>
    public const string TrailingHighsKey = "TrailingHighPrices";

    private static bool _trailingHighsLoaded;
    private static Dictionary<string, decimal> _savedHighs = new();
    private static DateTime _lastHighsSaveUtc = DateTime.MinValue;

    private static readonly TimeSpan HighsMaxSaveAge = TimeSpan.FromMinutes(30);
    private const decimal HighsSaveMovePct = 1m;

    private readonly TradingStateService _state;
    private readonly IOrderGateway _kraken;
    private readonly INotifier _notify;
    private readonly IDbContextFactory<KrakenDbContext> _dbFactory;
    private readonly ILogger<StopLossTakeProfitJob> _logger;
    private readonly SqlTimeoutDiagnostics _sqlDiag;
    private static readonly HashSet<string> FIAT = new(StringComparer.OrdinalIgnoreCase)
        { "USD", "USDT", "USDC", "GBP", "EUR", "CAD", "AUD", "JPY", "CHF" };

    public StopLossTakeProfitJob(TradingStateService state, IOrderGateway kraken, INotifier notify,
        IDbContextFactory<KrakenDbContext> dbFactory, ILogger<StopLossTakeProfitJob> logger,
        SqlTimeoutDiagnostics sqlDiag)
    {
        _state = state;
        _kraken = kraken;
        _notify = notify;
        _dbFactory = dbFactory;
        _logger = logger;
        _sqlDiag = sqlDiag;
    }

    // No automatic retry: this job sells real holdings, and a retry after a partial run must not act twice
    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 10)]
    public async Task ExecuteAsync(CancellationToken ct = default)
    {
        if (_sqlDiag.RecentTimeout(SqlTimeoutDiagnostics.RecentTimeoutBackoff))
        {
            _logger.LogWarning("[StopLoss] Skipping tick — recent SQL timeout elsewhere, backing off");
            return;
        }

        // Every decision below compares a price to a threshold. If the live feed has gone quiet the "latest price" is
        // whatever it was when it died, so do nothing rather than sell (or fail to sell) against a market that has moved on.
        if (!_state.IsPriceFeedAlive())
        {
            _logger.LogWarning("[StopLoss] Skipping tick — no price ticks for {Age}", _state.FeedAge?.ToString() ?? "ever");
            await NotifyFeedStaleAsync();
            return;
        }

        // The three checks are independent: a failure in one must not stop the others running this tick
        _actedOnThisTick.Clear();
        _committedSells = null;
        await RunCheckAsync("StopLoss", () => CheckStopLossTakeProfitAsync(ct));
        await RunCheckAsync("TrailingStop", () => CheckTrailingStopAsync(ct));
        await RunCheckAsync("ProfitLadder", () => CheckProfitLadderAsync(ct));
    }

    private static DateTime _feedStaleNotifiedAt = DateTime.MinValue;

    /// <summary>Assets a check has already sold (or may have sold) this tick. Every check reads the same balance
    /// snapshot, so without this a stop-loss market sell was followed by a trailing-stop sell of the same coins —
    /// rejected for insufficient funds, with a false "FAILED" alert.</summary>
    private readonly HashSet<string> _actedOnThisTick = new(StringComparer.OrdinalIgnoreCase);

    private bool AlreadyActedOn(string asset) => _actedOnThisTick.Contains(TradingStateService.NormalizeAsset(asset));
    private void MarkActedOn(string asset) => _actedOnThisTick.Add(TradingStateService.NormalizeAsset(asset));

    /// <summary>Tells the user their protection is paused — at most once an hour, so a long outage isn't a flood.</summary>
    private async Task NotifyFeedStaleAsync()
    {
        if (DateTime.UtcNow - _feedStaleNotifiedAt < TimeSpan.FromHours(1)) return;
        _feedStaleNotifiedAt = DateTime.UtcNow;
        await _notify.Pushover("Price feed stalled — protection paused",
            "No live prices have arrived for over 5 minutes, so stop-loss / take-profit / trailing stop are not running until the feed recovers.");
    }

    private async Task RunCheckAsync(string name, Func<Task> check)
    {
        try { await check(); }
        catch (Exception ex)
        {
            _sqlDiag.CaptureIfTimeout($"StopLossTakeProfitJob.{name}", ex);
            _logger.LogError(ex, "[{Check}] Check failed; the remaining checks still run", name);
        }
    }

    private async Task<HashSet<string>> LoadExcludedAssetsAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var value = (await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == ExcludedAssetsKey, ct))?.Value;
            return ParseExcludedAssets(value);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[StopLoss] Could not read {Key}; treating the exclusion list as empty", ExcludedAssetsKey);
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    internal static HashSet<string> ParseExcludedAssets(string? value) =>
        new((value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(TradingStateService.NormalizeAsset),
            StringComparer.OrdinalIgnoreCase);

    private async Task CheckStopLossTakeProfitAsync(CancellationToken ct)
    {
        if (!_state.StopLossEnabled && !_state.TakeProfitEnabled) return;

        var excluded = await LoadExcludedAssetsAsync(ct);
        foreach (var bal in _state.Balances.Values.ToList())
        {
            if (FIAT.Contains(bal.Asset)) continue;
            if (excluded.Contains(TradingStateService.NormalizeAsset(bal.Asset))) continue;
            if (SellableQty(bal) <= 0 || bal.LatestValue < 5m) continue;
            if (!bal.TotalCostBasis.HasValue || bal.TotalCostBasis.Value <= 0 || bal.Total <= 0) continue;

            // One asset failing (network error, rejection) must not stop the rest being protected
            try { await ProcessStopLossTakeProfitAsync(bal); }
            catch (Exception ex) { _logger.LogError(ex, "[StopLoss] Error processing {Asset}", bal.Asset); }
        }
    }

    private async Task ProcessStopLossTakeProfitAsync(BalanceDto bal)
    {
        var avgCost = bal.TotalCostBasis!.Value / bal.Total;
        var currentPrice = bal.LatestPrice;
        if (currentPrice <= 0) return;
        var sellable = SellableQty(bal);

        var changePct = (currentPrice - avgCost) / avgCost * 100m;

        if (_state.StopLossEnabled && changePct <= -_state.StopLossPct)
        {
            _logger.LogWarning("[StopLoss] {Asset} at {Price:F4}, down {Pct:F1}% from avg {Avg:F4}",
                bal.Asset, currentPrice, changePct, avgCost);

            var sym = FindSymbol(bal.Asset);
            if (sym == null) return;

            if (_state.DryRunJobs)
            {
                _logger.LogInformation("[StopLoss] DRY RUN — would market-sell {Qty} {Asset}", sellable, bal.Asset);
                await _notify.Pushover($"DRY RUN — Stop-Loss {bal.Asset}",
                    $"Would sell {sellable:F4} {bal.Asset} at market (down {Math.Abs(changePct):F1}% from avg cost {avgCost:F4})");
                return;
            }

            var clientId = KrakenReact.Server.Utils.ClientOrderId.GenerateTimestampWithPrefix("SL");
            var result = await _kraken.PlaceOrderWithRecoveryAsync(sym, OrderSide.Sell, OrderType.Market, sellable, 0, clientId);
            if (result.Success || result.Unknown) MarkActedOn(bal.Asset);
            if (result.Success)
            {
                await _notify.Pushover($"Stop-Loss Triggered — {bal.Asset}",
                    $"Sold {sellable:F4} {bal.Asset} at market price (down {Math.Abs(changePct):F1}% from avg cost {avgCost:F4})");
                _logger.LogInformation("[StopLoss] Stop-loss order placed for {Asset}", bal.Asset);
            }
            else
            {
                _logger.LogError("[StopLoss] Failed to place stop-loss for {Asset}: {Error}", bal.Asset, result.Error);
                await _notify.Pushover(result.Unknown ? $"Stop-Loss UNCONFIRMED — {bal.Asset}" : $"Stop-Loss FAILED — {bal.Asset}",
                    result.Unknown
                        ? $"Could not confirm whether the market sell was placed ({result.Error}). Check Kraken before doing anything else."
                        : result.Error ?? "unknown error");
            }
        }
        else if (_state.TakeProfitEnabled && changePct >= _state.TakeProfitPct)
        {
            _logger.LogInformation("[TakeProfit] {Asset} at {Price:F4}, up {Pct:F1}% from avg {Avg:F4}",
                bal.Asset, currentPrice, changePct, avgCost);

            var sym = FindSymbol(bal.Asset);
            if (sym == null) return;

            if (_state.DryRunJobs)
            {
                _logger.LogInformation("[TakeProfit] DRY RUN — would limit-sell {Qty} {Asset} @ {Price}", sellable, bal.Asset, currentPrice);
                await _notify.Pushover($"DRY RUN — Take-Profit {bal.Asset}",
                    $"Would limit-sell {sellable:F4} {bal.Asset} @ {currentPrice:F4} (up {changePct:F1}% from avg {avgCost:F4})");
                return;
            }

            var clientId = KrakenReact.Server.Utils.ClientOrderId.GenerateTimestampWithPrefix("TP");
            var result = await _kraken.PlaceOrderWithRecoveryAsync(sym, OrderSide.Sell, OrderType.Limit, sellable, currentPrice, clientId, postOnly: false);
            if (result.Success || result.Unknown) MarkActedOn(bal.Asset);
            if (result.Success)
            {
                await _notify.Pushover($"Take-Profit Triggered — {bal.Asset}",
                    $"Limit sell {sellable:F4} {bal.Asset} @ {currentPrice:F4} (up {changePct:F1}% from avg {avgCost:F4})");
                _logger.LogInformation("[TakeProfit] Take-profit order placed for {Asset}", bal.Asset);
            }
            else
            {
                _logger.LogError("[TakeProfit] Failed to place take-profit for {Asset}: {Error}", bal.Asset, result.Error);
                // Notified like the stop-loss: an unconfirmed sell may be live on Kraken, and a failure means no profit is being taken
                await _notify.Pushover(result.Unknown ? $"Take-Profit UNCONFIRMED — {bal.Asset}" : $"Take-Profit FAILED — {bal.Asset}",
                    result.Unknown
                        ? $"Could not confirm whether the limit sell was placed ({result.Error}). Check Kraken before doing anything else."
                        : result.Error ?? "unknown error");
            }
        }
    }

    private async Task CheckTrailingStopAsync(CancellationToken ct)
    {
        if (!_state.TrailingStopEnabled) return;

        if (!_trailingHighsLoaded) await LoadTrailingHighsAsync(ct);
        var excluded = await LoadExcludedAssetsAsync(ct);
        var changed = false;

        foreach (var bal in _state.Balances.Values.ToList())
        {
            if (FIAT.Contains(bal.Asset)) continue;
            if (excluded.Contains(TradingStateService.NormalizeAsset(bal.Asset))) continue;
            // A high belongs to one position. Once the asset is no longer held (sold by hand, moved away) forget it, or
            // a later re-buy at a lower price would look like an instant drop from the old high and be market-sold.
            // Held is judged on the TOTAL balance: coins resting in a sell order are still the same position.
            if (!IsPositionHeld(bal.Total, bal.LatestValue))
            {
                if (_state.TrailingHighPrices.TryRemove(bal.Asset, out _)) changed = true;
                continue;
            }
            var sellable = SellableQty(bal);
            if (sellable <= 0) continue;

            var currentPrice = bal.LatestPrice;
            if (currentPrice <= 0) continue;
            if (AlreadyActedOn(bal.Asset)) continue; // the coins were just sold by another check this tick

            try
            {
                // Update tracked high
                var before = _state.TrailingHighPrices.TryGetValue(bal.Asset, out var prev) ? prev : 0m;
                _state.TrailingHighPrices.AddOrUpdate(bal.Asset, currentPrice, (_, existing) => Math.Max(existing, currentPrice));
                var high = _state.TrailingHighPrices[bal.Asset];
                if (high != before) changed = true;

                var dropPct = (high - currentPrice) / high * 100m;
                if (dropPct < _state.TrailingStopPct) continue;

                var sym = FindSymbol(bal.Asset);
                if (sym == null) continue;

                _logger.LogWarning("[TrailingStop] {Asset} dropped {Pct:F1}% from high {High:F4} (now {Price:F4})",
                    bal.Asset, dropPct, high, currentPrice);

                if (_state.DryRunJobs)
                {
                    await _notify.Pushover($"DRY RUN — Trailing Stop {bal.Asset}",
                        $"Would market-sell {sellable:F4} {bal.Asset} — dropped {dropPct:F1}% from high {high:F4}");
                    _state.TrailingHighPrices[bal.Asset] = currentPrice;
                    changed = true;
                    continue;
                }

                var clientId = KrakenReact.Server.Utils.ClientOrderId.GenerateTimestampWithPrefix("TS");
                var result = await _kraken.PlaceOrderWithRecoveryAsync(sym, OrderSide.Sell, OrderType.Market, sellable, 0, clientId);
                if (result.Success || result.Unknown) MarkActedOn(bal.Asset);
                if (result.Success)
                {
                    await _notify.Pushover($"Trailing Stop Triggered — {bal.Asset}",
                        $"Sold {sellable:F4} {bal.Asset} at market — dropped {dropPct:F1}% from high {high:F4}");
                    _logger.LogInformation("[TrailingStop] Order placed for {Asset}", bal.Asset);
                    _state.TrailingHighPrices.TryRemove(bal.Asset, out _);
                    changed = true;
                }
                else
                {
                    _logger.LogError("[TrailingStop] Failed to place order for {Asset}: {Error}", bal.Asset, result.Error);
                    // A rejected stop leaves a falling position unprotected, so it is alerted as well as an unconfirmed one
                    await _notify.Pushover(result.Unknown ? $"Trailing Stop UNCONFIRMED — {bal.Asset}" : $"Trailing Stop FAILED — {bal.Asset}",
                        result.Unknown
                            ? $"Could not confirm whether the market sell was placed ({result.Error}). Check Kraken."
                            : $"The market sell was rejected: {result.Error ?? "unknown error"} — it will be retried next run");
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "[TrailingStop] Error processing {Asset}", bal.Asset); }
        }

        // Drop highs for assets that no longer have a balance entry at all
        var heldAssets = _state.Balances.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in _state.TrailingHighPrices.Keys.ToList())
            if (!heldAssets.Contains(asset) && _state.TrailingHighPrices.TryRemove(asset, out _)) changed = true;

        if (changed && ShouldPersistHighs(_savedHighs, _state.TrailingHighPrices, _lastHighsSaveUtc, DateTime.UtcNow))
            await SaveTrailingHighsAsync(ct);
    }

    /// <summary>
    /// How much of a balance a protective sell may use: the available balance, less anything already committed to open sell
    /// orders. Available only catches up with a new order at the next balance refresh (up to an hour), so a take-profit or
    /// ladder sell that rested on the book left it unchanged — and the next tick tried to sell the same coins again, was
    /// rejected for insufficient funds and alerted "FAILED" every five minutes.
    /// </summary>
    private decimal SellableQty(BalanceDto bal)
    {
        // Worked out once per tick: resolving an order's symbol scans the symbol table, so doing it per balance per order
        // was needlessly quadratic. Orders this tick places are covered by _actedOnThisTick instead.
        _committedSells ??= _state.Orders.Values
            .Where(o => o.Side == "Sell" && TradingStateService.IsOpenOrderStatus(o.Status))
            .GroupBy(o => _state.NormalizeOrderSymbolBase(o.Symbol), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(o => Math.Max(o.Quantity - o.QuantityFilled, 0m)), StringComparer.OrdinalIgnoreCase);
        var committed = _committedSells.GetValueOrDefault(TradingStateService.NormalizeAsset(bal.Asset));
        return SellableQty(bal.Total, bal.Available, committed);
    }

    private Dictionary<string, decimal>? _committedSells;

    internal static decimal SellableQty(decimal total, decimal available, decimal committedToOpenSells) =>
        Math.Max(Math.Min(available, total - committedToOpenSells), 0m);

    /// <summary>True while a balance is a real position (worth more than dust).</summary>
    internal static bool IsPositionHeld(decimal total, decimal latestValueUsd) => total > 0 && latestValueUsd >= 5m;

    /// <summary>Restores the trailing-stop highs saved by an earlier run. Without this a restart reset every high to the
    /// current price, silently loosening the stop by however far the price had already fallen.</summary>
    private async Task LoadTrailingHighsAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var json = (await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == TrailingHighsKey, ct))?.Value;
            var saved = ParseTrailingHighs(json);
            foreach (var (asset, high) in saved)
                _state.TrailingHighPrices.AddOrUpdate(asset, high, (_, existing) => Math.Max(existing, high));
            _savedHighs = saved;
            _lastHighsSaveUtc = DateTime.UtcNow;
            _trailingHighsLoaded = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[TrailingStop] Could not load saved highs; will retry next tick");
        }
    }

    private async Task SaveTrailingHighsAsync(CancellationToken ct)
    {
        try
        {
            var json = SerializeTrailingHighs(_state.TrailingHighPrices);
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var setting = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == TrailingHighsKey, ct);
            if (setting == null)
                db.AppSettings.Add(new AppSettings { Key = TrailingHighsKey, Value = json, Description = "Trailing-stop high-water marks (managed automatically)" });
            else
                setting.Value = json;
            await db.SaveChangesAsync(ct);
            _savedHighs = new Dictionary<string, decimal>(_state.TrailingHighPrices);
            _lastHighsSaveUtc = DateTime.UtcNow;
        }
        catch (Exception ex) { _logger.LogWarning(ex, "[TrailingStop] Could not save highs"); }
    }

    /// <summary>
    /// Whether the trailing highs are worth writing yet. A high moves whenever any held coin makes a new peak, so saving on
    /// every change meant a database write nearly every five-minute tick — on a server already sensitive to write volume.
    /// Save immediately when a position is added or dropped (that changes what the stop protects), or when a high has moved
    /// by at least 1% from what is stored; otherwise let small drifts wait up to 30 minutes.
    /// </summary>
    internal static bool ShouldPersistHighs(IReadOnlyDictionary<string, decimal> saved, IEnumerable<KeyValuePair<string, decimal>> current, DateTime lastSaveUtc, DateTime nowUtc)
    {
        var now = current.ToDictionary(k => k.Key, k => k.Value, StringComparer.OrdinalIgnoreCase);
        if (now.Count != saved.Count) return true;

        var differs = false;
        foreach (var (asset, high) in now)
        {
            if (!saved.TryGetValue(asset, out var was)) return true;           // a different set of positions
            if (high == was) continue;
            differs = true;
            if (was > 0 && Math.Abs(high - was) / was * 100m >= HighsSaveMovePct) return true;
        }
        return differs && nowUtc - lastSaveUtc >= HighsMaxSaveAge;
    }

    internal static Dictionary<string, decimal> ParseTrailingHighs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<Dictionary<string, decimal>>(json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    internal static string SerializeTrailingHighs(IEnumerable<KeyValuePair<string, decimal>> highs) =>
        JsonSerializer.Serialize(highs.ToDictionary(k => k.Key, k => k.Value));

    private async Task CheckProfitLadderAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        // Short timeout for the polling read — tiny table, runs every 5 min;
        // failing fast frees the pool slot for jobs that need it more.
        if (db.Database.IsRelational()) // the in-memory test provider has no command timeout
            db.Database.SetCommandTimeout(TimeSpan.FromSeconds(15));
        var rules = await db.ProfitLadderRules.Where(r => r.Active).ToListAsync(ct);
        if (rules.Count == 0) return;

        var disarmedRow = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == DisarmedRulesKey, ct);
        var disarmed = ParseDisarmedRules(disarmedRow?.Value);
        var saved = SerializeDisarmedRules(disarmed);

        foreach (var rule in rules)
        {
            try { await ProcessProfitLadderRuleAsync(rule, disarmed); }
            catch (Exception ex)
            {
                rule.LastResult = $"Exception: {ex.Message}";
                _logger.LogError(ex, "[ProfitLadder] Error processing rule {Id}", rule.Id);
            }

            // Saved after every rule, not once at the end: a sell placed for this rule must have its cooldown and disarm
            // recorded even if a later rule or the final save fails, or the next tick sells another slice
            var now = SerializeDisarmedRules(disarmed);
            if (now != saved)
            {
                if (disarmedRow == null)
                {
                    disarmedRow = new AppSettings { Key = DisarmedRulesKey, Value = now, Description = "Profit ladder rules that have sold and are waiting for the gain to fall back below their trigger (managed automatically)" };
                    db.AppSettings.Add(disarmedRow);
                }
                else
                    disarmedRow.Value = now;
            }
            try
            {
                await db.SaveChangesAsync(CancellationToken.None);
                saved = now;
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "[ProfitLadder] Could not record the result of rule {Id}: {Result}", rule.Id, rule.LastResult);
            }
        }
    }

    /// <summary>AppSettings key holding the ids of profit-ladder rules that have fired and not yet re-armed.</summary>
    public const string DisarmedRulesKey = "ProfitLadderDisarmedRules";

    internal static HashSet<int> ParseDisarmedRules(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var id) ? id : -1).Where(id => id >= 0).ToHashSet();

    internal static string SerializeDisarmedRules(IEnumerable<int> ids) => string.Join(",", ids.OrderBy(i => i));

    private async Task ProcessProfitLadderRuleAsync(ProfitLadderRule rule, HashSet<int> disarmed)
    {
        var normalizedAsset = TradingStateService.NormalizeAsset(rule.Symbol.Split('/')[0]);
        var bal = _state.Balances.Values.FirstOrDefault(b =>
            string.Equals(b.Asset, normalizedAsset, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(b.Asset, rule.Symbol.Split('/')[0], StringComparison.OrdinalIgnoreCase));

        if (bal == null || bal.LatestPrice <= 0) return;
        if (!bal.TotalCostBasis.HasValue || bal.TotalCostBasis.Value <= 0 || bal.Total <= 0) return;

        var avgCost = bal.TotalCostBasis.Value / bal.Total;
        var changePct = (bal.LatestPrice - avgCost) / avgCost * 100m;

        // A rung sells once per crossing. After it fires the rule is disarmed and stays so while the gain remains at or
        // above the trigger — the cooldown alone re-sold another slice every period for as long as the price stayed high.
        // It re-arms once the gain has fallen back below the trigger, so the next crossing sells again. Checked before
        // the cooldown so a dip that happens during the cooldown isn't missed.
        if (disarmed.Contains(rule.Id))
        {
            if (changePct < rule.TriggerPct) disarmed.Remove(rule.Id);
            return;
        }

        if (rule.LastTriggeredAt.HasValue &&
            (DateTime.UtcNow - rule.LastTriggeredAt.Value).TotalHours < rule.CooldownHours)
            return;

        var sellable = SellableQty(bal);
        if (sellable <= 0) return;
        if (changePct < rule.TriggerPct) return;
        // Another check (or an earlier rung) already sold from this balance this tick — the snapshot's Available is stale
        if (AlreadyActedOn(bal.Asset)) return;

        _logger.LogInformation("[ProfitLadder] {Asset} up {Pct:F1}% — triggering rule {Id} (sell {SellPct}%)",
            bal.Asset, changePct, rule.Id, rule.SellPct);

        // Floor rather than round (never sell more than the rule's share); PlaceOrderAsync applies the pair's lot precision
        var sellQty = KrakenReact.Server.Utils.DecimalMath.FloorToDecimals(sellable * rule.SellPct / 100m, 8);
        if (sellQty <= 0) return;

        var sym = FindSymbol(bal.Asset);
        if (sym == null) return;

        if (_state.DryRunJobs)
        {
            _logger.LogInformation("[ProfitLadder] DRY RUN — would limit-sell {Qty} {Asset} @ {Price}", sellQty, bal.Asset, bal.LatestPrice);
            rule.LastTriggeredAt = DateTime.UtcNow;
            rule.LastResult = $"DRY RUN — would sell {sellQty:F6} {bal.Asset} @ {bal.LatestPrice:F4} (up {changePct:F1}%)";
            disarmed.Add(rule.Id);
            await _notify.Pushover($"DRY RUN — Profit Ladder {bal.Asset}",
                $"Would limit-sell {sellQty:F6} {bal.Asset} @ {bal.LatestPrice:F4} (+{changePct:F1}% from avg cost)");
            return;
        }

        var clientId = KrakenReact.Server.Utils.ClientOrderId.GenerateTimestampWithPrefix($"PL{rule.Id}_");
        var result = await _kraken.PlaceOrderWithRecoveryAsync(sym, OrderSide.Sell, OrderType.Limit, sellQty, bal.LatestPrice, clientId, postOnly: false);

        rule.LastTriggeredAt = DateTime.UtcNow;
        rule.LastResult = result.Success
            ? $"OK — sold {sellQty:F6} {bal.Asset} @ {bal.LatestPrice:F4} (up {changePct:F1}%)"
            : $"FAIL: {result.Error ?? "unknown"}";

        // Disarm on success and on an unconfirmed outcome (the sell may exist — don't risk selling the slice twice);
        // a definite failure stays armed and is retried after the cooldown.
        if (result.Success || result.Unknown) { disarmed.Add(rule.Id); MarkActedOn(bal.Asset); }

        if (result.Success)
        {
            await _notify.Pushover($"Profit Ladder Triggered — {bal.Asset}",
                $"Limit sell {sellQty:F6} {bal.Asset} @ {bal.LatestPrice:F4} (+{changePct:F1}% from avg cost)");
        }
        else
        {
            _logger.LogError("[ProfitLadder] Failed to place order for {Asset}: {Error}", bal.Asset, result.Error);
            await _notify.Pushover(result.Unknown ? $"Profit Ladder UNCONFIRMED — {bal.Asset}" : $"Profit Ladder FAILED — {bal.Asset}",
                result.Unknown
                    ? $"Could not confirm whether the sell of {sellQty:F6} {bal.Asset} was placed ({result.Error}). Check Kraken."
                    : $"Sell of {sellQty:F6} {bal.Asset} failed: {result.Error ?? "unknown"} — will retry after the cooldown");
        }
    }

    private string? FindSymbol(string asset)
    {
        var key = _state.Symbols.Values.FirstOrDefault(s =>
            TradingStateService.NormalizeAsset(s.BaseAsset) == asset && s.WebsocketName.EndsWith("/USD"))
            ?.WebsocketName;
        return key?.Replace("/", "");
    }
}
