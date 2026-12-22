using Phonix.Api.Data;
using Phonix.Api.Models;
using Xunit;

namespace Phonix.Api.Tests;

// A code limited to a product can be narrowed further to ONE of that product's plans. Until now a code filed
// against a product covered every plan it had, which is fine for a shop-wide promotion and wrong for one
// meant to move a single plan. A product left without a pick keeps covering all of its plans, which is how
// every code filed before this existed goes on behaving.
public class DiscountPlanRuleTests
{
    private static readonly DateTime Now = new(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc);

    private static DiscountCode Code(long percent, int productId, int? planId = null)
    {
        var dc = new DiscountCode
        {
            Id = 1, Code = "PLANONLY", Type = DiscountType.Percent, Value = percent, IsActive = true,
            ProductIds = new List<int> { productId },
        };
        if (planId is int p) dc.PlanPicks.Add(new DiscountPlanPick { ProductId = productId, PlanId = p });
        return dc;
    }

    [Fact]
    public void The_discount_comes_off_the_chosen_plan_alone()
    {
        var basket = new List<DiscountLine> { new(1, 300_000, 2), new(1, 200_000, 3) };

        var result = DiscountRules.Resolve(Code(10, productId: 1, planId: 2), basket, Now);

        Assert.Null(result.Error);
        Assert.Equal(30_000, result.Amount); // 10% of the plan-2 line only, not of the product's 500,000
    }

    [Fact]
    public void A_basket_holding_only_the_products_other_plans_is_refused_and_says_why()
    {
        var basket = new List<DiscountLine> { new(1, 400_000, 3) };

        var result = DiscountRules.Resolve(Code(10, productId: 1, planId: 2), basket, Now);

        Assert.Equal(0, result.Amount);
        Assert.Contains("پلن", result.Error);
    }

    [Fact]
    public void A_product_with_no_pick_still_covers_every_one_of_its_plans()
    {
        var basket = new List<DiscountLine> { new(1, 300_000, 2), new(1, 200_000, 3) };

        var result = DiscountRules.Resolve(Code(10, productId: 1), basket, Now);

        Assert.Equal(50_000, result.Amount);
    }

    // The storefront can send a line with no plan at all (a product bought without one). A code pinned to a
    // plan must not treat "no plan" as a match.
    [Fact]
    public void A_line_with_no_plan_never_satisfies_a_plan_pick()
    {
        var basket = new List<DiscountLine> { new(1, 300_000) };

        Assert.Equal(0, DiscountRules.Resolve(Code(10, productId: 1, planId: 2), basket, Now).Amount);
        Assert.Equal(30_000, DiscountRules.Resolve(Code(10, productId: 1), basket, Now).Amount);
    }

    [Fact]
    public void A_pick_on_one_product_leaves_another_products_plans_alone()
    {
        var dc = Code(10, productId: 1, planId: 2);
        dc.ProductIds.Add(5);                                  // listed, never narrowed
        var basket = new List<DiscountLine> { new(1, 100_000, 3), new(5, 200_000, 9) };

        var result = DiscountRules.Resolve(dc, basket, Now);

        Assert.Equal(20_000, result.Amount);                   // product 5's line only
    }
}

// What the order records, and what a refund gives back. A code that lowered one plan of a product must not
// have its discount spread over the same product's other plans when an account is cancelled.
public class DiscountPlanRefundTests
{
    private static Order Order(long discount, params (int productId, int planId, long price)[] lines)
    {
        var order = new Order
        {
            Subtotal = lines.Sum(l => l.price),
            DiscountAmount = discount,
            DiscountProductIds = new List<int> { 1 },
            DiscountPlanPicks = new List<DiscountPlanPick> { new() { ProductId = 1, PlanId = 2 } },
        };
        foreach (var (productId, planId, price) in lines)
        {
            order.Items.Add(new OrderItem
            {
                ProductId = productId, PlanId = planId, Plan = $"p{planId}", Quantity = 1, UnitPrice = price,
            });
            order.Units.Add(new OrderUnit
            {
                Id = order.Units.Count + 1, ProductId = productId, PlanId = planId, Plan = $"p{planId}",
            });
        }
        return order;
    }

    [Fact]
    public void The_account_on_the_discounted_plan_refunds_what_it_actually_paid()
    {
        var order = Order(30_000, (1, 2, 300_000), (1, 3, 200_000));

        var discounted = OrderRules.UnitRefundAmount(order, order.Units[0]);
        var fullPrice = OrderRules.UnitRefundAmount(order, order.Units[1]);

        Assert.Equal(270_000, discounted);   // its own 300,000 less the whole 30,000 it carried
        Assert.Equal(200_000, fullPrice);    // the other plan never saw the code
    }
}

// The whole way through: a code saved for one plan, then a real purchase of that plan and of another one.
// Seed reference: product 1 = Netflix, user 5 = reza.
public class DiscountPlanPurchaseTests
{
    private static int PlanId(IDataStore store, int months)
    {
        var product = store.GetProduct(1)!;
        product.Plans.Clear();
        product.Plans.Add(new ProductPlan { Type = "اشتراکی", Months = 1, Price = 100_000, IsActive = true, UserCount = 1 });
        product.Plans.Add(new ProductPlan { Type = "اشتراکی", Months = 6, Price = 300_000, IsActive = true, UserCount = 1 });
        store.UpdateProduct(product);
        return store.GetProduct(1)!.Plans.Single(p => p.Months == months).Id;
    }

    [Fact]
    public void A_code_pinned_to_one_plan_prices_a_real_order_of_that_plan_only()
    {
        var store = TestStore.Create();
        var sixMonths = PlanId(store, 6);
        var oneMonth = PlanId(store, 1);
        store.AddDiscountCode(new DiscountCode
        {
            Code = "SIXONLY", Type = DiscountType.Percent, Value = 10, IsActive = true,
            ProductIds = new List<int> { 1 },
            PlanPicks = new List<DiscountPlanPick> { new() { ProductId = 1, PlanId = sixMonths } },
        });

        var taken = store.PlaceOrder(store.GetUser(5)!, new[] { (1, 1, (int?)sixMonths) }, "wallet", fromWallet: true, discountCode: "SIXONLY");
        Assert.Null(taken.Error);
        Assert.True(taken.Order!.DiscountAmount > 0);
        // The order remembers the narrowing, so a refund later can tell the plans apart.
        Assert.Contains(taken.Order.DiscountPlanPicks, p => p.ProductId == 1 && p.PlanId == sixMonths);

        var refused = store.PlaceOrder(store.GetUser(5)!, new[] { (1, 1, (int?)oneMonth) }, "wallet", fromWallet: true, discountCode: "SIXONLY");
        Assert.NotNull(refused.Error);
        Assert.Contains("پلن", refused.Error);
    }
}
