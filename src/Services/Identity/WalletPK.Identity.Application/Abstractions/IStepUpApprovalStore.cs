using WalletPK.Common.Identifiers;

namespace WalletPK.Identity.Application.Abstractions;

/// <summary>Where an approval request stands.</summary>
public static class ApprovalStatuses
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Denied = "Denied";

    /// <summary>Denied with "This wasn't me": the asking phone was removed and the wallet frozen.</summary>
    public const string Reported = "Reported";

    /// <summary>The asking phone confirmed the payment another way, or gave up: the question is taken back.</summary>
    public const string Withdrawn = "Withdrawn";
}

/// <summary>A new phone asking the user's other phones to approve a payment (M10.F2).</summary>
/// <param name="Id">The request.</param>
/// <param name="UserId">Whose.</param>
/// <param name="DeviceId">The phone asking.</param>
/// <param name="DeviceName">Its name.</param>
/// <param name="Status">See <see cref="ApprovalStatuses"/>.</param>
/// <param name="RequestedAt">When it asked.</param>
/// <param name="ExpiresAt">When the question lapses.</param>
/// <param name="AnsweredAt">When it was answered.</param>
/// <param name="AnsweredBy">The phone that answered.</param>
public sealed record StepUpApproval(
    Guid Id,
    UserId UserId,
    Guid DeviceId,
    string DeviceName,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? AnsweredAt = null,
    Guid? AnsweredBy = null);

/// <summary>Short-lived storage for approval requests (Redis): they live for minutes.</summary>
public interface IStepUpApprovalStore
{
    Task SaveAsync(StepUpApproval approval, TimeSpan timeToLive, CancellationToken cancellationToken);

    Task<StepUpApproval?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The user's requests still waiting for an answer, newest first.</summary>
    Task<IReadOnlyList<StepUpApproval>> PendingAsync(UserId userId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Answers a pending request, once: false when it was answered already (two phones answering at once).
    /// </summary>
    Task<bool> AnswerAsync(StepUpApproval answered, TimeSpan timeToLive, CancellationToken cancellationToken);

    /// <summary>Counts a face check for the user; the number in the last hour, this one included.</summary>
    Task<long> CountFaceCheckAsync(UserId userId, DateTimeOffset now, CancellationToken cancellationToken);
}
