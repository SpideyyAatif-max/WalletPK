using WalletPK.Identity.Domain.Kyc;

namespace WalletPK.Identity.Application.Abstractions;

public enum NadraOutcome
{
    /// <summary>The CNIC exists and the name and date of birth match.</summary>
    Verified = 0,

    /// <summary>No citizen with this CNIC.</summary>
    NotFound = 1,

    /// <summary>The CNIC exists but the name or date of birth do not match it.</summary>
    Mismatch = 2,

    /// <summary>NADRA could not be reached; the customer should try again later.</summary>
    Unavailable = 3,
}

/// <param name="Outcome">The verification outcome.</param>
/// <param name="Reference">NADRA's transaction reference when verified.</param>
public sealed record NadraVerification(NadraOutcome Outcome, string? Reference);

/// <summary>
/// Verifies a citizen's identity with NADRA (the national database). Simulated in-process for now;
/// replaced by an HTTP client to the mock provider in M5.5, wrapped in retries and a circuit breaker in M6.
/// </summary>
public interface INadraClient
{
    Task<NadraVerification> VerifyAsync(Cnic cnic, string fullName, DateOnly dateOfBirth, CancellationToken cancellationToken);
}

public enum FaceOutcome
{
    /// <summary>A live face, and it is the citizen on the CNIC.</summary>
    Match = 0,

    /// <summary>A live face, but someone else's.</summary>
    NoMatch = 1,

    /// <summary>No live face: a photo held up to the camera, or nobody there.</summary>
    LivenessFailed = 2,

    /// <summary>The frames could not be read.</summary>
    Invalid = 3,

    /// <summary>NADRA could not be reached.</summary>
    Unavailable = 4,
}

/// <summary>
/// NADRA's face check (M10.F3): a live selfie, taken while the person follows liveness prompts, matched with the
/// photo on the citizen's record. The frames go to NADRA and are not kept anywhere.
/// </summary>
public interface INadraFaceClient
{
    Task<FaceOutcome> VerifyFaceAsync(Cnic cnic, IReadOnlyList<string> frames, CancellationToken cancellationToken);
}
