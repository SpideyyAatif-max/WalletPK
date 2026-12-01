using WalletPK.Common.Domain;
using WalletPK.Common.Identifiers;

namespace WalletPK.Identity.Domain.Users;

/// <summary>
/// The user confirmed that they are making a payment the fraud engine asked to step up: with a texted code,
/// by approving it on another phone or with a face check (<see cref="StepUpMethods"/>). It covers one payment
/// from <paramref name="DeviceId"/> until <paramref name="ValidUntil"/>.
/// </summary>
public sealed record PaymentStepUpConfirmed(UserId UserId, Guid? DeviceId, DateTimeOffset ConfirmedAt, DateTimeOffset ValidUntil, string Method = StepUpMethods.Sms) : DomainEvent(ConfirmedAt);

/// <summary>A payment on a new phone waits for approval on one of the user's other phones (M10.F2).</summary>
public sealed record StepUpApprovalRequested(UserId UserId, Guid ApprovalId, Guid DeviceId, string DeviceName, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt) : DomainEvent(RequestedAt);

/// <summary>How a stepped-up payment can be confirmed (M10.F).</summary>
public static class StepUpMethods
{
    /// <summary>A code texted to the number: not on a new phone or after a SIM change, where the texts may be someone else's.</summary>
    public const string Sms = "sms";

    /// <summary>Approved on another of the user's phones, one out of its cooling-off.</summary>
    public const string Device = "device";

    /// <summary>A live selfie matched with NADRA's photo for the user's CNIC.</summary>
    public const string Face = "face";
}
