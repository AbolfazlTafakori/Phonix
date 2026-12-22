using Phonix.Api.Models;

namespace Phonix.Api.Data;

// Order money rules that don't depend on how an order is stored. Keeping them here means the refund a buyer
// sees is computed one way, whichever store is behind it.
public static class OrderRules
{
    // What a buyer gets back when ONE account of an order is cancelled: everything they were actually charged
    // for it — its price, less its slice of the order discount, plus its slice of the VAT and gateway fee.
    // Including tax and fee matters: they were levied on the whole order, so the share belonging to something
    // never delivered is not the shop's to keep. Every slice is proportional to the unit's price within the
    // order, which is also what makes the sum of the parts add back up to the order total.
    public static long UnitRefundAmount(Order order, OrderUnit unit)
    {
        // EVERY line for this product+plan, not just the first. A basket may carry the same product on two
        // separate lines (the API accepts it, and an unmerged cart produces it). Reading the quantity off one
        // line while counting the units of all of them made each account refund a fraction of its own price.
        var lines = order.Items
            .Where(i => i.ProductId == unit.ProductId && (i.Plan ?? "") == (unit.Plan ?? ""))
            .ToList();
        if (lines.Count == 0) return 0;
        var chargedForProduct = lines.Sum(i => i.UnitPrice * (long)i.Quantity);
        // A line normally fans out into Quantity units (one unit = one UnitPrice), but a slot-fulfilled line
        // is a SINGLE unit covering the whole quantity — its refund is the line's share, not one seat's.
        var unitsOfLine = Math.Max(1, order.Units.Count(u =>
            u.ProductId == unit.ProductId && (u.Plan ?? "") == (unit.Plan ?? "")));
        var price = (long)Math.Round((double)chargedForProduct / unitsOfLine, MidpointRounding.AwayFromZero);
        if (order.Subtotal <= 0) return price;

        long Share(long total, long of) => total <= 0 || of <= 0
            ? 0
            : (long)Math.Round(total * (double)price / of, MidpointRounding.AwayFromZero);

        // A code limited to some products lowered only those lines: its discount comes back out of them alone,
        // and an account it never touched is refunded its full price.
        var limited = order.DiscountProductIds is { Count: > 0 };
        var discountShare = !limited
            ? Share(order.DiscountAmount, order.Subtotal)
            : DiscountCovered(order, unit.ProductId, unit.PlanId)
                ? Share(order.DiscountAmount, order.Items
                    .Where(i => DiscountCovered(order, i.ProductId, i.PlanId))
                    .Sum(i => i.UnitPrice * (long)i.Quantity))
                : 0;
        var net = Math.Max(0, price - discountShare);
        // VAT was charged on the discounted total; it comes back in proportion to what is actually refunded.
        var goods = order.Subtotal - order.DiscountAmount;
        var vatShare = goods > 0 ? (long)Math.Round(order.VatAmount * (double)net / goods, MidpointRounding.AwayFromZero) : 0;
        return net + vatShare + Share(order.FeeAmount, order.Subtotal);
    }

    // Which lines of a restricted code's order the discount actually came off — the same test the checkout
    // applied, read from what the order recorded rather than from the code, which may have been edited since.
    private static bool DiscountCovered(Order order, int productId, int? planId)
    {
        if (!order.DiscountProductIds.Contains(productId)) return false;
        var pick = order.DiscountPlanPicks?.FirstOrDefault(p => p.ProductId == productId);
        return pick is null || (planId is int chosen && chosen == pick.PlanId);
    }

    // What is still owed back to stock for a line: the portion of its quantity that is still genuinely
    // outstanding. A delivered account keeps its stock spent; a REJECTED account already had its stock (or
    // V2Ray slot) restored at the moment it was rejected (see RejectUnit) — counting it here too would
    // restore the same seat's stock twice.
    public static long UndeliveredQuantity(Order order, OrderItem line)
    {
        var lineUnits = order.Units.Where(u => u.ProductId == line.ProductId && (u.Plan ?? "") == (line.Plan ?? "")).ToList();
        if (lineUnits.Count == 0) return line.Quantity;
        return (long)line.Quantity * lineUnits.Count(u => !u.Delivered && !u.Rejected) / lineUnits.Count;
    }

    // The order-level delivery text, stitched from every delivered account in order. A single-account order
    // reads as one block; a multi-account one labels each.
    public static string AggregateDeliveryContent(Order o) =>
        string.Join("\n\n", o.Units.Where(u => u.Delivered).OrderBy(u => u.UnitIndex)
            .Select(u => o.Units.Count > 1 ? $"اکانت {u.UnitIndex}:\n{u.DeliveryContent}" : u.DeliveryContent));
}
