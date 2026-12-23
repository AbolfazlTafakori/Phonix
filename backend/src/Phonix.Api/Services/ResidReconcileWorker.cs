using Phonix.Api.Data;
using Phonix.Api.Models;

namespace Phonix.Api.Services;

// The safety net under the gateway's webhook.
//
// A confirmation can fail to arrive for reasons that have nothing to do with the payment: the site was
// restarting, a proxy dropped it, the shop's TLS certificate was briefly unhappy. The gateway retries for a
// day, but a customer who paid is not going to wait a day — so every minute this asks the gateway, for each
// payment still waiting on it, what it thinks. A payment confirmed there becomes confirmed here, through
// exactly the same single-winner path the webhook uses.
public sealed class ResidReconcileWorker : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<ResidReconcileWorker> _logger;

    public ResidReconcileWorker(IServiceProvider services, ILogger<ResidReconcileWorker> logger)
    {
        _services = services;
        _logger = logger;
    }

    // Long enough not to hammer the gateway, short enough that nobody stares at a paid order wondering.
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(60);

    // A link that was never going to be paid is not worth asking about forever; after this it is left to
    // staff, who can still approve or reject it by hand like any other payment.
    private static readonly TimeSpan StopAskingAfter = TimeSpan.FromHours(6);

    // How long a payment the gateway calls finished — expired, or cancelled at the payment page — is left
    // alone before the order behind it is let go. The gateway's word is what counts here, not our own clock,
    // but a transfer made in the last moments can still be confirmed a little afterwards, and a buyer who
    // paid must never find their order cancelled. So the deadline passes, this much more goes by, and only
    // then is the order released — with the stock put back and the buyer told why.
    private static readonly TimeSpan LetGoAfter = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await SweepAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { _logger.LogError(e, "Resid reconcile sweep failed"); }

            try { await Task.Delay(Every, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDataStore>();
        var gateway = scope.ServiceProvider.GetRequiredService<IResidGateway>();
        var mailer = scope.ServiceProvider.GetRequiredService<IUserMailer>();
        var stock = scope.ServiceProvider.GetRequiredService<IStockFulfillmentService>();
        var v2ray = scope.ServiceProvider.GetRequiredService<IV2RayFulfillmentService>();
        var wireguard = scope.ServiceProvider.GetService<IWireGuardFulfillmentService>();
        var orderBot = scope.ServiceProvider.GetRequiredService<ITelegramOrderService>();

        var settings = store.GetResidSettings();
        if (!settings.Enabled) return;

        // A gateway that accepts connections but never answers costs fifteen seconds per payment. Without a
        // ceiling one slow spell would leave a sweep running for hours, so each pass does what it can in a
        // fair share of the minute and the rest waits for the next one — they are not going anywhere.
        var until = DateTime.UtcNow.AddSeconds(45);
        var asked = 0;

        foreach (var tx in store.GetPendingGatewayTransactions("resid"))
        {
            if (ct.IsCancellationRequested) return;
            if (asked >= 100 || DateTime.UtcNow > until) break;
            if (tx.GatewayLinkId is not { Length: > 0 } linkId) continue;
            // Nothing to chase before the buyer has had a chance to pay, and nothing to chase forever.
            if (tx.GatewayExpiresAtUtc is DateTime expires && DateTime.UtcNow - expires > StopAskingAfter) continue;

            asked++;
            var live = await gateway.GetStatusAsync(linkId, ct);
            if (live is null) continue;

            var state = (live.Status ?? "").Trim().ToLowerInvariant();
            store.SetGatewayStatus(tx.Id, state.Length == 0 ? "unknown" : state);

            // Nobody paid, and the gateway says the chance has gone. Hold the order while the deadline and
            // the grace after it run out, then release it: the seats go back on sale and the buyer is told,
            // rather than being left with an order that says «در انتظار» for ever and stock nobody can buy.
            if (state is "expired" or "cancelled")
            {
                if (tx.GatewayExpiresAtUtc is not DateTime deadline || DateTime.UtcNow - deadline < LetGoAfter) continue;

                var note = state == "cancelled"
                    ? "پرداخت در درگاه لغو شد."
                    : "مهلت پرداخت در درگاه به پایان رسید و مبلغی دریافت نشد.";
                var released = store.DecideTransaction(tx.Id, TxStatus.Rejected, "درگاه پرداخت خودکار", note, "درگاه رسید");
                if (!released.Applied) continue;

                _logger.LogInformation("Resid {Code} released: {Note}", tx.Code, note);
                var closed = store.GetTransaction(tx.Id) ?? tx;
                _ = mailer.TransactionDecidedAsync(closed);
                continue;
            }

            if (state != "paid" && state != "manual_confirmed") continue;

            // The same guard the webhook has: the gateway must be confirming the figure we reserved for this
            // payment, not some other one. A mismatch is left for staff rather than settled on a guess.
            if (live.TotalRial > 0 && tx.GatewayAmountRial > 0 && live.TotalRial != tx.GatewayAmountRial)
            {
                _logger.LogError("Resid reports {Paid:N0} rial paid for {Code}, but {Want:N0} rial was reserved; leaving it for staff.",
                    live.TotalRial, tx.Code, tx.GatewayAmountRial);
                continue;
            }

            var decision = store.DecideTransaction(tx.Id, TxStatus.Approved, "درگاه پرداخت خودکار (پیگیری)", null, "درگاه رسید");
            if (!decision.Applied) continue;

            _logger.LogInformation("Resid reconcile confirmed {Code}: the webhook never reached us", tx.Code);
            var fresh = store.GetTransaction(tx.Id) ?? tx;
            _ = mailer.TransactionDecidedAsync(fresh);

            // A payment found this way is as paid as one the webhook brought, so it is fulfilled the same.
            PaidOrderFulfillment.Run(fresh, stock, v2ray, wireguard, orderBot);
        }
    }
}
