using WalletPK.Common.Domain;
using WalletPK.Common.Identifiers;
using WalletPK.Common.Results;

namespace WalletPK.Identity.Domain.Devices;

/// <summary>Raised when a device becomes trusted (new, or trusted again after being revoked).</summary>
public sealed record DeviceTrusted(DeviceId DeviceId, UserId UserId, DateTimeOffset TrustedAt, DateTimeOffset? CoolingOffUntil, DateTimeOffset? SimChangedAt = null, string? Name = null)
    : DomainEvent(TrustedAt);

/// <summary>Raised when the user says a phone on their account is not theirs (M10.F5).</summary>
public sealed record DeviceReported(DeviceId DeviceId, UserId UserId, string Name, DeviceId ReportedFrom, DateTimeOffset ReportedAt)
    : DomainEvent(ReportedAt);

public static class DeviceErrors
{
    public static Error Reported { get; } = Error.Forbidden(
        "identity.device_reported", "This phone was reported as not yours and cannot be added again. Please call WalletPK support.");
}

/// <summary>Raised when a device is removed from the user's trusted devices.</summary>
public sealed record DeviceRevoked(DeviceId DeviceId, UserId UserId, DateTimeOffset RevokedAt) : DomainEvent(RevokedAt);
