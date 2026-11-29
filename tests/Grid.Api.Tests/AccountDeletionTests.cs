using System.Net.Http.Json;
using Grid.Api.Features.Consumers;
using Grid.Api.Features.Marketplace;
using Grid.Api.Features.Providers;
using Grid.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace Grid.Api.Tests;

/// <summary>DELETE /consumers/me: what is erased, what is kept, and when it must wait.</summary>
public class AccountDeletionTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Deleting_erases_personal_data_ends_the_session_and_frees_the_number()
    {
        var (client, homeId) = await Market.CustomerAsync(api, "0541300001");
        await Json.ExpectSuccessAsync(await client.PutAsJsonAsync("/api/v1/consumers/me",
            new { firstName = "Ama", lastName = "Mensah", email = "ama@example.com" }));
        await Json.ExpectSuccessAsync(await client.PostAsJsonAsync("/api/v1/utility-accounts",
            new { type = "Ecg", accountNumber = "0123456789", nickname = "Meter", propertyId = homeId }));
        await Json.ExpectSuccessAsync(await client.PostAsJsonAsync("/api/v1/support-tickets",
            new { category = "Account", subject = "My meter", details = "Meter 0123456789 at 12 Lagos Avenue" }));
        var oldId = (await Json.ExpectSuccessAsync(await client.GetAsync("/api/v1/consumers/me"))).GetProperty("id").GetGuid();

        await Json.ExpectSuccessAsync(await client.DeleteAsync("/api/v1/consumers/me"));

        // The access token stops working at once.
        await Json.ExpectErrorAsync(await client.GetAsync("/api/v1/consumers/me"), 401, "auth.unauthenticated");

        await api.WithDbAsync(async db =>
        {
            var old = await db.Consumers.SingleAsync(c => c.Id == oldId);
            Assert.Equal(ConsumerStatus.Deleted, old.Status);
            Assert.NotNull(old.DeletedAt);
            Assert.DoesNotContain("233541300001", old.PhoneNumber);
            Assert.Null(old.FirstName);
            Assert.Null(old.Email);

            var home = await db.Properties.SingleAsync(p => p.Id == homeId);
            Assert.Equal(AccountDeletion.Removed, home.Address);
            Assert.NotNull(home.ArchivedAt);
            Assert.False(await db.UtilityAccounts.AnyAsync(a => a.OwnerConsumerId == oldId));
            Assert.False(await db.RefreshTokens.AnyAsync(t => t.ConsumerId == oldId));
            var ticket = await db.SupportTickets.SingleAsync(t => t.ConsumerId == oldId);
            Assert.Equal(AccountDeletion.Removed, ticket.Details);
            return 0;
        });

        // Signing up again with the same number starts a fresh account.
        var again = (await api.SignInAsync("0541300001")).Client;
        var fresh = await Json.ExpectSuccessAsync(await again.GetAsync("/api/v1/consumers/me"));
        Assert.NotEqual(oldId, fresh.GetProperty("id").GetGuid());
        Assert.Empty((await Json.ExpectSuccessAsync(await again.GetAsync("/api/v1/properties"))).EnumerateArray());
    }

    [Fact]
    public async Task A_booking_in_progress_blocks_deletion_and_past_bookings_lose_the_address()
    {
        await Market.ProviderAsync(api, "0241300001", "Airport Residential");
        var (customer, home) = await Market.CustomerAsync(api, "0541300002", "Airport Residential");
        var booking = await Json.ExpectSuccessAsync(await Market.BookAsync(api, customer, home));
        var requestId = booking.GetProperty("id").GetGuid();

        var blocked = await Json.ExpectErrorAsync(await customer.DeleteAsync("/api/v1/consumers/me"), 409, "account.deletion_blocked");
        Assert.Contains("booking in progress", blocked.GetProperty("message").GetString());
        Assert.NotEmpty(blocked.GetProperty("detail").GetProperty("reasons").EnumerateArray());

        await Json.ExpectSuccessAsync(await customer.PostAsync($"/api/v1/service-requests/{requestId}/cancel", null));
        await Json.ExpectSuccessAsync(await customer.DeleteAsync("/api/v1/consumers/me"));

        var request = await api.WithDbAsync(db => db.ServiceRequests.SingleAsync(r => r.Id == requestId));
        Assert.Equal("Deleted customer", request.CustomerName);
        Assert.Equal(AccountDeletion.Removed, request.Address);
        Assert.Null(request.Notes);
        Assert.Equal(330m, request.Total);   // the record of the booking itself is kept
    }

    [Fact]
    public async Task A_provider_with_a_job_under_way_must_finish_it_first()
    {
        var provider = await Market.ProviderAsync(api, "0241300002", "Cantonments");
        var (customer, home) = await Market.CustomerAsync(api, "0541300003", "Cantonments");
        await Json.ExpectSuccessAsync(await Market.BookAsync(api, customer, home));
        var offer = Assert.Single(await Market.OffersAsync(provider.Client));
        await Json.ExpectSuccessAsync(await provider.Client.PostAsync($"/api/v1/job-offers/{offer.GetProperty("id")}/accept", null));

        var blocked = await Json.ExpectErrorAsync(await provider.Client.DeleteAsync("/api/v1/consumers/me"), 409, "account.deletion_blocked");
        Assert.Contains("job in progress", blocked.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Deleting_a_provider_removes_id_images_and_takes_them_out_of_dispatch()
    {
        var provider = await Market.ProviderAsync(api, "0241300003", "Madina");
        var keys = await api.WithDbAsync(db => db.VerificationDocuments
            .Where(d => d.ProviderAccountId == provider.AccountId).Select(d => d.StorageKey).ToListAsync());
        Assert.NotEmpty(keys);

        await Json.ExpectSuccessAsync(await provider.Client.DeleteAsync("/api/v1/consumers/me"));

        await api.WithDbAsync(async db =>
        {
            var account = await db.ProviderAccounts.SingleAsync(a => a.Id == provider.AccountId);
            Assert.Equal("Deleted provider", account.DisplayName);
            Assert.Equal(ProviderVerificationStatus.Withdrawn, account.VerificationStatus);
            Assert.Equal(OperatingStatus.Offline, account.OperatingStatus);
            Assert.False(await db.VerificationDocuments.AnyAsync(d => d.ProviderAccountId == provider.AccountId));
            Assert.False(await db.MediaObjects.AnyAsync(m => keys.Contains(m.StorageKey)));
            var payout = await db.PayoutMethods.SingleAsync(m => m.ProviderAccountId == provider.AccountId);
            Assert.Empty(payout.AccountNumberEncrypted);
            Assert.NotNull(payout.ArchivedAt);
            return 0;
        });
        foreach (var key in keys) Assert.False(await api.MediaExistsAsync(key), $"{key} is still in storage");

        var (customer, home) = await Market.CustomerAsync(api, "0541300004", "Madina");
        await Json.ExpectSuccessAsync(await Market.BookAsync(api, customer, home));
        Assert.Equal(0, await api.WithDbAsync(db => db.JobOffers.CountAsync(o => o.ProviderAccountId == provider.AccountId)));
    }
}
