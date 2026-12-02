using System.Net;
using System.Net.Http.Headers;
using System.Text;
using WalletPK.Gateway.Hardening;
using WalletPK.Gateway.IntegrationTests.Infrastructure;

namespace WalletPK.Gateway.IntegrationTests;

public class HardeningTests(GatewayFactory factory) : IClassFixture<GatewayFactory>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HttpClient Signed()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.CreateToken("user-1"));
        return client;
    }

    private static StringContent Json(long bytes) =>
        new($$"""{"pad":"{{new string('x', (int)bytes - 10)}}"}""", Encoding.UTF8, "application/json");

    [Fact]
    public async Task Every_response_is_neither_sniffed_framed_nor_cached()
    {
        using var client = Signed();

        using var response = await client.GetAsync(new Uri("/api/wallets/me", UriKind.Relative), Cancel);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        response.Headers.GetValues("X-Frame-Options").ShouldBe(["DENY"]);
        response.Headers.GetValues("Referrer-Policy").ShouldBe(["no-referrer"]);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
    }

    [Fact]
    public async Task Errors_carry_the_headers_too()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/api/wallets/me", UriKind.Relative), Cancel);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
    }

    [Fact]
    public async Task An_oversized_body_is_refused_before_it_reaches_a_service()
    {
        using var client = Signed();

        using var small = await client.PostAsync(new Uri("/api/payments/p2p-transfers", UriKind.Relative), Json(10_000), Cancel);
        using var large = await client.PostAsync(new Uri("/api/payments/p2p-transfers", UriKind.Relative), Json(GatewayHardeningExtensions.MaxBodyBytes + 1), Cancel);

        small.StatusCode.ShouldBe(HttpStatusCode.OK);
        large.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task Selfie_frames_may_be_larger()
    {
        using var client = Signed();

        using var frames = await client.PostAsync(new Uri(GatewayHardeningExtensions.FaceCheckPath, UriKind.Relative), Json(3_000_000), Cancel);
        using var tooMany = await client.PostAsync(new Uri(GatewayHardeningExtensions.FaceCheckPath, UriKind.Relative), Json(GatewayHardeningExtensions.MaxFaceCheckBodyBytes + 1), Cancel);

        frames.StatusCode.ShouldBe(HttpStatusCode.OK);
        tooMany.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }
}
