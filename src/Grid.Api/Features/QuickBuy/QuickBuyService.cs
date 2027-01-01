using System.Globalization;
using System.Text.RegularExpressions;
using Grid.Api.Common;
using Grid.Api.Features.BillPayments;
using Grid.Api.Features.Consumers;
using Microsoft.Extensions.Options;

namespace Grid.Api.Features.QuickBuy;

public enum QuickBuyState { Off, Pending, Failed, On }

public sealed record ApprovalResponse(string? Method, string? CodePrefix, bool CanRetry, DateTimeOffset RequestedAt);

/// <summary>
/// <c>available</c> says whether to offer Quick Buy. It can be false while <c>state</c> is <c>On</c>
/// (GRID paused it), when the customer can still turn it off.
/// </summary>
public sealed record QuickBuyResponse(bool Available, QuickBuyState State, ApprovalResponse? Approval, string Channel, string MaskedPhone,
    MoneyDto MaxPerPurchase, MoneyDto MaxPerDay, MoneyDto RemainingToday, decimal ChargePercent);

public sealed record VerifyMandateRequest(string? Code);
public sealed record PurchaseRequest(string? Text);

public enum PurchaseStatus { Ready, NeedsAmount, ChooseBundle, Unsupported }

/// <summary>
/// What to show next: a card to confirm (<c>Ready</c>), an amount to fill in, bundles to pick from,
/// or a <c>message</c> saying why not. Nothing is stored or charged; buying is a normal
/// <c>POST /orders</c> with <c>directDebit</c>.
/// </summary>
public sealed record PurchaseResponse(PurchaseStatus Status, string? Message = null, string? ProductCode = null, string? AccountNumber = null,
    MoneyDto? Amount = null, BundleResponse? Bundle = null, IReadOnlyList<BundleResponse>? Bundles = null, MoneyDto? MaxAmount = null);

/// <summary>The customer side of Quick Buy: where it stands, and what a typed request means.</summary>
public sealed partial class QuickBuyService(CurrentConsumer current, MandateService mandates, OrderService orders, IPurchaseParser parser,
    IOptions<QuickBuyOptions> options, IOptions<BillPaymentOptions> payments)
{
    private const int MaxTextLength = 200, MaxChoices = 5;
    private const string DidntCatch = "We didn't catch that. Try \"GHS 5 airtime\" or \"1GB data\".";
    private const string OwnNumberOnly = "Quick Buy only tops up your own number for now. Use Airtime or Data to buy for someone else.";

    public async Task<QuickBuyResponse> GetAsync(CancellationToken ct) => await DescribeAsync(await current.LoadAsync(ct), ct);

    public async Task<QuickBuyResponse> TurnOnAsync(CancellationToken ct)
    {
        var consumer = await current.LoadAsync(ct);
        await mandates.StartAsync(consumer, ct);
        return await DescribeAsync(consumer, CancellationToken.None);
    }

    public async Task<QuickBuyResponse> VerifyAsync(VerifyMandateRequest request, CancellationToken ct)
    {
        var consumer = await current.LoadAsync(ct);
        await mandates.VerifyAsync(consumer, request.Code?.Trim(), ct);
        return await DescribeAsync(consumer, CancellationToken.None);
    }

    public async Task<QuickBuyResponse> TurnOffAsync(CancellationToken ct)
    {
        var consumer = await current.LoadAsync(ct);
        await mandates.CancelAsync(consumer.Id, ct);
        return await DescribeAsync(consumer, CancellationToken.None);
    }

    private async Task<QuickBuyResponse> DescribeAsync(Consumer consumer, CancellationToken ct)
    {
        var m = await mandates.FindAsync(consumer.Id, ct);
        var state = m?.State switch
        {
            MandateState.Approved when m.Phone == consumer.PhoneNumber => QuickBuyState.On,
            MandateState.Submitting or MandateState.Pending => QuickBuyState.Pending,
            MandateState.Failed => QuickBuyState.Failed,
            _ => QuickBuyState.Off,
        };
        return new(mandates.IsAvailable(consumer), state,
            state == QuickBuyState.Pending ? new(m!.Verification, m.OtpPrefix, mandates.CanRetry(m), m.RequestedAt) : null,
            m?.Channel ?? MandateService.WalletOf(consumer.PhoneNumber)?.Code ?? "", PhoneNumbers.Mask(consumer.PhoneNumber),
            MoneyDto.From(options.Value.MaxPerPurchase), MoneyDto.From(options.Value.MaxPerDay),
            MoneyDto.From(await mandates.RemainingTodayAsync(consumer.Id, ct)), payments.Value.ChargePercent);
    }

    // ---- Requests ----

    public async Task<PurchaseResponse> UnderstandAsync(PurchaseRequest request, CancellationToken ct)
    {
        var v = new Validator();
        var text = v.Required("text", request.Text, MaxTextLength, "Your request");
        v.ThrowIfInvalid();
        var consumer = await current.LoadAsync(ct);
        mandates.RequireAvailable(consumer);
        if (await mandates.FindAsync(consumer.Id, ct) is not { State: MandateState.Approved } mandate)
            throw Errors.Conflict("quick_buy.not_on", "Turn on Quick Buy first.");

        // No phone number leaves GRID, and another person's settles the matter here.
        var (safe, otherNumber) = HideNumbers(text, consumer.PhoneNumber);
        if (otherNumber) return No(OwnNumberOnly);

        var wanted = await parser.ParseAsync(safe, ct);
        if (wanted is null) return No(DidntCatch);
        if (wanted.Kind == PurchaseKind.Other)
            return No("Quick Buy does one airtime or data purchase at a time. Try \"GHS 5 airtime\" or \"1GB data\".");
        if (wanted.ForSomeoneElse) return No(OwnNumberOnly);

        var remaining = await mandates.RemainingTodayAsync(consumer.Id, ct);
        var least = payments.Value.MinAmount;
        if (remaining < least) return No(mandates.DailyLimitMessage(remaining));
        var most = Math.Min(options.Value.MaxPerPurchase, remaining);
        // Only ever offer what the order itself would accept.
        if (wanted.AmountGhs is { } amount)
        {
            if (amount <= 0 || decimal.Round(amount, 2) != amount) return No(DidntCatch);
            if (amount > options.Value.MaxPerPurchase)
                return No($"Quick Buy covers up to {MandateService.Ghs(options.Value.MaxPerPurchase)} at a time. Use Airtime or Data for more.");
            if (amount > remaining) return No(mandates.DailyLimitMessage(remaining));
        }

        var type = wanted.Kind == PurchaseKind.Airtime ? UtilityAccounts.UtilityType.Airtime : UtilityAccounts.UtilityType.DataBundle;
        var network = Integrations.Hubtel.HubtelPayments.Channels.First(c => c.Code == mandate.Channel).Network;
        var product = BillProducts.All.First(p => p.Type == type && p.Network == network);
        return wanted.Kind == PurchaseKind.Airtime
            ? Airtime(product, consumer.PhoneNumber, wanted.AmountGhs, least, most)
            : await DataAsync(product, consumer.PhoneNumber, wanted, most, ct);
    }

    private static PurchaseResponse Airtime(BillProduct product, string phone, decimal? amount, decimal least, decimal most)
    {
        if (amount is not { } price) return new(PurchaseStatus.NeedsAmount, null, product.Code, phone, MaxAmount: MoneyDto.From(most));
        return price < least
            ? No($"The smallest airtime purchase is {MandateService.Ghs(least)}.")
            : new(PurchaseStatus.Ready, null, product.Code, phone, MoneyDto.From(price), MaxAmount: MoneyDto.From(most));
    }

    private async Task<PurchaseResponse> DataAsync(BillProduct product, string phone, ParsedPurchase wanted, decimal most, CancellationToken ct)
    {
        var offered = (await orders.LookupAsync(new(product.Code), ct)).Bundles
            .Select(b => (Bundle: b, Price: b.Amount.Parse(), Size: DataSizes.Find(b.Label) ?? DataSizes.Find(b.Value)))
            .Where(b => b.Price <= most).ToList();
        if (offered.Count == 0) return No($"No bundles cost {MandateService.Ghs(most)} or less right now. Use Data to see them all.");

        var exact = offered.Where(b => (wanted.AmountGhs is null || b.Price == wanted.AmountGhs)
            && (wanted.DataMegabytes is null || b.Size == wanted.DataMegabytes)).ToList();
        var specific = wanted.AmountGhs is not null || wanted.DataMegabytes is not null;
        if (specific && exact.Count == 1)
            return new(PurchaseStatus.Ready, null, product.Code, phone, exact[0].Bundle.Amount, exact[0].Bundle, MaxAmount: MoneyDto.From(most));

        var choices = specific && exact.Count > 0 ? exact.OrderBy(b => b.Price) : offered
            .OrderBy(b => wanted.DataMegabytes is { } size ? (b.Size is { } s ? Math.Abs(s - size) : decimal.MaxValue) : 0)
            .ThenBy(b => wanted.AmountGhs is { } price ? Math.Abs(b.Price - price) : b.Price);
        return new(PurchaseStatus.ChooseBundle, specific && exact.Count == 0 ? "There's no exact match. These are the closest." : "Choose a bundle.",
            product.Code, phone, Bundles: choices.Take(MaxChoices).Select(b => b.Bundle).ToList(), MaxAmount: MoneyDto.From(most));
    }

    private static PurchaseResponse No(string message) => new(PurchaseStatus.Unsupported, message);

    /// <summary>Takes phone numbers out of a request, and says whether one isn't the customer's.</summary>
    internal static (string Text, bool OtherNumber) HideNumbers(string text, string own)
    {
        var other = false;
        var safe = LongNumber().Replace(text, match =>
        {
            if (PhoneNumbers.TryNormalize(match.Value, out var phone) && phone == own) return "my number";
            other = true;
            return "another number";
        });
        return (safe, other);
    }

    /// <summary>Nine or more digits, spaced or not: a phone number, and never a price Quick Buy allows.</summary>
    [GeneratedRegex(@"\+?\d(?:[ \-.()]{0,2}\d){8,}")]
    private static partial Regex LongNumber();
}

/// <summary>Reads the size out of a bundle's name, in megabytes.</summary>
public static partial class DataSizes
{
    public const int MegabytesPerGigabyte = 1024;

    public static decimal? Find(string? label)
    {
        if (label is null) return null;
        var match = Size().Match(label);
        if (!match.Success || !decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var size))
            return null;
        return match.Groups[2].Value.ToUpperInvariant() switch
        {
            "KB" => size / 1024, "GB" => size * MegabytesPerGigabyte, "TB" => size * MegabytesPerGigabyte * MegabytesPerGigabyte, _ => size,
        };
    }

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s?(KB|MB|GB|TB)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Size();
}
