using Kraken.Net.Enums;
using Kraken.Net.Objects.Models;
using KrakenReact.Server.Controllers;
using KrakenReact.Server.Data;
using KrakenReact.Server.DTOs;
using KrakenReact.Server.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;

namespace KrakenReact.Tests;

/// <summary>
/// Builds the SQL timeout diagnostics DbMethods now requires. The tests run against the EF in-memory
/// provider, so nothing here ever opens the connection — it only needs a string to be constructed with.
/// </summary>
internal static class TestDiagnostics
{
    public static SqlTimeoutDiagnostics Create()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:EFDB"] = "Server=(local);Database=test;" })
            .Build();
        return new SqlTimeoutDiagnostics(cfg, new Mock<ILogger<SqlTimeoutDiagnostics>>().Object);
    }
}

internal sealed class InMemoryDbFactory : IDbContextFactory<KrakenDbContext>
{
    private readonly DbContextOptions<KrakenDbContext> _options;
    public InMemoryDbFactory(string name) =>
        _options = new DbContextOptionsBuilder<KrakenDbContext>()
            .UseInMemoryDatabase(name)
            .Options;

    public KrakenDbContext CreateDbContext() => new(_options);
}

// ── TradesController ──────────────────────────────────────────────────────────

public class TradesControllerTests : IDisposable
{
    private readonly InMemoryDbFactory _factory;
    private readonly DbMethods _dbm;
    private readonly TradingStateService _state;

    public TradesControllerTests()
    {
        var dbName = $"trades-{Guid.NewGuid()}";
        _factory = new InMemoryDbFactory(dbName);
        _dbm = new DbMethods(_factory, new Mock<ILogger<DbMethods>>().Object, TestDiagnostics.Create());

        var dlog = new Mock<ILogger<DelistedPriceService>>();
        _state = new TradingStateService(new DelistedPriceService(dlog.Object));
    }
    public void Dispose() { /* nothing to dispose */ }

    private TradesController NewCtrl() => new(_dbm, _state);

    private async Task SeedTrade(string id, string symbol, OrderSide side, decimal price, decimal qty, DateTime ts, decimal quoteQty = 0m, decimal fee = 0m, string orderId = "")
    {
        await using var ctx = _factory.CreateDbContext();
        ctx.Trades.Add(new KrakenUserTrade
        {
            Id = id, OrderId = orderId == "" ? id : orderId, Symbol = symbol,
            Side = side, Type = OrderType.Limit, Price = price, Quantity = qty,
            QuoteQuantity = quoteQty == 0m ? price * qty : quoteQty,
            Fee = fee, Timestamp = ts
        });
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task GetAll_Empty_ReturnsEmpty()
    {
        var result = await NewCtrl().GetAll();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Empty((List<TradeDto>)ok.Value!);
    }

    [Fact]
    public async Task GetAll_BuyTrade_NettTotalIncludesFee()
    {
        await SeedTrade("t1", "XBT/USD", OrderSide.Buy, price: 50000m, qty: 0.1m, ts: DateTime.UtcNow, fee: 10m);

        var result = await NewCtrl().GetAll();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var list = (List<TradeDto>)ok.Value!;
        Assert.Single(list);
        // QuoteQuantity = 50000*0.1 = 5000, fee = 10, Buy → NettTotal = 5000 + 10 = 5010
        Assert.Equal(5010m, list[0].NettTotal);
        Assert.Equal("Buy", list[0].Side);
    }

    [Fact]
    public async Task GetAll_SellTrade_NettTotalSubtractsFee()
    {
        await SeedTrade("t1", "XBT/USD", OrderSide.Sell, price: 60000m, qty: 0.1m, ts: DateTime.UtcNow, fee: 12m);

        var result = await NewCtrl().GetAll();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var list = (List<TradeDto>)ok.Value!;
        Assert.Equal(5988m, list[0].NettTotal);
    }

    // ── GetGrouped ──────────────────────────────────────────────────────────

    [Fact]
    public async Task GetGrouped_NoSymbol_GroupsByOrderId()
    {
        var now = DateTime.UtcNow;
        await SeedTrade("t1", "XBT/USD", OrderSide.Buy, 100m, 1m, now, orderId: "ORDER1", fee: 1m);
        await SeedTrade("t2", "XBT/USD", OrderSide.Buy, 110m, 2m, now, orderId: "ORDER1", fee: 1m);
        await SeedTrade("t3", "ETH/USD", OrderSide.Buy, 3000m, 0.5m, now, orderId: "ORDER2");

        var result = await NewCtrl().GetGrouped();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var groups = (List<TradeDto>)ok.Value!;
        Assert.Equal(2, groups.Count);

        var order1 = groups.First(g => g.OrderId == "ORDER1");
        Assert.Equal(3m, order1.Quantity); // 1 + 2
        // Volume-weighted average: (100*1 + 110*2) / 3 = 320/3 ≈ 106.667
        Assert.True(order1.Price > 106m && order1.Price < 107m);
    }

    [Fact]
    public async Task GetGrouped_WithSymbolFilter_FiltersByBaseAsset()
    {
        var now = DateTime.UtcNow;
        await SeedTrade("t1", "XBT/USD", OrderSide.Buy, 100m, 1m, now, orderId: "O1");
        await SeedTrade("t2", "ETH/USD", OrderSide.Buy, 3000m, 0.5m, now, orderId: "O2");

        var result = await NewCtrl().GetGrouped("XBT/USD");
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var groups = (List<TradeDto>)ok.Value!;
        Assert.Single(groups);
        Assert.Equal("XBT/USD", groups[0].Symbol);
    }

    [Fact]
    public async Task GetGrouped_NullSymbol_ReturnsAllTrades()
    {
        await SeedTrade("t1", "XBT/USD", OrderSide.Buy, 100m, 1m, DateTime.UtcNow, orderId: "O1");
        await SeedTrade("t2", "ETH/USD", OrderSide.Buy, 3000m, 0.5m, DateTime.UtcNow, orderId: "O2");
        var result = await NewCtrl().GetGrouped(null);
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(2, ((List<TradeDto>)ok.Value!).Count);
    }

    // ── GetPnl ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetPnl_NoTrades_ReturnsEmpty()
    {
        var ok = Assert.IsType<OkObjectResult>(await NewCtrl().GetPnl());
        Assert.Empty((System.Collections.IEnumerable)ok.Value!);
    }

    [Fact]
    public async Task GetPnl_BuyThenSell_ComputesProfit()
    {
        var t1 = DateTime.UtcNow.AddDays(-1);
        var t2 = DateTime.UtcNow;
        // Buy 1 BTC at $50k, then sell 1 BTC at $60k → PnL = 10k
        await SeedTrade("b1", "XBT/USD", OrderSide.Buy, 50000m, 1m, t1);
        await SeedTrade("s1", "XBT/USD", OrderSide.Sell, 60000m, 1m, t2);

        var ok = Assert.IsType<OkObjectResult>(await NewCtrl().GetPnl());
        var rows = ((System.Collections.IEnumerable)ok.Value!).Cast<object>().ToList();
        Assert.Single(rows); // only sells produce rows

        var pnl = (decimal)rows[0].GetType().GetProperty("pnl")!.GetValue(rows[0])!;
        Assert.Equal(10000m, pnl);

        var basis = (decimal)rows[0].GetType().GetProperty("avgCostBasis")!.GetValue(rows[0])!;
        Assert.Equal(50000m, basis);
    }

    [Fact]
    public async Task GetPnl_MultiBuy_RunningAverageCost()
    {
        var t = DateTime.UtcNow;
        // Buy 1 at 100, buy 1 at 300 → avg = 200; sell 1 at 250 → pnl = 50
        await SeedTrade("b1", "SOL/USD", OrderSide.Buy, 100m, 1m, t.AddHours(-3));
        await SeedTrade("b2", "SOL/USD", OrderSide.Buy, 300m, 1m, t.AddHours(-2));
        await SeedTrade("s1", "SOL/USD", OrderSide.Sell, 250m, 1m, t);

        var ok = Assert.IsType<OkObjectResult>(await NewCtrl().GetPnl());
        var rows = ((System.Collections.IEnumerable)ok.Value!).Cast<object>().ToList();
        var pnl = (decimal)rows[0].GetType().GetProperty("pnl")!.GetValue(rows[0])!;
        Assert.Equal(50m, pnl);
    }

    [Fact]
    public async Task GetPnl_MixedQuoteCurrencies_AreComparedInUsd()
    {
        var t = DateTime.UtcNow;
        // GBP/USD unknown in this state, so 1 GBP = $1.27 (the documented fallback). Buy at $100, sell for £100 = $127.
        await SeedTrade("b1", "SOL/USD", OrderSide.Buy, 100m, 1m, t.AddHours(-1));
        await SeedTrade("s1", "SOL/GBP", OrderSide.Sell, 100m, 1m, t);

        var ok = Assert.IsType<OkObjectResult>(await NewCtrl().GetPnl());
        var row = ((System.Collections.IEnumerable)ok.Value!).Cast<object>().Single();
        Assert.Equal(27m, (decimal?)row.GetType().GetProperty("pnl")!.GetValue(row));
    }

    [Fact]
    public async Task GetPnl_SellInAnUnvaluableQuote_ReportsNoPnl_RatherThanAWrongOne()
    {
        var t = DateTime.UtcNow;
        await SeedTrade("b1", "ETH/USD", OrderSide.Buy, 3000m, 1m, t.AddHours(-1));
        await SeedTrade("s1", "ETH/XBT", OrderSide.Sell, 0.05m, 1m, t); // no XBT price known here

        var ok = Assert.IsType<OkObjectResult>(await NewCtrl().GetPnl());
        var row = ((System.Collections.IEnumerable)ok.Value!).Cast<object>().Single();
        Assert.Null(row.GetType().GetProperty("pnl")!.GetValue(row)); // was a ~$3,000 "loss"
    }

    // ── GetSummary ──────────────────────────────────────────────────────────

    [Fact]
    public async Task GetSummary_NoTrades_ReturnsEmpty()
    {
        var ok = Assert.IsType<OkObjectResult>(await NewCtrl().GetSummary());
        Assert.Empty((System.Collections.IEnumerable)ok.Value!);
    }

    [Fact]
    public async Task GetSummary_AggregatesByAsset()
    {
        var t = DateTime.UtcNow;
        await SeedTrade("b1", "XBT/USD", OrderSide.Buy, 50000m, 1m, t.AddHours(-2), quoteQty: 50000m, fee: 100m);
        await SeedTrade("b2", "XBT/USD", OrderSide.Buy, 60000m, 1m, t.AddHours(-1), quoteQty: 60000m, fee: 100m);
        await SeedTrade("s1", "XBT/USD", OrderSide.Sell, 65000m, 0.5m, t, quoteQty: 32500m, fee: 50m);

        var ok = Assert.IsType<OkObjectResult>(await NewCtrl().GetSummary());
        var list = ((System.Collections.IEnumerable)ok.Value!).Cast<object>().ToList();
        Assert.Single(list);

        var first = list[0];
        Assert.Equal("BTC", (string)first.GetType().GetProperty("asset")!.GetValue(first)!); // XBT normalized, like XXBTZUSD trades
        Assert.Equal(3, (int)first.GetType().GetProperty("tradeCount")!.GetValue(first)!);
        // bought 2, sold 0.5 → net 1.5
        Assert.Equal(1.5m, (decimal)first.GetType().GetProperty("netQty")!.GetValue(first)!);
        Assert.Equal(250m, (decimal)first.GetType().GetProperty("totalFees")!.GetValue(first)!);
        // Average cost 55,000; 0.5 sold for 32,500 against a cost of 27,500. Was always 0 (Kraken's margin-only field).
        Assert.Equal(5000m, (decimal?)first.GetType().GetProperty("realisedPl")!.GetValue(first));
    }

    [Fact]
    public async Task GetSummary_ConvertsOtherQuoteCurrenciesToUsd()
    {
        var t = DateTime.UtcNow;
        // No GBP/USD price in this state, so the documented 1.27 fallback applies
        await SeedTrade("b1", "SOL/GBP", OrderSide.Buy, 100m, 1m, t.AddHours(-1), quoteQty: 100m);

        var ok = Assert.IsType<OkObjectResult>(await NewCtrl().GetSummary());
        var row = ((System.Collections.IEnumerable)ok.Value!).Cast<object>().Single();
        Assert.Equal(127m, (decimal)row.GetType().GetProperty("totalCost")!.GetValue(row)!);
    }

    [Fact]
    public async Task GetSummary_SellingCoinsNeverBought_DoesNotCountTheProceedsAsProfit()
    {
        await SeedTrade("s1", "SOL/USD", OrderSide.Sell, 100m, 1m, DateTime.UtcNow, quoteQty: 100m); // e.g. staked or deposited coins

        var ok = Assert.IsType<OkObjectResult>(await NewCtrl().GetSummary());
        var row = ((System.Collections.IEnumerable)ok.Value!).Cast<object>().Single();
        Assert.Equal(0m, (decimal?)row.GetType().GetProperty("realisedPl")!.GetValue(row));
    }
}

// ── LedgerController.GetAll ──────────────────────────────────────────────────

public class LedgerGetAllTests
{
    [Fact]
    public async Task GetAll_Empty_ReturnsEmpty()
    {
        var factory = new InMemoryDbFactory($"ledger-{Guid.NewGuid()}");
        var dbm = new DbMethods(factory, new Mock<ILogger<DbMethods>>().Object, TestDiagnostics.Create());
        var state = new TradingStateService(new DelistedPriceService(new Mock<ILogger<DelistedPriceService>>().Object));
        var ctrl = new LedgerController(dbm, state);

        var result = await ctrl.GetAll();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Empty((List<LedgerDto>)ok.Value!);
    }

    [Fact]
    public async Task GetAll_ComputesFeePercentage()
    {
        var factory = new InMemoryDbFactory($"ledger-{Guid.NewGuid()}");
        await using (var ctx = factory.CreateDbContext())
        {
            ctx.Ledgers.Add(new KrakenLedgerEntry
            {
                Id = "L1", ReferenceId = "R1", Type = LedgerEntryType.Trade,
                Asset = "USD", Quantity = -990m, Fee = 10m, BalanceAfter = 5000m,
                Timestamp = DateTime.UtcNow
            });
            await ctx.SaveChangesAsync();
        }
        var dbm = new DbMethods(factory, new Mock<ILogger<DbMethods>>().Object, TestDiagnostics.Create());
        var state = new TradingStateService(new DelistedPriceService(new Mock<ILogger<DelistedPriceService>>().Object));
        var ctrl = new LedgerController(dbm, state);

        var result = await ctrl.GetAll();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var list = (List<LedgerDto>)ok.Value!;
        Assert.Single(list);
        // FeePercentage = 10 / (990 + 10) * 100 = 1.0 — against the entry's own amount, whatever the balance
        Assert.Equal(1.0m, list[0].FeePercentage);
    }

    [Fact]
    public async Task GetAll_ZeroBalanceAfter_StillReportsTheFee()
    {
        var factory = new InMemoryDbFactory($"ledger-{Guid.NewGuid()}");
        await using (var ctx = factory.CreateDbContext())
        {
            ctx.Ledgers.Add(new KrakenLedgerEntry
            {
                Id = "L1", ReferenceId = "R1", Type = LedgerEntryType.Deposit,
                Asset = "USD", Quantity = 100m, Fee = 5m, BalanceAfter = 0m,
                Timestamp = DateTime.UtcNow
            });
            await ctx.SaveChangesAsync();
        }
        var dbm = new DbMethods(factory, new Mock<ILogger<DbMethods>>().Object, TestDiagnostics.Create());
        var state = new TradingStateService(new DelistedPriceService(new Mock<ILogger<DelistedPriceService>>().Object));
        var ctrl = new LedgerController(dbm, state);

        var result = await ctrl.GetAll();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var list = (List<LedgerDto>)ok.Value!;
        Assert.Equal(4.76m, list[0].FeePercentage); // 5 / (100 + 5): an emptied balance no longer hides the fee
    }
}
