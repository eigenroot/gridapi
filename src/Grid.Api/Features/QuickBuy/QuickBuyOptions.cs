using Grid.Api.Common;
using Microsoft.Extensions.Options;

namespace Grid.Api.Features.QuickBuy;

/// <summary>
/// Quick Buy: typed airtime and data requests paid by Hubtel Direct Debit, with no Mobile Money
/// PIN. Switching it off stops new approvals and debits at once; customers can still turn theirs off.
/// </summary>
public sealed class QuickBuyOptions
{
    public const string Section = "QuickBuy";

    public bool Enabled { get; set; }
    /// <summary>False while piloting: only <see cref="PilotPhones"/> see Quick Buy.</summary>
    public bool OpenToEveryone { get; set; }
    public List<string> PilotPhones { get; set; } = [];

    /// <summary>Before Hubtel's own charge, which is added on top.</summary>
    public decimal MaxPerPurchase { get; set; } = 20m;
    /// <summary>Per customer, midnight to midnight in Accra.</summary>
    public decimal MaxPerDay { get; set; } = 50m;

    /// <summary>The OpenAI model that reads requests. It never sees who is asking.</summary>
    public string Model { get; set; } = "gpt-6-luna";
    public string OpenAiApiKey { get; set; } = "";
    /// <summary>Per attempt; there is one retry.</summary>
    public int TimeoutSeconds { get; set; } = 6;

    public bool IsOpenTo(string phone) => Enabled
        && (OpenToEveryone || PilotPhones.Any(p => PhoneNumbers.TryNormalize(p, out var n) && n == phone));
}

public sealed class QuickBuyOptionsValidator : IValidateOptions<QuickBuyOptions>
{
    public ValidateOptionsResult Validate(string? name, QuickBuyOptions o)
    {
        if (!o.Enabled) return ValidateOptionsResult.Success;
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(o.OpenAiApiKey) || string.IsNullOrWhiteSpace(o.Model))
            errors.Add("QuickBuy needs OpenAiApiKey and Model.");
        if (o.MaxPerPurchase <= 0 || o.MaxPerDay < o.MaxPerPurchase)
            errors.Add("QuickBuy needs 0 < MaxPerPurchase ≤ MaxPerDay.");
        if (o.TimeoutSeconds is < 1 or > 30) errors.Add("QuickBuy:TimeoutSeconds must be 1–30.");
        foreach (var phone in o.PilotPhones.Where(p => !PhoneNumbers.TryNormalize(p, out _)))
            errors.Add($"QuickBuy:PilotPhones has an invalid phone number '{phone}'.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
