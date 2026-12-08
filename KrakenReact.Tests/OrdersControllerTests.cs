using KrakenReact.Server.Controllers;
using KrakenReact.Server.Data;
using KrakenReact.Server.DTOs;
using KrakenReact.Server.Services;
using KrakenReact.Server.Hubs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace KrakenReact.Tests;

public class OrdersControllerTests
{
    private static (OrdersController controller, TradingStateService state) CreateController()
    {
        var delistedLogger = new Mock<ILogger<DelistedPriceService>>();
        var delisted = new DelistedPriceService(delistedLogger.Object);
        var state = new TradingStateService(delisted);
        var hub = new Mock<IHubContext<TradingHub>>();
        var clients = new Mock<IHubClients>();
        var clientProxy = new Mock<IClientProxy>();
        clients.Setup(c => c.All).Returns(clientProxy.Object);
        hub.Setup(h => h.Clients).Returns(clients.Object);

        // GetAll() only uses _state — pass null for kraken since Create/Amend/Cancel need it but GetAll doesn't
        var dbFactory = new Mock<IDbContextFactory<KrakenDbContext>>();
        var controller = new OrdersController(state, null!, hub.Object, dbFactory.Object);
        return (controller, state);
    }

    [Fact]
    public void GetAll_EmptyOrders_ReturnsEmptyList()
    {
        var (controller, _) = CreateController();
        var result = controller.GetAll();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var orders = Assert.IsType<List<OrderDto>>(ok.Value);
        Assert.Empty(orders);
    }

    [Fact]
    public void GetAll_WithOrders_ReturnsSortedByCreateTimeDesc()
    {
        var (controller, state) = CreateController();

        state.Orders.TryAdd("o1", new OrderDto
        {
            Id = "o1", Symbol = "SOLUSD", Side = "Buy", Status = "Open",
            CreateTime = DateTime.UtcNow.AddHours(-2)
        });
        state.Orders.TryAdd("o2", new OrderDto
        {
            Id = "o2", Symbol = "ETHUSD", Side = "Sell", Status = "Open",
            CreateTime = DateTime.UtcNow.AddHours(-1)
        });
        state.Orders.TryAdd("o3", new OrderDto
        {
            Id = "o3", Symbol = "XBTUSD", Side = "Buy", Status = "Open",
            CreateTime = DateTime.UtcNow
        });

        var result = controller.GetAll();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var orders = Assert.IsType<List<OrderDto>>(ok.Value);

        Assert.Equal(3, orders.Count);
        Assert.Equal("o3", orders[0].Id); // Most recent first
        Assert.Equal("o2", orders[1].Id);
        Assert.Equal("o1", orders[2].Id);
    }

    [Theory]
    [InlineData("Buy", 95, 110)]  // long: stop below entry, take-profit above
    [InlineData("Sell", 105, 90)] // short: stop above entry, take-profit below (as BracketMonitorJob reads them)
    public void BracketPrices_AreOnTheCorrectSideOfEntryForTheOrderSide(string side, double stop, double tp)
    {
        var (s, t) = OrdersController.BracketPrices(side, 100m, 5m, 10m);
        Assert.Equal((decimal)stop, s);
        Assert.Equal((decimal)tp, t);
        Assert.False(KrakenReact.Server.Services.BracketMonitorJob.IsStopHit(side, 100m, s)); // not hit at entry
    }

    [Theory]
    [InlineData("Buy", -5.0, null)]
    [InlineData("Buy", 100.0, null)]
    [InlineData("Buy", null, 0.0)]
    [InlineData("Sell", null, 100.0)] // a sell's take-profit at -100% would be a price of 0
    public async Task Create_InvalidBracket_IsRefusedBeforeAnyOrderIsPlaced(string side, double? stopPct, double? tpPct)
    {
        var (controller, _) = CreateController(); // kraken is null: reaching placement would throw
        var result = await controller.Create(new CreateOrderRequest
        {
            Symbol = "XBT/USD", Side = side, Price = 100m, Quantity = 1m,
            BracketStopPct = (decimal?)stopPct, BracketTakeProfitPct = (decimal?)tpPct,
        });
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(100, 0)]
    [InlineData(-1, 1)]
    public async Task Amend_NonPositivePriceOrQuantity_IsRefused(double price, double qty)
    {
        var (controller, state) = CreateController();
        state.Orders["o1"] = new OrderDto { Id = "o1", Symbol = "XBTUSD", Side = "Buy", Status = "Open" };
        var result = await controller.Amend("o1", new AmendOrderRequest { Price = (decimal)price, Quantity = (decimal)qty });
        Assert.IsType<BadRequestObjectResult>(result);
    }
}
