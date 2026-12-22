namespace Phonix.Api.Models;

public enum DiscountType
{
    Percent,
    Fixed,
}

public class DiscountCode
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public DiscountType Type { get; set; } = DiscountType.Percent;
    public long Value { get; set; }          // percent (0-100) when Percent, otherwise a fixed Toman amount
    public long MinOrder { get; set; }       // minimum order subtotal required to use the code
    public long MaxDiscount { get; set; }    // cap for percent discounts (0 = no cap)
    public int UsageLimit { get; set; }      // total allowed uses (0 = unlimited)
    public int UsedCount { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime? ExpiresAt { get; set; }  // UTC; null = never expires

    // The products this code works on. Empty = every product, which is how every code filed before this
    // existed keeps behaving. When set, only those lines of the basket are discounted: a percentage is taken
    // of their total alone, a fixed amount never exceeds it, and MinOrder is measured against it too — so
    // padding the basket with other products can neither unlock the code nor enlarge the discount.
    public List<int> ProductIds { get; set; } = new();

    // Narrows some of those products to ONE of their plans. A product listed in ProductIds with no pick here
    // keeps working on all of its plans — which is every code filed before this existed. A product with a
    // pick is discounted only when the buyer chose that plan; its other plans pay full price, and if the
    // basket holds nothing else the code is refused rather than quietly applied to the wrong plan.
    public List<DiscountPlanPick> PlanPicks { get; set; } = new();
}

// One product of a code narrowed to a single plan. PlanId is a product's own plan number (ProductPlan.Id,
// which is positional within the product — see NumberPlans), so it only means anything next to ProductId.
// Reordering or deleting a product's plans renumbers them, so a pick can come to mean the neighbouring plan;
// the panel renders each pick's current plan name from the live product for exactly that reason, and the
// discount form drops a pick whose product or plan no longer exists when the code is saved.
public class DiscountPlanPick
{
    public int ProductId { get; set; }
    public int PlanId { get; set; }
}
