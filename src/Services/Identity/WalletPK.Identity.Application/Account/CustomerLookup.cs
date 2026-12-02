using WalletPK.Common.Identifiers;
using WalletPK.Common.Results;
using WalletPK.Identity.Application.Abstractions;
using WalletPK.Identity.Application.Limits;
using WalletPK.Identity.Domain.Devices;
using WalletPK.Identity.Domain.Kyc;
using WalletPK.Identity.Domain.Users;

namespace WalletPK.Identity.Application.Account;

/// <summary>A customer found by a staff search.</summary>
/// <param name="UserId">The customer.</param>
/// <param name="PhoneNumber">Their mobile number (E.164).</param>
/// <param name="FullName">The name on their verified CNIC, if they have one.</param>
/// <param name="KycTier">L0, L1 or L2.</param>
/// <param name="Status">Active, Locked or Frozen.</param>
/// <param name="Role">customer, merchant, agent or a staff role.</param>
/// <param name="CreatedAt">When they signed up.</param>
/// <param name="MatchedBy">id, phone, cnic or name.</param>
public sealed record CustomerMatch(
    UserId UserId, string PhoneNumber, string? FullName, KycTier KycTier, UserStatus Status, string Role, DateTimeOffset CreatedAt, string MatchedBy);

/// <summary>What NADRA verified (the CNIC itself stays encrypted; only its masked form is shown).</summary>
public sealed record CustomerKyc(string FullName, string CnicMasked, DateOnly DateOfBirth, DateTimeOffset VerifiedAt, string Reference);

/// <summary>A phone on the account, as staff see it.</summary>
public sealed record CustomerDevice(
    DeviceId DeviceId,
    string Name,
    DeviceStatus Status,
    DateTimeOffset TrustedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? CoolingOffUntil,
    DateTimeOffset? SimChangedAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? ReportedAt);

/// <summary>Identity's part of Customer 360 (M14.C5).</summary>
/// <param name="UserId">The customer.</param>
/// <param name="PhoneNumber">Their mobile number (E.164).</param>
/// <param name="Status">Active, Locked or Frozen.</param>
/// <param name="Role">customer, merchant, agent or a staff role.</param>
/// <param name="KycTier">L0, L1 or L2.</param>
/// <param name="CreatedAt">Signed up.</param>
/// <param name="LastLoginAt">Last logged in.</param>
/// <param name="LockedUntil">Locked after wrong MPINs until then.</param>
/// <param name="FailedMpinAttempts">Wrong MPINs in a row.</param>
/// <param name="Kyc">The verified CNIC, if any.</param>
/// <param name="Devices">Every phone, newest first, trusted or not.</param>
/// <param name="Limits">Limits and what is used today and this month.</param>
public sealed record CustomerProfile(
    UserId UserId,
    string PhoneNumber,
    UserStatus Status,
    string Role,
    KycTier KycTier,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt,
    DateTimeOffset? LockedUntil,
    int FailedMpinAttempts,
    CustomerKyc? Kyc,
    IReadOnlyList<CustomerDevice> Devices,
    LimitsSummary? Limits);

/// <summary>
/// Finds a customer for back-office staff (M14.C5) by user id, mobile number, CNIC (through its blind index,
/// never by decrypting) or the name on the CNIC, and gathers what Identity knows about them.
/// </summary>
public sealed class CustomerLookup(
    IUserRepository users,
    IKycProfileRepository profiles,
    IDeviceRepository devices,
    IBlindIndex blindIndex,
    LimitService limits,
    TimeProvider timeProvider)
{
    public const int MaxMatches = 20;

    public static readonly Error QueryTooShort = Error.Validation(
        "identity.customer_query_invalid", "Search by mobile number, CNIC (13 digits), user id, or at least 3 letters of the name.");

    public async Task<Result<IReadOnlyList<CustomerMatch>>> SearchAsync(string? query, CancellationToken cancellationToken)
    {
        var text = query?.Trim() ?? "";
        if (Guid.TryParse(text, out var id))
        {
            return await MatchesAsync([new UserId(id)], "id", cancellationToken);
        }

        var digits = new string([.. text.Where(char.IsDigit)]);
        var onlyNumber = text.All(character => char.IsDigit(character) || character is '-' or ' ' or '+');
        if (onlyNumber && digits.Length == 13 && !text.StartsWith('+') && Cnic.Create(text) is { IsSuccess: true } cnic)
        {
            var profile = await profiles.GetByCnicLookupAsync(blindIndex.Compute(cnic.Value.Value), cancellationToken);
            return await MatchesAsync(profile is null ? [] : [profile.Id], "cnic", cancellationToken);
        }

        if (onlyNumber && PhoneNumber.Create(text) is { IsSuccess: true } phone)
        {
            var user = await users.GetByPhoneAsync(phone.Value, cancellationToken);
            return await MatchesAsync(user is null ? [] : [user.Id], "phone", cancellationToken);
        }

        if (text.Count(char.IsLetter) >= 3 && !onlyNumber)
        {
            var named = await profiles.SearchByNameAsync(text, MaxMatches, cancellationToken);
            return await MatchesAsync([.. named.Select(profile => profile.Id)], "name", cancellationToken);
        }

        return QueryTooShort;
    }

    public async Task<Result<CustomerProfile>> ProfileAsync(UserId userId, CancellationToken cancellationToken)
    {
        var user = await users.GetByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return AccountErrors.UserNotFound;
        }

        var now = timeProvider.GetUtcNow();
        var profile = await profiles.GetByUserIdAsync(userId, cancellationToken);
        var phones = await devices.ListByUserAsync(userId, cancellationToken);
        var limitSummary = await limits.GetSummaryAsync(userId, null, cancellationToken);
        return new CustomerProfile(
            user.Id,
            user.PhoneNumber.Value,
            user.Status,
            user.Role.ToClaimValue(),
            user.KycTier,
            user.CreatedAt,
            user.LastLoginAt,
            user.LockedUntil is { } locked && locked > now ? locked : null,
            user.FailedMpinAttempts,
            profile is null ? null : new CustomerKyc(profile.FullName, profile.CnicMasked, profile.DateOfBirth, profile.VerifiedAt, profile.VerificationReference),
            [
                .. phones
                    .OrderByDescending(device => device.TrustedAt)
                    .Select(device => new CustomerDevice(
                        device.Id, device.Name, device.Status, device.TrustedAt, device.LastSeenAt, device.ActiveCoolingOffUntil(now),
                        device.SimChangedAt, device.RevokedAt, device.ReportedAt)),
            ],
            limitSummary.IsSuccess ? limitSummary.Value : null);
    }

    private async Task<Result<IReadOnlyList<CustomerMatch>>> MatchesAsync(IReadOnlyList<UserId> ids, string matchedBy, CancellationToken cancellationToken)
    {
        var found = new List<CustomerMatch>();
        foreach (var id in ids.Take(MaxMatches))
        {
            if (await users.GetByIdAsync(id, cancellationToken) is not { } user)
            {
                continue;
            }

            var profile = await profiles.GetByUserIdAsync(id, cancellationToken);
            found.Add(new CustomerMatch(user.Id, user.PhoneNumber.Value, profile?.FullName, user.KycTier, user.Status, user.Role.ToClaimValue(), user.CreatedAt, matchedBy));
        }

        return found;
    }
}
