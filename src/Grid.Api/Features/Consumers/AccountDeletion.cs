using System.Globalization;
using Grid.Api.Common;
using Grid.Api.Data;
using Grid.Api.Features.BillPayments;
using Grid.Api.Features.Marketplace;
using Grid.Api.Features.Media;
using Grid.Api.Features.Providers;
using Microsoft.EntityFrameworkCore;

namespace Grid.Api.Features.Consumers;

/// <summary>
/// Deletes a person's GRID account, from GRID Home or GRID Pro (one account covers both), as app
/// stores and Ghana's Data Protection Act require.
///
/// <para>Refused while anything is still moving: a payment or refund going through, a booking or
/// job under way, or money GRID still owes a provider. The response says what to finish first.</para>
///
/// <para>Erased: name, email and phone (the number is freed, so the person can sign up again as
/// someone new), home addresses and saved utility accounts, addresses on past bookings, the
/// Quick Buy approval (cancelled with Hubtel first), the provider profile, ID and portfolio images
/// (deleted from storage), payout account numbers, support messages, leads and sessions.</para>
///
/// <para>Kept, no longer tied to a name: bill payment, booking, earning and payout records,
/// which GRID must keep as financial records.</para>
/// </summary>
public sealed class AccountDeletion(GridDbContext db, IMediaStore media, QuickBuy.MandateService mandates, TimeProvider time,
    ILogger<AccountDeletion> logger)
{
    public const string Removed = "Removed";

    /// <summary>Why the account can't be deleted yet; empty when it can.</summary>
    public async Task<List<string>> BlockersAsync(Consumer consumer, CancellationToken ct)
    {
        var reasons = new List<string>();
        var id = consumer.Id;

        if (await db.Orders.AnyAsync(o => o.ConsumerId == id &&
                (o.Status == OrderStatus.AwaitingPayment || o.Status == OrderStatus.Processing || o.Status == OrderStatus.Refunding), ct))
            reasons.Add("A bill payment is still going through. Try again once it has finished.");

        if (await db.ServiceRequests.AnyAsync(r => r.CustomerConsumerId == id &&
                (r.Status == ServiceRequestStatus.AwaitingPayment || r.Status == ServiceRequestStatus.Searching ||
                 r.Status == ServiceRequestStatus.Assigned || r.Status == ServiceRequestStatus.InProgress), ct))
            reasons.Add("You have a booking in progress. Cancel it or wait until it's done.");

        TxnState[] moving = [TxnState.Created, TxnState.Submitting, TxnState.Pending, TxnState.Unknown];
        if (await db.ServicePayments.AnyAsync(p => p.ConsumerId == id &&
                (moving.Contains(p.State) || (p.RefundState != null && moving.Contains(p.RefundState.Value))), ct))
            reasons.Add("A booking payment or refund is still going through. Try again once it has finished.");

        var account = await db.ProviderAccounts.SingleOrDefaultAsync(a => a.OwnerConsumerId == id, ct);
        if (account is not null)
        {
            if (await db.Jobs.AnyAsync(j => j.ProviderAccountId == account.Id &&
                    j.Stage != JobStage.Completed && j.Stage != JobStage.Cancelled, ct))
                reasons.Add("You have a job in progress. Finish or cancel it first.");

            var owed = await db.ProviderEarnings
                .Where(e => e.ProviderAccountId == account.Id &&
                            (e.Status == EarningStatus.Pending || e.Status == EarningStatus.Available))
                .SumAsync(e => (decimal?)e.Net, ct) ?? 0m;
            if (owed > 0m || await db.ProviderPayouts.AnyAsync(p => p.ProviderAccountId == account.Id && p.Status == PayoutStatus.Scheduled, ct))
                reasons.Add($"GRID still owes you GH₵ {owed.ToString("N2", CultureInfo.InvariantCulture)}. Contact GRID support so we can pay you before your account is deleted.");
        }

        return reasons;
    }

    /// <summary>Erases the account. Call <see cref="BlockersAsync"/> first.</summary>
    public async Task DeleteAsync(Consumer consumer, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var id = consumer.Id;
        var phone = consumer.PhoneNumber;
        List<string> storageKeys;

        // GRID must not keep a standing approval on a wallet whose owner has left.
        if (!await mandates.CancelAsync(id, ct))
        {
            const string reason = "We couldn't turn off Quick Buy with your mobile money network. Try again in a few minutes.";
            throw new ApiException(409, "account.deletion_blocked", reason, new { reasons = new[] { reason } });
        }
        db.ChangeTracker.Clear();
        db.Attach(consumer);

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Bookings keep their own copy of the address and name.
            await db.ServiceRequests
                .Where(r => r.CustomerConsumerId == id && r.Status == ServiceRequestStatus.PaymentFailed)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, ServiceRequestStatus.Cancelled)
                    .SetProperty(r => r.CancelledAt, now)
                    .SetProperty(r => r.CancelReason, "Account deleted"), ct);
            await db.ServiceRequests.Where(r => r.CustomerConsumerId == id).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.CustomerName, "Deleted customer")
                .SetProperty(r => r.Address, Removed)
                .SetProperty(r => r.GhanaPostGps, (string?)null)
                .SetProperty(r => r.Latitude, (double?)null)
                .SetProperty(r => r.Longitude, (double?)null)
                .SetProperty(r => r.Notes, (string?)null), ct);

            consumer.DefaultPropertyId = null;
            await db.SaveChangesAsync(ct);
            await db.Properties.Where(p => p.OwnerConsumerId == id).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Nickname, "Deleted")
                .SetProperty(p => p.Address, Removed)
                .SetProperty(p => p.GhanaPostGps, (string?)null)
                .SetProperty(p => p.Latitude, (double?)null)
                .SetProperty(p => p.Longitude, (double?)null)
                .SetProperty(p => p.ArchivedAt, p => p.ArchivedAt ?? now), ct);

            // Orders keep their own copy of the account number they paid.
            await db.Orders.Where(o => o.ConsumerId == id && o.SavedAccountId != null)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.SavedAccountId, (Guid?)null), ct);
            await db.UtilityAccounts.Where(a => a.OwnerConsumerId == id).ExecuteDeleteAsync(ct);

            await db.SupportTickets.Where(t => t.ConsumerId == id).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Subject, Removed)
                .SetProperty(t => t.Details, Removed), ct);

            var account = await db.ProviderAccounts.SingleOrDefaultAsync(a => a.OwnerConsumerId == id, ct);
            if (account is not null) await EraseProviderAsync(account, now, ct);

            // Files go after the commit: a deleted file can't be put back if the transaction fails.
            storageKeys = await db.MediaObjects.Where(m => m.OwnerConsumerId == id).Select(m => m.StorageKey).ToListAsync(ct);
            await db.MediaObjects.Where(m => m.OwnerConsumerId == id).ExecuteDeleteAsync(ct);

            await db.ProviderLeads.Where(l => l.ConsumerId == id || l.PhoneNumber == phone).ExecuteDeleteAsync(ct);
            await db.Mandates.Where(m => m.ConsumerId == id).ExecuteDeleteAsync(ct);
            await db.OtpChallenges.Where(c => c.PhoneNumber == phone).ExecuteDeleteAsync(ct);
            await db.RefreshTokens.Where(t => t.ConsumerId == id).ExecuteDeleteAsync(ct);

            // The number is freed for a new sign-up; the tombstone can never be a real number.
            consumer.PhoneNumber = $"D{id:N}"[..12];
            consumer.FirstName = null;
            consumer.LastName = null;
            consumer.Email = null;
            consumer.KycName = null;
            consumer.KycProvider = null;
            consumer.KycLastError = null;
            consumer.KycStatus = KycStatus.Failed;
            consumer.KycNextAttemptAt = null;
            consumer.Status = ConsumerStatus.Deleted;
            consumer.DeletedAt = now;
            await db.SaveChangesAsync(ct);

            await tx.CommitAsync(ct);
        }

        foreach (var key in storageKeys)
        {
            try { await media.DeleteAsync(key, ct); }
            catch (Exception ex) { logger.LogWarning(ex, "Couldn't delete media {Key} of a deleted account", key); }
        }
        logger.LogInformation("Deleted account {ConsumerId}", id);
    }

    private async Task EraseProviderAsync(ProviderAccount account, DateTimeOffset now, CancellationToken ct)
    {
        var aid = account.Id;

        account.DisplayName = "Deleted provider";
        account.LegalName = null;
        account.Description = null;
        account.Email = null;
        account.BusinessRegistrationNumber = null;
        account.PremisesAddress = null;
        account.BaseLatitude = null;
        account.BaseLongitude = null;
        account.OperatingStatus = OperatingStatus.Offline;
        account.VerificationStatus = ProviderVerificationStatus.Withdrawn;
        await db.SaveChangesAsync(ct);

        await db.ProviderOfferings.Where(o => o.ProviderAccountId == aid)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.IsActive, false), ct);
        await db.ProviderServiceAreas.Where(a => a.ProviderAccountId == aid).ExecuteDeleteAsync(ct);
        await db.ProviderAvailabilityRules.Where(r => r.ProviderAccountId == aid).ExecuteDeleteAsync(ct);
        await db.JobOffers.Where(o => o.ProviderAccountId == aid && o.Status == OfferStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, OfferStatus.Withdrawn)
                .SetProperty(o => o.RespondedAt, now), ct);

        await db.ProviderApplications.Where(a => a.ProviderAccountId == aid).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.Status, a => a.Status == ApplicationStatus.Approved || a.Status == ApplicationStatus.Rejected
                ? a.Status : ApplicationStatus.Withdrawn)
            .SetProperty(a => a.MainSkill, (string?)null)
            .SetProperty(a => a.SecondarySkills, (string?)null)
            .SetProperty(a => a.ToolsNotes, (string?)null)
            .SetProperty(a => a.Certifications, (string?)null)
            .SetProperty(a => a.ExperienceDescription, (string?)null)
            .SetProperty(a => a.ReviewNote, (string?)null), ct);
        await db.ProviderApplicationSubmissions
            .Where(s => db.ProviderApplications.Any(a => a.Id == s.ProviderApplicationId && a.ProviderAccountId == aid))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Snapshot, "{}"), ct);

        // Archive first so the one-per-number index no longer covers the row.
        await db.PayoutMethods.Where(m => m.ProviderAccountId == aid).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.ArchivedAt, m => m.ArchivedAt ?? now)
            .SetProperty(m => m.IsDefault, false)
            .SetProperty(m => m.AccountName, Removed)
            .SetProperty(m => m.AccountNumberEncrypted, Array.Empty<byte>())
            .SetProperty(m => m.AccountNumberFingerprint, ""), ct);

        await db.VerificationDocuments.Where(d => d.ProviderAccountId == aid).ExecuteDeleteAsync(ct);
        await db.PortfolioItems.Where(p => p.ProviderAccountId == aid).ExecuteDeleteAsync(ct);
    }
}
