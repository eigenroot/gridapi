using System.Globalization;
using Grid.Api.Data;
using Grid.Api.Integrations.Sms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Grid.Api.Features.BillPayments;

/// <summary>
/// Texts sent once an order is fulfilled: one to the payer, and one to whoever received airtime or
/// data bought for a number other than the payer's. Sent at most once per order; the
/// <see cref="SentEvent"/> row in the order's history is the record.
/// </summary>
public sealed class FulfilmentTexts(GridDbContext db, SmsRouter sms, IOptions<BillPaymentOptions> options)
{
    public const string SentEvent = "FulfilmentSmsSent";
    public const string PayerPurpose = "OrderFulfilled";
    public const string RecipientPurpose = "TopUpReceived";

    public async Task SendAsync(Guid orderId, CancellationToken ct)
    {
        if (!options.Value.FulfilmentSms) return;
        if (await db.OrderEvents.AnyAsync(e => e.OrderId == orderId && e.Kind == SentEvent, ct)) return;
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, ct);
        if (order.Status != OrderStatus.Completed) return;
        var firstName = await db.Consumers.AsNoTracking().Where(c => c.Id == order.ConsumerId).Select(c => c.FirstName).SingleOrDefaultAsync(ct);

        var results = new List<string>();
        foreach (var message in Compose(order, BillProducts.Require(order.ProductCode), firstName))
        {
            var result = await sms.SendAsync(message, ct);
            results.Add($"{message.Purpose}:{(result.Accepted ? "accepted" : result.ErrorCode ?? "failed")}");
        }
        db.OrderEvents.Add(new OrderEvent { OrderId = order.Id, Kind = SentEvent, Detail = string.Join(' ', results) });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The texts for a fulfilled order. Plain GSM characters only, so each fits one SMS.</summary>
    public static IReadOnlyList<SmsMessage> Compose(Order order, BillProduct product, string? payerFirstName)
    {
        var amount = "GHS " + order.Principal.ToString("0.00", CultureInfo.InvariantCulture);
        var reference = OrderViews.Reference(order);
        if (!product.PhoneDestination)
            return [new(order.PayerPhone, $"GRID: Your {amount} {product.Name} payment for {order.AccountNumber} is complete. Ref {reference}.", PayerPurpose)];

        if (order.Destination == order.PayerPhone)
            return [new(order.PayerPhone, $"GRID: {amount} of {product.Name} is now on your number. Ref {reference}.", PayerPurpose)];

        var payer = Local(order.PayerPhone);
        var from = Gsm(payerFirstName) is { Length: > 0 } name ? $"{name} ({payer})" : payer;
        return
        [
            new(order.PayerPhone, $"GRID: {amount} of {product.Name} sent to {Local(order.Destination)}. Ref {reference}.", PayerPurpose),
            new(order.Destination, $"{from} sent you {amount} of {product.Name} with GRID.", RecipientPurpose),
        ];
    }

    /// <summary><c>233244000111</c> → <c>0244000111</c>, the way people write their numbers.</summary>
    private static string Local(string phone) => phone.Length == 12 && phone.StartsWith("233", StringComparison.Ordinal) ? "0" + phone[3..] : phone;

    /// <summary>
    /// The name as typed, cut to 20 characters, or empty if it holds anything outside basic Latin
    /// letters (which would force the whole text into the shorter Unicode SMS format).
    /// </summary>
    private static string Gsm(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Any(c => !(char.IsAsciiLetter(c) || c is ' ' or '-' or '\'' or '.'))) return "";
        return trimmed.Length <= 20 ? trimmed : trimmed[..20].TrimEnd();
    }
}
