using System.Text.Json;
using System.Text.RegularExpressions;
using Grid.Api.Common;
using Grid.Api.Data;
using Grid.Api.Features.Auth;
using Grid.Api.Features.BillPayments;
using Grid.Api.Features.Consumers;
using Grid.Api.Integrations.Hubtel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Grid.Api.Features.QuickBuy;

/// <summary>
/// Turning Quick Buy on and off, and the rules every silent debit must pass. Only Hubtel's status
/// API can approve a mandate: a callback just asks for a status check straight away.
/// </summary>
public sealed partial class MandateService(GridDbContext db, HubtelPayments hubtel, CallbackUrls callbacks, OrderTransitions transitions,
    IOptions<QuickBuyOptions> options, IOptions<BillPaymentOptions> payments, ReviewAccounts reviewAccounts, TimeProvider time,
    ILogger<MandateService> logger)
{
    /// <summary>How long before the customer may ask for the approval prompt again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ExpiresAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(15);
    public const int MaxOtpAttempts = 5;

    private QuickBuyOptions Config => options.Value;
    private DateTimeOffset Now => time.GetUtcNow();

    /// <summary>The customer's wallet, or null where Direct Debit isn't offered (AirtelTigo).</summary>
    public static MobileMoneyChannel? WalletOf(string phone) =>
        HubtelPayments.Channels.FirstOrDefault(c => c.Network == PhoneNumbers.GuessNetwork(phone) && HubtelPayments.DirectDebitChannel(c.Code) is not null);

    public bool IsAvailable(Consumer consumer) =>
        payments.Value.Enabled && Config.IsOpenTo(consumer.PhoneNumber) && WalletOf(consumer.PhoneNumber) is not null
        && !reviewAccounts.Contains(consumer.PhoneNumber);

    public void RequireAvailable(Consumer consumer)
    {
        if (!IsAvailable(consumer)) throw new ApiException(403, "quick_buy.unavailable", "Quick Buy isn't available on this account.");
    }

    public Task<Mandate?> FindAsync(Guid consumerId, CancellationToken ct) =>
        db.Mandates.AsNoTracking().SingleOrDefaultAsync(m => m.ConsumerId == consumerId, ct);

    public bool CanRetry(Mandate m) => Now - m.RequestedAt >= RetryAfter;

    // ---- Turning on ----

    /// <summary>
    /// Asks Hubtel for the customer's approval, which prompts their phone. Asking again returns the
    /// approval already in progress until <see cref="RetryAfter"/> has passed.
    /// </summary>
    public async Task<Mandate> StartAsync(Consumer consumer, CancellationToken ct)
    {
        RequireAvailable(consumer);
        var phone = consumer.PhoneNumber;
        var wallet = WalletOf(phone)!.Code;
        var reactivate = false;
        Mandate mandate;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAsync(consumer.Id, ct);
            var existing = await db.Mandates.SingleOrDefaultAsync(m => m.ConsumerId == consumer.Id, ct);
            if (existing is not null && existing.Phone == phone
                && (existing.State == MandateState.Approved
                    || (existing.State is MandateState.Submitting or MandateState.Pending && !CanRetry(existing))))
                return existing;

            // Hubtel brings back a mandate the customer cancelled; anything else starts afresh.
            reactivate = existing is { State: MandateState.Cancelled, ApprovedAt: not null } && existing.Phone == phone;
            mandate = existing ?? new Mandate { ConsumerId = consumer.Id, Phone = phone, Channel = wallet, ClientReference = "" };
            if (existing is null) db.Mandates.Add(mandate);
            mandate.Phone = phone;
            mandate.Channel = wallet;
            mandate.RequestedAt = Now;
            Submit(mandate, newReference: !reactivate);
            transitions.Event(null, "MandateRequested", mandate.ClientReference);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        // The prompt is on its way from here; the customer leaving must not lose Hubtel's answer.
        var callback = callbacks.For(CallbackKind.Mandate, mandate.Id);
        var channel = HubtelPayments.DirectDebitChannel(wallet)!;
        HubtelMandate answer;
        if (reactivate)
        {
            answer = await hubtel.ReactivateMandateAsync(phone, callback, CancellationToken.None);
            if (answer.Outcome == HubtelOutcome.Failed)
            {
                mandate = await ChangeAsync(mandate.Id, m => Submit(m, newReference: true)) ?? throw Gone();
                answer = await hubtel.StartMandateAsync(mandate.ClientReference, phone, channel, callback, CancellationToken.None);
            }
        }
        else answer = await hubtel.StartMandateAsync(mandate.ClientReference, phone, channel, callback, CancellationToken.None);

        var reference = mandate.ClientReference;
        return await ChangeAsync(mandate.Id, m =>
        {
            if (m.State != MandateState.Submitting || m.ClientReference != reference) return;
            switch (answer.Outcome)
            {
                case HubtelOutcome.Failed:
                    Fail(m, answer.ErrorCode);
                    break;
                case HubtelOutcome.Unknown:
                    m.Error = answer.ErrorCode; // Stays Submitting for the status checks.
                    break;
                default:
                    Describe(m, answer);
                    if (answer.Outcome == HubtelOutcome.Succeeded) Approve(m);
                    else m.State = MandateState.Pending;
                    break;
            }
        }) ?? throw Gone();
    }

    /// <summary>Checks the four digits Hubtel texted the customer.</summary>
    public async Task<Mandate> VerifyAsync(Consumer consumer, string? code, CancellationToken ct)
    {
        if (code is null || !FourDigits().IsMatch(code)) throw Errors.Validation([new("code", "Enter the 4-digit code.")]);
        RequireAvailable(consumer);
        var found = await FindAsync(consumer.Id, ct);
        if (found is { State: MandateState.Approved }) return found;
        if (found is not { State: MandateState.Pending, Verification: "OTP", HubtelId: not null, OtpPrefix: not null })
            throw Errors.Conflict("quick_buy.nothing_to_verify", "There's no code to check. Turn on Quick Buy again.");

        var allowed = false;
        var mandate = await ChangeAsync(found.Id, m =>
        {
            if (m.State != MandateState.Pending || m.ClientReference != found.ClientReference) return;
            allowed = ++m.OtpAttempts <= MaxOtpAttempts;
            if (!allowed) Fail(m, "mandate.too_many_codes");
        }) ?? throw Gone();
        if (!allowed) throw new ApiException(429, "quick_buy.code_attempts_exceeded", "Too many wrong codes. Turn on Quick Buy again.");

        var answer = await hubtel.VerifyMandateAsync(mandate.Phone, mandate.HubtelId!, mandate.ClientReference, $"{mandate.OtpPrefix}-{code}", CancellationToken.None);
        if (answer.Outcome == HubtelOutcome.Failed)
            throw new ApiException(400, "quick_buy.code_invalid", "That code isn't right. Check the text message and try again.",
                new { attemptsRemaining = MaxOtpAttempts - mandate.OtpAttempts });
        await CheckAsync(mandate.Id, CancellationToken.None);
        return await FindAsync(consumer.Id, CancellationToken.None) ?? throw Gone();
    }

    // ---- Turning off ----

    /// <summary>
    /// Stops debits at once, then tells Hubtel. If Hubtel can't be reached the worker keeps trying.
    /// Returns whether nothing is left to cancel there.
    /// </summary>
    public async Task<bool> CancelAsync(Guid consumerId, CancellationToken ct)
    {
        Guid id;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAsync(consumerId, ct);
            var m = await db.Mandates.SingleOrDefaultAsync(x => x.ConsumerId == consumerId, ct);
            if (m is null or { State: MandateState.Failed } or { State: MandateState.Cancelled, NextCheckAt: null }) return true;
            id = m.Id;
            if (m.State != MandateState.Cancelled)
            {
                Cancel(m);
                m.NextCheckAt = Now.AddMinutes(1);
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return await SendCancelAsync(id);
    }

    private async Task<bool> SendCancelAsync(Guid id)
    {
        db.ChangeTracker.Clear();
        var snapshot = await db.Mandates.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id);
        if (snapshot is not { State: MandateState.Cancelled }) return true;
        var done = await hubtel.CancelMandateAsync(snapshot.Phone, CancellationToken.None);
        await ChangeAsync(id, m =>
        {
            if (m.State != MandateState.Cancelled) return; // Turned back on meanwhile.
            m.NextCheckAt = done ? null : Now.AddMinutes(Math.Min(60, 1 << Math.Min(m.Checks, 6)));
        });
        if (!done) logger.LogWarning("Hubtel hasn't confirmed cancelling mandate {MandateId}; trying again later", id);
        return done;
    }

    // ---- Hubtel's news ----

    /// <summary>
    /// Hubtel's preapproval callback, whose fields sit at the top level. It only brings the next
    /// status check forward, so a stale or repeated one can't turn anything on.
    /// </summary>
    public async Task CallbackAsync(Guid id, JsonElement body, CancellationToken ct)
    {
        var (reference, status) = HubtelPayments.InterpretMandateCallback(body);
        var mandate = await db.Mandates.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct)
            ?? throw Errors.NotFound("payments.callback_unknown", "That approval was not found.");
        if (reference is not null && reference != mandate.ClientReference)
            throw new ApiException(400, "payments.callback_mismatch", "The callback does not match this approval.");
        // Our own cancellation can cause a callback; only an approval needs cancelling again.
        if (mandate.State == MandateState.Cancelled && status != HubtelOutcome.Succeeded) return;
        await WakeAsync(db, m => m.Id == id, Now, ct);
    }

    /// <summary>Makes the worker look at a mandate now, e.g. after a refused debit.</summary>
    public static Task WakeAsync(GridDbContext db, System.Linq.Expressions.Expression<Func<Mandate, bool>> which, DateTimeOffset now, CancellationToken ct) =>
        db.Mandates.Where(which).ExecuteUpdateAsync(s => s.SetProperty(m => m.NextCheckAt, now).SetProperty(m => m.Checks, 0), ct);

    /// <summary>The worker's turn: finish a cancellation, or ask Hubtel where the approval stands.</summary>
    public async Task CheckAsync(Guid id, CancellationToken ct)
    {
        var snapshot = await db.Mandates.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct);
        if (snapshot is null) return;
        if (snapshot.State == MandateState.Cancelled) { await SendCancelAsync(id); return; }

        var answer = await hubtel.GetMandateAsync(snapshot.ClientReference, ct);
        await ChangeAsync(id, m =>
        {
            if (m.ClientReference != snapshot.ClientReference || m.State == MandateState.Cancelled) return;
            var age = Now - m.RequestedAt;
            switch (answer.Outcome)
            {
                case HubtelOutcome.Succeeded:
                    Describe(m, answer);
                    Approve(m);
                    return;
                case HubtelOutcome.Failed when answer.Cancelled && m.State == MandateState.Approved:
                    Cancel(m); // Withdrawn through the network; Hubtel already knows.
                    m.NextCheckAt = null;
                    return;
                // Just after asking, Hubtel may not list the request yet.
                case HubtelOutcome.Failed when answer.NotFound && m.State != MandateState.Approved && age < RetryAfter:
                    break;
                case HubtelOutcome.Failed:
                    if (m.State == MandateState.Failed) m.NextCheckAt = null;
                    else Fail(m, answer.ErrorCode);
                    return;
            }
            if (m.State == MandateState.Failed || (m.State == MandateState.Approved && m.Checks >= 5)) m.NextCheckAt = null;
            else if (m.State == MandateState.Approved) m.NextCheckAt = Now.AddMinutes(m.Checks);
            else if (age >= ExpiresAfter) Fail(m, "mandate.expired");
            else
            {
                if (answer.Outcome == HubtelOutcome.Pending) { Describe(m, answer); m.State = MandateState.Pending; }
                m.NextCheckAt = Now + CheckEvery;
            }
        });
    }

    // ---- Paying ----

    /// <summary>
    /// Every rule a silent debit must pass. Runs inside the order's transaction and holds the
    /// customer's lock until it commits, so two taps can't both fit under the daily limit.
    /// </summary>
    public async Task RequireDebitAsync(Consumer consumer, BillProduct product, string destination, string channel, decimal total, CancellationToken ct)
    {
        RequireAvailable(consumer);
        var network = HubtelPayments.Channels.First(c => c.Code == channel).Network;
        if (!product.PhoneDestination || product.Network != network || destination != consumer.PhoneNumber)
            throw new ApiException(400, "quick_buy.unsupported", "Quick Buy is for airtime and data on your own number.");
        if (total > Config.MaxPerPurchase)
            throw new ApiException(400, "quick_buy.purchase_limit", $"Quick Buy covers up to {Ghs(Config.MaxPerPurchase)} at a time.");

        await LockAsync(consumer.Id, ct);
        var mandate = await FindAsync(consumer.Id, ct);
        if (mandate is not { State: MandateState.Approved } || mandate.Phone != consumer.PhoneNumber || mandate.Channel != channel)
            throw Errors.Conflict("quick_buy.not_on", "Turn on Quick Buy first.");
        var remaining = await RemainingTodayAsync(consumer.Id, ct);
        if (total > remaining)
            throw new ApiException(409, "quick_buy.daily_limit", DailyLimitMessage(remaining), new { remaining = MoneyDto.From(remaining) });
    }

    /// <summary>What is left of today's limit. A purchase counts unless its payment failed.</summary>
    public async Task<decimal> RemainingTodayAsync(Guid consumerId, CancellationToken ct)
    {
        // Accra keeps UTC all year.
        var midnight = new DateTimeOffset(Now.UtcDateTime.Date, TimeSpan.Zero);
        var spent = await db.Orders.Where(o => o.ConsumerId == consumerId && o.DirectDebit && o.CreatedAt >= midnight
            && o.Status != OrderStatus.PaymentFailed).SumAsync(o => (decimal?)o.Total, ct) ?? 0m;
        return Math.Max(0m, Config.MaxPerDay - spent);
    }

    public string DailyLimitMessage(decimal remaining) => remaining < payments.Value.MinAmount
        ? $"You've reached today's Quick Buy limit of {Ghs(Config.MaxPerDay)}."
        : $"You have {Ghs(remaining)} left of today's Quick Buy limit.";

    public static string Ghs(decimal amount) => $"GH₵ {MoneyDto.From(amount).Amount}";

    // ---- Changes to a row ----

    private void Submit(Mandate m, bool newReference)
    {
        if (newReference)
        {
            m.ClientReference = "M" + Guid.CreateVersion7().ToString("N");
            m.ApprovedAt = null;
        }
        m.State = MandateState.Submitting;
        m.HubtelId = m.Verification = m.OtpPrefix = m.Error = null;
        m.OtpAttempts = m.Checks = 0;
        m.CancelledAt = null;
        m.NextCheckAt = Now + CheckEvery + CheckEvery;
    }

    private static void Describe(Mandate m, HubtelMandate answer)
    {
        m.HubtelId = answer.HubtelId ?? m.HubtelId;
        m.ClientReference = answer.Reference ?? m.ClientReference;
        m.Verification = answer.Verification ?? m.Verification;
        m.OtpPrefix = answer.OtpPrefix ?? m.OtpPrefix;
    }

    private void Approve(Mandate m)
    {
        m.NextCheckAt = null;
        m.Error = null;
        if (m.State == MandateState.Approved) return;
        m.State = MandateState.Approved;
        m.ApprovedAt = Now;
        transitions.Event(null, "MandateApproved", m.ClientReference);
    }

    private void Fail(Mandate m, string? error)
    {
        m.State = MandateState.Failed;
        m.Error = error ?? "mandate.failed";
        m.NextCheckAt = null;
        transitions.Event(null, "MandateFailed", $"{m.ClientReference} {m.Error}");
    }

    private void Cancel(Mandate m)
    {
        m.State = MandateState.Cancelled;
        m.CancelledAt = Now;
        m.Checks = 0;
        transitions.Event(null, "MandateCancelled", m.ClientReference);
    }

    /// <summary>Applies <paramref name="change"/> under the customer's lock. Null when the row is gone.</summary>
    private async Task<Mandate?> ChangeAsync(Guid id, Action<Mandate> change)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var owner = await db.Mandates.Where(m => m.Id == id).Select(m => (Guid?)m.ConsumerId).SingleOrDefaultAsync();
        if (owner is null) return null;
        await LockAsync(owner.Value, CancellationToken.None);
        var mandate = await db.Mandates.SingleOrDefaultAsync(m => m.Id == id);
        if (mandate is null) return null;
        change(mandate);
        await db.SaveChangesAsync(CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
        return mandate;
    }

    private Task LockAsync(Guid consumerId, CancellationToken ct) => OrderLocks.AdvisoryAsync(db, $"quick-buy:{consumerId}", ct);

    private static ApiException Gone() => Errors.Conflict("quick_buy.not_on", "Turn on Quick Buy first.");

    [GeneratedRegex(@"^[0-9]{4}$")]
    private static partial Regex FourDigits();
}
