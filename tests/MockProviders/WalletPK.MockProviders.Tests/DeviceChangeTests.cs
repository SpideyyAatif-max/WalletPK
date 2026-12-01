using System.Net;
using System.Net.Http.Json;
using WalletPK.MockProviders.Tests.Infrastructure;
using static WalletPK.MockProviders.Tests.Infrastructure.TestKit;

namespace WalletPK.MockProviders.Tests;

/// <summary>M10.F: the networks' SIM-swap API and NADRA's face check.</summary>
[Collection(MockProvidersCollection.Name)]
public sealed class DeviceChangeTests(MockProvidersFactory factory)
{
    private static string RandomCnic() => $"35202{Random.Shared.Next(1_000_000, 9_999_999)}{Random.Shared.Next(0, 10)}";

    private static string RandomMobile() => $"+92300{Random.Shared.Next(1_000_000, 9_999_999)}";

    /// <summary>Three different "frames" (any bytes will do: the mock compares, it cannot see).</summary>
    private static string[] LiveFrames() => [.. Enumerable.Range(1, 3).Select(i => Convert.ToBase64String(Enumerable.Repeat((byte)i, 64).ToArray()))];

    [Fact]
    public async Task A_number_nobody_changed_has_no_sim_change_and_a_recorded_one_is_reported()
    {
        using var client = factory.Client();
        using var admin = factory.Admin();
        var number = RandomMobile();

        var before = await (await client.PostJsonAsync("/telcos/sim-swap/retrieve-date", new { phoneNumber = number })).JsonAsync();
        before.GetProperty("latestSimChange").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);

        var changedAt = DateTimeOffset.UtcNow.AddHours(-3);
        using (var recorded = await admin.PutAsJsonAsync(new Uri($"/admin/telcos/sim-changes/{Uri.EscapeDataString(number)}", UriKind.Relative), new { changedAt }, Cancel))
        {
            recorded.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var after = await (await client.PostJsonAsync("/telcos/sim-swap/retrieve-date", new { phoneNumber = "0" + number[3..] })).JsonAsync();
        after.GetProperty("latestSimChange").GetDateTimeOffset().ShouldBe(changedAt, TimeSpan.FromSeconds(1));

        (await (await client.PostJsonAsync("/telcos/sim-swap/check", new { phoneNumber = number, maxAge = 24 })).JsonAsync()).GetProperty("swapped").GetBoolean().ShouldBeTrue();
        (await (await client.PostJsonAsync("/telcos/sim-swap/check", new { phoneNumber = number, maxAge = 1 })).JsonAsync()).GetProperty("swapped").GetBoolean().ShouldBeFalse();

        using var foreign = await client.PostJsonAsync("/telcos/sim-swap/retrieve-date", new { phoneNumber = "+14155550100" });
        foreign.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_live_selfie_matches_a_still_photo_does_not_and_a_planted_answer_wins()
    {
        using var client = factory.Client();
        using var admin = factory.Admin();
        var cnic = RandomCnic();

        async Task<string?> VerifyAsync(string who, string[] frames)
        {
            using var response = await client.PostJsonAsync("/nadra/v1/face-verifications", new { cnic = who, frames });
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            return (await response.JsonAsync()).GetProperty("result").GetString();
        }

        (await VerifyAsync(cnic, LiveFrames())).ShouldBe("Match");
        var still = Convert.ToBase64String(new byte[64]);
        (await VerifyAsync(cnic, [still, still, still])).ShouldBe("LivenessFailed", "the same frame three times is a photo held up to the camera");
        (await VerifyAsync("73333" + cnic[5..], LiveFrames())).ShouldBe("NoMatch");

        // Scenario S6: the fraudster is the one in front of the camera.
        using (var planted = await admin.PutAsJsonAsync(new Uri($"/admin/nadra/faces/{cnic}", UriKind.Relative), new { result = "NoMatch", minutes = 5 }, Cancel))
        {
            planted.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (await VerifyAsync(cnic, LiveFrames())).ShouldBe("NoMatch");
        using (await admin.DeleteAsync(new Uri($"/admin/nadra/faces/{cnic}", UriKind.Relative), Cancel))
        {
        }

        (await VerifyAsync(cnic, LiveFrames())).ShouldBe("Match");

        using var tooFew = await client.PostJsonAsync("/nadra/v1/face-verifications", new { cnic, frames = LiveFrames()[..2] });
        tooFew.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
