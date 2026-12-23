using Phonix.Api.Models;

namespace Phonix.Api.Services;

// What has to happen the moment an order's payment is confirmed, wherever the confirmation came from.
//
// The site's own approval path has done this for a long time (FinanceControllers.Decide): the stock pool
// serves what it can there and then, V2Ray and WireGuard services go and build themselves on their panels,
// and the orders group is told. The gateway confirms payments too — on its webhook and in the sweep that
// catches a webhook that never arrived — and those are no different: the customer has paid, and a product
// the pool can serve should be in their hands within the second, not when someone next opens the panel.
//
// It lives here, in one place, so the gateway and the site cannot drift apart. The order inside matters:
// delivery first, the announcement after, so the group is told about accounts that are already served and
// has nothing left to decide on them.
public static class PaidOrderFulfillment
{
    public static void Run(Transaction tx, IStockFulfillmentService stock, IV2RayFulfillmentService v2ray,
        IWireGuardFulfillmentService? wireguard, ITelegramOrderService orderBot)
    {
        // Never throws: it logs its own refusals, because a payment that has landed must not be undone by a
        // pool that happens to be empty.
        stock.AutoDeliverForTransaction(tx);

        // Not awaited, and for the same reason the site does not await them: these talk to panels over the
        // network, and a confirmed payment must not hang on a server that is slow. Neither throws.
        _ = v2ray.ProvisionForTransactionAsync(tx);
        if (wireguard is not null) _ = wireguard.ProvisionForTransactionAsync(tx);

        // Posts what is left for a person, and a plain «تحویل خودکار» notice for what was already served.
        // Its own claim keeps a second confirmation from posting the same order twice.
        _ = orderBot.AnnounceApprovedOrderAsync(tx);
    }
}
