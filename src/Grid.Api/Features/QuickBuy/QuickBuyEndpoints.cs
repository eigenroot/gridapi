using Grid.Api.Common;
using Grid.Api.Features.BillPayments;

namespace Grid.Api.Features.QuickBuy;

public static class QuickBuyEndpoints
{
    public static void MapQuickBuyEndpoints(this IEndpointRouteBuilder api)
    {
        var quickBuy = api.MapGroup("/quick-buy").WithTags("Quick Buy").RequireAuthorization();
        quickBuy.AddEndpointFilter(NoStore.Filter);

        quickBuy.MapGet("", async (QuickBuyService q, CancellationToken ct) => Envelope.Ok(await q.GetAsync(ct)));
        // The customer's agreement in the app: this prompts their phone to approve future debits.
        quickBuy.MapPost("/mandate", async (QuickBuyService q, CancellationToken ct) => Envelope.Ok(await q.TurnOnAsync(ct)))
            .RequireRateLimiting(BillPaymentEndpoints.RateLimitPolicy);
        quickBuy.MapPost("/mandate/verify", async (VerifyMandateRequest body, QuickBuyService q, CancellationToken ct) =>
            Envelope.Ok(await q.VerifyAsync(body, ct))).RequireRateLimiting(BillPaymentEndpoints.RateLimitPolicy);
        quickBuy.MapDelete("/mandate", async (QuickBuyService q, CancellationToken ct) => Envelope.Ok(await q.TurnOffAsync(ct)));
        quickBuy.MapPost("/requests", async (PurchaseRequest body, QuickBuyService q, CancellationToken ct) =>
            Envelope.Ok(await q.UnderstandAsync(body, ct))).RequireRateLimiting(BillPaymentEndpoints.RateLimitPolicy);
    }
}
