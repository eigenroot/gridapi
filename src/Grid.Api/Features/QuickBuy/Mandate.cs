using Grid.Api.Data;
using Grid.Api.Features.BillPayments;

namespace Grid.Api.Features.QuickBuy;

/// <summary>
/// <see cref="Submitting"/> is committed before Hubtel is asked, so a lost answer is found by a
/// status check. <see cref="Cancelled"/> with a check still due means GRID has stopped debiting
/// but Hubtel hasn't confirmed the cancellation yet.
/// </summary>
public enum MandateState { Submitting, Pending, Approved, Failed, Cancelled }

/// <summary>
/// A customer's standing approval for GRID to debit their own Mobile Money wallet (Hubtel calls it
/// a preapproval). One row per customer, reused each time they turn Quick Buy on.
/// </summary>
public sealed class Mandate : Entity, IScheduled
{
    public Guid ConsumerId { get; set; }
    /// <summary>The number that was approved. A debit is refused if the customer's number differs.</summary>
    public required string Phone { get; set; }
    /// <summary>The wallet network as orders name it, e.g. <c>mtn-gh</c>.</summary>
    public required string Channel { get; set; }
    public required string ClientReference { get; set; }
    public string? HubtelId { get; set; }
    public MandateState State { get; set; }

    /// <summary>How the customer approves, which Hubtel chooses: <c>USSD</c> or <c>OTP</c>.</summary>
    public string? Verification { get; set; }
    public string? OtpPrefix { get; set; }
    public int OtpAttempts { get; set; }
    public string? Error { get; set; }

    /// <summary>When the customer agreed to Quick Buy in the app and asked for this approval.</summary>
    public DateTimeOffset RequestedAt { get; set; }
    /// <summary>When the wallet approval for <see cref="ClientReference"/> was confirmed.</summary>
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }

    public DateTimeOffset? NextCheckAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public int Checks { get; set; }
}
