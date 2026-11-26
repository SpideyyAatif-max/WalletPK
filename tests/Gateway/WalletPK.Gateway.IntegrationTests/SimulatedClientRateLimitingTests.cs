using System.Net;
using System.Net.Http.Json;
using WalletPK.Gateway.IntegrationTests.Infrastructure;

namespace WalletPK.Gateway.IntegrationTests;

/// <summary>
/// M13: thousands of virtual users come from one machine. With the shared simulation key each is limited as
/// its own phone, with the same limits as a real one; without it, the headers change nothing.
/// </summary>
public class SimulatedClientRateLimitingTests(SimulatedClientsGatewayFactory factory) : IClassFixture<SimulatedClientsGatewayFactory>
{
    private static readonly Uri Login = new("/api/identity/auth/login", UriKind.Relative);

    [Fact]
    public async Task With_the_key_each_simulated_phone_has_its_own_limit_and_without_it_the_ip_does()
    {
        using var client = factory.CreateClient();

        // Phone A uses up its own three logins; phone B is not affected.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            (await LogInAsync(client, SimulatedClientsGatewayFactory.SimulationKey, "+923001110001")).ShouldBe(HttpStatusCode.OK, $"phone A, attempt {attempt}");
        }

        (await LogInAsync(client, SimulatedClientsGatewayFactory.SimulationKey, "+923001110001")).ShouldBe(HttpStatusCode.TooManyRequests, "phone A has the same limit as a real phone");
        (await LogInAsync(client, SimulatedClientsGatewayFactory.SimulationKey, "+923001110002")).ShouldBe(HttpStatusCode.OK, "phone B has a limit of its own");

        // A wrong key: the client header is ignored, so every "phone" shares the machine's limit.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            (await LogInAsync(client, "not-the-key", $"+92300222000{attempt}")).ShouldBe(HttpStatusCode.OK, $"attempt {attempt} from this machine");
        }

        (await LogInAsync(client, "not-the-key", "+923002220009")).ShouldBe(HttpStatusCode.TooManyRequests, "a forged client header does not escape the per-IP limit");
    }

    private static async Task<HttpStatusCode> LogInAsync(HttpClient client, string key, string phone)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Login) { Content = JsonContent.Create(new { phone }) };
        request.Headers.Add("X-Simulation-Key", key);
        request.Headers.Add("X-Simulated-Client", phone);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }
}
