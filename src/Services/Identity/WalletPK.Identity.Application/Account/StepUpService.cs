using System.Security.Cryptography;
using WalletPK.Common.Identifiers;
using WalletPK.Common.Results;
using WalletPK.Identity.Application.Abstractions;
using WalletPK.Identity.Application.Authentication;
using WalletPK.Identity.Domain.Devices;
using WalletPK.Identity.Domain.Kyc;
using WalletPK.Identity.Domain.Users;

namespace WalletPK.Identity.Application.Account;

/// <summary>Step-up on a new phone, from the "StepUp" section (M10.F).</summary>
public sealed class StepUpOptions
{
    public const string SectionName = "StepUp";

    /// <summary>A SIM change this recent means the texts may be someone else's: no SMS step-up.</summary>
    public int SimSwapWindowHours { get; set; } = 48;

    /// <summary>How long the other phones have to approve.</summary>
    public int ApprovalMinutes { get; set; } = 5;

    /// <summary>Face checks a user may try in an hour.</summary>
    public int FaceChecksPerHour { get; set; } = 5;

    public bool IsValid() => SimSwapWindowHours is >= 1 and <= 720 && ApprovalMinutes is >= 1 and <= 60 && FaceChecksPerHour is >= 1 and <= 50;
}

/// <param name="Methods">What may confirm a payment on this phone, best first: "device", "face", "sms".</param>
/// <param name="Reason">Why there is no texted code: "new_phone", "sim_changed", or null when there is one.</param>
/// <param name="CoolingOffUntil">End of this phone's cooling-off period, if it runs.</param>
/// <param name="SimChangedAt">When the number last moved to a new SIM, if recently.</param>
public sealed record StepUpMethodsView(IReadOnlyList<string> Methods, string? Reason, DateTimeOffset? CoolingOffUntil, DateTimeOffset? SimChangedAt);

/// <param name="Id">The request.</param>
/// <param name="Status">Pending, Approved, Denied, Reported, Withdrawn or Expired.</param>
/// <param name="DeviceName">The phone asking.</param>
/// <param name="RequestedAt">When it asked.</param>
/// <param name="ExpiresAt">When the question lapses.</param>
/// <param name="ValidUntil">On approval: until when the payment may be sent again.</param>
public sealed record ApprovalView(Guid Id, string Status, string DeviceName, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt, DateTimeOffset? ValidUntil = null);

/// <param name="Frames">Camera frames (base64 JPEG or PNG, or data URLs), 3 to 10, taken while following the prompts.</param>
public sealed record FaceCheckRequest(IReadOnlyList<string>? Frames);

/// <summary>
/// Confirming a stepped-up payment on a new phone (M10.F). A SIM swap gives a fraudster the victim's texts, so
/// a texted code proves nothing on a phone in its cooling-off, or after a recent SIM change (the networks'
/// SIM-swap API). There the payment is confirmed by something the fraudster does not have:
/// <list type="bullet">
/// <item><b>device</b>: approved on another of the user's phones, one they have had longer than the cooling-off.
/// The approving phone may also answer "This wasn't me": the asking phone is removed and the wallet frozen.</item>
/// <item><b>face</b>: a live selfie that NADRA matches with the photo for the user's verified CNIC.</item>
/// </list>
/// Each confirmation covers one payment from the asking phone for a few minutes, like a texted code.
/// </summary>
public sealed class StepUpService(
    IUserRepository users,
    IDeviceRepository devices,
    IKycProfileRepository kycProfiles,
    IFieldEncryptor encryptor,
    ISimSwapClient simSwap,
    INadraFaceClient nadra,
    IStepUpApprovalStore approvals,
    IRefreshTokenRepository refreshTokens,
    IUnitOfWork unitOfWork,
    StepUpOptions options,
    TimeProvider timeProvider)
{
    public const string ExpiredStatus = "Expired";
    public const int MinFrames = 3;
    public const int MaxFrames = 10;

    /// <summary>Base64 of 512 KB, with room for a data-URL prefix.</summary>
    public const int MaxFrameLength = 700_000;

    /// <summary>What may confirm a payment on <paramref name="deviceId"/>.</summary>
    public async Task<Result<StepUpMethodsView>> MethodsAsync(UserId userId, DeviceId? deviceId, CancellationToken cancellationToken)
    {
        var context = await ContextAsync(userId, deviceId, cancellationToken);
        return context.IsFailure ? context.Error : Methods(context.Value);
    }

    /// <summary>Whether a texted code may confirm a payment on this phone (the SMS step-up checks this first).</summary>
    public async Task<Result> EnsureSmsAllowedAsync(UserId userId, DeviceId? deviceId, CancellationToken cancellationToken)
    {
        var context = await ContextAsync(userId, deviceId, cancellationToken);
        if (context.IsFailure)
        {
            return context.Error;
        }

        return Methods(context.Value).Methods.Contains(StepUpMethods.Sms) ? Result.Success() : AccountErrors.SmsStepUpNotAllowed;
    }

    /// <summary>Asks the user's other phones to approve a payment on this one.</summary>
    public async Task<Result<ApprovalView>> RequestApprovalAsync(UserId userId, DeviceId? deviceId, CancellationToken cancellationToken)
    {
        var loaded = await ContextAsync(userId, deviceId, cancellationToken);
        if (loaded.IsFailure)
        {
            return loaded.Error;
        }

        var context = loaded.Value;
        if (!context.Approvers.Any())
        {
            return AccountErrors.NoApprovingDevice;
        }

        // Asking again while a request waits returns that one: one question on the other phone, not ten.
        var now = context.Now;
        var waiting = (await approvals.PendingAsync(userId, now, cancellationToken)).FirstOrDefault(approval => approval.DeviceId == context.Device.Id.Value);
        if (waiting is not null)
        {
            return View(waiting, now);
        }

        var approval = new StepUpApproval(
            Guid.CreateVersion7(), userId, context.Device.Id.Value, context.Device.Name, ApprovalStatuses.Pending, now, now.AddMinutes(options.ApprovalMinutes));
        await approvals.SaveAsync(approval, Keep, cancellationToken);
        context.User.RequestStepUpApproval(approval.Id, approval.DeviceId, approval.DeviceName, now, approval.ExpiresAt);
        var saved = await unitOfWork.TrySaveChangesAsync(AuthErrors.ConcurrentRequest, cancellationToken);
        return saved.IsFailure ? saved.Error : View(approval, now);
    }

    /// <summary>The asking phone follows its request.</summary>
    public async Task<Result<ApprovalView>> ApprovalAsync(UserId userId, Guid id, CancellationToken cancellationToken)
    {
        var approval = await approvals.GetAsync(id, cancellationToken);
        return approval is null || approval.UserId != userId ? AccountErrors.ApprovalNotFound : View(approval, timeProvider.GetUtcNow());
    }

    /// <summary>Requests waiting for this phone's answer: none unless it is one that may approve.</summary>
    public async Task<IReadOnlyList<ApprovalView>> PendingAsync(UserId userId, DeviceId? deviceId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (deviceId is not { } id || await devices.GetByIdAsync(id, cancellationToken) is not { } device || device.UserId != userId || !device.IsEstablished(now))
        {
            return [];
        }

        return [.. (await approvals.PendingAsync(userId, now, cancellationToken)).Where(approval => approval.DeviceId != id.Value).Select(approval => View(approval, now))];
    }

    /// <summary>Approves a payment on the user's new phone, from an established one.</summary>
    public async Task<Result<ApprovalView>> ApproveAsync(UserId userId, DeviceId? deviceId, Guid id, CancellationToken cancellationToken)
    {
        var answer = await AnswerAsync(userId, deviceId, id, ApprovalStatuses.Approved, cancellationToken);
        if (answer.IsFailure)
        {
            return answer.Error;
        }

        var (user, approval, now) = answer.Value;
        user.ConfirmPaymentStepUp(approval.DeviceId, now, PaymentStepUpHandler.ValidFor, StepUpMethods.Device);
        var saved = await unitOfWork.TrySaveChangesAsync(AuthErrors.ConcurrentRequest, cancellationToken);
        return saved.IsFailure ? saved.Error : View(approval, now) with { ValidUntil = now + PaymentStepUpHandler.ValidFor };
    }

    /// <summary>
    /// Refuses it; with <paramref name="thisWasntMe"/> the asking phone is reported (removed, wallet frozen).
    /// </summary>
    public async Task<Result<ApprovalView>> DenyAsync(UserId userId, DeviceId? deviceId, Guid id, bool thisWasntMe, CancellationToken cancellationToken)
    {
        var answer = await AnswerAsync(userId, deviceId, id, thisWasntMe ? ApprovalStatuses.Reported : ApprovalStatuses.Denied, cancellationToken);
        if (answer.IsFailure)
        {
            return answer.Error;
        }

        var (_, approval, now) = answer.Value;
        if (thisWasntMe)
        {
            var reported = await ReportAsync(userId, deviceId!.Value, new DeviceId(approval.DeviceId), now, cancellationToken);
            if (reported.IsFailure)
            {
                return reported.Error;
            }
        }

        return View(approval, now);
    }

    /// <summary>
    /// Takes back this phone's questions still waiting on the other phones: it confirmed the payment another way
    /// (a face check, a texted code) or gave up, so the other phone should not keep asking.
    /// </summary>
    public async Task WithdrawAsync(UserId userId, DeviceId? deviceId, CancellationToken cancellationToken)
    {
        if (deviceId is not { } id)
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        foreach (var waiting in await approvals.PendingAsync(userId, now, cancellationToken))
        {
            if (waiting.DeviceId == id.Value)
            {
                await approvals.AnswerAsync(waiting with { Status = ApprovalStatuses.Withdrawn, AnsweredAt = now, AnsweredBy = id.Value }, Keep, cancellationToken);
            }
        }
    }

    /// <summary>"This wasn't me" about a phone on the account, from an established one (the new-phone alert).</summary>
    public Task<Result> ReportDeviceAsync(UserId userId, DeviceId? deviceId, DeviceId reportedId, CancellationToken cancellationToken) =>
        ReportAsync(userId, deviceId, reportedId, timeProvider.GetUtcNow(), cancellationToken);

    /// <summary>Confirms a payment on this phone with a live selfie that NADRA matches with the user's CNIC.</summary>
    public async Task<Result<PaymentStepUpResult>> VerifyFaceAsync(UserId userId, DeviceId? deviceId, IReadOnlyList<string>? frames, CancellationToken cancellationToken)
    {
        if (frames is not { Count: >= MinFrames and <= MaxFrames } || frames.Any(frame => string.IsNullOrEmpty(frame) || frame.Length > MaxFrameLength))
        {
            return AccountErrors.FaceFramesInvalid;
        }

        var loaded = await ContextAsync(userId, deviceId, cancellationToken);
        if (loaded.IsFailure)
        {
            return loaded.Error;
        }

        var context = loaded.Value;
        if (await CnicAsync(context.User, cancellationToken) is not { } cnic)
        {
            return AccountErrors.FaceCheckNotAvailable;
        }

        if (await approvals.CountFaceCheckAsync(userId, context.Now, cancellationToken) > options.FaceChecksPerHour)
        {
            return AccountErrors.TooManyFaceChecks;
        }

        switch (await nadra.VerifyFaceAsync(cnic, frames, cancellationToken))
        {
            case FaceOutcome.Match:
                break;
            case FaceOutcome.NoMatch:
                return AccountErrors.FaceNoMatch;
            case FaceOutcome.LivenessFailed:
                return AccountErrors.FaceLivenessFailed;
            case FaceOutcome.Invalid:
                return AccountErrors.FaceFramesInvalid;
            default:
                return AccountErrors.FaceCheckUnavailable;
        }

        var now = timeProvider.GetUtcNow();
        context.User.ConfirmPaymentStepUp(context.Device.Id.Value, now, PaymentStepUpHandler.ValidFor, StepUpMethods.Face);
        var saved = await unitOfWork.TrySaveChangesAsync(AuthErrors.ConcurrentRequest, cancellationToken);
        if (saved.IsFailure)
        {
            return saved.Error;
        }

        await WithdrawAsync(userId, deviceId, cancellationToken);
        return new PaymentStepUpResult(now + PaymentStepUpHandler.ValidFor);
    }

    /// <summary>Kept a while past expiry so the asking phone can still read the outcome.</summary>
    private TimeSpan Keep => TimeSpan.FromMinutes(options.ApprovalMinutes + 10);

    private StepUpMethodsView Methods(StepUpContext context)
    {
        var coolingOff = context.Device.ActiveCoolingOffUntil(context.Now);
        var simChanged = context.SimChangedAt is { } at && at > context.Now.AddHours(-options.SimSwapWindowHours) ? at : (DateTimeOffset?)null;
        var methods = new List<string>();
        if (context.Approvers.Any())
        {
            methods.Add(StepUpMethods.Device);
        }

        if (context.HasVerifiedCnic)
        {
            methods.Add(StepUpMethods.Face);
        }

        string? reason = coolingOff is not null ? "new_phone" : simChanged is not null ? "sim_changed" : null;
        if (reason is null)
        {
            methods.Add(StepUpMethods.Sms);
        }

        return new StepUpMethodsView(methods, reason, coolingOff, simChanged);
    }

    private async Task<Result<StepUpContext>> ContextAsync(UserId userId, DeviceId? deviceId, CancellationToken cancellationToken)
    {
        if (deviceId is not { } id)
        {
            return AccountErrors.DeviceRequired;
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

        var all = await devices.ListByUserAsync(userId, cancellationToken);
        if (all.FirstOrDefault(device => device.Id == id) is not { IsTrusted: true } device)
        {
            return AccountErrors.DeviceNotTrusted;
        }

        // The network's answer now, and what it said when the phone was trusted: the later of the two.
        var live = await simSwap.LatestSimChangeAsync(user.PhoneNumber, cancellationToken);
        var simChangedAt = new[] { live, device.SimChangedAt }.Max();
        var approvers = all.Where(other => other.Id != id && other.IsEstablished(now)).ToList();
        var hasCnic = await kycProfiles.GetByUserIdAsync(userId, cancellationToken) is not null;
        return new StepUpContext(user, device, approvers, simChangedAt, hasCnic, now);
    }

    private async Task<Result<(User User, StepUpApproval Approval, DateTimeOffset Now)>> AnswerAsync(
        UserId userId, DeviceId? deviceId, Guid id, string status, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (deviceId is not { } answeringId
            || await devices.GetByIdAsync(answeringId, cancellationToken) is not { } answering
            || answering.UserId != userId
            || !answering.IsEstablished(now))
        {
            return AccountErrors.NotAnApprovingDevice;
        }

        var approval = await approvals.GetAsync(id, cancellationToken);
        if (approval is null || approval.UserId != userId)
        {
            return AccountErrors.ApprovalNotFound;
        }

        if (approval.DeviceId == answeringId.Value)
        {
            return AccountErrors.NotAnApprovingDevice;
        }

        if (approval.Status != ApprovalStatuses.Pending)
        {
            return AccountErrors.ApprovalAlreadyAnswered;
        }

        if (approval.ExpiresAt <= now)
        {
            return AccountErrors.ApprovalNotFound;
        }

        var user = await users.GetByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return AccountErrors.UserNotFound;
        }

        var answered = approval with { Status = status, AnsweredAt = now, AnsweredBy = answeringId.Value };
        if (!await approvals.AnswerAsync(answered, Keep, cancellationToken))
        {
            return AccountErrors.ApprovalAlreadyAnswered;
        }

        return (user, answered, now);
    }

    private async Task<Result> ReportAsync(UserId userId, DeviceId? deviceId, DeviceId reportedId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (deviceId is not { } reporterId
            || await devices.GetByIdAsync(reporterId, cancellationToken) is not { } reporter
            || reporter.UserId != userId
            || !reporter.IsEstablished(now))
        {
            return AccountErrors.NotAnApprovingDevice;
        }

        if (reporterId == reportedId)
        {
            return AccountErrors.CannotReportThisDevice;
        }

        var reported = await devices.GetByIdAsync(reportedId, cancellationToken);
        if (reported is null || reported.UserId != userId)
        {
            return AccountErrors.DeviceNotFound;
        }

        reported.Report(reporterId, now);
        foreach (var token in await refreshTokens.ListUnusedByDeviceAsync(reportedId, cancellationToken))
        {
            token.Revoke(now);
        }

        return await unitOfWork.TrySaveChangesAsync(AuthErrors.ConcurrentRequest, cancellationToken);
    }

    private async Task<Cnic?> CnicAsync(User user, CancellationToken cancellationToken)
    {
        if (await kycProfiles.GetByUserIdAsync(user.Id, cancellationToken) is not { } profile)
        {
            return null;
        }

        try
        {
            var cnic = Cnic.Create(encryptor.Decrypt(profile.CnicCiphertext, associatedData: user.Id.ToString()));
            return cnic.IsSuccess ? cnic.Value : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static ApprovalView View(StepUpApproval approval, DateTimeOffset now) =>
        new(approval.Id, approval.Status == ApprovalStatuses.Pending && approval.ExpiresAt <= now ? ExpiredStatus : approval.Status,
            approval.DeviceName, approval.RequestedAt, approval.ExpiresAt);

    private sealed record StepUpContext(User User, Device Device, IReadOnlyList<Device> Approvers, DateTimeOffset? SimChangedAt, bool HasVerifiedCnic, DateTimeOffset Now);
}
