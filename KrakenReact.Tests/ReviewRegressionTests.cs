using KrakenReact.Server.Services;
using Xunit;

namespace KrakenReact.Tests;

public class PredictionEvaluationTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(3, 2)]
    [InlineData(6, 5)]
    public void PurgeRows_DropsTrainingLabelsThatOverlapTheTestWindow(int horizon, int expected) =>
        Assert.Equal(expected, PredictionJob.PurgeRows(horizon));

    [Fact]
    public void SmaBenchmark_ScoresTheGivenTestRows()
    {
        // Candles rise for the first half and fall for the second. SMA5 > SMA20 is stubbed true throughout, so the
        // benchmark is right on rising rows and wrong on falling ones: which rows it scores decides the answer.
        int n = FeatureEngineering.Warmup + 200;
        var closes = new float[n];
        for (int i = 0; i < n; i++) closes[i] = i < n / 2 ? i + 1 : n - i;
        var fs = new FeatureSet
        {
            Closes = closes,
            Sma5 = Enumerable.Repeat(2f, n).ToArray(),
            Sma20 = Enumerable.Repeat(1f, n).ToArray(),
        };

        Assert.Equal(1f, PredictionJob.ComputeSmaBenchmark(fs, 0, 20, 1));      // early rows: rising
        Assert.Equal(0f, PredictionJob.ComputeSmaBenchmark(fs, 150, 20, 1));    // late rows: falling
    }
}

public class LedgerFeePctTests
{
    [Theory]
    [InlineData(-99.74, 0.26, 0.26)]   // quote spent on a buy: 0.26 fee on 100 gross
    [InlineData(99.74, 0.26, 0.26)]    // credited on a sell
    [InlineData(5, 0, 0)]              // no fee
    [InlineData(0, 0, 0)]
    public void FeePct_IsRelativeToTheEntry_NotTheBalance(double qty, double fee, double expected) =>
        Assert.Equal((decimal)expected, KrakenReact.Server.Controllers.LedgerController.FeePct((decimal)qty, (decimal)fee));
}

public class LadderSliceTests
{
    [Theory]
    [InlineData(1.0, 3, 8, 0.33333333)]
    [InlineData(0.0000005, 2, 6, 0.0)]       // rounding to 6 places used to give 0.000001 each — more than the total
    [InlineData(2.0000009, 3, 6, 0.666666)]  // 3 × 0.666667 would have overspent
    [InlineData(10, 3, 0, 3)]                // whole-unit lots
    public void SlicesNeverSumToMoreThanTheTotal(double total, int count, int lot, double expected)
    {
        var each = KrakenReact.Server.Controllers.OrdersController.LadderSliceQty((decimal)total, count, lot);
        Assert.Equal((decimal)expected, each);
        Assert.True(each * count <= (decimal)total);
    }
}

public class UtcDateTimeConventionTests
{
    [Fact]
    public async Task DatesReadFromTheDatabase_AreUtc_SoTheySerialiseWithAZ()
    {
        var factory = new InMemoryDbFactory($"utc-{Guid.NewGuid()}");
        var at = new DateTime(2026, 7, 1, 9, 0, 0, DateTimeKind.Utc);
        await using (var ctx = factory.CreateDbContext())
        {
            // As SQL Server's datetime2 hands it back: no zone
            var stored = DateTime.SpecifyKind(at, DateTimeKind.Unspecified);
            ctx.ScheduledOrders.Add(new KrakenReact.Server.Models.ScheduledOrder { Symbol = "XBT/USD", Side = "Buy", Price = 1, Quantity = 1, ScheduledAt = stored, CreatedAt = stored });
            await ctx.SaveChangesAsync();
        }
        await using (var ctx = factory.CreateDbContext())
        {
            var o = ctx.ScheduledOrders.Single();
            Assert.Equal(DateTimeKind.Utc, o.ScheduledAt.Kind);
            Assert.Equal(at, o.ScheduledAt);
            Assert.EndsWith("Z\"", System.Text.Json.JsonSerializer.Serialize(o.ScheduledAt));
        }
    }
}

public class RebalanceCooldownTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("OK — rebalanced: BTC: BUY $50", 60, true)]
    [InlineData("Partial — errors: ETH: no symbol found", 60, true)]
    [InlineData("OK — rebalanced: BTC: BUY $50", 600, false)]        // long enough ago
    [InlineData("All within 5% drift — no action", 60, false)]       // nothing was traded
    public void OnlyARecentExecutionBlocksAnotherOne(string lastResult, int secondsAgo, bool expected)
    {
        var s = new KrakenReact.Server.Models.RebalanceSchedule { LastRunAt = Now.AddSeconds(-secondsAgo), LastRunResult = lastResult };
        Assert.Equal(expected, KrakenReact.Server.Services.RebalanceJob.RecentlyExecuted(s, Now));
    }
}

public class AmendRepointTests
{
    [Fact]
    public async Task AnAmendedOrder_IsFollowedByThePositionsThatOwnIt()
    {
        var factory = new InMemoryDbFactory($"repoint-{Guid.NewGuid()}");
        await using var db = factory.CreateDbContext();
        db.MicroTradeOrders.Add(new KrakenReact.Server.Models.MicroTradeOrder { Symbol = "XBT/USD", Status = "Selling", BuyOrderId = "B1", SellOrderId = "OLD", SellPrice = 110, Quantity = 1 });
        db.BracketOrders.Add(new KrakenReact.Server.Models.BracketOrder { Symbol = "ETH/USD", Side = "Buy", Status = "Active", KrakenOrderId = "E1", TakeProfitOrderId = "OLD2", TakeProfitPrice = 50, Quantity = 2, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        Assert.Equal(1, await KrakenReact.Server.Services.ManagedOrders.RepointAsync(db, "OLD", "NEW", 120m, 1m));
        Assert.Equal(1, await KrakenReact.Server.Services.ManagedOrders.RepointAsync(db, "OLD2", "NEW2", 55m, 2m));
        Assert.Equal(0, await KrakenReact.Server.Services.ManagedOrders.RepointAsync(db, "UNRELATED", "X", 1m, 1m));

        var m = db.MicroTradeOrders.Single();
        Assert.Equal(("NEW", 120m, "B1"), (m.SellOrderId, m.SellPrice, m.BuyOrderId));
        var b = db.BracketOrders.Single();
        Assert.Equal(("NEW2", 55m, "E1"), (b.TakeProfitOrderId, b.TakeProfitPrice, b.KrakenOrderId));
    }
}

public class PushoverFitTests
{
    [Fact]
    public void LongTextIsCutToPushoversLimit_ShortTextIsUntouched()
    {
        var fitted = KrakenReact.Server.Services.NotificationService.Fit(new string('x', 5000), 1024);
        Assert.Equal(1024, fitted.Length);
        Assert.EndsWith("…", fitted);
        Assert.Equal("short", KrakenReact.Server.Services.NotificationService.Fit("short", 1024));
        Assert.Equal("", KrakenReact.Server.Services.NotificationService.Fit(null, 250));
    }
}

public class UkTaxYearBoundaryTests
{
    [Theory]
    [InlineData("2025-04-05T23:30:00Z", 2025)]   // BST: already 00:30 on 6 April in the UK — the new tax year
    [InlineData("2025-04-05T22:59:00Z", 2024)]   // 23:59 UK on 5 April — still the old one
    [InlineData("2025-04-06T00:30:00Z", 2025)]
    public void TradesNearMidnightUseTheUkCalendarDay(string utc, int expectedStartYear)
    {
        var at = DateTime.Parse(utc, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var year = KrakenReact.Server.Tax.UkTaxYear.ContainingDate(KrakenReact.Server.Tax.UkTime.ToUkDate(at));
        Assert.Equal(expectedStartYear, year.StartYear);
    }
}

public class TaxYearsEndpointTests
{
    [Fact]
    public async Task ATradeFromBeforeTheModelledRates_DoesNotBreakTheYearList()
    {
        var factory = new InMemoryDbFactory($"tax-{Guid.NewGuid()}");
        await using (var ctx = factory.CreateDbContext())
        {
            ctx.Trades.Add(new Kraken.Net.Objects.Models.KrakenUserTrade { Id = "t1", OrderId = "o1", Symbol = "XBT/GBP", Side = Kraken.Net.Enums.OrderSide.Buy, Price = 300m, Quantity = 1m, Timestamp = new DateTime(2014, 6, 1, 12, 0, 0, DateTimeKind.Utc) });
            ctx.Trades.Add(new Kraken.Net.Objects.Models.KrakenUserTrade { Id = "t2", OrderId = "o2", Symbol = "XBT/GBP", Side = Kraken.Net.Enums.OrderSide.Sell, Price = 30000m, Quantity = 1m, Timestamp = new DateTime(2024, 6, 1, 12, 0, 0, DateTimeKind.Utc) });
            await ctx.SaveChangesAsync();
        }
        var state = new KrakenReact.Server.Services.TradingStateService(new KrakenReact.Server.Services.DelistedPriceService(new Moq.Mock<Microsoft.Extensions.Logging.ILogger<KrakenReact.Server.Services.DelistedPriceService>>().Object));
        var svc = new KrakenReact.Server.Tax.TaxReportService(factory, state, new Moq.Mock<Microsoft.Extensions.Logging.ILogger<KrakenReact.Server.Tax.TaxReportService>>().Object);
        var ctrl = new KrakenReact.Server.Controllers.TaxController(svc);

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await ctrl.GetYears(default));
        var years = ((System.Collections.IEnumerable)ok.Value!).Cast<object>()
            .Select(o => (int)o.GetType().GetProperty("startYear")!.GetValue(o)!).ToList();
        Assert.Contains(2024, years);
        Assert.DoesNotContain(2014, years);

        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(await ctrl.GetReport(2014));
    }
}

public class CronSchedulesTests
{
    [Theory]
    [InlineData(10, 0, "0,10,20,30,40,50 * * * *")]
    [InlineData(15, 1, "1,16,31,46 * * * *")]
    [InlineData(60, 0, "0 * * * *")]
    [InlineData(240, 0, "0 */4 * * *")]   // was "*/240" — not every four hours
    [InlineData(120, 1, "1 */2 * * *")]   // was "1 * * * *" — hourly
    public void BuildsTheIntervalAsked(int minutes, int offset, string expected) =>
        Assert.Equal(expected, KrakenReact.Server.Services.CronSchedules.EveryMinutes(minutes, offset));

    [Theory]
    [InlineData(5)] [InlineData(7)] [InlineData(45)] [InlineData(90)] [InlineData(240)] [InlineData(1440)]
    public void EveryResultParses(int minutes) =>
        Assert.True(KrakenReact.Server.Services.InputRules.IsValidCron(KrakenReact.Server.Services.CronSchedules.EveryMinutes(minutes), out _));
}

public class PriceAlertRearmTests
{
    [Theory]
    [InlineData("below", 100, 99, true)]
    [InlineData("below", 100, 101, false)]
    [InlineData("above", 100, 100, true)]
    [InlineData("above", 100, 0, false)]   // no price known
    public void AlreadyTriggered(string dir, double target, double price, bool expected) =>
        Assert.Equal(expected, KrakenReact.Server.Controllers.PriceAlertsController.IsAlreadyTriggered(dir, (decimal)target, (decimal)price));
}
