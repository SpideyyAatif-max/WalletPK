using WalletPK.Identity.Application.Account;
using WalletPK.Identity.Domain.Devices;
using WalletPK.Web.Errors;
using WalletPK.Web.Identity;

namespace WalletPK.Identity.Api.Endpoints;

/// <param name="Code">The six-digit code from the SMS.</param>
public sealed record StepUpCodeRequest(string? Code);

/// <param name="ThisWasntMe">The phone asking is not the user's: remove it and freeze the wallet.</param>
public sealed record DenyApprovalRequest(bool ThisWasntMe);

/// <param name="Mpin">The user's five-digit MPIN.</param>
/// <param name="IdempotencyKey">The Idempotency-Key the payment will be sent with (for paying a money request: "money-request:{id}").</param>
public sealed record ConfirmMpinRequest(string? Mpin, string? IdempotencyKey);

/// <summary>
/// The signed-in user's own account; every endpoint needs a valid access token:
/// <list type="bullet">
/// <item>GET    /api/identity/me                   profile + current device</item>
/// <item>GET    /api/identity/devices              all devices</item>
/// <item>DELETE /api/identity/devices/{deviceId}   remove a device and end its sessions</item>
/// <item>POST   /api/identity/devices/{deviceId}/report  "This wasn't me": remove a phone for good and freeze the wallet</item>
/// <item>GET    /api/identity/step-up/methods      how a stepped-up payment may be confirmed on this phone (M10.F)</item>
/// <item>POST   /api/identity/step-up              send a code to confirm a payment the fraud engine stepped up (not on a new phone)</item>
/// <item>POST   /api/identity/step-up/verify       check it; the payment can then be sent again</item>
/// <item>POST   /api/identity/step-up/approvals    ask the user's other phones to approve it</item>
/// <item>GET    /api/identity/step-up/approvals/{id}  the asking phone follows the answer</item>
/// <item>DELETE /api/identity/step-up/approvals    take back this phone's waiting questions (it gave up)</item>
/// <item>POST   /api/identity/step-up/face         confirm it with a live selfie that NADRA matches with the user's CNIC</item>
/// <item>GET    /api/identity/approvals            requests waiting for this phone's answer (an established phone only)</item>
/// <item>POST   /api/identity/approvals/{id}/approve  approve</item>
/// <item>POST   /api/identity/approvals/{id}/deny  refuse ({"thisWasntMe": true} also reports the phone asking)</item>
/// <item>POST   /api/identity/mpin/confirm         MPIN for one payment: a token to send as X-Mpin-Confirmation</item>
/// </list>
/// </summary>
public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/identity").WithTags("Account").RequireAuthorization();

        group.MapGet("/me", async (ICurrentUser currentUser, GetProfileHandler handler, CancellationToken cancellationToken) =>
        {
            var result = await handler.HandleAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), cancellationToken);
            return result.ToHttpResult();
        });

        group.MapGet("/devices", async (ICurrentUser currentUser, ListDevicesHandler handler, CancellationToken cancellationToken) =>
            TypedResults.Ok(await handler.HandleAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), cancellationToken)));

        group.MapDelete("/devices/{deviceId:guid}", async (Guid deviceId, ICurrentUser currentUser, RevokeDeviceHandler handler, CancellationToken cancellationToken) =>
        {
            var result = await handler.HandleAsync(currentUser.GetRequiredId(), new DeviceId(deviceId), cancellationToken);
            return result.ToHttpResult();
        });

        group.MapPost("/devices/{deviceId:guid}/report", async (Guid deviceId, ICurrentUser currentUser, StepUpService stepUps, CancellationToken cancellationToken) =>
            (await stepUps.ReportDeviceAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), new DeviceId(deviceId), cancellationToken)).ToHttpResult());

        group.MapGet("/step-up/methods", async (ICurrentUser currentUser, StepUpService stepUps, CancellationToken cancellationToken) =>
            (await stepUps.MethodsAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), cancellationToken)).ToHttpResult());

        group.MapPost("/step-up", async (ICurrentUser currentUser, PaymentStepUpHandler handler, CancellationToken cancellationToken) =>
            (await handler.StartAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), cancellationToken)).ToHttpResult());

        group.MapPost("/step-up/verify", async (StepUpCodeRequest request, ICurrentUser currentUser, PaymentStepUpHandler handler, CancellationToken cancellationToken) =>
            (await handler.VerifyAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), request.Code, cancellationToken)).ToHttpResult());

        group.MapPost("/step-up/approvals", async (ICurrentUser currentUser, StepUpService stepUps, CancellationToken cancellationToken) =>
            (await stepUps.RequestApprovalAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), cancellationToken)).ToHttpResult());

        group.MapGet("/step-up/approvals/{id:guid}", async (Guid id, ICurrentUser currentUser, StepUpService stepUps, CancellationToken cancellationToken) =>
            (await stepUps.ApprovalAsync(currentUser.GetRequiredId(), id, cancellationToken)).ToHttpResult());

        group.MapDelete("/step-up/approvals", async (ICurrentUser currentUser, StepUpService stepUps, CancellationToken cancellationToken) =>
        {
            await stepUps.WithdrawAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), cancellationToken);
            return TypedResults.NoContent();
        });

        group.MapPost("/step-up/face", async (FaceCheckRequest request, ICurrentUser currentUser, StepUpService stepUps, CancellationToken cancellationToken) =>
            (await stepUps.VerifyFaceAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), request.Frames, cancellationToken)).ToHttpResult());

        group.MapGet("/approvals", async (ICurrentUser currentUser, StepUpService stepUps, CancellationToken cancellationToken) =>
            TypedResults.Ok(await stepUps.PendingAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), cancellationToken)));

        group.MapPost("/approvals/{id:guid}/approve", async (Guid id, ICurrentUser currentUser, StepUpService stepUps, CancellationToken cancellationToken) =>
            (await stepUps.ApproveAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), id, cancellationToken)).ToHttpResult());

        group.MapPost("/approvals/{id:guid}/deny", async (Guid id, DenyApprovalRequest? request, ICurrentUser currentUser, StepUpService stepUps, CancellationToken cancellationToken) =>
            (await stepUps.DenyAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), id, request?.ThisWasntMe ?? false, cancellationToken)).ToHttpResult());

        group.MapPost("/mpin/confirm", async (ConfirmMpinRequest request, ICurrentUser currentUser, ConfirmMpinHandler handler, CancellationToken cancellationToken) =>
            (await handler.HandleAsync(currentUser.GetRequiredId(), CurrentDevice(currentUser), request.Mpin, request.IdempotencyKey, cancellationToken)).ToHttpResult());

        return endpoints;
    }

    private static DeviceId? CurrentDevice(ICurrentUser currentUser) =>
        DeviceId.TryParse(currentUser.DeviceId, null, out var deviceId) ? deviceId : null;
}
