using Hangfire;
using KrakenReact.Server.Data;
using KrakenReact.Server.Models;
using KrakenReact.Server.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace KrakenReact.Server.Controllers;

[ApiController]
[Route("api/microtrade")]
public class MicroTradeController : ControllerBase
{
    private readonly KrakenDbContext _db;
    private readonly KrakenRestService _kraken;
    private readonly KrakenWebSocketV2Service _wsV2;
    private readonly ILogger<MicroTradeController> _logger;

    private static readonly HashSet<int> ValidDropIntervals = new() { 1, 4, 6, 12, 24 };

    public MicroTradeController(KrakenDbContext db, KrakenRestService kraken, KrakenWebSocketV2Service wsV2, ILogger<MicroTradeController> logger)
    {
        _db = db;
        _kraken = kraken;
        _wsV2 = wsV2;
        _logger = logger;
    }

    /// <summary>Fire-and-forget resubscribe so a new/edited rule's pair gets a live ticker
    /// immediately instead of waiting for the next websocket reconnect.</summary>
    private void ResubscribeTicker()
    {
        _ = Task.Run(async () =>
        {
            try { await _wsV2.ResubscribeTickerAsync(); }
            catch (Exception ex) { _logger.LogWarning(ex, "[MicroTrade] Ticker resubscribe failed"); }
        });
    }

    [HttpGet]
    public async Task<IActionResult> GetAll() =>
        Ok(await _db.MicroTradeRules.AsNoTracking().OrderBy(r => r.Id).ToListAsync());

    [HttpGet("emergency-stop")]
    public async Task<IActionResult> GetEmergencyStop()
    {
        var setting = await _db.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == MicroTradeJob.EmergencyStopKey);
        var enabled = setting != null && string.Equals(setting.Value, "true", StringComparison.OrdinalIgnoreCase);
        return Ok(new { enabled });
    }

    [HttpPost("emergency-stop")]
    public async Task<IActionResult> SetEmergencyStop([FromBody] EmergencyStopRequest request)
    {
        var setting = await _db.AppSettings.FirstOrDefaultAsync(s => s.Key == MicroTradeJob.EmergencyStopKey);
        var value = request.Enabled.ToString().ToLowerInvariant();
        if (setting == null)
        {
            _db.AppSettings.Add(new AppSettings
            {
                Key = MicroTradeJob.EmergencyStopKey,
                Value = value,
                Description = "Blocks all new Micro Trade buy orders when enabled; existing open positions are still monitored and sold as normal",
            });
        }
        else
        {
            setting.Value = value;
        }
        await _db.SaveChangesAsync();
        _logger.LogWarning("[MicroTrade] Emergency stop {State}", request.Enabled ? "ENABLED" : "disabled");
        return Ok(new { enabled = request.Enabled });
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] MicroTradeRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Symbol)) return BadRequest(new { message = "Symbol is required" });
        if (!ValidDropIntervals.Contains(rule.DropIntervalHours)) return BadRequest(new { message = "Drop interval must be one of 1, 4, 6, 12, 24 hours" });
        if (rule.DropPct <= 0) return BadRequest(new { message = "Drop % must be positive" });
        if (rule.BuyLimitPct <= 0) rule.BuyLimitPct = rule.DropPct + 5;
        if (rule.BuyLimitPct <= rule.DropPct) return BadRequest(new { message = "Buy limit % must be greater than the buy drop %" });
        if (rule.RisePct <= 0) return BadRequest(new { message = "Rise % must be positive" });
        if (rule.BuyOrderTotal <= 0) return BadRequest(new { message = "Buy order total must be positive" });
        if (rule.MaxOrdersPerWindow < 1) return BadRequest(new { message = "Max orders per window must be at least 1" });
        if (rule.WindowHours < 1) return BadRequest(new { message = "Window hours must be at least 1" });
        if (rule.CooldownHours < 0) return BadRequest(new { message = "Cooldown hours cannot be negative" });
        if (rule.StopLossEnabled && rule.StopLossPct is <= 0 or >= 100) return BadRequest(new { message = "Stop loss % must be between 0 and 100" });

        rule.Id = 0;
        rule.CreatedAt = DateTime.UtcNow;
        rule.LastCheckedAt = null;
        rule.LastResult = "";
        _db.MicroTradeRules.Add(rule);
        await _db.SaveChangesAsync();
        ResubscribeTicker();
        return Ok(rule);
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] MicroTradeRule updated)
    {
        if (string.IsNullOrWhiteSpace(updated.Symbol)) return BadRequest(new { message = "Symbol is required" });
        if (!ValidDropIntervals.Contains(updated.DropIntervalHours)) return BadRequest(new { message = "Drop interval must be one of 1, 4, 6, 12, 24 hours" });
        if (updated.DropPct <= 0) return BadRequest(new { message = "Drop % must be positive" });
        if (updated.BuyLimitPct <= 0) updated.BuyLimitPct = updated.DropPct + 5;
        if (updated.BuyLimitPct <= updated.DropPct) return BadRequest(new { message = "Buy limit % must be greater than the buy drop %" });
        if (updated.RisePct <= 0) return BadRequest(new { message = "Rise % must be positive" });
        if (updated.BuyOrderTotal <= 0) return BadRequest(new { message = "Buy order total must be positive" });
        if (updated.MaxOrdersPerWindow < 1) return BadRequest(new { message = "Max orders per window must be at least 1" });
        if (updated.WindowHours < 1) return BadRequest(new { message = "Window hours must be at least 1" });
        if (updated.CooldownHours < 0) return BadRequest(new { message = "Cooldown hours cannot be negative" });
        if (updated.StopLossEnabled && updated.StopLossPct is <= 0 or >= 100) return BadRequest(new { message = "Stop loss % must be between 0 and 100" });

        var rule = await _db.MicroTradeRules.FindAsync(id);
        if (rule == null) return NotFound();
        rule.Symbol = updated.Symbol;
        rule.DropPct = updated.DropPct;
        rule.BuyLimitPct = updated.BuyLimitPct;
        rule.DropIntervalHours = updated.DropIntervalHours;
        rule.RisePct = updated.RisePct;
        rule.BuyOrderTotal = updated.BuyOrderTotal;
        rule.MaxOrdersPerWindow = updated.MaxOrdersPerWindow;
        rule.WindowHours = updated.WindowHours;
        rule.CooldownHours = updated.CooldownHours;
        rule.StopLossEnabled = updated.StopLossEnabled;
        rule.StopLossPct = updated.StopLossPct;
        rule.Active = updated.Active;
        rule.DryRun = updated.DryRun;
        await _db.SaveChangesAsync();
        ResubscribeTicker();
        return Ok(rule);
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var rule = await _db.MicroTradeRules.FindAsync(id);
        if (rule == null) return NotFound();

        // Open positions take their sell target and stop-loss from the rule; deleting it would quietly swap those for
        // defaults (10% rise, no stop). Make the user finish or cancel the positions first, or just deactivate the rule.
        var hasOpenPositions = await _db.MicroTradeOrders.AnyAsync(o =>
            o.RuleId == id && (o.Status == "Placing" || o.Status == "Buying" || o.Status == "Selling"));
        if (hasOpenPositions)
            return Conflict(new { message = "This rule still has open orders. Cancel them (or wait for them to finish) before deleting the rule — or untick Active to stop new buys." });

        _db.MicroTradeRules.Remove(rule);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpPost("{id:int}/trigger")]
    public IActionResult TriggerNow(int id)
    {
        BackgroundJob.Enqueue<MicroTradeJob>(j => j.ExecuteRuleAsync(id, CancellationToken.None));
        return Ok(new { message = $"Micro trade rule {id} check enqueued" });
    }

    [HttpGet("orders")]
    public async Task<IActionResult> GetOrders([FromQuery] int? ruleId)
    {
        var query = _db.MicroTradeOrders.AsNoTracking().AsQueryable();
        if (ruleId.HasValue) query = query.Where(o => o.RuleId == ruleId.Value);
        var orders = await query.OrderByDescending(o => o.CreatedAt).Take(200).ToListAsync();
        return Ok(orders);
    }

    [HttpPost("orders/{id:int}/cancel")]
    public async Task<IActionResult> CancelOrder(int id)
    {
        var order = await _db.MicroTradeOrders.FindAsync(id);
        if (order == null) return NotFound();
        if (order.Status != "Buying" && order.Status != "Selling")
            return BadRequest(new { message = "Only Buying or Selling orders can be cancelled" });

        var openOrderId = order.Status == "Buying" ? order.BuyOrderId : order.SellOrderId;
        if (!string.IsNullOrEmpty(openOrderId))
        {
            // Only mark it cancelled if Kraken actually cancelled it. Ignoring a failure left a live order that the
            // monitor no longer tracked — a buy could later fill and never get its sell.
            var cancelled = await _kraken.CancelOrderAsync(openOrderId);
            if (!cancelled)
                return StatusCode(502, new { message = "Kraken did not confirm the cancellation (the order may already have filled or been cancelled). The record was left unchanged — it will update on the next check." });

            // A buy may have partly filled before the cancel. Marking it Cancelled would strand those coins with no sell;
            // left as Buying, the monitor sells exactly what was filled (it already handles a cancelled, part-filled buy).
            if (order.Status == "Buying")
            {
                var info = await _kraken.GetOrderInfoAsync(openOrderId);
                if (info == null || info.QuantityFilled > 0)
                {
                    order.Note = info == null
                        ? "Buy cancelled on Kraken; any partial fill will be sold at the target on the next check"
                        : $"Buy cancelled after {info.QuantityFilled} filled — a sell for that amount is placed on the next check";
                    await _db.SaveChangesAsync();
                    return Ok(order);
                }
            }
        }

        order.Status = "Cancelled";
        await _db.SaveChangesAsync();
        return Ok(order);
    }
}

public class EmergencyStopRequest
{
    public bool Enabled { get; set; }
}
