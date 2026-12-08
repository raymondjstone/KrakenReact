using KrakenReact.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace KrakenReact.Server.Services;

/// <summary>
/// Kraken order ids that another feature is actively managing: an open MicroTrade position's buy or sell, or an unfinished
/// bracket's entry, take-profit or stop. Housekeeping jobs (auto-cancel, smart reprice) must leave these alone — cancelling
/// or replacing one strips that position of its exit, and the owning record then points at a dead order.
/// </summary>
public static class ManagedOrders
{
    public static async Task<HashSet<string>> LoadIdsAsync(KrakenDbContext db, CancellationToken ct)
    {
        var ids = new HashSet<string>();

        var micro = await db.MicroTradeOrders.AsNoTracking()
            .Where(o => o.Status == "Buying" || o.Status == "Selling" || o.Status == "Placing")
            .Select(o => new { o.BuyOrderId, o.SellOrderId })
            .ToListAsync(ct);
        foreach (var o in micro)
        {
            if (!string.IsNullOrEmpty(o.BuyOrderId)) ids.Add(o.BuyOrderId);
            if (!string.IsNullOrEmpty(o.SellOrderId)) ids.Add(o.SellOrderId);
        }

        var brackets = await db.BracketOrders.AsNoTracking()
            .Where(b => b.Status == "Watching" || b.Status == "Active")
            .Select(b => new { b.KrakenOrderId, b.TakeProfitOrderId, b.StopOrderId })
            .ToListAsync(ct);
        foreach (var b in brackets)
        {
            if (!string.IsNullOrEmpty(b.KrakenOrderId)) ids.Add(b.KrakenOrderId);
            if (!string.IsNullOrEmpty(b.TakeProfitOrderId)) ids.Add(b.TakeProfitOrderId);
            if (!string.IsNullOrEmpty(b.StopOrderId)) ids.Add(b.StopOrderId);
        }

        return ids;
    }

    /// <summary>
    /// An amended order comes back from Kraken under a NEW id (edit = cancel and replace). A MicroTrade position or bracket that
    /// held the old id then watched a dead order: MicroTrade took its sell as gone, and a bracket dropped its take-profit, missed
    /// the amended one filling, and later tried to close coins that had already been sold. Repoints them to the new order and
    /// carries the new price (and, for entries, quantity) across. Returns how many records changed.
    /// </summary>
    public static async Task<int> RepointAsync(KrakenDbContext db, string oldId, string newId, decimal price, decimal qty, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(oldId) || string.IsNullOrEmpty(newId) || oldId == newId) return 0;
        var changed = 0;

        foreach (var m in await db.MicroTradeOrders.Where(o => o.BuyOrderId == oldId || o.SellOrderId == oldId).ToListAsync(ct))
        {
            if (m.BuyOrderId == oldId) { m.BuyOrderId = newId; m.BuyPrice = price; m.Quantity = qty; }
            if (m.SellOrderId == oldId) { m.SellOrderId = newId; m.SellPrice = price; }
            changed++;
        }

        foreach (var b in await db.BracketOrders
                     .Where(o => o.KrakenOrderId == oldId || o.TakeProfitOrderId == oldId || o.StopOrderId == oldId).ToListAsync(ct))
        {
            if (b.KrakenOrderId == oldId) { b.KrakenOrderId = newId; b.EntryPrice = price; b.Quantity = qty; }
            if (b.TakeProfitOrderId == oldId) { b.TakeProfitOrderId = newId; b.TakeProfitPrice = price; }
            if (b.StopOrderId == oldId) { b.StopOrderId = newId; b.StopPrice = price; }
            changed++;
        }

        if (changed > 0) await db.SaveChangesAsync(ct);
        return changed;
    }
}
