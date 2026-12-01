using WalletPK.Common.Results;

namespace WalletPK.Identity.Application.Account;

public static class AccountErrors
{
    public static Error UserNotFound { get; } =
        Error.NotFound("identity.user_not_found", "This account no longer exists.");

    /// <summary>Also returned for another user's device, so device IDs cannot be probed.</summary>
    public static Error DeviceNotFound { get; } =
        Error.NotFound("identity.device_not_found", "Device not found.");

    public static Error CannotTransact { get; } =
        Error.Forbidden("identity.cannot_transact", "This account cannot make payments right now.");

    public static Error BindingRequired { get; } =
        Error.Validation("identity.confirmation_binding_required", "Give the payment's Idempotency-Key (at most 100 characters) to confirm it.");

    public static Error DeviceRequired { get; } =
        Error.Forbidden("identity.device_required", "Sign in on this device again to confirm payments.");

    /// <summary>The session's phone was removed (or reported) since it signed in; its token has not run out yet.</summary>
    public static Error DeviceNotTrusted { get; } =
        Error.Forbidden("identity.device_not_trusted", "This phone was removed from your account. Sign in again.");

    // Step-up on a new phone (M10.F).

    public static Error SmsStepUpNotAllowed { get; } =
        Error.Forbidden(
            "identity.step_up_sms_not_allowed",
            "This phone is new on your account, or your SIM was changed recently, so a texted code cannot confirm payments. Approve the payment on your other phone or verify your face.");

    public static Error NoApprovingDevice { get; } =
        Error.Forbidden("identity.no_approving_device", "You have no other phone that can approve this. Verify your face instead.");

    public static Error FaceCheckNotAvailable { get; } =
        Error.Forbidden("identity.face_check_not_available", "Verify your CNIC first (Account & limits): your face is checked against NADRA's photo for it.");

    public static Error ApprovalNotFound { get; } =
        Error.NotFound("identity.approval_not_found", "This request has expired or does not exist.");

    public static Error ApprovalAlreadyAnswered { get; } =
        Error.Conflict("identity.approval_answered", "This request was already answered.");

    /// <summary>Approving or reporting needs a phone the user has had for a while, not the new one asking.</summary>
    public static Error NotAnApprovingDevice { get; } =
        Error.Forbidden("identity.not_an_approving_device", "Only one of your other phones, added more than a day ago, can answer this.");

    public static Error CannotReportThisDevice { get; } =
        Error.Validation("identity.cannot_report_device", "You cannot report the phone you are using.");

    public static Error FaceNoMatch { get; } =
        Error.Forbidden("identity.face_no_match", "Your face did not match NADRA's photo for your CNIC.");

    public static Error FaceLivenessFailed { get; } =
        Error.Validation("identity.face_liveness_failed", "We could not see a live face. Follow the prompts on screen (blink, turn your head) in good light.");

    public static Error FaceFramesInvalid { get; } =
        Error.Validation("identity.face_frames_invalid", "Send 3 to 10 camera frames, each a JPEG or PNG image of at most 512 KB.");

    public static Error FaceCheckUnavailable { get; } =
        Error.Unavailable("identity.face_check_unavailable", "NADRA's face check is not answering. Please try again in a few minutes.");

    public static Error TooManyFaceChecks { get; } =
        Error.TooManyRequests("identity.too_many_face_checks", "Too many face checks. Please wait an hour or approve on your other phone.");

    /// <summary>400, not 401: the session is fine, only the MPIN typed was wrong.</summary>
    public static Error IncorrectMpin(int attemptsLeft) =>
        Error.Validation(
            "identity.incorrect_mpin",
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Incorrect MPIN. {attemptsLeft} attempt(s) left before your account is locked."));
}
