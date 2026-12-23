namespace Phonix.Api.Models;

// Resid (رسید) is the shop's own card-to-card confirmation gateway: the buyer transfers an amount made
// unique to the Rial, the bank's SMS reaches the gateway's phone, and the gateway tells us the moment it
// matches. It does not replace the manual receipt path — it sits beside it as another payment method, so a
// gateway outage costs the shop nothing but the automation.
public class ResidSettings
{
    public bool Enabled { get; set; }

    // Where the gateway's API lives, e.g. https://pay.example.ir — everything before /v1.
    public string BaseUrl { get; set; } = "";

    // Merchant key pair from the gateway's panel (Merchants → API Keys). The secret and the webhook secret
    // are encrypted at rest like every other credential the panel holds, and never leave the server.
    public string ApiId { get; set; } = "";
    public string ApiSecret { get; set; } = "";
    public string WebhookSecret { get; set; } = "";

    // Which payment method on the checkout page IS this gateway. Picking a method is how the buyer chooses
    // to pay through it, so the shop keeps one row for it like any other method (its fee, its sort order,
    // its title) and this just says which one.
    public int PaymentMethodId { get; set; }

    public bool ForOrders { get; set; } = true;
    public bool ForWallet { get; set; } = true;

    // How long a payment link stays payable. The gateway allows 60..3600 seconds.
    public int TtlSeconds { get; set; } = 900;

    // A ceiling, in Toman, on what this gateway may confirm by itself; above it the payment is still filed
    // but waits for a person. 0 means no ceiling of ours (the gateway's own plan limit still applies).
    public long MaxAutoAmount { get; set; }
}

// What the gateway answers with when a payment link is reserved: where to send the buyer, and the exact
// Rial figure it will be watching for.
public sealed record ResidLink(string Id, string Url, long TotalRial, DateTime? ExpiresAtUtc, string? MaskedCard);

// Where a link stands, as the gateway sees it.
public sealed record ResidStatus(string Id, string Status, long TotalRial, DateTime? PaidAtUtc, string? OrderRef);
