using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WalletPK.Identity.Infrastructure.Persistence;
using WalletPK.Identity.IntegrationTests.Infrastructure;

namespace WalletPK.Identity.IntegrationTests;

/// <summary>
/// M10.F: on a new phone (or after a SIM change) a texted code proves nothing, because a SIM swap gives a
/// fraudster the texts. The payment is confirmed on the old phone or with a face check instead.
/// </summary>
[Collection(IdentityCollection.Name)]
public class DeviceChangeTests(IdentityApiFactory factory)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Three different frames: the stand-in compares them, it cannot see.</summary>
    private static string[] LiveFrames() => [.. Enumerable.Range(1, 3).Select(i => Convert.ToBase64String(Enumerable.Repeat((byte)i, 64).ToArray()))];

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpClient client, TestSession session, HttpMethod method, string path, object? body = null)
    {
        using var request = session.Request(method, path, body);
        using var response = await client.SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static IEnumerable<string> Methods(JsonElement view) => view.GetProperty("methods").EnumerateArray().Select(method => method.GetString()!);

    /// <summary>A customer on their first phone (old) who signs in on a second one (new, in cooling-off).</summary>
    private async Task<(HttpClient Client, TestSession Old, TestSession New)> TwoPhonesAsync(string? cnic = null)
    {
        var client = factory.CreateClient();
        var old = await TestAccounts.SignUpAndSignInAsync(factory, client, Cancel);
        if (cnic is not null)
        {
            (await SendAsync(client, old, HttpMethod.Post, "/api/identity/kyc", new { cnic, fullName = "Ayesha Khan", dateOfBirth = "1998-04-21" })).Status.ShouldBe(HttpStatusCode.OK);
        }

        var phone = await TestAccounts.SignInOnNewDeviceAsync(factory, client, old.LocalNumber, Cancel);
        return (client, old, phone);
    }

    private async Task<JsonElement> OutboxAsync(Guid userId, string eventType)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var message = await db.OutboxMessages.Where(m => m.PartitionKey == userId.ToString() && m.EventType == eventType).OrderBy(m => m.Id).LastAsync(Cancel);
        return JsonDocument.Parse(message.Payload).RootElement.Clone();
    }

    [Fact]
    public async Task On_a_new_phone_a_texted_code_cannot_confirm_a_payment_but_the_old_phone_still_can()
    {
        var (client, old, phone) = await TwoPhonesAsync();
        using var _ = client;

        var (status, view) = await SendAsync(client, phone, HttpMethod.Get, "/api/identity/step-up/methods");
        status.ShouldBe(HttpStatusCode.OK);
        Methods(view).ShouldBe(["device"], "no CNIC yet, so no face check; and no texted code on a new phone");
        view.GetProperty("reason").GetString().ShouldBe("new_phone");

        var (refused, problem) = await SendAsync(client, phone, HttpMethod.Post, "/api/identity/step-up");
        refused.ShouldBe(HttpStatusCode.Forbidden);
        problem.GetProperty("code").GetString().ShouldBe("identity.step_up_sms_not_allowed");

        var (_, oldView) = await SendAsync(client, old, HttpMethod.Get, "/api/identity/step-up/methods");
        Methods(oldView).ShouldBe(["sms"], "the first phone has no other phone to approve it, and texts are fine there");
    }

    [Fact]
    public async Task After_a_recent_sim_change_no_phone_gets_a_texted_code()
    {
        using var client = factory.CreateClient();
        var session = await TestAccounts.SignUpAndSignInAsync(factory, client, Cancel);
        factory.SimSwap.Record(session.E164, DateTimeOffset.UtcNow.AddHours(-3));

        var (_, view) = await SendAsync(client, session, HttpMethod.Get, "/api/identity/step-up/methods");

        Methods(view).ShouldNotContain("sms");
        view.GetProperty("reason").GetString().ShouldBe("sim_changed");
        (await SendAsync(client, session, HttpMethod.Post, "/api/identity/step-up")).Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_old_phone_approves_a_payment_on_the_new_one_once()
    {
        var (client, old, phone) = await TwoPhonesAsync();
        using var _ = client;

        var (asked, approval) = await SendAsync(client, phone, HttpMethod.Post, "/api/identity/step-up/approvals");
        asked.ShouldBe(HttpStatusCode.OK, approval.ToString());
        approval.GetProperty("status").GetString().ShouldBe("Pending");
        var id = approval.GetProperty("id").GetGuid();
        (await SendAsync(client, phone, HttpMethod.Post, "/api/identity/step-up/approvals")).Body.GetProperty("id").GetGuid().ShouldBe(id, "asking again while it waits is the same question");

        var requested = await OutboxAsync(old.UserId, "identity.step_up_approval_requested");
        requested.GetProperty("approvalId").GetGuid().ShouldBe(id);
        requested.GetProperty("deviceId").GetGuid().ShouldBe(phone.DeviceId);

        (await SendAsync(client, phone, HttpMethod.Get, "/api/identity/approvals")).Body.GetArrayLength().ShouldBe(0, "the new phone cannot see, let alone answer, its own question");
        (await SendAsync(client, phone, HttpMethod.Post, $"/api/identity/approvals/{id}/approve")).Status.ShouldBe(HttpStatusCode.Forbidden);

        var (_, waiting) = await SendAsync(client, old, HttpMethod.Get, "/api/identity/approvals");
        waiting.EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ShouldContain(id);

        var (approved, answer) = await SendAsync(client, old, HttpMethod.Post, $"/api/identity/approvals/{id}/approve");
        approved.ShouldBe(HttpStatusCode.OK, answer.ToString());
        answer.GetProperty("status").GetString().ShouldBe("Approved");
        (await SendAsync(client, old, HttpMethod.Post, $"/api/identity/approvals/{id}/approve")).Status.ShouldBe(HttpStatusCode.Conflict);

        (await SendAsync(client, phone, HttpMethod.Get, $"/api/identity/step-up/approvals/{id}")).Body.GetProperty("status").GetString().ShouldBe("Approved");
        var confirmed = await OutboxAsync(old.UserId, "identity.payment_step_up_confirmed");
        confirmed.GetProperty("deviceId").GetGuid().ShouldBe(phone.DeviceId, "the payment is let through from the new phone");
        confirmed.GetProperty("method").GetString().ShouldBe("device");
    }

    [Fact]
    public async Task This_wasnt_me_removes_the_new_phone_for_good_and_tells_the_fraud_service()
    {
        var (client, old, phone) = await TwoPhonesAsync();
        using var _ = client;
        var id = (await SendAsync(client, phone, HttpMethod.Post, "/api/identity/step-up/approvals")).Body.GetProperty("id").GetGuid();

        var (denied, answer) = await SendAsync(client, old, HttpMethod.Post, $"/api/identity/approvals/{id}/deny", new { thisWasntMe = true });

        denied.ShouldBe(HttpStatusCode.OK, answer.ToString());
        answer.GetProperty("status").GetString().ShouldBe("Reported");
        var reported = await OutboxAsync(old.UserId, "identity.device_reported");
        reported.GetProperty("deviceId").GetGuid().ShouldBe(phone.DeviceId);
        reported.GetProperty("reportedFromDeviceId").GetGuid().ShouldBe(old.DeviceId);

        // Its access token still runs for a few minutes, but it can no longer confirm payments or sign in again.
        var (mpin, problem) = await SendAsync(client, phone, HttpMethod.Post, "/api/identity/mpin/confirm", new { mpin = TestAccounts.Mpin, idempotencyKey = "pay-after-report-0001" });
        mpin.ShouldBe(HttpStatusCode.Forbidden);
        problem.GetProperty("code").GetString().ShouldBe("identity.device_not_trusted");
        using var refresh = await client.PostAsJsonAsync(new Uri("/api/identity/auth/refresh", UriKind.Relative), new { refreshToken = phone.RefreshToken }, Cancel);
        refresh.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Only_an_established_phone_can_report_another_and_never_itself()
    {
        var (client, old, phone) = await TwoPhonesAsync();
        using var _ = client;

        (await SendAsync(client, phone, HttpMethod.Post, $"/api/identity/devices/{old.DeviceId}/report")).Status.ShouldBe(HttpStatusCode.Forbidden, "the new phone cannot get the old one removed");
        (await SendAsync(client, old, HttpMethod.Post, $"/api/identity/devices/{old.DeviceId}/report")).Status.ShouldBe(HttpStatusCode.BadRequest);

        (await SendAsync(client, old, HttpMethod.Post, $"/api/identity/devices/{phone.DeviceId}/report")).Status.ShouldBe(HttpStatusCode.NoContent);
        (await OutboxAsync(old.UserId, "identity.device_reported")).GetProperty("deviceId").GetGuid().ShouldBe(phone.DeviceId);
    }

    [Fact]
    public async Task A_live_face_that_nadra_matches_confirms_a_payment_on_the_new_phone()
    {
        var (client, old, phone) = await TwoPhonesAsync(TestAccounts.NewCnic());
        using var _ = client;
        Methods((await SendAsync(client, phone, HttpMethod.Get, "/api/identity/step-up/methods")).Body).ShouldBe(["device", "face"]);

        var still = Convert.ToBase64String(new byte[64]);
        var (photo, liveness) = await SendAsync(client, phone, HttpMethod.Post, "/api/identity/step-up/face", new { frames = new[] { still, still, still } });
        photo.ShouldBe(HttpStatusCode.BadRequest);
        liveness.GetProperty("code").GetString().ShouldBe("identity.face_liveness_failed");

        var (matched, body) = await SendAsync(client, phone, HttpMethod.Post, "/api/identity/step-up/face", new { frames = LiveFrames() });
        matched.ShouldBe(HttpStatusCode.OK, body.ToString());
        body.GetProperty("validUntil").GetDateTimeOffset().ShouldBeGreaterThan(DateTimeOffset.UtcNow);
        var confirmed = await OutboxAsync(old.UserId, "identity.payment_step_up_confirmed");
        confirmed.GetProperty("method").GetString().ShouldBe("face");
        confirmed.GetProperty("deviceId").GetGuid().ShouldBe(phone.DeviceId);
    }

    [Fact]
    public async Task Confirming_by_face_or_giving_up_takes_the_question_off_the_old_phone()
    {
        var (client, old, phone) = await TwoPhonesAsync(TestAccounts.NewCnic());
        using var _ = client;

        var first = (await SendAsync(client, phone, HttpMethod.Post, "/api/identity/step-up/approvals")).Body.GetProperty("id").GetGuid();
        (await SendAsync(client, old, HttpMethod.Get, "/api/identity/approvals")).Body.GetArrayLength().ShouldBe(1);
        (await SendAsync(client, phone, HttpMethod.Post, "/api/identity/step-up/face", new { frames = LiveFrames() })).Status.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(client, old, HttpMethod.Get, "/api/identity/approvals")).Body.GetArrayLength().ShouldBe(0, "the face check answered it");
        (await SendAsync(client, phone, HttpMethod.Get, $"/api/identity/step-up/approvals/{first}")).Body.GetProperty("status").GetString().ShouldBe("Withdrawn");
        (await SendAsync(client, old, HttpMethod.Post, $"/api/identity/approvals/{first}/approve")).Status.ShouldBe(HttpStatusCode.Conflict);

        var second = (await SendAsync(client, phone, HttpMethod.Post, "/api/identity/step-up/approvals")).Body.GetProperty("id").GetGuid();
        second.ShouldNotBe(first);
        (await SendAsync(client, old, HttpMethod.Delete, "/api/identity/step-up/approvals")).Status.ShouldBe(HttpStatusCode.NoContent);
        (await SendAsync(client, old, HttpMethod.Get, "/api/identity/approvals")).Body.GetArrayLength().ShouldBe(1, "only the asking phone can take its question back");
        (await SendAsync(client, phone, HttpMethod.Delete, "/api/identity/step-up/approvals")).Status.ShouldBe(HttpStatusCode.NoContent);
        (await SendAsync(client, old, HttpMethod.Get, "/api/identity/approvals")).Body.GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Someone_else_s_face_or_no_cnic_confirms_nothing()
    {
        var (client, _, phone) = await TwoPhonesAsync(TestAccounts.NewCnic("73333"));
        using var __ = client;

        var (refused, problem) = await SendAsync(client, phone, HttpMethod.Post, "/api/identity/step-up/face", new { frames = LiveFrames() });
        refused.ShouldBe(HttpStatusCode.Forbidden);
        problem.GetProperty("code").GetString().ShouldBe("identity.face_no_match");

        var (other, _, otherPhone) = await TwoPhonesAsync();
        using var ___ = other;
        var (noCnic, why) = await SendAsync(other, otherPhone, HttpMethod.Post, "/api/identity/step-up/face", new { frames = LiveFrames() });
        noCnic.ShouldBe(HttpStatusCode.Forbidden);
        why.GetProperty("code").GetString().ShouldBe("identity.face_check_not_available");
    }
}
