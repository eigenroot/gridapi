using System.Net.Http.Json;
using Grid.Api.Features.Auth;
using Grid.Api.Features.Marketplace;
using Grid.Api.Tests.Support;
using Microsoft.Extensions.Options;

namespace Grid.Api.Tests;

/// <summary>
/// App-store review numbers sign in with a fixed code that is shared with Google and Apple, so they
/// can look around but never move money or reach real people.
/// </summary>
public class ReviewAccountTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private const string ReviewCustomer = "0209999999";
    private const string ReviewProvider = "0209999998";

    [Fact]
    public async Task A_review_account_can_look_around_but_not_pay_a_bill_or_book()
    {
        var (client, home) = await Market.CustomerAsync(api, ReviewCustomer);
        await Json.ExpectSuccessAsync(await client.GetAsync("/api/v1/bill-products"));
        await Json.ExpectSuccessAsync(await client.GetAsync("/api/v1/service-catalogue"));

        var order = new HttpRequestMessage(HttpMethod.Post, "/api/v1/orders")
        {
            Content = JsonContent.Create(new { productCode = "EcgPrepaid", amount = new { amount = "50.00", currency = "GHS" } }),
        };
        order.Headers.TryAddWithoutValidation("Idempotency-Key", "review-order");
        var refused = await Json.ExpectErrorAsync(await client.SendAsync(order), 403, "review.read_only");
        Assert.Contains("review account", refused.GetProperty("message").GetString());

        await Json.ExpectErrorAsync(await Market.BookAsync(api, client, home), 403, "review.read_only");
    }

    [Fact]
    public async Task An_approved_review_provider_is_never_offered_real_jobs()
    {
        var review = await Market.ProviderAsync(api, ReviewProvider, "Cantonments");
        var real = await Market.ProviderAsync(api, "0241200001", "Cantonments");

        var (customer, home) = await Market.CustomerAsync(api, "0541200001", "Cantonments");
        await Json.ExpectSuccessAsync(await Market.BookAsync(api, customer, home));

        Assert.Single(await Market.OffersAsync(real.Client));
        Assert.Empty(await Market.OffersAsync(review.Client));
    }

    [Theory]
    [InlineData("0209999999", "4242")]       // wrong length
    [InlineData("0209999999", "42424x")]     // not digits
    [InlineData("0302123456", "424242")]     // a landline, not a mobile number
    public void Bad_review_numbers_stop_the_api_starting(string phone, string code)
    {
        var options = ValidOtp();
        options.ReviewNumbers[phone] = code;
        Assert.False(new OtpOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void A_well_formed_review_number_passes()
    {
        var options = ValidOtp();
        options.ReviewNumbers["020 999 9999"] = "424242";
        Assert.True(new OtpOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void A_review_number_can_never_be_an_ops_operator()
    {
        var otp = ValidOtp();
        otp.ReviewNumbers["0209999999"] = "424242";
        var validator = new ReviewNumbersNotOperatorsValidator(Options.Create(otp));

        Assert.True(validator.Validate(null, new OpsOptions { Operators = ["0209000001"] }).Succeeded);
        Assert.False(validator.Validate(null, new OpsOptions { Operators = ["0209000001", "+233 20 999 9999"] }).Succeeded);
    }

    private static OtpOptions ValidOtp() => new() { Pepper = new string('p', 32) };
}
