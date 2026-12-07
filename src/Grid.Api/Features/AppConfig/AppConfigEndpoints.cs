using Grid.Api.Common;
using Grid.Api.Features.BillPayments;
using Grid.Api.Features.Marketplace;
using Microsoft.Extensions.Options;

namespace Grid.Api.Features.AppConfig;

/// <summary>Optional wording the apps show next to a feature that is switched off.</summary>
public sealed class AppConfigOptions
{
    public const string Section = "App";

    /// <summary>Replaces GRID's own "coming soon" line for home services, e.g. "Booking opens in January".</summary>
    public string? HomeServicesMessage { get; set; }

    /// <summary>Replaces GRID's own line when bill payments are paused, e.g. "Back by 6pm".</summary>
    public string? BillPaymentsMessage { get; set; }
}

/// <summary>Whether a feature is open, and what to tell people when it isn't.</summary>
public sealed record FeatureState(bool Enabled, string? Message);

/// <summary>What the GRID app should offer right now.</summary>
public sealed record AppConfigResponse(FeatureState HomeServices, FeatureState BillPayments);

/// <summary>
/// The switches the GRID app reads at launch and on resume, so features open and close
/// without a store release. Each mirrors the setting that already guards its endpoints:
/// <c>Marketplace:Enabled</c> for booking and <c>Payments:Enabled</c> for bills. The app only
/// hides what the API would refuse anyway.
/// </summary>
public static class AppConfigEndpoints
{
    public static void MapAppConfigEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/app-config", Get).WithTags("App config").AllowAnonymous();
    }

    private static EnvelopeResult<AppConfigResponse> Get(
        HttpContext http, IOptions<MarketplaceOptions> marketplace, IOptions<BillPaymentOptions> payments,
        IOptions<AppConfigOptions> app)
    {
        // A switch must take effect on the next launch, not whenever a cache expires.
        http.Response.Headers.CacheControl = "no-store";
        var text = app.Value;
        return Envelope.Ok(new AppConfigResponse(
            new FeatureState(marketplace.Value.Enabled, Clean(text.HomeServicesMessage)),
            new FeatureState(payments.Value.Enabled, Clean(text.BillPaymentsMessage))));
    }

    private static string? Clean(string? message) => string.IsNullOrWhiteSpace(message) ? null : message.Trim();
}
