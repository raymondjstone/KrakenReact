using KrakenReact.Server.Data;
using KrakenReact.Server.DTOs;
using KrakenReact.Server.Services;
using Kraken.Net.Enums;
using Microsoft.AspNetCore.Mvc;

namespace KrakenReact.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class LedgerController : ControllerBase
{
    private readonly DbMethods _db;
    private readonly TradingStateService _state;

    public LedgerController(DbMethods db, TradingStateService state)
    {
        _db = db;
        _state = state;
    }

    /// <summary>The fee as a percentage of the amount the entry moved. (This used to divide by the account's balance after
    /// the entry, so a 0.26% fee on a small trade out of a large holding showed as 0.00%.)</summary>
    internal static decimal FeePct(decimal quantity, decimal fee)
    {
        var gross = Math.Abs(quantity) + fee;
        return gross == 0 || fee <= 0 ? 0 : Math.Round(fee / gross * 100, 2);
    }

    [HttpGet]
    public async Task<ActionResult<List<LedgerDto>>> GetAll()
    {
        var ledgers = await _db.GetLedgersAsync();
        return Ok(ledgers.Select(l => new LedgerDto
        {
            Id = l.Id, ReferenceId = l.ReferenceId, Timestamp = l.Timestamp,
            Type = l.Type.ToString(), SubType = l.SubType, Asset = l.Asset,
            Quantity = l.Quantity, Fee = l.Fee, BalanceAfter = l.BalanceAfter,
            FeePercentage = FeePct(l.Quantity, l.Fee),
            AssetClass = l.AssetClass
        }).ToList());
    }

    /// <summary>GET /api/ledger/staking/entries?asset=BTC — individual staking reward payments, oldest first</summary>
    [HttpGet("staking/entries")]
    public async Task<ActionResult> GetStakingEntries([FromQuery] string? asset = null)
    {
        // Reads from the DB rather than the in-memory cache so the timeline lines up
        // with the full trade history the paired-trades view is built from.
        var rewards = (await _db.GetLedgersAsync())
            .Where(l =>
                l.Type == LedgerEntryType.Staking &&
                l.Quantity > 0 &&
                l.SubType != "spotFromStaking" &&
                l.SubType != "spotToStaking");

        if (!string.IsNullOrEmpty(asset))
        {
            var wanted = TradingStateService.NormalizeAsset(asset);
            rewards = rewards.Where(l =>
                string.Equals(TradingStateService.NormalizeAsset(l.Asset), wanted, StringComparison.OrdinalIgnoreCase));
        }

        return Ok(rewards
            .OrderBy(l => l.Timestamp)
            .Select(l => new
            {
                id           = l.Id,
                referenceId  = l.ReferenceId,
                timestamp    = l.Timestamp,
                asset        = TradingStateService.NormalizeAsset(l.Asset),
                quantity     = l.Quantity,
                fee          = l.Fee,
                balanceAfter = l.BalanceAfter,
            })
            .ToList());
    }

    /// <summary>GET /api/ledger/staking — staking rewards summary per asset</summary>
    [HttpGet("staking")]
    public ActionResult GetStaking()
    {
        var rewards = _state.CachedLedgers
            .Where(l =>
                l.Type == LedgerEntryType.Staking &&
                l.Quantity > 0 &&
                l.SubType != "spotFromStaking" &&
                l.SubType != "spotToStaking")
            .ToList();

        if (!rewards.Any()) return Ok(new List<object>());

        var usdGbpRate = _state.GetUsdGbpRate();

        var grouped = rewards
            .GroupBy(l => TradingStateService.NormalizeAsset(l.Asset))
            .Select(g =>
            {
                var asset = g.Key;
                var entries = g.OrderBy(l => l.Timestamp).ToList();
                var totalQty = entries.Sum(l => l.Quantity);
                var currentPrice = 0m;
                var kline = _state.LatestPrice(asset);
                if (kline != null) currentPrice = kline.Close;

                var totalUsd = totalQty * currentPrice;
                var totalGbp = usdGbpRate > 0 ? totalUsd * usdGbpRate : 0m;

                // Estimate APY: total earned / average balance over period * annualisation factor
                decimal estimatedApy = 0m;
                if (entries.Count >= 2)
                {
                    var periodDays = (entries.Last().Timestamp - entries.First().Timestamp).TotalDays;
                    if (periodDays > 0)
                    {
                        var bal = _state.Balances.TryGetValue(asset, out var b) ? b.Total : totalQty;
                        if (bal > 0)
                            estimatedApy = Math.Round((decimal)(totalQty / bal) / (decimal)periodDays * 365m * 100m, 2);
                    }
                }

                // Projected annual income at current price
                var projectedAnnualUsd = estimatedApy > 0 && currentPrice > 0
                    ? Math.Round((_state.Balances.TryGetValue(asset, out var bal2) ? bal2.Total : totalQty) * (estimatedApy / 100m) * currentPrice, 2)
                    : 0m;

                var recent30d = entries.Where(l => l.Timestamp >= DateTime.UtcNow.AddDays(-30)).Sum(l => l.Quantity);
                var recent7d  = entries.Where(l => l.Timestamp >= DateTime.UtcNow.AddDays(-7)).Sum(l => l.Quantity);

                return new
                {
                    asset,
                    totalQty        = Math.Round(totalQty, 8),
                    currentPrice    = Math.Round(currentPrice, 6),
                    totalUsd        = Math.Round(totalUsd, 2),
                    totalGbp        = Math.Round(totalGbp, 2),
                    estimatedApy,
                    projectedAnnualUsd,
                    rewardCount     = entries.Count,
                    firstRewardAt   = entries.First().Timestamp,
                    lastRewardAt    = entries.Last().Timestamp,
                    recent7dQty     = Math.Round(recent7d, 8),
                    recent30dQty    = Math.Round(recent30d, 8),
                };
            })
            .OrderByDescending(r => r.totalUsd)
            .ToList();

        return Ok(grouped);
    }
}
