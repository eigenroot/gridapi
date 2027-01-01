using System.Net;
using System.Text;
using System.Text.Json;
using Grid.Api.Features.QuickBuy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grid.Api.Tests;

/// <summary>The real request reader against a canned OpenAI reply. What the model itself understands is measured by <see cref="PhraseTests"/>.</summary>
public class PurchaseParserTests
{
    private sealed class Canned(Func<HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return reply();
        }
    }

    private static HttpResponseMessage Message(string text, string status = "completed", string type = "output_text") => Json(HttpStatusCode.OK, new
    {
        id = "resp_1", status,
        output = new object[]
        {
            new { type = "reasoning", summary = Array.Empty<string>() },
            new { type = "message", role = "assistant", content = new[] { type == "refusal" ? (object)new { type, refusal = text } : new { type, text } } },
        },
    });

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(HttpStatusCode status, string code) => Json(status, new { error = new { message = "about GHS 2 airtime", code } });

    private static async Task<(ParsedPurchase? Result, Canned Server)> ParseAsync(Func<HttpResponseMessage> reply)
    {
        var server = new Canned(reply);
        var parser = new OpenAiPurchaseParser(new HttpClient(server), Options.Create(new QuickBuyOptions { OpenAiApiKey = "test" }), NullLogger<OpenAiPurchaseParser>.Instance);
        return (await parser.ParseAsync("GHS 2 airtime", CancellationToken.None), server);
    }

    private static string Reply(string kind = "airtime", string amount = "2", string size = "null", string unit = "null", string other = "false") =>
        $$"""{"kind":"{{kind}}","amount_ghs":{{amount}},"data_size":{{size}},"data_unit":{{unit}},"for_someone_else":{{other}}}""";

    [Fact]
    public async Task Sends_one_small_schema_bound_request_that_is_not_stored()
    {
        var (result, server) = await ParseAsync(() => Message(Reply()));
        Assert.Equal(new ParsedPurchase(PurchaseKind.Airtime, 2m), result);
        var body = JsonDocument.Parse(Assert.Single(server.Bodies)).RootElement;
        Assert.Equal("gpt-6-luna", body.GetProperty("model").GetString());
        Assert.Equal("none", body.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(body.GetProperty("store").GetBoolean());
        var format = body.GetProperty("text").GetProperty("format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.True(format.GetProperty("strict").GetBoolean());
        Assert.Contains("GHS 2 airtime", body.GetProperty("input").GetString());
    }

    [Fact]
    public async Task Sizes_become_megabytes_and_missing_values_stay_missing()
    {
        Assert.Equal(new ParsedPurchase(PurchaseKind.Data, null, 1536m), (await ParseAsync(() => Message(Reply("data", "null", "1.5", "\"GB\"")))).Result);
        Assert.Equal(new ParsedPurchase(PurchaseKind.Airtime), (await ParseAsync(() => Message(Reply(amount: "null")))).Result);
        Assert.Equal(new ParsedPurchase(PurchaseKind.Airtime, 5m, ForSomeoneElse: true), (await ParseAsync(() => Message(Reply(amount: "5", other: "true")))).Result);
    }

    [Fact]
    public async Task Refusals_cut_off_replies_errors_and_nonsense_are_unread()
    {
        Assert.Null((await ParseAsync(() => Message(Reply(), type: "refusal"))).Result);
        Assert.Null((await ParseAsync(() => Message(Reply(), "incomplete"))).Result);
        Assert.Null((await ParseAsync(() => Message("{\"kind\":\"airtime\"}"))).Result);
        Assert.Null((await ParseAsync(() => Message("not json"))).Result);
        Assert.Null((await ParseAsync(() => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") })).Result);
        Assert.Null((await ParseAsync(() => throw new HttpRequestException("no network"))).Result);
    }

    [Fact]
    public async Task A_passing_failure_is_tried_once_more_and_a_rejected_request_is_not()
    {
        var calls = 0;
        var (result, _) = await ParseAsync(() => ++calls == 1 ? Error(HttpStatusCode.ServiceUnavailable, "server_error") : Message(Reply()));
        Assert.Equal(new ParsedPurchase(PurchaseKind.Airtime, 2m), result);
        Assert.Equal(2, (await ParseAsync(() => Error(HttpStatusCode.TooManyRequests, "slow_down"))).Server.Bodies.Count);
        Assert.Single((await ParseAsync(() => Error(HttpStatusCode.Unauthorized, "invalid_api_key"))).Server.Bodies);
    }

    [Theory]
    [InlineData("1.19GB", 1218.56)]
    [InlineData("Chat Monthly · 2 GB", 2048)]
    [InlineData("349.24MB", 349.24)]
    [InlineData("512KB", 0.5)]
    public void Bundle_names_give_their_size(string label, double megabytes) => Assert.Equal((decimal)megabytes, DataSizes.Find(label));

    [Fact]
    public void A_name_without_a_size_has_none() => Assert.Null(DataSizes.Find("Kokrokoo"));

    [Fact]
    public void Options_need_a_key_sane_limits_and_real_numbers_only_when_on()
    {
        static bool Passes(Action<QuickBuyOptions> change)
        {
            var o = new QuickBuyOptions { Enabled = true, OpenAiApiKey = "key" };
            change(o);
            return new QuickBuyOptionsValidator().Validate(null, o).Succeeded;
        }
        Assert.True(Passes(_ => { }));
        Assert.True(Passes(o => { o.Enabled = false; o.OpenAiApiKey = ""; }));
        Assert.False(Passes(o => o.OpenAiApiKey = ""));
        Assert.False(Passes(o => o.MaxPerDay = 10m));
        Assert.False(Passes(o => o.PilotPhones.Add("123")));
        // On but not open: nobody gets it until their number is listed.
        Assert.False(new QuickBuyOptions { Enabled = true }.IsOpenTo("233551234567"));
    }
}
