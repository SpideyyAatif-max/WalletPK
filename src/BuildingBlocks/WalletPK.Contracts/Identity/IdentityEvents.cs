using WalletPK.Messaging;
using WalletPK.Messaging.Events;

namespace WalletPK.Contracts.Identity;

// Integration events published by the Identity service on the "identity.events" topic.
// Every event is keyed by the user ID, so one user's events are consumed in order.

/// <summary>A new account was created. The Ledger opens the user's wallet when it sees this (UserRegisteredHandler).</summary>
/// <param name="UserId">The new user.</param>
/// <param name="PhoneNumber">E.164 mobile number; it is also the wallet number customers send money to.</param>
/// <param name="KycTier">Starting KYC tier, always "L0".</param>
/// <param name="RegisteredAt">When the account was created.</param>
[IntegrationEvent("identity.user_registered", KafkaTopics.IdentityEvents)]
public sealed record UserRegistered(Guid UserId, string PhoneNumber, string KycTier, DateTimeOffset RegisteredAt) : IntegrationEvent
{
    public override string GetPartitionKey() => UserId.ToString();
}

/// <summary>A device became trusted after OTP verification (new phone, or a removed phone added back).</summary>
/// <param name="UserId">The device's owner.</param>
/// <param name="DeviceId">The trusted device.</param>
/// <param name="CoolingOffUntil">End of the new-device cooling-off period, if any (Fraud watches these devices closely).</param>
/// <param name="BoundAt">When the device was trusted.</param>
/// <param name="SimChangedAt">
/// When the user's number last moved to a new SIM, as the network told Identity when the device was trusted
/// (M10.F4); null when it knows of none. A new phone right after a SIM change is how a SIM swap looks.
/// </param>
/// <param name="DeviceName">The name the app gave the device, for the "new phone" alert.</param>
[IntegrationEvent("identity.device_bound", KafkaTopics.IdentityEvents)]
public sealed record DeviceBound(Guid UserId, Guid DeviceId, DateTimeOffset? CoolingOffUntil, DateTimeOffset BoundAt, DateTimeOffset? SimChangedAt = null, string? DeviceName = null) : IntegrationEvent
{
    public override string GetPartitionKey() => UserId.ToString();
}

/// <summary>The user's KYC tier went up, so their limits did too.</summary>
/// <param name="UserId">The upgraded user.</param>
/// <param name="PreviousTier">For example "L0".</param>
/// <param name="NewTier">For example "L1".</param>
/// <param name="UpgradedAt">When the upgrade happened.</param>
[IntegrationEvent("identity.kyc_upgraded", KafkaTopics.IdentityEvents)]
public sealed record KycUpgraded(Guid UserId, string PreviousTier, string NewTier, DateTimeOffset UpgradedAt) : IntegrationEvent
{
    public override string GetPartitionKey() => UserId.ToString();
}

/// <summary>
/// The user confirmed a stepped-up payment (M10.4): with a texted code, by approving it on another of their
/// phones, or with a face check (M10.F). The Fraud service lets the user's next payment from
/// <paramref name="DeviceId"/> that would need a step-up through, until <paramref name="ValidUntil"/>.
/// </summary>
/// <param name="UserId">Who confirmed.</param>
/// <param name="DeviceId">The device the payment must come from, if known.</param>
/// <param name="ConfirmedAt">When it was confirmed.</param>
/// <param name="ValidUntil">When the confirmation lapses unused.</param>
/// <param name="Method">"sms", "device" or "face".</param>
[IntegrationEvent("identity.payment_step_up_confirmed", KafkaTopics.IdentityEvents)]
public sealed record PaymentStepUpConfirmed(Guid UserId, Guid? DeviceId, DateTimeOffset ConfirmedAt, DateTimeOffset ValidUntil, string? Method = null) : IntegrationEvent
{
    public override string GetPartitionKey() => UserId.ToString();
}

/// <summary>
/// A payment on a new phone waits for the user to approve it on one of their other phones (M10.F2).
/// Notifications puts the question on those phones.
/// </summary>
/// <param name="UserId">Whose payment.</param>
/// <param name="ApprovalId">Answer it at /api/identity/approvals/{id}.</param>
/// <param name="DeviceId">The new phone asking.</param>
/// <param name="DeviceName">Its name, to show the user.</param>
/// <param name="RequestedAt">When it asked.</param>
/// <param name="ExpiresAt">When the question lapses.</param>
[IntegrationEvent("identity.step_up_approval_requested", KafkaTopics.IdentityEvents)]
public sealed record StepUpApprovalRequested(Guid UserId, Guid ApprovalId, Guid DeviceId, string DeviceName, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt) : IntegrationEvent
{
    public override string GetPartitionKey() => UserId.ToString();
}

/// <summary>
/// The user said "This wasn't me" about a phone on their account (M10.F5): Identity removed it and signed it
/// out; the Fraud service freezes the wallets, opens a case and looks for the wallets it tried to pay.
/// </summary>
/// <param name="UserId">Whose account.</param>
/// <param name="DeviceId">The phone they did not add.</param>
/// <param name="DeviceName">Its name.</param>
/// <param name="ReportedFromDeviceId">The trusted phone the report came from.</param>
/// <param name="ReportedAt">When.</param>
[IntegrationEvent("identity.device_reported", KafkaTopics.IdentityEvents)]
public sealed record DeviceReported(Guid UserId, Guid DeviceId, string DeviceName, Guid ReportedFromDeviceId, DateTimeOffset ReportedAt) : IntegrationEvent
{
    public override string GetPartitionKey() => UserId.ToString();
}
