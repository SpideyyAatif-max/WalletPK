namespace WalletPK.Identity.Application.Abstractions;

/// <summary>
/// One-way hashing for MPINs (Argon2id with a server-side pepper in production). Asynchronous because a hash
/// may have to wait its turn: only so many run at once (MpinHashing:MaxConcurrentHashes), and a request
/// waiting for one must not hold a thread the rest of the service needs.
/// </summary>
public interface IMpinHasher
{
    Task<string> HashAsync(string mpin, CancellationToken cancellationToken = default);

    Task<bool> VerifyAsync(string mpin, string hash, CancellationToken cancellationToken = default);
}
