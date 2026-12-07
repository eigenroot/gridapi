using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Grid.Api.Tests.Support;
using Microsoft.AspNetCore.Hosting;

namespace Grid.Api.Tests;

/// <summary>Booking closed, with a custom line for it.</summary>
public sealed class ComingSoonFactory : ApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Marketplace:Enabled", "false");
        builder.UseSetting("App:HomeServicesMessage", "  Booking opens in January.  ");
    }
}

public class AppConfigTests(ComingSoonFactory closed, ApiFactory open)
    : IClassFixture<ComingSoonFactory>, IClassFixture<ApiFactory>
{
    [Fact]
    public async Task App_config_says_home_services_are_closed_with_the_configured_line_and_needs_no_sign_in()
    {
        var response = await closed.Client().GetAsync("/api/v1/app-config");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var data = await Json.ExpectSuccessAsync(response);
        var services = data.GetProperty("homeServices");
        Assert.False(services.GetProperty("enabled").GetBoolean());
        Assert.Equal("Booking opens in January.", services.GetProperty("message").GetString());
        // Bills are off in the base test setup and have no custom line.
        var bills = data.GetProperty("billPayments");
        Assert.False(bills.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, bills.GetProperty("message").ValueKind);
    }

    [Fact]
    public async Task App_config_follows_Marketplace_Enabled()
    {
        var data = await Json.ExpectSuccessAsync(await open.Client().GetAsync("/api/v1/app-config"));

        Assert.True(data.GetProperty("homeServices").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Booking_is_refused_while_home_services_are_closed()
    {
        var (client, _) = await closed.SignInAsync("0247000101");
        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());

        var response = await client.PostAsJsonAsync("/api/v1/service-requests", new { });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("services.disabled", (await Json.ReadAsync(response)).GetProperty("error").GetProperty("code").GetString());
    }
}
