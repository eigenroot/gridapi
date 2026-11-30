using Grid.Api.Tests.Support;

namespace Grid.Api.Tests;

/// <summary>The launch areas on the website are areas GRID can book in.</summary>
public class LaunchAreaTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    [Theory]
    [InlineData("Kwabenya", 5.6830, -0.2410)]     // near ACP junction
    [InlineData("Haatso", 5.6660, -0.2040)]
    [InlineData("Adabraka", 5.5610, -0.2100)]     // central Accra
    [InlineData("Asylum Down", 5.5700, -0.2000)]
    [InlineData("Kokomlemle", 5.5775, -0.2125)]
    public async Task A_phone_in_a_launch_area_is_placed_in_it(string name, double lat, double lng)
    {
        var located = await Json.ExpectSuccessAsync(
            await api.Client().GetAsync($"/api/v1/service-areas/locate?latitude={lat}&longitude={lng}"));
        Assert.True(located.GetProperty("served").GetBoolean());
        Assert.Equal(name, located.GetProperty("area").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_home_in_Kwabenya_by_name_can_be_booked()
    {
        await Market.ProviderAsync(api, "0241400001", "Kwabenya");
        var (customer, home) = await Market.CustomerAsync(api, "0541400001", "Kwabenya");
        var booked = await Json.ExpectSuccessAsync(await Market.BookAsync(api, customer, home));
        Assert.Equal("Searching", booked.GetProperty("status").GetString());
        Assert.Single(await Market.OffersAsync((await api.ResumeAsync("0241400001", "pro"))));
    }

    [Fact]
    public async Task The_areas_list_includes_the_launch_areas()
    {
        var areas = await Json.ExpectSuccessAsync(await api.Client().GetAsync("/api/v1/service-areas"));
        var names = areas.EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToList();
        Assert.Contains("Kwabenya", names);
        Assert.Contains("East Legon", names);
        Assert.Contains("Spintex", names);
        Assert.Contains("Adabraka", names);
    }
}
