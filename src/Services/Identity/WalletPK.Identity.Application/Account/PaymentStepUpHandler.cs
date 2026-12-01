using WalletPK.Common.Identifiers;
using WalletPK.Common.Results;
using WalletPK.Identity.Application.Abstractions;
using WalletPK.Identity.Application.Authentication;
using WalletPK.Identity.Application.Otp;
using WalletPK.Identity.Domain.Devices;

namespace WalletPK.Identity.Application.Account;

/// <param name="ValidUntil">Until when the next payment that needs a code goes through.</param>
public sealed record PaymentStepUpResult(DateTimeOffset ValidUntil);

/// <summary>
/// Step-up OTP for payments (M10.4, FR-5.1): when the fraud engine answers "step up" a payment is refused
/// with <c>fraud.step_up_required</c>; the app asks for a code here, the user types it, and the payment is
/// sent again. A confirmed code covers one payment from the same device for a few minutes.
/// <para>
/// Not on a phone in its cooling-off or after a recent SIM change (M10.F1): there the texts may be a
/// fraudster's, so <see cref="StepUpService"/> confirms the payment another way.
/// </para>
/// </summary>
public sealed class PaymentStepUpHandler(
    IUserRepository users,
    IUnitOfWork unitOfWork,
    OtpService otp,
    StepUpService stepUps,
    TimeProvider timeProvider)
{
    /// <summary>How long a confirmation waits for its payment.</summary>
    public static TimeSpan ValidFor { get; } = TimeSpan.FromMinutes(5);

    public async Task<Result<OtpIssued>> StartAsync(UserId userId, DeviceId? deviceId, CancellationToken cancellationToken)
    {
        var allowed = await stepUps.EnsureSmsAllowedAsync(userId, deviceId, cancellationToken);
        if (allowed.IsFailure)
        {
            return allowed.Error;
        }

        var user = await users.GetByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return AccountErrors.UserNotFound;
        }

        return user.CanTransact(timeProvider.GetUtcNow())
            ? await otp.IssueAsync(OtpPurpose.PaymentStepUp, user.PhoneNumber, cancellationToken)
            : AccountErrors.CannotTransact;
    }

    public async Task<Result<PaymentStepUpResult>> VerifyAsync(UserId userId, DeviceId? deviceId, string? code, CancellationToken cancellationToken)
    {
        // Checked again here: a code sent before the SIM changed must not confirm a payment after it.
        var allowed = await stepUps.EnsureSmsAllowedAsync(userId, deviceId, cancellationToken);
        if (allowed.IsFailure)
        {
            return allowed.Error;
        }

        var user = await users.GetByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return AccountErrors.UserNotFound;
        }

        var now = timeProvider.GetUtcNow();
        if (!user.CanTransact(now))
        {
            return AccountErrors.CannotTransact;
        }

        // OtpService enforces expiry, the attempt limit and single use.
        var verified = await otp.VerifyAsync(OtpPurpose.PaymentStepUp, user.PhoneNumber, code, cancellationToken);
        if (verified.IsFailure)
        {
            return verified.Error;
        }

        user.ConfirmPaymentStepUp(deviceId?.Value, now, ValidFor);
        var saved = await unitOfWork.TrySaveChangesAsync(AuthErrors.ConcurrentRequest, cancellationToken);
        if (saved.IsFailure)
        {
            return saved.Error;
        }

        await stepUps.WithdrawAsync(userId, deviceId, cancellationToken);
        return new PaymentStepUpResult(now + ValidFor);
    }
}
