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

        var settings = store.GetResidSettings();
        if (!settings.Enabled) return;

        foreach (var tx in store.GetPendingGatewayTransactions("resid"))
        {
            if (ct.IsCancellationRequested) return;
            if (tx.GatewayLinkId is not { Length: > 0 } linkId) continue;
            // Nothing to chase before the buyer has had a chance to pay, and nothing to chase forever.
            if (tx.GatewayExpiresAtUtc is DateTime expires && DateTime.UtcNow - expires > StopAskingAfter) continue;

            var live = await gateway.GetStatusAsync(linkId, ct);
            if (live is null) continue;

            var state = (live.Status ?? "").Trim().ToLowerInvariant();
            store.SetGatewayStatus(tx.Id, state.Length == 0 ? "unknown" : state);
            if (state != "paid" && state != "manual_confirmed") continue;

            var decision = store.DecideTransaction(tx.Id, TxStatus.Approved, "درگاه پرداخت خودکار (پیگیری)", null, "درگاه رسید");
            if (!decision.Applied) continue;

            _logger.LogInformation("Resid reconcile confirmed {Code}: the webhook never reached us", tx.Code);
            var fresh = store.GetTransactions().FirstOrDefault(t => t.Id == tx.Id) ?? tx;
            _ = mailer.TransactionDecidedAsync(fresh);
        }
    }
}
