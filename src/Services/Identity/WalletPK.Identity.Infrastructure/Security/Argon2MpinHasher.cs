using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using WalletPK.Identity.Application.Abstractions;

namespace WalletPK.Identity.Infrastructure.Security;

/// <summary>
/// Argon2id (memory-hard, the current OWASP recommendation) over HMAC-SHA256(pepper, MPIN), with a
/// random 16-byte salt per user. The stored string is self-describing (PHC format), so cost
/// parameters can be raised later without breaking existing hashes:
/// <c>$argon2id$v=19$m=19456,t=2,p=1$&lt;salt&gt;$&lt;hash&gt;</c>
/// </summary>
internal sealed class Argon2MpinHasher(MpinHashingOptions options) : IMpinHasher, IDisposable
{
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    private readonly SemaphoreSlim gate = new(options.EffectiveConcurrency, options.EffectiveConcurrency);
    private int running;
    private int peak;

    /// <summary>The most hashes that have run at the same time (for tests).</summary>
    internal int PeakConcurrency => Volatile.Read(ref peak);

    public void Dispose() => gate.Dispose();

    public async Task<string> HashAsync(string mpin, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(mpin);

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = await ComputeAsync(mpin, salt, options.MemoryKiB, options.Iterations, options.Parallelism, cancellationToken);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"$argon2id$v=19$m={options.MemoryKiB},t={options.Iterations},p={options.Parallelism}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    public async Task<bool> VerifyAsync(string mpin, string hash, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(mpin) || string.IsNullOrEmpty(hash))
        {
            return false;
        }

        // ["", "argon2id", "v=19", "m=..,t=..,p=..", salt, hash]
        var parts = hash.Split('$');
        if (parts.Length != 6 || parts[1] != "argon2id" || !TryParseCost(parts[3], out var memory, out var iterations, out var parallelism))
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[4]);
            var expected = Convert.FromBase64String(parts[5]);
            var actual = await ComputeAsync(mpin, salt, memory, iterations, parallelism, cancellationToken);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            // Corrupt or tampered hash (bad Base64, salt too short, ...): never a match.
            return false;
        }
    }

    private async Task<byte[]> ComputeAsync(string mpin, byte[] salt, int memoryKiB, int iterations, int parallelism, CancellationToken cancellationToken)
    {
        var peppered = HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.Pepper), Encoding.UTF8.GetBytes(mpin));

        // Waiting for a turn holds no thread (found by the M13 simulator: a blocking wait here starved the
        // thread pool, and Identity's limit checks for the Ledger timed out behind the queued confirmations).
        await gate.WaitAsync(cancellationToken);
        try
        {
            var now = Interlocked.Increment(ref running);
            for (var seen = Volatile.Read(ref peak); now > seen; seen = Volatile.Read(ref peak))
            {
                if (Interlocked.CompareExchange(ref peak, now, seen) == seen)
                {
                    break;
                }
            }

            using var argon2 = new Argon2id(peppered)
            {
                Salt = salt,
                MemorySize = memoryKiB,
                Iterations = iterations,
                DegreeOfParallelism = parallelism,
            };

            return argon2.GetBytes(HashBytes);
        }
        finally
        {
            Interlocked.Decrement(ref running);
            gate.Release();
        }
    }

    private static bool TryParseCost(string text, out int memory, out int iterations, out int parallelism)
    {
        memory = iterations = parallelism = 0;
        foreach (var pair in text.Split(','))
        {
            var keyValue = pair.Split('=');
            if (keyValue.Length != 2 || !int.TryParse(keyValue[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return false;
            }

            switch (keyValue[0])
            {
                case "m": memory = value; break;
                case "t": iterations = value; break;
                case "p": parallelism = value; break;
                default: return false;
            }
        }

        return memory > 0 && iterations > 0 && parallelism > 0;
    }
}
