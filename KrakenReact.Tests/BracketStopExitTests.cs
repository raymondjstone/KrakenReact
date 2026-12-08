using Kraken.Net.Enums;
using Kraken.Net.Objects.Models;
using KrakenReact.Server.Models;
using KrakenReact.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace KrakenReact.Tests;

using Placement = KrakenRestService.PlacementResult;

/// <summary>BracketMonitorJob's software stop: closing what is actually still held after a partly filled take-profit.</summary>
public class BracketStopExitTests : OrderJobTestBase
{
    public BracketStopExitTests()
    {
        var item = new PriceDataItem { Symbol = "XBT/USD" };
        item.TickerData = new TickerDataItem { LastTradePrice = 90m }; // below the 95 stop
        State.Prices["XBT/USD"] = item;
        Gateway.Setup(g => g.CancelOrderAsync("TP1")).ReturnsAsync(true);
    }

    private BracketMonitorJob NewJob() => new(Factory, Gateway.Object, State, Notifier.Object,
        new Mock<ILogger<BracketMonitorJob>>().Object, TestDiagnostics.Create());

    private Task<BracketOrder> ActiveBracket() => Seed(new BracketOrder
    {
        KrakenOrderId = "E1", Symbol = "XBT/USD", Side = "Buy", Quantity = 1m, EntryPrice = 100m,
        StopPrice = 95m, TakeProfitPrice = 110m, TakeProfitOrderId = "TP1", Status = "Active",
        CreatedAt = DateTime.UtcNow.AddHours(-1), ActivatedAt = DateTime.UtcNow.AddHours(-1),
    });

    private async Task<BracketOrder> Reload(int id)
    {
        await using var db = Factory.CreateDbContext();
        return await db.BracketOrders.AsNoTracking().SingleAsync(b => b.Id == id);
    }

    private void TakeProfitFilledSoFar(params decimal[] fills)
    {
        var seq = Gateway.SetupSequence(g => g.GetOrderInfoAsync("TP1"));
        foreach (var f in fills)
            seq = seq.ReturnsAsync(new CombinedOrder { Id = "TP1", Status = f > 0.5m ? OrderStatus.Canceled : OrderStatus.Open, QuantityFilled = f, Quantity = 1m });
    }

    private void ExitReturns(Placement result) =>
        Gateway.Setup(g => g.PlaceOrderWithRecoveryAsync("XBTUSD", OrderSide.Sell, OrderType.Market, It.IsAny<decimal>(), 0m, It.IsAny<string?>(), false))
            .ReturnsAsync(result);

    [Fact]
    public async Task StopHit_ClosesOnlyWhatTheTakeProfitDidNotSell_CountingFillsUpToTheCancel()
    {
        var b = await ActiveBracket();
        TakeProfitFilledSoFar(0.3m, 0.4m);   // 0.3 when read, 0.4 by the time it was cancelled
        ExitReturns(new Placement(true, "X1", null));

        await NewJob().ExecuteAsync(CancellationToken.None);

        Gateway.Verify(g => g.PlaceOrderWithRecoveryAsync("XBTUSD", OrderSide.Sell, OrderType.Market, 0.6m, 0m, It.IsAny<string?>(), false), Times.Once);
        Assert.Equal("Stopped", (await Reload(b.Id)).Status);
    }

    [Fact]
    public async Task AFailedExit_IsRetriedForTheRemainingQuantity_NotTheOriginal()
    {
        var b = await ActiveBracket();
        TakeProfitFilledSoFar(0.3m, 0.3m);
        ExitReturns(new Placement(false, null, "EGeneral:Temporary lockout"));

        await NewJob().ExecuteAsync(CancellationToken.None); // TP cancelled, exit fails: stays Active
        Assert.Equal("Active", (await Reload(b.Id)).Status);

        ExitReturns(new Placement(true, "X1", null));
        await NewJob().ExecuteAsync(CancellationToken.None); // retry

        // Both attempts were for the 0.7 still held — the retry used to ask for the full 1.0
        Gateway.Verify(g => g.PlaceOrderWithRecoveryAsync("XBTUSD", OrderSide.Sell, OrderType.Market, 0.7m, 0m, It.IsAny<string?>(), false), Times.Exactly(2));
        Gateway.Verify(g => g.PlaceOrderWithRecoveryAsync("XBTUSD", OrderSide.Sell, OrderType.Market, 1m, 0m, It.IsAny<string?>(), false), Times.Never);
        Assert.Equal("Stopped", (await Reload(b.Id)).Status);
    }

    [Fact]
    public async Task ATakeProfitCancelledAfterPartFilling_KeepsTheStopWatchingTheRest()
    {
        var b = await ActiveBracket();
        State.Prices["XBT/USD"].TickerData = new TickerDataItem { LastTradePrice = 100m }; // above the stop for now
        Gateway.Setup(g => g.GetOrderInfoAsync("TP1"))
            .ReturnsAsync(new CombinedOrder { Id = "TP1", Status = OrderStatus.Canceled, QuantityFilled = 0.4m, Quantity = 1m });

        await NewJob().ExecuteAsync(CancellationToken.None);

        var after = await Reload(b.Id);
        Assert.Equal("Active", after.Status);   // used to be written off as "TookProfit", leaving 0.6 unprotected
        Assert.Equal(0.6m, after.Quantity);
        Assert.Null(after.TakeProfitOrderId);

        State.Prices["XBT/USD"].TickerData = new TickerDataItem { LastTradePrice = 90m };
        ExitReturns(new Placement(true, "X1", null));
        await NewJob().ExecuteAsync(CancellationToken.None);

        Gateway.Verify(g => g.PlaceOrderWithRecoveryAsync("XBTUSD", OrderSide.Sell, OrderType.Market, 0.6m, 0m, It.IsAny<string?>(), false), Times.Once);
        Assert.Equal("Stopped", (await Reload(b.Id)).Status);
    }
}
