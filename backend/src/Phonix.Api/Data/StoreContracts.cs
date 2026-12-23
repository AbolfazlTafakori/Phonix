using Phonix.Api.Admin;
using Phonix.Api.Models;

namespace Phonix.Api.Data;

// The result and argument types IDataStore speaks in. They used to be scattered through the JSON store's
// partials, which made them look like that store's own types; they are the store CONTRACT, so they live in one
// place beside the interface and outlived the implementation that happened to declare them.

// A store operation that either produced a thing or explains, in the customer's language, why it could not.
public record StaffResult(AppUser? User, string? Error);
public record AddCardResult(BankCard? Card, string? Error);
public record DiscountResult(DiscountCode? Code, long Amount, string? Error);
// One basket line as a discount code sees it: which product, which of its plans the buyer chose, and what
// the line costs in total. PlanId is null for a product bought without a plan.
public record DiscountLine(int ProductId, long LineTotal, int? PlanId = null);
public record WithdrawalResult(Transaction? Tx, string? Error);
public record PlaceOrderResult(Order? Order, string? Error);
// SettledPayment: the order's still-pending receipt, when this action settled it too (approved with the order,
// or closed with a cancellation) — so the caller can update the receipt's message in the Telegram group.
public record OrderActionResult(Order? Order, string? Error, Transaction? SettledPayment = null);

// What the customer supplied for ONE account of an order line at checkout, and for the line as a whole.
public record OrderUnitInfo(List<OrderInputValue> Inputs, string? Note);
// `RenewToken`, when set, marks the line as extending a V2Ray config the buyer already holds rather than
// buying a new one. It is validated before it gets here (see OrdersController.ResolveRenewal), so the store
// only has to carry it onto the unit fulfilment will read it from.
public record OrderLineInfo(IReadOnlyList<OrderUnitInfo>? Units, string? RenewToken = null);

// A staff decision on something that waits for one (a receipt, a bank card, identity documents). Item is null
// when it doesn't exist; Applied is false when it was already decided — by the panel or a bot — and Item then
// shows that earlier decision, which stands.
public sealed record Decision<T>(T? Item, bool Applied) where T : class;

// A purchase made inside the customer Telegram bot: the receipt photo it sent (a protected receipts id), the
// tracking number it may have written under it, and how the payer shows on the receipt for staff.
public record BotCheckout(string ReceiptId, string? TrackingNumber, string PayerName);

// The out-of-band part of a partly-paid order: the card the buyer sent money to and the proof they attached.
// Gateway: the buyer is paying the remainder through the automatic card-to-card gateway, so there is no
// receipt, tracking number or payment date to give — they have not transferred anything yet. The payment is
// filed waiting, a link is reserved for it, and the gateway confirms it from the bank's own message.
public record RemainderPayment(int? CardId, string? ReceiptUrl, string? TrackingNumber, string? PaymentDate,
    string? Description, bool Gateway = false);

// One subscription coming up for renewal, as the reminder worker needs it.
public sealed record RenewalReminder(int UserId, string Email, string OrderCode, string ExpiresFa);

// One provisioned V2Ray account flattened out of its order, which is all the monitor needs to pair it with
// what the panel reports and decide whether it is due a warning or due to be cleared away.
public sealed record V2RayServiceRef(
    int OrderId, int UnitId, string OrderCode, int UserId,
    int PanelId, string Email, string Token,
    DateTime? ExpiresAtUtc, long VolumeGb,
    bool ExpiryWarned, bool VolumeWarned);

// Who to tell, once a warning or a removal has actually been claimed. Null is returned instead when another
// pass (or another server in the cluster) got there first, which is what makes each message go out once.
public sealed record V2RayNotifyTarget(int UserId, string Email, string OrderCode, string Token);

// The WireGuard sibling of V2RayServiceRef: the panel asks about a customer by ClientId, not by name.
public sealed record WireGuardServiceRef(
    int OrderId, int UnitId, string OrderCode, int UserId,
    int PanelId, int ClientId, string Name, string Token,
    DateTime? ExpiresAtUtc, long VolumeGb,
    bool ExpiryWarned, bool VolumeWarned);

// Live "needs attention" counters for the admin sidebar badges.
public sealed record AdminBadgeCounts(
    int PendingOrders,
    int PreparingOrders,
    int PendingTransactions,
    int OpenTickets,
    int PendingKyc,
    int PendingCards,
    int PendingComments,
    int UnreadChats,
    int PendingSeatInfo)
{
    public int For(AdminBadge badge) => badge switch
    {
        AdminBadge.PendingOrders       => PendingOrders,
        AdminBadge.PreparingOrders     => PreparingOrders,
        AdminBadge.PendingTransactions => PendingTransactions,
        AdminBadge.OpenTickets         => OpenTickets,
        AdminBadge.PendingKyc          => PendingKyc,
        AdminBadge.PendingCards        => PendingCards,
        AdminBadge.PendingComments     => PendingComments,
        AdminBadge.UnreadChats         => UnreadChats,
        AdminBadge.PendingSeatInfo     => PendingSeatInfo,
        _ => 0,
    };
}

// What one order unit lost when staff freed its seats, so the caller can tell that customer why. One entry
// per affected unit, however many of its seats were on the account being freed. Ended says the unit holds no
// seat anywhere any more — a unit split across accounts is only over once its last seat is gone.
public sealed record FreedSeats(int OrderId, string OrderCode, int UserId, int UnitId, string ProductName,
    IReadOnlyList<string> Labels, bool Ended);
