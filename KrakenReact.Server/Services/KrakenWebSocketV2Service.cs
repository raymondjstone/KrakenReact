using KrakenReact.Server.Data;
using KrakenReact.Server.DTOs;
using KrakenReact.Server.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Text.Json;
using Websocket.Client;

namespace KrakenReact.Server.Services;

public class KrakenWebSocketV2Service : BackgroundService
{
    private static readonly JsonSerializerOptions _jsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly TradingStateService _state;
    private readonly KrakenRestService _kraken;
    private readonly DbMethods _db;
    private readonly IDbContextFactory<KrakenDbContext> _dbFactory;
    private readonly IHubContext<TradingHub> _hub;
    private readonly NotificationService _notify;
    private readonly ILogger<KrakenWebSocketV2Service> _logger;
    private WebsocketClient? _socket;
    private WebsocketClient? _publicSocket;
    internal const string PingMessage = "{\"method\":\"ping\"}";
    private string? _wsToken;
    private DateTime _lastTradeSync = DateTime.MinValue;

    public KrakenWebSocketV2Service(TradingStateService state, KrakenRestService kraken, DbMethods db, IDbContextFactory<KrakenDbContext> dbFactory, IHubContext<TradingHub> hub, NotificationService notify, ILogger<KrakenWebSocketV2Service> logger)
    {
        _state = state;
        _kraken = kraken;
        _db = db;
        _dbFactory = dbFactory;
        _hub = hub;
        _notify = notify;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Wait for initial data to load
            await Task.Delay(15000, stoppingToken);

            // Establish the initial connection, retrying with backoff until the network is
            // reachable. A connectivity outage at startup must neither crash the host nor
            // permanently disable the feed — once the link returns this loop connects, and
            // the WebsocketClient's own auto-reconnect keeps it alive through later drops.
            var retryDelay = TimeSpan.FromSeconds(10);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await TryStartAsync(stoppingToken)) break;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[WS V2] Initial connection attempt failed; retrying in {Seconds}s", (int)retryDelay.TotalSeconds);
                }
                await Task.Delay(retryDelay, stoppingToken);
                retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, 120));
            }

            // Ping timer
            _ = Task.Run(async () =>
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    try { await Task.Delay(60000, stoppingToken); }
                    catch (OperationCanceledException) { break; }
                    // v2 pings are {"method":"ping"} ({"event":"ping"} is the v1 form, which v2 rejects as an unknown request)
                    foreach (var socket in new[] { _socket, _publicSocket })
                    {
                        try { socket?.Send(PingMessage); }
                        catch (Exception ex) { _logger.LogDebug(ex, "[WS V2] Ping failed"); }
                    }
                }
            }, stoppingToken);

            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("[WS V2] Shutting down gracefully");
        }
        catch (Exception ex)
        {
            // Last-resort guard: never let an unhandled exception escape and stop the host.
            _logger.LogError(ex, "[WS V2] Unexpected fatal error; feed stopping but host stays up");
        }
    }

    private async Task<bool> TryStartAsync(CancellationToken stoppingToken)
    {
        var tokenResult = await _kraken.GetWebSocketAsyncToken();
        if (tokenResult == null)
        {
            _logger.LogWarning("[WS V2] Could not get WS token (network unavailable?)");
            return false;
        }
        _wsToken = tokenResult.Token;

        // Dispose any half-initialised socket from a previous failed attempt
        _socket?.Dispose();

        var uri = new Uri("wss://ws-auth.kraken.com/v2");
        _socket = new WebsocketClient(uri);
        _socket.LostReconnectTimeout = TimeSpan.FromMinutes(10);
        _socket.IsReconnectionEnabled = true;
        _socket.ReconnectTimeout = TimeSpan.FromSeconds(120);

        _socket.ReconnectionHappened.Subscribe(info =>
        {
            _logger.LogInformation("[WS V2] Reconnection: {Type}", info.Type);
            // The first connection is subscribed by TryStartAsync itself; doing it here too asked for every channel twice
            if (info.Type == ReconnectionType.Initial) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var freshToken = await WsTokenRefresh.TryGetAsync(
                        async () => (await _kraken.GetWebSocketAsyncToken())?.Token, WsTokenRefresh.DefaultDelays, stoppingToken);
                    if (freshToken == null)
                    {
                        // Subscribing with the old token would only be rejected and leave a silent, connected-looking socket
                        _logger.LogError("[WS V2] Could not get a new websocket token after reconnecting - executions and balances are NOT live until the next reconnect");
                        return;
                    }
                    _wsToken = freshToken;
                    Subscribe();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
                catch (Exception ex) { _logger.LogError(ex, "[WS V2] Error during reconnect subscribe"); }
            });
        });

        _socket.DisconnectionHappened.Subscribe(info =>
            _logger.LogWarning("[WS V2] Disconnected: {Type}", info.Type));

        _socket.MessageReceived.Subscribe(msg =>
        {
            try { ProcessMessage(msg.Text); }
            catch (Exception ex) { _logger.LogError(ex, "[WS V2] Error processing message"); }
        });

        await _socket.Start();
        Subscribe();
        await StartPublicSocket(stoppingToken);
        _logger.LogInformation("[WS V2] Connected and subscribed");
        return true;
    }

    private void Subscribe()
    {
        if (_wsToken == null) return;

        // Subscribe to executions
        var execSub = JsonSerializer.Serialize(new { method = "subscribe", @params = new { channel = "executions", token = _wsToken } });
        _socket?.Send(Encoding.UTF8.GetBytes(execSub));

        // Subscribe to balances
        var balSub = JsonSerializer.Serialize(new { method = "subscribe", @params = new { channel = "balances", token = _wsToken } });
        _socket?.Send(Encoding.UTF8.GetBytes(balSub));
    }

    private async Task StartPublicSocket(CancellationToken stoppingToken)
    {
        // Dispose any socket left over from a previous (failed) connection attempt
        _publicSocket?.Dispose();

        var uri = new Uri("wss://ws.kraken.com/v2");
        _publicSocket = new WebsocketClient(uri);
        _publicSocket.LostReconnectTimeout = TimeSpan.FromMinutes(10);
        _publicSocket.IsReconnectionEnabled = true;
        _publicSocket.ReconnectTimeout = TimeSpan.FromSeconds(120);

        _publicSocket.ReconnectionHappened.Subscribe(info =>
        {
            _logger.LogInformation("[WS V2 Public] Reconnection: {Type}", info.Type);
            if (info.Type == ReconnectionType.Initial) return;   // StartPublicSocket subscribes right after Start()
            _ = Task.Run(async () =>
            {
                try { await SubscribePublicTicker(stoppingToken); }
                catch (Exception ex) { _logger.LogError(ex, "[WS V2 Public] Error during reconnect subscribe"); }
            });
        });

        _publicSocket.MessageReceived.Subscribe(msg =>
        {
            try { ProcessPublicMessage(msg.Text); }
            catch (Exception ex) { _logger.LogError(ex, "[WS V2 Public] Error processing message"); }
        });

        await _publicSocket.Start();
        await SubscribePublicTicker(stoppingToken);
    }

    /// <summary>Re-sends the ticker subscription, picking up any newly added/activated micro trade
    /// rule pair immediately instead of waiting for the next reconnect.</summary>
    public Task ResubscribeTickerAsync(CancellationToken ct = default) => SubscribePublicTicker(ct);

    private async Task SubscribePublicTicker(CancellationToken ct = default)
    {
        static string ToV2Pair(string wsPair)
        {
            var parts = wsPair.Split('/');
            return parts.Length == 2
                ? TradingStateService.NormalizeAsset(parts[0]) + "/" + TradingStateService.NormalizeAsset(parts[1])
                : wsPair;
        }

        var pairs = _state.Symbols.Values
            .Where(s => TradingStateService.BaseCurrencies.Contains(s.QuoteAsset))
            .Select(s => ToV2Pair(s.WebsocketName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var dp in TradingStateService.DefaultPairs.Concat(TradingStateService.RequiredPairs))
        {
            var v2 = ToV2Pair(dp);
            if (!pairs.Contains(v2, StringComparer.OrdinalIgnoreCase))
                pairs.Add(v2);
        }

        // Micro trading needs the real Kraken change_pct for its buy trigger and never falls back
        // to an approximation (a kline-derived guess once triggered a buy at an apparent -1% when
        // the true 24h change was +2%). A rule's pair must therefore always get a live ticker
        // subscription, even if its quote asset or spelling falls outside the BaseCurrencies/
        // DefaultPairs filters above — otherwise the rule sits forever reporting "no data" for a
        // pair that was never actually subscribed, which looks like the data went missing.
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var ruleSymbols = await db.MicroTradeRules.Where(r => r.Active).Select(r => r.Symbol).Distinct().ToListAsync(ct);
            foreach (var rs in ruleSymbols)
            {
                var v2 = ToV2Pair(rs);
                if (!pairs.Contains(v2, StringComparer.OrdinalIgnoreCase))
                    pairs.Add(v2);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[WS V2 Public] Could not load micro trade pairs for ticker subscription");
        }

        foreach (var batch in pairs.Chunk(100))
        {
            var sub = JsonSerializer.Serialize(new { method = "subscribe", @params = new { channel = "ticker", symbol = batch } });
            _publicSocket?.Send(Encoding.UTF8.GetBytes(sub));
            await Task.Delay(100, ct);
        }
    }

    private void ProcessPublicMessage(string? message)
    {
        if (string.IsNullOrEmpty(message)) return;

        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("method", out _)) return;
            if (!root.TryGetProperty("channel", out var ch) || ch.GetString() != "ticker") return;
        }
        catch { return; }

        try
        {
            var tickerMsg = JsonSerializer.Deserialize<TickerV2WsMessage>(message, _jsonOpts);
            if (tickerMsg?.Data == null) return;

            foreach (var data in tickerMsg.Data)
            {
                if (string.IsNullOrEmpty(data.Symbol)) continue;

                var internalKey = _state.ResolveSymbolKey(data.Symbol);
                if (!_state.Prices.TryGetValue(internalKey, out var priceItem))
                    priceItem = _state.GetOrAddPrice(internalKey);

                // Both 24h fields published together as one snapshot, so a reader never pairs a new change with an old percentage
                priceItem.EnsureTickerData().SetStats(new TickerDataItem.StatsSnapshot(data.Change, data.ChangePct));

                // At most one broadcast per pair per TickerBroadcastMinMs (this feed ticks on every trade)
                var nowMs = Environment.TickCount64;
                if (nowMs - _lastTickerBroadcastMs.GetOrAdd(internalKey, 0L) < TickerBroadcastMinMs) continue;
                _lastTickerBroadcastMs[internalKey] = nowMs;

                _ = _hub.Clients.All.SendAsync("TickerUpdate", new
                {
                    symbol = internalKey,
                    closePriceMovement = data.ChangePct,
                    closePriceDifference = data.Change
                }).ContinueWith(t =>
                {
                    if (t.IsFaulted) _logger.LogWarning(t.Exception, "[WS V2 Public] TickerUpdate broadcast failed");
                }, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "[WS V2 Public] Error parsing ticker"); }
    }

    // Orders an auto-sell has already been issued for. Bounded FIFO so it can't grow without limit.
    private readonly HashSet<string> _autoSold = new();
    private readonly Queue<string> _autoSoldOrder = new();
    private readonly object _autoSoldLock = new();
    private const int MaxAutoSoldTracked = 2000;

    /// <summary>True exactly once per order id.</summary>
    private bool TryMarkAutoSold(string orderId)
    {
        lock (_autoSoldLock)
        {
            if (!_autoSold.Add(orderId)) return false;
            _autoSoldOrder.Enqueue(orderId);
            while (_autoSoldOrder.Count > MaxAutoSoldTracked)
                _autoSold.Remove(_autoSoldOrder.Dequeue());
            return true;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _lastTickerBroadcastMs = new();
    private const int TickerBroadcastMinMs = 500;

    private void ProcessMessage(string? message)
    {
        if (string.IsNullOrEmpty(message)) return;

        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;

            // Skip control messages
            if (root.TryGetProperty("method", out _)) return;
            if (root.TryGetProperty("channel", out var channelProp))
            {
                var channel = channelProp.GetString();
                if (channel == "status" || channel == "heartbeat") return;
            }
        }
        catch { return; }

        if (message.Contains("executions"))
        {
            try
            {
                var execMsg = JsonSerializer.Deserialize<ExecutionWsMessage>(message, _jsonOpts);
                if (execMsg?.Data != null)
                {
                    bool hasFill = false;
                    foreach (var exec in execMsg.Data)
                    {
                        if (string.IsNullOrEmpty(exec.OrderId)) continue;

                        // Merge into existing order if available, so we don't lose fields
                        // that the execution update doesn't include
                        if (_state.Orders.TryGetValue(exec.OrderId, out var existing))
                        {
                            if (!string.IsNullOrEmpty(exec.Symbol)) existing.Symbol = exec.Symbol;
                            if (!string.IsNullOrEmpty(exec.Side)) existing.Side = NormalizeSide(exec.Side);
                            if (!string.IsNullOrEmpty(exec.OrderType)) existing.Type = exec.OrderType;
                            if (!string.IsNullOrEmpty(exec.OrderStatus)) existing.Status = exec.OrderStatus;
                            if (exec.LimitPrice != 0) existing.Price = exec.LimitPrice;
                            if (exec.OrderQty != 0) existing.Quantity = exec.OrderQty;
                            // Without this the cache never knew an order had part-filled, so everything that works out what an
                            // open order still holds (balance coverage, protective sells) counted filled coins as still committed
                            if (exec.CumQty > existing.QuantityFilled) existing.QuantityFilled = exec.CumQty;
                            // An execution's timestamp is when THAT event happened, not when the order was created.
                            // Overwriting CreateTime on every update made orders look brand new after each fill, which
                            // broke the age checks in smart reprice and auto-cancel. Only fill it in if it's missing.
                            if (exec.Timestamp != default && existing.CreateTime == default) existing.CreateTime = exec.Timestamp;
                            _state.RecalculateOrderFields(existing);
                        }
                        else
                        {
                            var newOrder = new OrderDto
                            {
                                Id = exec.OrderId,
                                Symbol = exec.Symbol ?? "",
                                Side = NormalizeSide(exec.Side),
                                Type = exec.OrderType ?? "Limit",
                                Status = exec.OrderStatus ?? "Open",
                                Price = exec.LimitPrice,
                                Quantity = exec.OrderQty,
                                QuantityFilled = exec.CumQty,
                                CreateTime = exec.Timestamp
                            };
                            _state.RecalculateOrderFields(newOrder);
                            _state.Orders[exec.OrderId] = newOrder;
                        }
                        // Detect fills (status changes that indicate a trade occurred)
                        var status = (exec.OrderStatus ?? "").ToLower();
                        if (status == "filled" || status == "partially_filled" || status == "closed")
                            hasFill = true;
                    }
                    // Broadcast updated orders list (with recalculated fields) to all clients
                    _ = _hub.BroadcastOrdersAsync(_state)
                        .ContinueWith(t => { if (t.IsFaulted) _logger.LogWarning(t.Exception, "[WS V2] OrderUpdate broadcast failed"); }, TaskContinuationOptions.OnlyOnFaulted);
                    _ = _hub.Clients.All.SendAsync("ExecutionUpdate", execMsg.Data)
                        .ContinueWith(t => { if (t.IsFaulted) _logger.LogWarning(t.Exception, "[WS V2] ExecutionUpdate broadcast failed"); }, TaskContinuationOptions.OnlyOnFaulted);

                    // Auto-sell: when a buy order fills completely, create a sell order at configured percentage above buy price
                    if (_state.AutoSellOnBuyFill)
                    {
                        foreach (var exec in execMsg.Data)
                        {
                            var status = (exec.OrderStatus ?? "").ToLower();
                            // Execution messages are deltas and may omit fields; fall back to the merged order state
                            _state.Orders.TryGetValue(exec.OrderId ?? "", out var mergedAuto);
                            var side = (!string.IsNullOrEmpty(exec.Side) ? exec.Side : mergedAuto?.Side ?? "").ToLower();
                            var autoSymbol = !string.IsNullOrEmpty(exec.Symbol) ? exec.Symbol : mergedAuto?.Symbol;
                            if (status == "filled" && side == "buy" && !string.IsNullOrEmpty(autoSymbol) && !string.IsNullOrEmpty(exec.OrderId))
                            {
                                var buyPrice = exec.LimitPrice != 0 ? exec.LimitPrice : mergedAuto?.Price ?? 0m;
                                var qty = exec.OrderQty != 0 ? exec.OrderQty : mergedAuto?.Quantity ?? 0m;
                                // One auto-sell per order: a reconnect can replay filled orders, which would otherwise
                                // place a second sell for the same fill
                                if (buyPrice > 0 && qty > 0 && TryMarkAutoSold(exec.OrderId))
                                {
                                    var sellPrice = Math.Round(buyPrice * (1 + _state.AutoSellPercentage / 100), 8);
                                    _ = Task.Run(async () =>
                                    {
                                        try
                                        {
                                            await Task.Delay(2000); // Brief delay to let Kraken settle
                                            // A MicroTrade or bracket buy places its own exit: a second, auto-sell order for the same
                                            // coins would leave one of the two rejected for insufficient funds
                                            await using (var mdb = await _dbFactory.CreateDbContextAsync())
                                            {
                                                if ((await ManagedOrders.LoadIdsAsync(mdb, CancellationToken.None)).Contains(exec.OrderId!))
                                                {
                                                    _logger.LogInformation("[WS V2] No auto-sell for {OrderId} — its MicroTrade position or bracket places its own exit", exec.OrderId);
                                                    return;
                                                }
                                            }
                                            if (_state.DryRunJobs)
                                            {
                                                _logger.LogInformation("[WS V2] DRY RUN — would auto-sell: {Symbol} {Qty} @ {Price} (+{Pct}% from {BuyPrice})",
                                                    autoSymbol, qty, sellPrice, _state.AutoSellPercentage, buyPrice);
                                                await _notify.Pushover($"DRY RUN — Auto-Sell {autoSymbol}",
                                                    $"Would sell {qty} @ {sellPrice:F4} (+{_state.AutoSellPercentage}% from buy {buyPrice:F4})");
                                                return;
                                            }
                                            var clientOrderId = KrakenReact.Server.Utils.ClientOrderId.GenerateWithPrefix("AS");
                                            var result = await _kraken.PlaceOrderWithRecoveryAsync(
                                                autoSymbol, Kraken.Net.Enums.OrderSide.Sell, Kraken.Net.Enums.OrderType.Limit,
                                                qty, sellPrice, clientOrderId);
                                            if (result.Success)
                                            {
                                                _logger.LogInformation("[WS V2] Auto-sell created: {Symbol} {Qty} @ {Price} (+{Pct}% from {BuyPrice})",
                                                    autoSymbol, qty, sellPrice, _state.AutoSellPercentage, buyPrice);
                                            }
                                            else
                                            {
                                                // Nothing retries this, so the bought coins are left with no sell: say so rather than only logging it
                                                _logger.LogError("[WS V2] Auto-sell {Outcome} for {Symbol}: {Error}",
                                                    result.Unknown ? "unconfirmed" : "failed", autoSymbol, result.Error);
                                                await _notify.Pushover(result.Unknown ? $"Auto-sell UNCONFIRMED — {autoSymbol}" : $"Auto-sell FAILED — {autoSymbol}",
                                                    result.Unknown
                                                        ? $"Could not confirm whether the sell of {qty} @ {sellPrice:F4} was placed ({result.Error}). Check Kraken."
                                                        : $"The sell of {qty} @ {sellPrice:F4} was rejected: {result.Error}. The bought coins have no sell order.");
                                            }
                                        }
                                        catch (Exception ex) { _logger.LogError(ex, "[WS V2] Error creating auto-sell for {Symbol}", autoSymbol); }
                                    });
                                }
                            }
                        }
                    }

                    // Push notification for filled orders
                    foreach (var exec in execMsg.Data)
                    {
                        var execStatus = (exec.OrderStatus ?? "").ToLower();
                        if (execStatus == "filled" && !string.IsNullOrEmpty(exec.OrderId))
                        {
                            // This execution message is a delta and may omit fields (symbol/qty/price)
                            // that were only sent on an earlier "new" update. Use the merged order
                            // state (populated above) so the notification isn't sent with blanks/zeros.
                            _state.Orders.TryGetValue(exec.OrderId, out var mergedOrder);
                            var side = !string.IsNullOrEmpty(exec.Side)
                                ? ((exec.Side ?? "buy").ToLower() == "sell" ? "Sell" : "Buy")
                                : (mergedOrder?.Side ?? "Buy");
                            var sym = !string.IsNullOrEmpty(exec.Symbol) ? exec.Symbol : (mergedOrder?.Symbol ?? "?");
                            var qty = exec.OrderQty != 0 ? exec.OrderQty : (mergedOrder?.Quantity ?? 0);
                            var price = exec.LimitPrice != 0 ? exec.LimitPrice : (mergedOrder?.Price ?? 0);

                            // Skip if we still don't have enough information to form a meaningful notification
                            if (sym == "?" || qty <= 0 || price <= 0) continue;

                            // Compute P/L vs average buy price (sell orders only)
                            var plText = "";
                            if (side == "Sell" && price > 0 && qty > 0)
                            {
                                var base_ = _state.NormalizeOrderSymbolBase(sym);
                                if (_state.Balances.TryGetValue(base_, out var bal) && bal.TotalCostBasis.HasValue && bal.Total > 0)
                                {
                                    var avgCost = (double)(bal.TotalCostBasis.Value / bal.Total);
                                    var plPct = ((double)price - avgCost) / avgCost * 100;
                                    plText = $" ({(plPct >= 0 ? "+" : "")}{plPct:F1}% vs avg {avgCost:F2})";
                                }
                            }

                            _ = Task.Run(async () =>
                            {
                                try { await _notify.Pushover($"Order Filled — {side} {sym}", $"{qty} @ {price:F4}{plText}"); }
                                catch (Exception ex) { _logger.LogWarning(ex, "[WS V2] Fill notification failed for {Symbol}", sym); }
                            });
                        }
                    }

                    // When a trade fills, fetch fresh trades+ledger from Kraken API so DB is up to date
                    if (hasFill)
                    {
                        _ = Task.Run(async () =>
                        {
                            // Throttle: don't sync more than once per 10 seconds
                            var now = DateTime.UtcNow;
                            if ((now - _lastTradeSync).TotalSeconds < 10) return;
                            _lastTradeSync = now;

                            // Brief delay to let Kraken's API reflect the trade
                            await Task.Delay(3000);
                            try
                            {
                                await _kraken.GetTradesAsync(false);
                                await _kraken.GetLedgerAsync(false);
                                _logger.LogInformation("[WS V2] Synced trades+ledger after execution fill");
                                // Notify frontend that fresh trade/ledger data is now available in DB
                                await _hub.Clients.All.SendAsync("TradesUpdated");
                            }
                            catch (Exception ex) { _logger.LogError(ex, "[WS V2] Error syncing trades after execution"); }
                        });
                    }
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "[WS V2] Error parsing execution"); }
        }

        if (message.Contains("balances"))
        {
            try
            {
                var balMsg = JsonSerializer.Deserialize<BalanceWsMessage>(message, _jsonOpts);
                if (balMsg?.Data != null && balMsg.Data.Any())
                {
                    var usdGbpRate = _state.GetUsdGbpRate();
                    // Group by normalized asset to handle XBT→BTC, XBT.S→BTC, etc.
                    var grouped = balMsg.Data
                        .GroupBy(b => TradingStateService.NormalizeAsset(b.Asset))
                        .Select(g => new { Asset = g.Key, Total = (decimal)g.Sum(x => x.Balance) });

                    foreach (var b in grouped)
                    {
                        var latestPrice = _state.LatestPrice(b.Asset);
                        var price = latestPrice?.Close ?? 0;
                        var previousBalance = _state.Balances.TryGetValue(b.Asset, out var existing)
                            ? existing
                            : _state.Balances.Values.FirstOrDefault(x =>
                                TradingStateService.NormalizeAsset(x.Asset).Equals(b.Asset, StringComparison.OrdinalIgnoreCase));

                        // Balance events can arrive before the price cache is warm.
                        // Preserve a prior market price instead of broadcasting a synthetic zero.
                        if (price <= 0 && previousBalance?.LatestPrice > 0)
                            price = previousBalance.LatestPrice;

                        var valueUsd = Math.Round(b.Total * price, 2);
                        var valueGbp = usdGbpRate > 0 ? Math.Round(valueUsd * usdGbpRate, 2) : 0;

                        if (existing != null)
                        {
                            // Update existing entry, preserving order coverage fields
                            existing.Total = b.Total;
                            existing.Available = b.Total - existing.Locked;
                            existing.LatestPrice = price;
                            existing.LatestValue = valueUsd;
                            existing.LatestValueGbp = valueGbp;
                            _state.ApplyCostBasis(existing);
                        }
                        else
                        {
                            var newBalance = previousBalance ?? new BalanceDto();
                            newBalance.Asset = b.Asset;
                            newBalance.Total = b.Total;
                            newBalance.Locked = previousBalance?.Locked ?? 0;
                            newBalance.Available = b.Total - newBalance.Locked;
                            newBalance.LatestPrice = price;
                            newBalance.LatestValue = valueUsd;
                            newBalance.LatestValueGbp = valueGbp;
                            _state.ApplyCostBasis(newBalance);
                            _state.Balances[b.Asset] = newBalance;
                        }
                    }

                    // Remove any un-normalized keys from state to prevent duplicates
                    foreach (var key in _state.Balances.Keys.ToList())
                    {
                        var normalized = TradingStateService.NormalizeAsset(key);
                        if (key != normalized)
                            _state.Balances.TryRemove(key, out _);
                    }
                    // Recalculate portfolio percentages
                    var totalPortfolioValue = _state.Balances.Values.Sum(x => x.LatestValue);
                    if (totalPortfolioValue > 0)
                    {
                        foreach (var bal in _state.Balances.Values)
                            bal.PortfolioPercentage = Math.Round(bal.LatestValue / totalPortfolioValue * 100, 2);
                    }

                    _ = _hub.BroadcastBalancesAsync(_state)
                        .ContinueWith(t => { if (t.IsFaulted) _logger.LogWarning(t.Exception, "[WS V2] BalanceUpdate broadcast failed"); }, TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "[WS V2] Error parsing balances"); }
        }
    }

    private static string NormalizeSide(string? side) =>
        (side ?? "").Equals("sell", StringComparison.OrdinalIgnoreCase) ? "Sell" : "Buy";

    public override void Dispose()
    {
        _socket?.Dispose();
        _publicSocket?.Dispose();
        base.Dispose();
    }
}

// WebSocket message models
public class ExecutionWsMessage
{
    public string? Channel { get; set; }
    public string? Type { get; set; }
    public List<ExecutionWsData>? Data { get; set; }
}

public class ExecutionWsData
{
    public string? Order_id { get; set; }
    public string? OrderId => Order_id;
    public string? Symbol { get; set; }
    public decimal Order_qty { get; set; }
    public decimal OrderQty => Order_qty;
    /// <summary>Cumulative quantity filled so far (v2 "cum_qty"); 0 when the update doesn't carry it.</summary>
    public decimal Cum_qty { get; set; }
    public decimal CumQty => Cum_qty;
    public string? Side { get; set; }
    public string? Order_type { get; set; }
    public string? OrderType => Order_type;
    public decimal Limit_price { get; set; }
    public decimal LimitPrice => Limit_price;
    public string? Order_status { get; set; }
    public string? OrderStatus => Order_status;
    public DateTime Timestamp { get; set; }
}

public class BalanceWsMessage
{
    public string? Channel { get; set; }
    public string? Type { get; set; }
    public List<BalanceWsData>? Data { get; set; }
}

public class BalanceWsData
{
    public string Asset { get; set; } = "";
    public double Balance { get; set; }
}

public class TickerV2WsMessage
{
    public string? Channel { get; set; }
    public string? Type { get; set; }
    public List<TickerV2Data>? Data { get; set; }
}

public class TickerV2Data
{
    public string? Symbol { get; set; }
    public decimal Bid { get; set; }
    public decimal Ask { get; set; }
    public decimal Last { get; set; }
    public decimal Volume { get; set; }
    public decimal Vwap { get; set; }
    public decimal Low { get; set; }
    public decimal High { get; set; }
    public decimal Change { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("change_pct")]
    public decimal ChangePct { get; set; }
}
