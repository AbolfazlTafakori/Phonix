using Microsoft.Extensions.Logging.Abstractions;
using Phonix.Api.Data;
using Phonix.Api.Models;
using Phonix.Api.Services;
using Xunit;

namespace Phonix.Api.Tests;

// Freeing seats that were already handed over, and deleting an order outright.
//
// A shared account outlives its buyers: a 5-seat subscription whose holders' terms have run out must be able
// to put those places back up for sale. Until now Delivered was a dead end — the capacity stayed spent until
// the whole account was deleted. Seed reference: product 1 = Netflix, user 5 = reza.
public class SeatFreeingTests
{
    private static IDataStore NewStore() => TestStore.Create();

    private static StockFulfillmentService Fulfillment(IDataStore store) =>
        new(store, NullLogger<StockFulfillmentService>.Instance);

    private static StockAccount Account(IDataStore store, int capacity, string username) =>
        store.AddStockAccount(new StockAccount
        {
            ProductId = 1,
            Username = username,
            Password = SensitiveField.Protect("p@ss"),
            Plan = "Premium",
            PlanType = "",
            Capacity = capacity,
            Months = 3,
            AddedBy = "admin",
        });

    // A wallet-paid slot order whose single unit takes `users` seats, delivered — the state a real customer
    // sitting on a shared account is in.
    private static Order DeliveredSlotOrder(IDataStore store, int users)
    {
        var product = store.GetProduct(1)!;
        product.SlotFulfillment = true;
        product.AutoDeliverStock = true;
        product.Plans.Clear();
        product.Plans.Add(new ProductPlan { Type = "اشتراکی", Months = 3, Price = 50_000, IsActive = true, UserCount = users });
        store.UpdateProduct(product);
        var planId = store.GetProduct(1)!.Plans.Single().Id;
        var placed = store.PlaceOrder(store.GetUser(5)!, new[] { (1, 1, (int?)planId) }, "wallet", fromWallet: true);
        Assert.Null(placed.Error);
        var order = placed.Order!;
        var served = Fulfillment(store).ServeUnit(order, order.Units.Single(), "انبار مجازی");
        Assert.NotNull(served);
        return served!.Value.order;
    }

    private static List<StockSlot> SlotsOf(IDataStore store, int accountId) =>
        store.GetStockAccount(accountId)!.Slots.OrderBy(s => s.Index).ToList();

    [Fact]
    public void Seats_handed_over_go_back_up_for_sale_and_the_customer_keeps_the_reason()
    {
        var store = NewStore();
        var acc = Account(store, capacity: 5, username: "shared@mail.com");
        var order = DeliveredSlotOrder(store, users: 3);
        var delivered = SlotsOf(store, acc.Id).Where(s => s.Status == StockItemStatus.Delivered).ToList();
        Assert.Equal(3, delivered.Count);

        var freed = store.FreeDeliveredSlots(acc.Id, delivered.Select(s => s.Id).ToList(), "پایان مدت اشتراک", "admin");

        var group = Assert.Single(freed);
        Assert.True(group.Ended);
        Assert.Equal(order.Id, group.OrderId);
        Assert.Equal(store.GetUser(5)!.Id, group.UserId);
        Assert.Equal(3, group.Labels.Count);

        // The capacity is sellable again, and nothing still points at the order.
        Assert.Equal(5, SlotsOf(store, acc.Id).Count(s => s.Status == StockItemStatus.Available));
        Assert.All(SlotsOf(store, acc.Id), s => Assert.Null(s.OrderId));

        var unit = store.GetOrder(order.Id)!.Units.Single();
        Assert.NotNull(unit.EndedAtUtc);
        Assert.Equal("پایان مدت اشتراک", unit.EndedReason);
    }

    [Fact]
    public void A_unit_that_still_holds_a_seat_elsewhere_is_not_declared_over()
    {
        var store = NewStore();
        var one = Account(store, capacity: 2, username: "one@mail.com");
        var two = Account(store, capacity: 2, username: "two@mail.com");
        var order = DeliveredSlotOrder(store, users: 4); // spans both accounts

        var freed = store.FreeDeliveredSlots(one.Id, SlotsOf(store, one.Id).Select(s => s.Id).ToList(), "تعویض اکانت", "admin");

        var group = Assert.Single(freed);
        Assert.False(group.Ended);                    // two seats of theirs still live on the other account
        Assert.Null(store.GetOrder(order.Id)!.Units.Single().EndedAtUtc);
        Assert.Equal(2, SlotsOf(store, one.Id).Count(s => s.Status == StockItemStatus.Available));
        Assert.Equal(2, SlotsOf(store, two.Id).Count(s => s.Status == StockItemStatus.Delivered));
    }

    [Fact]
    public void Only_the_seats_named_are_taken_back()
    {
        var store = NewStore();
        var acc = Account(store, capacity: 5, username: "shared@mail.com");
        DeliveredSlotOrder(store, users: 3);
        var delivered = SlotsOf(store, acc.Id).Where(s => s.Status == StockItemStatus.Delivered).ToList();

        store.FreeDeliveredSlots(acc.Id, new[] { delivered[0].Id }, "پایان اشتراک", "admin");

        var after = SlotsOf(store, acc.Id);
        Assert.Equal(3, after.Count(s => s.Status == StockItemStatus.Available));
        Assert.Equal(2, after.Count(s => s.Status == StockItemStatus.Delivered));
    }

    [Fact]
    public void Freeing_a_seat_nobody_holds_changes_nothing()
    {
        var store = NewStore();
        var acc = Account(store, capacity: 2, username: "idle@mail.com");

        var freed = store.FreeDeliveredSlots(acc.Id, SlotsOf(store, acc.Id).Select(s => s.Id).ToList(), "تست", "admin");

        Assert.Empty(freed);
        Assert.Equal(2, SlotsOf(store, acc.Id).Count(s => s.Status == StockItemStatus.Available));
    }

    // The one-tap seat actions must stay as they were: a delivered seat is never freed by cycling statuses,
    // only by the deliberate call above, which carries a reason and tells the customer.
    [Fact]
    public void The_ordinary_seat_actions_still_cannot_touch_a_delivered_seat()
    {
        var store = NewStore();
        var acc = Account(store, capacity: 2, username: "shared@mail.com");
        DeliveredSlotOrder(store, users: 1);
        var delivered = SlotsOf(store, acc.Id).First(s => s.Status == StockItemStatus.Delivered);

        Assert.False(store.SetStockSlotStatus(acc.Id, delivered.Id, StockItemStatus.Available));
        Assert.False(store.SetStockSlotStatus(acc.Id, delivered.Id, StockItemStatus.Disabled));
        Assert.Equal(StockItemStatus.Delivered, SlotsOf(store, acc.Id).Single(s => s.Id == delivered.Id).Status);
    }

    [Fact]
    public void Deleting_an_order_hands_its_seats_back()
    {
        var store = NewStore();
        var acc = Account(store, capacity: 5, username: "shared@mail.com");
        var order = DeliveredSlotOrder(store, users: 2);

        Assert.True(store.DeleteOrder(order.Id));

        Assert.Null(store.GetOrder(order.Id));
        Assert.Equal(5, SlotsOf(store, acc.Id).Count(s => s.Status == StockItemStatus.Available));
        Assert.All(SlotsOf(store, acc.Id), s => Assert.Null(s.OrderId));
    }

    [Fact]
    public void Deleting_an_order_that_is_not_there_is_not_an_error_to_act_on()
    {
        var store = NewStore();
        Assert.False(store.DeleteOrder(99999));
    }
}
