using WalletPK.Identity.Infrastructure.Security;

namespace WalletPK.Identity.UnitTests.Infrastructure;

public class Argon2MpinHasherTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Low cost keeps the tests fast; production uses the OWASP-recommended defaults.
    private static Argon2MpinHasher Hasher(string pepper = "unit-test-pepper-that-is-at-least-32-chars") =>
        new(new MpinHashingOptions { Pepper = pepper, MemoryKiB = 1024, Iterations = 1, Parallelism = 1 });

    [Fact]
    public async Task Hashes_use_the_self_describing_argon2id_format()
    {
        var hash = await Hasher().HashAsync("40291", Cancel);

        hash.ShouldStartWith("$argon2id$v=19$m=1024,t=1,p=1$");
        hash.Split('$').Length.ShouldBe(6);
        hash.ShouldNotContain("40291");
    }

    [Fact]
    public async Task The_right_mpin_verifies_and_a_wrong_one_does_not()
    {
        var hasher = Hasher();
        var hash = await hasher.HashAsync("40291", Cancel);

        (await hasher.VerifyAsync("40291", hash, Cancel)).ShouldBeTrue();
        (await hasher.VerifyAsync("40292", hash, Cancel)).ShouldBeFalse();
    }

    [Fact]
    public async Task The_same_mpin_gets_a_different_hash_each_time()
    {
        var hasher = Hasher();

        (await hasher.HashAsync("40291", Cancel)).ShouldNotBe(await hasher.HashAsync("40291", Cancel));
    }

    [Fact]
    public async Task Without_the_pepper_a_stolen_hash_cannot_be_verified()
    {
        var hash = await Hasher().HashAsync("40291", Cancel);

        (await Hasher("a-different-pepper-of-at-least-32-characters").VerifyAsync("40291", hash, Cancel)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_burst_of_hashes_never_runs_more_than_the_limit_at_once()
    {
        using var hasher = new Argon2MpinHasher(new MpinHashingOptions
        {
            Pepper = "unit-test-pepper-that-is-at-least-32-chars",
            MemoryKiB = 2048,
            Iterations = 2,
            Parallelism = 1,
            MaxConcurrentHashes = 2,
        });

        // Sixteen at once, from the thread pool as requests would.
        var hashes = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => hasher.HashAsync("40291", Cancel), Cancel)));

        hasher.PeakConcurrency.ShouldBeInRange(1, 2);
        foreach (var hash in hashes)
        {
            (await hasher.VerifyAsync("40291", hash, Cancel)).ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain-text")]
    [InlineData("$argon2id$v=19$m=x,t=1,p=1$AAAA$AAAA")]
    [InlineData("$bcrypt$v=19$m=1024,t=1,p=1$AAAA$AAAA")]
    [InlineData("$argon2id$v=19$m=1024,t=1,p=1$not-base64!$AAAA")]
    public async Task Malformed_hashes_never_verify(string hash)
    {
        (await Hasher().VerifyAsync("40291", hash, Cancel)).ShouldBeFalse();
    }
}
