using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WalletPK.Identity.IntegrationTests.Infrastructure;

namespace WalletPK.Identity.IntegrationTests;

/// <summary>M14.C5: staff find a customer by number, CNIC, name or id and see their profile, phones and limits.</summary>
[Collection(IdentityCollection.Name)]
public class CustomerOpsTests(IdentityApiFactory factory)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> JsonAsync(HttpClient client, TestSession session, string path, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var request = session.Request(HttpMethod.Get, path);
        using var response = await client.SendAsync(request, Cancel);
        response.StatusCode.ShouldBe(expected, path);
        return response.Content.Headers.ContentLength == 0 ? default : await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);
    }

    /// <summary>A user who took a staff role (development), with a fresh token carrying it.</summary>
    private async Task<TestSession> StaffAsync(HttpClient client, string role)
    {
        var session = await TestAccounts.SignUpAndSignInAsync(factory, client, Cancel);
        using (var request = session.Request(HttpMethod.Put, "/api/identity/dev/role", new { role }))
        using (var response = await client.SendAsync(request, Cancel))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var refreshed = await client.PostAsJsonAsync(new Uri("/api/identity/auth/refresh", UriKind.Relative), new { refreshToken = session.RefreshToken }, Cancel);
        var tokens = await refreshed.Content.ReadFromJsonAsync<JsonElement>(Cancel);
        return session with { AccessToken = tokens.GetProperty("accessToken").GetString()!, RefreshToken = tokens.GetProperty("refreshToken").GetString()! };
    }

    [Fact]
    public async Task Staff_find_a_customer_every_way_and_see_their_profile_phones_and_limits()
    {
        using var client = factory.CreateClient();
        var customer = await TestAccounts.SignUpAndSignInAsync(factory, client, Cancel);
        var cnic = TestAccounts.NewCnic();
        var name = $"Zarmeena Qadri {new string([.. Enumerable.Range(0, 6).Select(_ => (char)('a' + Random.Shared.Next(26)))])}";
        using (var kyc = customer.Request(HttpMethod.Post, "/api/identity/kyc", new { cnic, fullName = name, dateOfBirth = "1995-02-11" }))
        using (var verified = await client.SendAsync(kyc, Cancel))
        {
            verified.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await TestAccounts.SignInOnNewDeviceAsync(factory, client, customer.LocalNumber, Cancel);
        var staff = await StaffAsync(client, "ops");

        var formattedCnic = $"{cnic[..5]}-{cnic[5..12]}-{cnic[12..]}";
        foreach (var (query, by) in new[]
        {
            (customer.LocalNumber, "phone"),
            (customer.E164, "phone"),
            (formattedCnic, "cnic"),
            (cnic, "cnic"),
            (name[..18].ToUpperInvariant(), "name"),
            (customer.UserId.ToString(), "id"),
        })
        {
            var found = await JsonAsync(client, staff, $"/api/identity/ops/customers?q={Uri.EscapeDataString(query)}");
            var match = found.EnumerateArray().ShouldHaveSingleItem($"searching by {by}: {query}");
            match.GetProperty("userId").GetGuid().ShouldBe(customer.UserId);
            match.GetProperty("matchedBy").GetString().ShouldBe(by);
            match.GetProperty("fullName").GetString().ShouldBe(name);
            match.GetProperty("phoneNumber").GetString().ShouldBe(customer.E164);
        }

        (await JsonAsync(client, staff, $"/api/identity/ops/customers?q={TestAccounts.NewCnic()}")).GetArrayLength().ShouldBe(0, "an unknown CNIC finds nobody");
        (await JsonAsync(client, staff, "/api/identity/ops/customers?q=ab", HttpStatusCode.BadRequest)).GetProperty("code").GetString().ShouldBe("identity.customer_query_invalid");

        var profile = await JsonAsync(client, staff, $"/api/identity/ops/customers/{customer.UserId}");
        profile.GetProperty("phoneNumber").GetString().ShouldBe(customer.E164);
        profile.GetProperty("kycTier").GetString().ShouldBe("L1");
        profile.GetProperty("status").GetString().ShouldBe("Active");
        var kycDetails = profile.GetProperty("kyc");
        kycDetails.GetProperty("cnicMasked").GetString()!.ShouldNotContain(cnic[5..12], Case.Sensitive, "the CNIC is only shown masked");
        kycDetails.GetProperty("fullName").GetString().ShouldBe(name);
        kycDetails.GetProperty("dateOfBirth").GetString().ShouldBe("1995-02-11");
        var phones = profile.GetProperty("devices").EnumerateArray().ToList();
        phones.Count.ShouldBe(2);
        phones[0].GetProperty("coolingOffUntil").ValueKind.ShouldBe(JsonValueKind.String, "the newest phone is in its cooling-off");
        phones[1].GetProperty("deviceId").GetGuid().ShouldBe(customer.DeviceId);
        profile.GetProperty("limits").GetProperty("daily").ValueKind.ShouldBe(JsonValueKind.Object);

        await JsonAsync(client, staff, $"/api/identity/ops/customers/{Guid.NewGuid()}", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Customers_cannot_search_or_open_other_customers()
    {
        using var client = factory.CreateClient();
        var customer = await TestAccounts.SignUpAndSignInAsync(factory, client, Cancel);
        var other = await TestAccounts.SignUpAndSignInAsync(factory, client, Cancel);

        await JsonAsync(client, customer, $"/api/identity/ops/customers?q={other.LocalNumber}", HttpStatusCode.Forbidden);
        await JsonAsync(client, customer, $"/api/identity/ops/customers/{other.UserId}", HttpStatusCode.Forbidden);
        using var anonymous = await client.GetAsync(new Uri($"/api/identity/ops/customers/{other.UserId}", UriKind.Relative), Cancel);
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
