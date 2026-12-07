using System.Net.Http.Json;
using Grid.Api.Tests.Support;
using Microsoft.AspNetCore.Hosting;

namespace Grid.Api.Tests;

/// <summary>An API with a finance operator too, for the Ops console's sign-in check.</summary>
public sealed class OpsConsoleFactory : ApiFactory
{
    public const string FinanceOnlyPhone = "0209000003";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Payments:FinanceOperators:0", OpsPhone);
        builder.UseSetting("Payments:FinanceOperators:1", FinanceOnlyPhone);
    }
}

/// <summary>The routes the Ops console needs beyond the original Ops API.</summary>
public class OpsConsoleTests(OpsConsoleFactory api) : IClassFixture<OpsConsoleFactory>
{
    [Fact]
    public async Task Me_says_who_may_use_the_console()
    {
        var ops = await Json.ExpectSuccessAsync(await (await Market.OpsAsync(api)).GetAsync("/api/v1/ops/me"));
        Assert.True(ops.GetProperty("isOperator").GetBoolean());
        Assert.True(ops.GetProperty("isFinance").GetBoolean());

        var finance = (await api.SignInAsync(OpsConsoleFactory.FinanceOnlyPhone, "ops", "Fin Ance")).Client;
        var financeMe = await Json.ExpectSuccessAsync(await finance.GetAsync("/api/v1/ops/me"));
        Assert.False(financeMe.GetProperty("isOperator").GetBoolean());
        Assert.True(financeMe.GetProperty("isFinance").GetBoolean());

        var stranger = (await api.SignInAsync("0541400001", "ops", "Ama Stranger")).Client;
        var me = await Json.ExpectSuccessAsync(await stranger.GetAsync("/api/v1/ops/me"));
        Assert.False(me.GetProperty("isOperator").GetBoolean());
        Assert.False(me.GetProperty("isFinance").GetBoolean());
        Assert.Equal("233541400001", me.GetProperty("phoneNumber").GetString());
        // Everything else stays closed to them.
        await Json.ExpectErrorAsync(await stranger.GetAsync("/api/v1/ops/provider-applications"), 403, "ops.forbidden");
    }

    [Fact]
    public async Task Ops_responses_are_never_cached()
    {
        var ops = await Market.OpsAsync(api);
        var response = await ops.GetAsync("/api/v1/ops/provider-applications");
        await Json.ExpectSuccessAsync(response);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task A_booking_shows_its_job_offers_and_which_actions_apply_then_its_provider_shows_as_owed()
    {
        var provider = await Market.ProviderAsync(api, "0241400001", "Spintex");
        var (customer, home) = await Market.CustomerAsync(api, "0541400002", "Spintex");
        var requestId = (await Json.ExpectSuccessAsync(await Market.BookAsync(api, customer, home))).GetProperty("id").GetGuid();
        var ops = await Market.OpsAsync(api);

        var searching = await Json.ExpectSuccessAsync(await ops.GetAsync($"/api/v1/ops/service-requests/{requestId}"));
        Assert.Equal("Searching", searching.GetProperty("request").GetProperty("status").GetString());
        Assert.Equal("Ama Customer", searching.GetProperty("customerName").GetString());
        Assert.Equal("233541400002", searching.GetProperty("customerPhone").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, searching.GetProperty("jobId").ValueKind);
        Assert.Single(searching.GetProperty("offers").EnumerateArray());
        Assert.True(searching.GetProperty("canRedispatch").GetBoolean());
        Assert.True(searching.GetProperty("canRefund").GetBoolean());
        Assert.False(searching.GetProperty("canConfirm").GetBoolean());

        var offer = Assert.Single(await Market.OffersAsync(provider.Client));
        var jobId = (await Json.ExpectSuccessAsync(await provider.Client.PostAsync(
            $"/api/v1/job-offers/{offer.GetProperty("id")}/accept", null))).GetProperty("id").GetGuid();
        foreach (var command in new[] { "start-journey", "arrive", "start-work", "complete-work" })
            await Market.CommandAsync(provider.Client, jobId, command);

        var done = await Json.ExpectSuccessAsync(await ops.GetAsync($"/api/v1/ops/service-requests/{requestId}"));
        Assert.Equal(jobId, done.GetProperty("jobId").GetGuid());
        Assert.Equal("AwaitingConfirmation", done.GetProperty("jobStage").GetString());
        Assert.True(done.GetProperty("canConfirm").GetBoolean());
        Assert.False(done.GetProperty("canRedispatch").GetBoolean());
        Assert.Equal("Accepted", done.GetProperty("offers")[0].GetProperty("status").GetString());

        // The list carries the job too, so the console can confirm from a row.
        var rows = await Json.ExpectSuccessAsync(await ops.GetAsync("/api/v1/ops/service-requests?status=InProgress"));
        Assert.Contains(rows.EnumerateArray(), r => r.GetProperty("id").GetGuid() == requestId && r.GetProperty("jobId").GetGuid() == jobId);

        Assert.DoesNotContain((await Json.ExpectSuccessAsync(await ops.GetAsync("/api/v1/ops/payouts/owed"))).EnumerateArray(),
            r => r.GetProperty("providerAccountId").GetGuid() == provider.AccountId);
        await Json.ExpectSuccessAsync(await ops.PostAsync($"/api/v1/ops/jobs/{jobId}/confirm-completion", null));

        var owed = Assert.Single((await Json.ExpectSuccessAsync(await ops.GetAsync("/api/v1/ops/payouts/owed"))).EnumerateArray(),
            r => r.GetProperty("providerAccountId").GetGuid() == provider.AccountId);
        Assert.Equal(280.5m, owed.GetProperty("amount").GetDecimal());
        Assert.Equal(1, owed.GetProperty("jobs").GetInt32());
        Assert.Contains("MTN Mobile Money", owed.GetProperty("payoutMethod").GetString());
        Assert.Equal("233241400001", owed.GetProperty("phoneNumber").GetString());

        await Json.ExpectSuccessAsync(await ops.PostAsJsonAsync("/api/v1/ops/provider-payouts",
            new { providerAccountId = provider.AccountId, externalReference = "HUB-OPS-1" }));
        Assert.DoesNotContain((await Json.ExpectSuccessAsync(await ops.GetAsync("/api/v1/ops/payouts/owed"))).EnumerateArray(),
            r => r.GetProperty("providerAccountId").GetGuid() == provider.AccountId);
    }

    [Fact]
    public async Task Tickets_show_who_filed_them_and_from_which_app()
    {
        var customer = (await api.SignInAsync("0541400003", "consumer", "Efua Filer")).Client;
        await Json.ExpectSuccessAsync(await customer.PostAsJsonAsync("/api/v1/support-tickets",
            new { category = "Payment", subject = "Meter not credited", details = "I paid for ECG but got no token." }));

        var ops = await Market.OpsAsync(api);
        var rows = await Json.ExpectSuccessAsync(await ops.GetAsync("/api/v1/ops/support-tickets"));
        var row = Assert.Single(rows.EnumerateArray(), r => r.GetProperty("filedByPhone").GetString() == "233541400003");
        Assert.Equal("Efua Filer", row.GetProperty("filedByName").GetString());
        Assert.Equal("Consumer", row.GetProperty("app").GetString());
        Assert.Equal("Meter not credited", row.GetProperty("ticket").GetProperty("subject").GetString());
    }
}
