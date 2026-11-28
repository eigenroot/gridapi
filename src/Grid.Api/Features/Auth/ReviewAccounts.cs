using Grid.Api.Common;
using Grid.Api.Features.Consumers;
using Grid.Api.Features.Marketplace;
using Microsoft.Extensions.Options;

namespace Grid.Api.Features.Auth;

/// <summary>
/// App-store review accounts: the phone numbers in <c>Otp:ReviewNumbers</c>, which sign in with a
/// fixed code and get no SMS so Google and Apple reviewers can get past sign-in.
///
/// Their code is shared with the store, so the accounts are read-only where money or real people
/// are involved: they can't pay a bill or book a service (a reviewer would otherwise send a Mobile
/// Money prompt to whatever number they typed, or a real job to real professionals), and a review
/// provider account is never offered real customers' jobs.
/// </summary>
public sealed class ReviewAccounts(IOptions<OtpOptions> options)
{
    private readonly List<string> _phones = [.. options.Value.ReviewNumbers.Keys
        .Select(p => PhoneNumbers.TryNormalize(p, out var n) ? n : null)
        .OfType<string>()
        .Distinct()];

    /// <summary>Review numbers in stored (233…) form.</summary>
    public IReadOnlyList<string> Phones => _phones;

    public bool Contains(string phoneNumber) => _phones.Contains(phoneNumber);

    /// <summary>Refuses anything that moves money or reaches real people for a review account.</summary>
    public void RequireRealAccount(Consumer consumer)
    {
        if (Contains(consumer.PhoneNumber))
        {
            throw new ApiException(403, "review.read_only",
                "This is an app review account. You can look around, but it can't pay bills or book services.");
        }
    }
}

/// <summary>A review number's code is shared with app stores, so it must never open GRID Ops.</summary>
public sealed class ReviewNumbersNotOperatorsValidator(IOptions<OtpOptions> otp) : IValidateOptions<OpsOptions>
{
    public ValidateOptionsResult Validate(string? name, OpsOptions ops)
    {
        var review = new ReviewAccounts(otp);
        var clash = ops.Operators
            .Select(p => PhoneNumbers.TryNormalize(p, out var n) ? n : null)
            .OfType<string>()
            .Where(review.Contains)
            .ToList();
        return clash.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"Ops:Operators can't include an app review number ({string.Join(", ", clash)}).");
    }
}
