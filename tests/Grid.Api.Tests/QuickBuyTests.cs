using System.Net.Http.Json;
using System.Text.Json;
using Grid.Api.Features.BillPayments;
using Grid.Api.Features.QuickBuy;
using Grid.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry.Logs;
using Rig = Grid.Api.Tests.BillPaymentFlowTests.Rig;

namespace Grid.Api.Tests;

internal static class QuickBuyRig
{
    public const string Own = "0551234567", OwnStored = "233551234567";

    public static QuickBuyOptions QuickBuy(this Rig rig) => rig.Factory.Services.GetRequiredService<IOptions<QuickBuyOptions>>().Value;

    public static async Task<JsonElement> StatusAsync(this Rig rig) => await Json.ExpectSuccessAsync(await rig.Client.GetAsync("/api/v1/quick-buy"));

    public static async Task<string> StateAsync(this Rig rig) => (await rig.StatusAsync()).GetProperty("state").GetString()!;

    public static Task<HttpResponseMessage> TurnOnAsync(this Rig rig) => rig.Client.PostAsync("/api/v1/quick-buy/mandate", null);

    public static Task<HttpResponseMessage> TurnOffAsync(this Rig rig) => rig.Client.DeleteAsync("/api/v1/quick-buy/mandate");

    public static Task<HttpResponseMessage> VerifyAsync(this Rig rig, string code) =>
        rig.Client.PostAsJsonAsync("/api/v1/quick-buy/mandate/verify", new { code });

    public static async Task ApproveAsync(this Rig rig)
    {
        await Json.ExpectSuccessAsync(await rig.TurnOnAsync());
        rig.Simulator.SetMandate("APPROVED");
        await rig.PumpAsync();
        Assert.Equal("On", await rig.StateAsync());
    }

    public static Task<HttpResponseMessage> BuyAsync(this Rig rig, string amount = "2.00", string key = "qb-1", string product = "MtnAirtime",
        string number = Own, string? bundle = null) =>
        rig.PlaceAsync(new { productCode = product, accountNumber = number, amount = Rig.Ghs(amount), bundle, directDebit = true }, key);

    public static async Task<JsonElement> AskAsync(this Rig rig, ParsedPurchase? answer, string text = "a request")
    {
        rig.Factory.Parser.Answer = answer;
        return await Json.ExpectSuccessAsync(await rig.Client.PostAsJsonAsync("/api/v1/quick-buy/requests", new { text }));
    }

    public static Task<Mandate> MandateAsync(this Rig rig) => rig.Factory.WithDbAsync(db => db.Mandates.AsNoTracking().SingleAsync());

    public static Task<HttpResponseMessage> MandateCallbackAsync(this Rig rig, string status, string? reference = null)
    {
        var m = rig.Simulator.Mandate!;
        return rig.Client.PostAsJsonAsync(new Uri(m.CallbackUrl).AbsolutePath, new
        {
            CustomerMsisdn = m.Phone, VerificationType = m.Verification, PreapprovalStatus = status, HubtelPreapprovalId = m.HubtelId,
            ClientReferenceId = reference ?? m.Reference, CreatedAt = DateTimeOffset.UtcNow,
        });
    }

    public static string Amount(this JsonElement e, string name) => e.GetProperty(name).GetProperty("amount").GetString()!;
}

/// <summary>Turning Quick Buy on and off.</summary>
public sealed class QuickBuyMandateTests
{
    [Fact]
    public async Task Approving_by_USSD_turns_it_on_after_Hubtel_confirms()
    {
        await using var rig = await Rig.CreateAsync();
        var off = await rig.StatusAsync();
        Assert.True(off.GetProperty("available").GetBoolean());
        Assert.Equal("Off", off.GetProperty("state").GetString());
        Assert.Equal("20.00", off.Amount("maxPerPurchase"));
        Assert.Equal("50.00", off.Amount("remainingToday"));

        var pending = await Json.ExpectSuccessAsync(await rig.TurnOnAsync());
        Assert.Equal("Pending", pending.GetProperty("state").GetString());
        Assert.Equal("USSD", pending.GetProperty("approval").GetProperty("method").GetString());
        Assert.Equal(QuickBuyRig.OwnStored, rig.Simulator.Mandate!.Phone);
        Assert.Equal("mtn-gh-direct-debit", rig.Simulator.Mandate.Channel);

        rig.Simulator.SetMandate("APPROVED");
        await Json.ExpectSuccessAsync(await rig.MandateCallbackAsync("APPROVED"));
        await rig.RunDueAsync();
        Assert.Equal("On", await rig.StateAsync());
        var events = await rig.Factory.WithDbAsync(db => db.OrderEvents.Where(e => e.OrderId == null).Select(e => e.Kind).ToListAsync());
        Assert.Contains("MandateRequested", events);
        Assert.Contains("MandateApproved", events);
    }

    [Fact]
    public async Task A_callback_alone_cannot_turn_it_on()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.TurnOnAsync();
        await Json.ExpectSuccessAsync(await rig.MandateCallbackAsync("APPROVED"));
        await rig.RunDueAsync();
        Assert.Equal("Pending", await rig.StateAsync());
        await Json.ExpectErrorAsync(await rig.MandateCallbackAsync("APPROVED", reference: "someone-else"), 400, "payments.callback_mismatch");
    }

    [Fact]
    public async Task Approving_by_code_checks_it_with_Hubtel_and_limits_guesses()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Simulator.ConfigureMandates(start: "otp");
        var approval = (await Json.ExpectSuccessAsync(await rig.TurnOnAsync())).GetProperty("approval");
        Assert.Equal("OTP", approval.GetProperty("method").GetString());
        Assert.Equal("HNRM", approval.GetProperty("codePrefix").GetString());

        await Json.ExpectErrorAsync(await rig.VerifyAsync("12"), 400, "validation.failed");
        await Json.ExpectErrorAsync(await rig.VerifyAsync("9999"), 400, "quick_buy.code_invalid");
        Assert.Equal("On", (await Json.ExpectSuccessAsync(await rig.VerifyAsync("1234"))).GetProperty("state").GetString());
        Assert.Contains("verify HNRM-1234", rig.Simulator.MandateCalls);

        await rig.TurnOffAsync();
        await rig.TurnOnAsync();
        for (var i = 0; i < MandateService.MaxOtpAttempts; i++) await Json.ExpectErrorAsync(await rig.VerifyAsync("9999"), 400, "quick_buy.code_invalid");
        await Json.ExpectErrorAsync(await rig.VerifyAsync("1234"), 429, "quick_buy.code_attempts_exceeded");
        Assert.Equal("Failed", await rig.StateAsync());
    }

    [Fact]
    public async Task A_lost_answer_is_found_by_a_status_check_without_prompting_twice()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Simulator.ConfigureMandates(start: "lost");
        Assert.Equal("Pending", (await Json.ExpectSuccessAsync(await rig.TurnOnAsync())).GetProperty("state").GetString());
        await rig.TurnOnAsync(); // An impatient second tap.
        rig.Simulator.SetMandate("APPROVED");
        await rig.PumpAsync();
        Assert.Equal("On", await rig.StateAsync());
        Assert.Single(rig.Simulator.MandateCalls, "initiate");
    }

    [Fact]
    public async Task Two_taps_at_once_prompt_once()
    {
        await using var rig = await Rig.CreateAsync();
        await Task.WhenAll(rig.TurnOnAsync(), rig.TurnOnAsync(), rig.TurnOnAsync());
        Assert.Single(rig.Simulator.MandateCalls, "initiate");
    }

    [Theory]
    [InlineData("REJECTED")]
    [InlineData("EXPIRED")]
    public async Task A_declined_approval_ends_and_can_be_asked_for_again(string status)
    {
        await using var rig = await Rig.CreateAsync();
        await rig.TurnOnAsync();
        rig.Simulator.SetMandate(status);
        await rig.PumpAsync();
        Assert.Equal("Failed", await rig.StateAsync());
        await rig.ApproveAsync();
    }

    [Fact]
    public async Task An_approval_Hubtel_refuses_or_nobody_answers_fails()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Simulator.ConfigureMandates(start: "reject");
        Assert.Equal("Failed", (await Json.ExpectSuccessAsync(await rig.TurnOnAsync())).GetProperty("state").GetString());

        rig.Simulator.ConfigureMandates(start: "ussd");
        await rig.TurnOnAsync();
        await rig.PumpAsync();
        Assert.Equal("Pending", await rig.StateAsync());
        rig.Factory.Time.Advance(MandateService.ExpiresAfter);
        await rig.PumpAsync();
        var m = await rig.MandateAsync();
        Assert.Equal((MandateState.Failed, "mandate.expired"), (m.State, m.Error));
        Assert.Null(m.NextCheckAt);
    }

    [Fact]
    public async Task Turning_off_cancels_with_Hubtel_and_turning_on_again_reactivates()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        Assert.Equal("Off", (await Json.ExpectSuccessAsync(await rig.TurnOffAsync())).GetProperty("state").GetString());
        Assert.Contains("cancel " + QuickBuyRig.OwnStored, rig.Simulator.MandateCalls);
        await Json.ExpectErrorAsync(await rig.BuyAsync(), 409, "quick_buy.not_on");

        // A late callback for the old approval, or for the cancellation itself, changes nothing.
        await rig.MandateCallbackAsync("CANCELLED");
        await rig.PumpAsync();
        Assert.Equal("Off", await rig.StateAsync());
        Assert.Single(rig.Simulator.MandateCalls, c => c.StartsWith("cancel"));

        await rig.ApproveAsync();
        Assert.Contains("reactivate", rig.Simulator.MandateCalls);
        Assert.Single(rig.Simulator.MandateCalls, "initiate");
    }

    [Fact]
    public async Task A_mandate_Hubtel_cannot_reactivate_starts_afresh()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        await rig.TurnOffAsync();
        rig.Simulator.ConfigureMandates(reactivate: "reject");
        await rig.ApproveAsync();
        Assert.Equal(2, rig.Simulator.MandateCalls.Count(c => c == "initiate"));
    }

    [Fact]
    public async Task Turning_off_stops_debits_even_while_Hubtel_is_unreachable_and_keeps_trying()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        rig.Simulator.ConfigureMandates(cancel: "http-error");
        Assert.Equal("Off", (await Json.ExpectSuccessAsync(await rig.TurnOffAsync())).GetProperty("state").GetString());
        await Json.ExpectErrorAsync(await rig.BuyAsync(), 409, "quick_buy.not_on");
        Assert.NotNull((await rig.MandateAsync()).NextCheckAt);

        // The account can't be erased while the network still holds the approval.
        await Json.ExpectErrorAsync(await rig.Client.DeleteAsync("/api/v1/consumers/me"), 409, "account.deletion_blocked");

        rig.Simulator.ConfigureMandates(cancel: "accept");
        await rig.PumpAsync();
        Assert.Null((await rig.MandateAsync()).NextCheckAt);
        Assert.Equal("CANCELLED", rig.Simulator.Mandate!.Status);
    }

    [Fact]
    public async Task Deleting_the_account_cancels_the_mandate_and_erases_it()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        await Json.ExpectSuccessAsync(await rig.Client.DeleteAsync("/api/v1/consumers/me"));
        Assert.Equal("CANCELLED", rig.Simulator.Mandate!.Status);
        Assert.False(await rig.Factory.WithDbAsync(db => db.Mandates.AnyAsync()));
        Assert.True(await rig.Factory.WithDbAsync(db => db.Consumers.AllAsync(c => c.PhoneNumber != QuickBuyRig.OwnStored)));
    }

    [Fact]
    public async Task Only_pilot_numbers_on_a_supported_network_are_offered_it()
    {
        await using var rig = await Rig.CreateAsync();
        async Task<bool> Offered(string phone)
        {
            var client = (await rig.Factory.SignInAsync(phone, fullName: "Someone")).Client;
            var available = (await Json.ExpectSuccessAsync(await client.GetAsync("/api/v1/quick-buy"))).GetProperty("available").GetBoolean();
            if (!available) await Json.ExpectErrorAsync(await client.PostAsync("/api/v1/quick-buy/mandate", null), 403, "quick_buy.unavailable");
            return available;
        }
        Assert.False(await Offered("0551230000"));
        rig.QuickBuy().OpenToEveryone = true;
        Assert.True(await Offered("0201230000"));
        Assert.False(await Offered("0271230000")); // AirtelTigo has no Direct Debit.
        Assert.False(await Offered("0209999999")); // An app-store review account.
    }

    [Fact]
    public async Task Switching_Quick_Buy_off_stops_debits_but_customers_can_still_cancel()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        rig.QuickBuy().Enabled = false;
        var status = await rig.StatusAsync();
        Assert.False(status.GetProperty("available").GetBoolean());
        Assert.Equal("On", status.GetProperty("state").GetString());
        await Json.ExpectErrorAsync(await rig.BuyAsync(), 403, "quick_buy.unavailable");
        await Json.ExpectErrorAsync(await rig.Client.PostAsJsonAsync("/api/v1/quick-buy/requests", new { text = "5 airtime" }), 403, "quick_buy.unavailable");
        Assert.Equal("Off", (await Json.ExpectSuccessAsync(await rig.TurnOffAsync())).GetProperty("state").GetString());
        Assert.Equal("CANCELLED", rig.Simulator.Mandate!.Status);
    }

    [Fact]
    public async Task Logs_never_hold_the_phone_number_or_the_request()
    {
        var logs = new List<LogRecord>();
        await using var rig = await Rig.CreateAsync(spans: [], logs: logs);
        await rig.ApproveAsync();
        await rig.AskAsync(null, "please zebra 0551234567 now");
        rig.Simulator.ConfigureMandates(cancel: "lost");
        await rig.TurnOffAsync();

        List<LogRecord> records;
        lock (logs) records = [.. logs];
        Assert.Contains(records, r => r.FormattedMessage?.Contains("23355****567/cancel") == true);
        Assert.DoesNotContain(records, r => r.FormattedMessage?.Contains(QuickBuyRig.OwnStored) == true || r.FormattedMessage?.Contains("zebra") == true);
    }
}

/// <summary>Paying with it, and what typed requests turn into.</summary>
public sealed class QuickBuyPurchaseTests
{
    [Fact]
    public async Task Buying_debits_the_approved_wallet_and_delivers_like_any_order()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        var order = await Json.ExpectSuccessAsync(await rig.BuyAsync());
        var id = order.GetProperty("id").GetGuid();
        Assert.True(order.GetProperty("directDebit").GetBoolean());
        Assert.False(order.TryGetProperty("nextAction", out var next) && next.ValueKind != JsonValueKind.Null);
        Assert.Equal("mtn-gh", order.GetProperty("payment").GetProperty("channel").GetString());

        var debit = rig.Simulator.Snapshot.Collection.Body;
        Assert.Equal("mtn-gh-direct-debit", debit.GetProperty("Channel").GetString());
        Assert.Equal(QuickBuyRig.OwnStored, debit.GetProperty("CustomerMsisdn").GetString());
        Assert.Equal(2m, debit.GetProperty("Amount").GetDecimal());

        await rig.DeliverAsync(id);
        Assert.Equal("Completed", (await rig.OrderAsync(id)).GetProperty("status").GetString());
        Assert.Equal("48.00", (await rig.StatusAsync()).Amount("remainingToday"));
    }

    [Fact]
    public async Task An_ordinary_order_still_prompts_the_wallet()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        var order = await Json.ExpectSuccessAsync(await rig.PlaceAsync(new { productCode = "MtnAirtime", amount = Rig.Ghs("30.00") }));
        Assert.Equal("ApproveOnPhone", order.GetProperty("nextAction").GetProperty("kind").GetString());
        Assert.Equal("mtn-gh", rig.Simulator.Snapshot.Collection.Body.GetProperty("Channel").GetString());
        Assert.Equal("50.00", (await rig.StatusAsync()).Amount("remainingToday"));
        // The stored hash must match what an older app version's identical request produces.
        Assert.DoesNotContain("DirectDebit", JsonSerializer.Serialize(new CreateOrderRequest("MtnAirtime", new MoneyDto("1.00"))));
    }

    [Fact]
    public async Task The_same_key_debits_once_and_a_lost_answer_is_never_sent_again()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        rig.Simulator.Configure(collection: "lost");
        var first = await Json.ExpectSuccessAsync(await rig.BuyAsync());
        var again = await Json.ExpectSuccessAsync(await rig.BuyAsync());
        Assert.Equal(first.GetProperty("id").GetGuid(), again.GetProperty("id").GetGuid());
        await rig.PumpAsync();
        Assert.Equal(1, rig.Simulator.Snapshot.CollectionCalls);
    }

    [Fact]
    public async Task Everything_outside_the_rules_is_refused_before_Hubtel_is_asked()
    {
        await using var rig = await Rig.CreateAsync();
        await Json.ExpectErrorAsync(await rig.BuyAsync(), 409, "quick_buy.not_on");
        await rig.TurnOnAsync();
        await Json.ExpectErrorAsync(await rig.BuyAsync(), 409, "quick_buy.not_on"); // Asked for, not approved.
        rig.Simulator.SetMandate("APPROVED");
        await rig.PumpAsync();

        await Json.ExpectErrorAsync(await rig.BuyAsync(number: "0244000111"), 400, "quick_buy.unsupported");
        await Json.ExpectErrorAsync(await rig.BuyAsync(product: "TelecelAirtime"), 400, "quick_buy.unsupported");
        await Json.ExpectErrorAsync(await rig.PlaceAsync(new { productCode = "EcgPrepaid", amount = Rig.Ghs("5.00"), directDebit = true }), 400, "quick_buy.unsupported");
        await Json.ExpectErrorAsync(await rig.BuyAsync("20.01"), 400, "quick_buy.purchase_limit");
        Assert.Equal(0, rig.Simulator.Snapshot.CollectionCalls);
    }

    [Fact]
    public async Task Two_purchases_at_once_cannot_pass_the_daily_limit_together()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        await Json.ExpectSuccessAsync(await rig.BuyAsync("20.00", "a"));

        // Holding the customer's lock makes the two overlap for certain: neither may decide until it is free.
        var owner = (await rig.MandateAsync()).ConsumerId;
        Task<HttpResponseMessage>[] racing = [];
        await rig.Factory.WithDbAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await OrderLocks.AdvisoryAsync(db, $"quick-buy:{owner}", CancellationToken.None);
            racing = [rig.BuyAsync("20.00", "b"), rig.BuyAsync("20.00", "c")];
            await Task.Delay(1000);
            Assert.DoesNotContain(racing, t => t.IsCompleted);
            await tx.CommitAsync();
            return true;
        });
        var both = await Task.WhenAll(racing);
        Assert.Single(both, r => r.IsSuccessStatusCode);
        var refused = await Json.ExpectErrorAsync(both.Single(r => !r.IsSuccessStatusCode), 409, "quick_buy.daily_limit");
        Assert.Equal("10.00", refused.GetProperty("detail").Amount("remaining"));
        Assert.Equal(2, rig.Simulator.Snapshot.CollectionCalls);

        rig.Factory.Time.Advance(TimeSpan.FromDays(1));
        var tomorrow = await rig.Factory.ResumeAsync(QuickBuyRig.Own);
        Assert.Equal("50.00", (await Json.ExpectSuccessAsync(await tomorrow.GetAsync("/api/v1/quick-buy"))).Amount("remainingToday"));
    }

    [Fact]
    public async Task A_refused_debit_frees_the_limit_and_notices_an_approval_withdrawn_on_the_network()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        rig.Simulator.Configure(collection: "reject");
        Assert.Equal("PaymentFailed", (await Json.ExpectSuccessAsync(await rig.BuyAsync())).GetProperty("status").GetString());
        Assert.Equal("50.00", (await rig.StatusAsync()).Amount("remainingToday"));
        await rig.RunDueAsync();
        Assert.Equal("On", await rig.StateAsync()); // Hubtel still holds it: perhaps the wallet was empty.

        await rig.BuyAsync(key: "qb-2");
        rig.Simulator.SetMandate("CANCELLED");
        await rig.RunDueAsync();
        Assert.Equal("Off", await rig.StateAsync());
    }

    [Fact]
    public async Task A_delivery_that_fails_is_refunded()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        rig.Simulator.Configure(purchase: "reject");
        var id = (await Json.ExpectSuccessAsync(await rig.BuyAsync())).GetProperty("id").GetGuid();
        rig.Simulator.SetStatus((await rig.OrderRowAsync(id)).ClientReference, "Paid");
        await rig.PumpAsync();
        await rig.PumpAsync();
        Assert.Equal("Refunding", (await rig.OrderAsync(id)).GetProperty("status").GetString());
        Assert.Single(rig.Simulator.Snapshot.Refunds);
    }

    // ---- Requests ----

    [Fact]
    public async Task Airtime_requests_become_a_card_or_ask_for_the_amount()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        var ready = await rig.AskAsync(new(PurchaseKind.Airtime, 2m));
        Assert.Equal("Ready", ready.GetProperty("status").GetString());
        Assert.Equal("MtnAirtime", ready.GetProperty("productCode").GetString());
        Assert.Equal(QuickBuyRig.OwnStored, ready.GetProperty("accountNumber").GetString());
        Assert.Equal("2.00", ready.Amount("amount"));

        Assert.Equal("NeedsAmount", (await rig.AskAsync(new(PurchaseKind.Airtime))).GetProperty("status").GetString());
        foreach (var (amount, says) in new[] { (0.5m, "smallest"), (20.01m, "up to GH₵ 20.00"), (2.005m, "catch"), (-2m, "catch") })
        {
            var no = await rig.AskAsync(new(PurchaseKind.Airtime, amount));
            Assert.Equal("Unsupported", no.GetProperty("status").GetString());
            Assert.Contains(says, no.GetProperty("message").GetString());
        }

        await rig.BuyAsync("20.00", "a"); await rig.BuyAsync("20.00", "b");
        Assert.Contains("GH₵ 10.00 left", (await rig.AskAsync(new(PurchaseKind.Airtime, 15m))).GetProperty("message").GetString());
        Assert.Equal("10.00", (await rig.AskAsync(new(PurchaseKind.Airtime))).Amount("maxAmount"));
        Assert.Equal(2, rig.Simulator.Snapshot.CollectionCalls); // Asking never charges.
    }

    [Fact]
    public async Task Data_requests_match_a_live_bundle_within_the_limit_or_offer_the_closest()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ApproveAsync();
        var byPrice = await rig.AskAsync(new(PurchaseKind.Data, 3m));
        Assert.Equal("Ready", byPrice.GetProperty("status").GetString());
        var bundle = byPrice.GetProperty("bundle");
        Assert.Equal(("349.24MB", "data_bundle_3"), (bundle.GetProperty("label").GetString(), bundle.GetProperty("value").GetString()));
        await Json.ExpectSuccessAsync(await rig.BuyAsync(byPrice.Amount("amount"), product: "MtnData", bundle: "data_bundle_3"));

        var bySize = await rig.AskAsync(new(PurchaseKind.Data, null, 1.19m * 1024));
        Assert.Equal("20.00", bySize.Amount("amount"));

        var close = await rig.AskAsync(new(PurchaseKind.Data, null, 1024m));
        Assert.Equal("ChooseBundle", close.GetProperty("status").GetString());
        var labels = close.GetProperty("bundles").EnumerateArray().Select(b => b.GetProperty("label").GetString()).ToList();
        Assert.Equal(["1.19GB", "349.24MB", "17.79MB"], labels); // The GHS 40 bundle is over the limit.

        var open = await rig.AskAsync(new(PurchaseKind.Data));
        Assert.Equal("17.79MB", open.GetProperty("bundles")[0].GetProperty("label").GetString());
        // Right price, wrong size: never a silent substitute.
        Assert.Equal("ChooseBundle", (await rig.AskAsync(new(PurchaseKind.Data, 3m, 1024m))).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Other_people_other_things_and_unread_requests_are_turned_down()
    {
        await using var rig = await Rig.CreateAsync();
        await Json.ExpectErrorAsync(await rig.Client.PostAsJsonAsync("/api/v1/quick-buy/requests", new { text = "5 airtime" }), 409, "quick_buy.not_on");
        await rig.ApproveAsync();
        Assert.Contains("your own number", (await rig.AskAsync(new(PurchaseKind.Airtime, 5m, ForSomeoneElse: true))).GetProperty("message").GetString());
        Assert.Contains("one airtime or data", (await rig.AskAsync(new(PurchaseKind.Other))).GetProperty("message").GetString());
        Assert.Contains("didn't catch", (await rig.AskAsync(null)).GetProperty("message").GetString());
        await Json.ExpectErrorAsync(await rig.Client.PostAsJsonAsync("/api/v1/quick-buy/requests", new { text = new string('x', 201) }), 400, "validation.failed");

        // Phone numbers stay with GRID; someone else's never reaches the model at all.
        rig.Factory.Parser.Seen.Clear();
        await rig.AskAsync(new(PurchaseKind.Airtime, 5m), "5 cedis airtime to 055 123 4567");
        Assert.Equal(["5 cedis airtime to my number"], rig.Factory.Parser.Seen);
        Assert.Equal("Unsupported", (await rig.AskAsync(new(PurchaseKind.Airtime, 5m), "5 airtime for +233 24 400 0111")).GetProperty("status").GetString());
        Assert.Single(rig.Factory.Parser.Seen);
    }
}
