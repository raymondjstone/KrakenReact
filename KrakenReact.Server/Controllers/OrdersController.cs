using CryptoExchange.Net.Objects;
using KrakenReact.Server.Data;
using KrakenReact.Server.DTOs;
using KrakenReact.Server.Models;
using KrakenReact.Server.Services;
using Kraken.Net.Enums;
using Kraken.Net.Objects.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using KrakenReact.Server.Hubs;
using Microsoft.EntityFrameworkCore;

namespace KrakenReact.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class OrdersController : ControllerBase
{
    private readonly TradingStateService _state;
    private readonly KrakenRestService _kraken;
    private readonly IHubContext<TradingHub> _hub;
    private readonly IDbContextFactory<KrakenDbContext> _dbFactory;

    public OrdersController(TradingStateService state, KrakenRestService kraken, IHubContext<TradingHub> hub, IDbContextFactory<KrakenDbContext> dbFactory)
    {
        _state = state;
        _kraken = kraken;
        _hub = hub;
        _dbFactory = dbFactory;
    }

    /// <summary>Pushes the new order and balance state to the clients without holding up the response. A failure is logged - a
    /// silent one leaves the screens stale with nothing to explain why.</summary>
    private void BroadcastInBackground() => _ = Task.Run(async () =>
    {
        try
        {
            await _hub.BroadcastOrdersAsync(_state);
            await _hub.BroadcastBalancesAsync(_state);
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Order/balance broadcast failed"); }
    });

    [HttpGet]
    public ActionResult<List<OrderDto>> GetAll()
    {
        return Ok(_state.Orders.Values.OrderByDescending(o => o.CreateTime).ToList());
    }

    /// <summary>The latest price for an order's symbol ("XBTUSD" or "XBT/USD"), or null if none is known.</summary>
    private decimal? MarketPriceFor(string symbol)
    {
        var wsName = symbol.Contains('/')
            ? symbol
            : _state.Symbols.Keys.FirstOrDefault(k => k.Replace("/", "") == symbol) ?? symbol;
        return _state.Prices.TryGetValue(_state.ResolveSymbolKey(wsName), out var item) ? item.BestKline?.Close : null;
    }

    /// <summary>
    /// Refuses (422) an order priced far through the market unless the client has confirmed it. The response carries a
    /// machine-readable code so the dialog can ask the user and resend. Returns null when the order may go ahead.
    /// </summary>
    internal ActionResult? CheckPriceDeviation(string symbol, string side, decimal price, bool confirmed, out bool asTaker)
    {
        asTaker = false;
        var market = MarketPriceFor(symbol);
        if (market == null || !OrderPriceGuard.IsSuspicious(side, price, market.Value)) return null;

        // Confirmed: the user has agreed to an order that executes against the market. Manual orders are otherwise sent post-only,
        // which Kraken rejects for a crossing order — so the confirmation must also lift that flag, or agreeing would just end in
        // a rejection.
        if (confirmed) { asTaker = true; return null; }

        var through = OrderPriceGuard.ThroughMarketPct(side, price, market.Value)!.Value;
        var verb = side.Equals("Buy", StringComparison.OrdinalIgnoreCase) ? "above" : "below";
        return StatusCode(422, new
        {
            code = "PRICE_DEVIATION",
            error = $"This {side.ToLower()} is priced {through:F1}% {verb} the current market ({market.Value:0.########}), so it would execute immediately against the market (at prices up to your limit) rather than rest on the book, and be charged taker fees.",
            deviationPct = Math.Round(through, 2),
            marketPrice = market.Value,
        });
    }

    private static bool IsSell(string side) => side.Equals("Sell", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Stop and take-profit prices for a bracket on an order of <paramref name="side"/>, 0 where not requested. A buy is
    /// protected by a stop below entry and takes profit above it; a sell the reverse — which is how BracketMonitorJob
    /// reads them. (Both used to be computed as for a buy, so a sell's stop sat below the market and fired at once.)
    /// Rounded to 8 places; the pair's exact precision is applied at placement.
    /// </summary>
    internal static (decimal Stop, decimal TakeProfit) BracketPrices(string side, decimal entry, decimal? stopPct, decimal? tpPct)
    {
        var sign = IsSell(side) ? -1m : 1m;
        var stop = stopPct.HasValue ? Math.Round(entry * (1 - sign * stopPct.Value / 100m), 8) : 0m;
        var tp = tpPct.HasValue ? Math.Round(entry * (1 + sign * tpPct.Value / 100m), 8) : 0m;
        return (Math.Max(stop, 0m), Math.Max(tp, 0m));
    }

    [HttpPost]
    public async Task<ActionResult> Create([FromBody] CreateOrderRequest req)
    {
        if (req == null || string.IsNullOrWhiteSpace(req.Symbol) || string.IsNullOrWhiteSpace(req.Side))
            return BadRequest(new { error = "Symbol and side are required" });
        if (req.Price <= 0 || req.Quantity <= 0)
            return BadRequest(new { error = "Price and quantity must be positive" });
        if (!req.Side.Equals("Buy", StringComparison.OrdinalIgnoreCase) && !req.Side.Equals("Sell", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "Side must be Buy or Sell" });
        // Checked before the order is placed: afterwards a bad bracket can only be dropped or, worse, acted on — a
        // negative stop % put the stop on the wrong side of entry, so the monitor exited the position at once.
        if (req.BracketStopPct is { } stopPct && (stopPct <= 0 || stopPct >= 100))
            return BadRequest(new { error = "Bracket stop % must be between 0 and 100" });
        if (req.BracketTakeProfitPct is { } tpPct && (tpPct <= 0 || tpPct > 1000 || (IsSell(req.Side) && tpPct >= 100)))
            return BadRequest(new { error = "Bracket take-profit % must be positive (and below 100 for a sell)" });

        var deviation = CheckPriceDeviation(req.Symbol, req.Side, req.Price, req.ConfirmPriceDeviation, out var asTaker);
        if (deviation != null) return deviation;

        var side = req.Side.Equals("Buy", StringComparison.OrdinalIgnoreCase) ? OrderSide.Buy : OrderSide.Sell;
        var clientOrderId = KrakenReact.Server.Utils.ClientOrderId.GenerateWithPrefix("UI");
        var result = await _kraken.PlaceOrderAsync(req.Symbol.Replace("/", ""), side, OrderType.Limit, req.Quantity, req.Price, clientOrderId, postOnly: !asTaker);
        if (!result.Success)
        {
            var reason = result.Error?.Message ?? "Failed to place order";
            if (reason.Contains("post only", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new
                {
                    code = "WOULD_CROSS",
                    error = "This order would execute immediately against the market, and manual orders are placed as post-only (resting) orders, which Kraken refuses in that case. " +
                            "Price it on the resting side of the market (a buy below it, a sell above it).",
                });
            return BadRequest(new { error = reason });
        }

        // Add the new order(s) to state immediately with calculated fields
        foreach (var orderId in result.Data.OrderIds)
        {
            var dto = new OrderDto
            {
                Id = orderId,
                Symbol = req.Symbol.Replace("/", ""),
                Side = req.Side,
                Type = "Limit",
                Status = "Open",
                Price = req.Price,
                Quantity = req.Quantity,
                CreateTime = DateTime.UtcNow,
                ClientOrderId = clientOrderId
            };
            _state.RecalculateOrderFields(dto);
            _state.Orders[orderId] = dto;
        }

        // Recalculate balance covered/uncovered amounts
        _state.RecalculateBalanceCoveredAmounts();

        // If bracket params provided, persist bracket for each placed order
        // The order is already on Kraken, so a failure saving its bracket must not become an error response — the user would
        // take it as "not placed" and place the order a second time. It is reported as a warning alongside the order ids.
        string? warning = null;
        if (req.BracketStopPct.HasValue || req.BracketTakeProfitPct.HasValue)
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync();
                foreach (var orderId in result.Data.OrderIds)
                {
                    var (stopPrice, tpPrice) = BracketPrices(req.Side, req.Price, req.BracketStopPct, req.BracketTakeProfitPct);

                    if (stopPrice > 0 || tpPrice > 0)
                    {
                        db.BracketOrders.Add(new BracketOrder
                        {
                            KrakenOrderId = orderId,
                            Symbol = req.Symbol,
                            Side = req.Side,
                            Quantity = req.Quantity,
                            EntryPrice = req.Price,
                            StopPrice = stopPrice,
                            TakeProfitPrice = tpPrice,
                            Note = req.BracketNote ?? "",
                            CreatedAt = DateTime.UtcNow,
                        });
                    }
                }
                await db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Order(s) {Ids} placed but the bracket could not be saved", string.Join(",", result.Data.OrderIds));
                warning = "The order was placed, but its stop-loss/take-profit bracket could not be saved — the order is NOT protected. Add the protection by hand.";
            }
        }

        // Broadcast updates to all clients
        BroadcastInBackground();

        return warning == null
            ? Ok(new { orderIds = result.Data.OrderIds })
            : Ok(new { orderIds = result.Data.OrderIds, warning });
    }

    [HttpPut("{id}")]
    public async Task<ActionResult> Amend(string id, [FromBody] AmendOrderRequest req)
    {
        // Find the order to get symbol
        if (req == null || req.Price <= 0 || req.Quantity <= 0)
            return BadRequest(new { error = "Price and quantity must be positive" });

        var order = _state.Orders.Values.FirstOrDefault(o => o.Id == id);
        if (order == null) return NotFound();

        var deviation = CheckPriceDeviation(order.Symbol, order.Side, req.Price, req.ConfirmPriceDeviation, out _);
        if (deviation != null) return deviation;

        WebCallResult<KrakenEditOrder> orderResult;
        try
        {
            orderResult = await _kraken.AmendOrderValues(id, order.Symbol, req.Price, req.Quantity);
        }
        catch (OperationCanceledException)
        {
            return StatusCode(504, new { error = "Kraken API timed out amending the order. Please try again." });
        }
        if (!orderResult.Success)
            return BadRequest(new { error = $"Failed to amend order {orderResult.Error?.ErrorDescription}" });

        // Kraken amend creates a new order ID — remove the old entry to avoid duplicates
        _state.Orders.TryRemove(id, out _);

        // Add or update with the new order ID if Kraken returned one
        var newId = orderResult.Data?.OrderId ?? id;
        var updatedOrder = new OrderDto
        {
            Id = newId,
            Symbol = order.Symbol,
            Side = order.Side,
            Type = order.Type,
            Status = order.Status,
            Price = req.Price,
            Quantity = req.Quantity,
            CreateTime = order.CreateTime,
            ClientOrderId = order.ClientOrderId,
            LatestPrice = order.LatestPrice,
        };
        _state.RecalculateOrderFields(updatedOrder);
        _state.Orders[newId] = updatedOrder;

        // Recalculate balance covered/uncovered amounts
        _state.RecalculateBalanceCoveredAmounts();

        // Broadcast updates to all clients
        BroadcastInBackground();

        // The amend already happened on Kraken, so a failure here must not turn into an error response (a retry would amend a
        // dead id) — but it is worth shouting about, because the owning position is now watching the wrong order
        if (newId != id)
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync();
                var n = await ManagedOrders.RepointAsync(db, id, newId, req.Price, req.Quantity);
                if (n > 0) Serilog.Log.Information("Amend of {OldId} -> {NewId}: repointed {Count} MicroTrade/bracket record(s)", id, newId, n);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Amend of {OldId} -> {NewId} succeeded but the MicroTrade/bracket records could not be repointed", id, newId);
                return Ok(new { warning = "The order was amended, but a MicroTrade position or bracket that owns it could not be updated to the new order id — check it." });
            }
        }

        return Ok();
    }

    /// <summary>Quantity of each ladder order: floored to the pair's lot precision so the slices never add up to more than
    /// the total. (Rounding to 6 places could round up, and a ladder selling a whole balance then had its last order
    /// rejected for insufficient funds.)</summary>
    internal static decimal LadderSliceQty(decimal totalQty, int count, int lotDecimals) =>
        count <= 0 ? 0 : KrakenReact.Server.Utils.DecimalMath.FloorToDecimals(totalQty / count, lotDecimals > 0 ? lotDecimals : 0);

    /// <summary>POST /api/orders/ladder — place N evenly-spaced limit orders</summary>
    [HttpPost("ladder")]
    public async Task<ActionResult> PlaceLadder([FromBody] OrderLadderRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Symbol)) return BadRequest("Symbol required");
        var ladderSide = InputRules.NormalizeSide(req.Side);
        if (ladderSide == null) return BadRequest("Side must be Buy or Sell");   // anything else used to become a SELL
        if (req.Count < 2 || req.Count > 20) return BadRequest("Count must be 2–20");
        if (req.StartPrice <= 0 || req.EndPrice <= 0) return BadRequest("Prices must be positive");
        if (req.TotalQty <= 0) return BadRequest("TotalQty must be positive");

        var side = ladderSide == "Buy" ? OrderSide.Buy : OrderSide.Sell;
        var priceStep = (req.EndPrice - req.StartPrice) / (req.Count - 1);
        var symbol = req.Symbol.Replace("/", "");
        var pairMeta = _state.Symbols.Values.FirstOrDefault(s =>
            s.WebsocketName.Replace("/", "").Equals(symbol, StringComparison.OrdinalIgnoreCase));
        var qtyEach = LadderSliceQty(req.TotalQty, req.Count, pairMeta?.LotDecimals ?? 8);
        if (qtyEach <= 0) return BadRequest($"TotalQty is too small to split into {req.Count} orders");

        var placed = new List<string>();
        var errors = new List<string>();

        for (int i = 0; i < req.Count; i++)
        {
            var price = Math.Round(req.StartPrice + priceStep * i, 8); // PlaceOrderAsync rounds to the pair's PriceDecimals
            var clientId = KrakenReact.Server.Utils.ClientOrderId.GenerateTimestampWithPrefix($"ladder{i}-");
            // With recovery, like every other order path: a timed-out request is looked up by userref rather than reported
            // as failed, so the user isn't prompted to re-place an order that is already on the book
            var result = await _kraken.PlaceOrderWithRecoveryAsync(symbol, side, OrderType.Limit, qtyEach, price, clientId);
            if (result.Success && result.OrderId != null)
                placed.Add(result.OrderId);
            else if (result.Unknown)
                errors.Add($"Order {i + 1} @ {price}: could not confirm whether it was placed ({result.Error}) — check Kraken before re-placing it");
            else
                errors.Add($"Order {i + 1} @ {price}: {result.Error}");
        }

        if (errors.Count > 0)
            return Ok(new { placed, errors, message = $"{placed.Count}/{req.Count} orders placed" });

        return Ok(new { placed, message = $"All {req.Count} ladder orders placed" });
    }

    /// <summary>POST /api/orders/close/{asset} — market-sell all available balance of an asset</summary>
    [HttpPost("close/{asset}")]
    public async Task<ActionResult> ClosePosition(string asset)
    {
        asset = Uri.UnescapeDataString(asset);
        if (!_state.Balances.TryGetValue(asset, out var bal))
            return NotFound(new { error = $"No balance found for {asset}" });

        if (bal.Available <= 0)
            return BadRequest(new { error = $"No available quantity for {asset} (locked: {bal.Locked})" });

        // Find the websocket symbol (prefer /USD pair)
        var sym = _state.Symbols.Values.FirstOrDefault(s =>
            TradingStateService.NormalizeAsset(s.BaseAsset) == asset && s.WebsocketName.EndsWith("/USD"))
            ?.WebsocketName.Replace("/", "");

        if (sym == null)
            return BadRequest(new { error = $"Cannot find a USD trading pair for {asset}" });

        var clientId = KrakenReact.Server.Utils.ClientOrderId.GenerateTimestampWithPrefix("CL");
        // With recovery: a timed-out market sell has usually gone through, and reporting it as failed invited a second click
        var result = await _kraken.PlaceOrderWithRecoveryAsync(sym, Kraken.Net.Enums.OrderSide.Sell, Kraken.Net.Enums.OrderType.Market, bal.Available, 0, clientId, postOnly: false);

        if (result.Unknown)
            return StatusCode(502, new { error = $"Could not confirm whether the close order was placed ({result.Error}). Check Kraken before trying again." });
        if (!result.Success)
            return BadRequest(new { error = result.Error ?? "Failed to place close order" });

        _ = Task.Run(async () =>
        {
            try { await _hub.BroadcastOrdersAsync(_state); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "OrderUpdate broadcast failed after closing {Asset}", asset); }
        });

        return Ok(new { message = $"Close order placed for {bal.Available} {asset}", orderIds = result.OrderId == null ? Array.Empty<string>() : new[] { result.OrderId } });
    }

    /// <summary>GET /api/orders/debug — diagnostic info for price lookups per order</summary>
    [DevelopmentOnly]
    [HttpGet("debug")]
    public ActionResult GetDebug()
    {
        var results = _state.Orders.Values.Select(order =>
        {
            var baseAsset = _state.NormalizeOrderSymbolBase(order.Symbol);
            var latestPrice = _state.LatestPrice(baseAsset);

            // Find matching symbols
            var matchingSymbols = _state.Symbols.Values
                .Where(a =>
                    baseAsset == a.AlternateName ||
                    baseAsset == TradingStateService.NormalizeAsset(a.BaseAsset) ||
                    (a.QuoteAsset == "ZUSD" && (a.BaseAsset == baseAsset || a.AlternateName == baseAsset || a.WebsocketName == baseAsset + "/USD")))
                .Select(a => new { a.WebsocketName, a.BaseAsset, a.AlternateName, a.QuoteAsset,
                    HasPriceEntry = _state.Prices.ContainsKey(a.WebsocketName),
                    BestKline = _state.Prices.TryGetValue(a.WebsocketName, out var pi) ? pi.BestKline?.Close : null
                })
                .ToList();

            // PAXG-specific: show all Prices keys containing PAXG
            var paxgPriceKeys = _state.Prices.Keys.Where(k => k.Contains("PAXG", StringComparison.OrdinalIgnoreCase)).ToList();

            return new
            {
                OrderId = order.Id,
                order.Symbol,
                BaseAsset = baseAsset,
                LatestPriceClose = latestPrice?.Close,
                order.LatestPrice,
                MatchingSymbolsCount = matchingSymbols.Count,
                MatchingSymbols = matchingSymbols,
                PaxgPriceKeys = paxgPriceKeys,
            };
        }).ToList();

        return Ok(results);
    }

    [HttpDelete("{id}")]
    public async Task<ActionResult> Cancel(string id)
    {
        var success = await _kraken.CancelOrderAsync(id);
        if (!success)
            return BadRequest(new { error = "Failed to cancel order" });

        // Remove the order from state entirely
        _state.Orders.TryRemove(id, out _);

        // Recalculate balance covered/uncovered amounts after order cancellation
        _state.RecalculateBalanceCoveredAmounts();

        // Broadcast order and balance updates to all clients
        BroadcastInBackground();

        return Ok();
    }
}
