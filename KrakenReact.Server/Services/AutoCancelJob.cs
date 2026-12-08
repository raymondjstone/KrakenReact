using Hangfire;
using KrakenReact.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace KrakenReact.Server.Services;

public class AutoCancelJob
{
    private readonly TradingStateService _state;
    private readonly IOrderGateway _kraken;
    private readonly INotifier _notify;
    private readonly IDbContextFactory<KrakenDbContext> _dbFactory;
    private readonly ILogger<AutoCancelJob> _logger;

    public AutoCancelJob(TradingStateService state, IOrderGateway kraken, INotifier notify,
        IDbContextFactory<KrakenDbContext> dbFactory, ILogger<AutoCancelJob> logger)
    {
        _state = state;
        _kraken = kraken;
        _notify = notify;
        _dbFactory = dbFactory;
        _logger = logger;
    }

    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 60)]
    public async Task ExecuteAsync(CancellationToken ct = default)
    {
        if (!_state.AutoCancelEnabled) return;
        if (!_state.AutoCancelBuys && !_state.AutoCancelSells) return;

        var cutoff = DateTime.UtcNow.AddDays(-_state.AutoCancelDays);
        var candidates = _state.Orders.Values
            .Where(o => TradingStateService.IsOpenOrderStatus(o.Status) && o.CreateTime < cutoff)
            .Where(o => (o.Side == "Buy" && _state.AutoCancelBuys) || (o.Side == "Sell" && _state.AutoCancelSells))
            .ToList();

        if (!candidates.Any()) return;

        // Orders another feature is actively managing are not "stale": a MicroTrade sell waiting for its target, or a bracket's
        // take-profit, can legitimately rest for months. Cancelling one silently strips that position of its exit.
        var managed = await GetManagedOrderIdsAsync(ct);

        foreach (var order in candidates)
        {
            try
            {
                if (managed.Contains(order.Id))
                {
                    _logger.LogInformation("[AutoCancel] Leaving {OrderId} alone — it belongs to a MicroTrade position or bracket", order.Id);
                    continue;
                }

                var age = (int)(DateTime.UtcNow - order.CreateTime).TotalDays;
                var label = $"{order.Side} {order.Quantity} {order.Symbol} @ {order.Price:F4} (age: {age}d)";

                if (_state.DryRunJobs)
                {
                    await _notify.Pushover($"DRY RUN — would cancel order", label);
                    _logger.LogInformation("[AutoCancel] DRY RUN — would cancel {OrderId} {Label}", order.Id, label);
                    continue;
                }

                var ok = await _kraken.CancelOrderAsync(order.Id);
                if (ok)
                {
                    await _notify.Pushover("Auto-cancelled stale order", label);
                    _logger.LogInformation("[AutoCancel] Cancelled {OrderId} {Label}", order.Id, label);
                }
                else
                {
                    _logger.LogWarning("[AutoCancel] Failed to cancel {OrderId}", order.Id);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[AutoCancel] Exception cancelling {OrderId}", order.Id);
            }
        }
    }

    private async Task<HashSet<string>> GetManagedOrderIdsAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await ManagedOrders.LoadIdsAsync(db, ct);
    }
}
