using System.Security.Cryptography;
using Dapper;
using WalletPK.Common.Results;
using WalletPK.MockProviders.Faults;
using WalletPK.MockProviders.Security;
using WalletPK.MockProviders.Storage;
using WalletPK.Web.Errors;

namespace WalletPK.MockProviders.Nadra;

/// <param name="Cnic">Whose face it should be: 13 digits, with or without dashes.</param>
/// <param name="Frames">Camera frames (JPEG or PNG, base64), taken while the person follows the liveness prompts.</param>
public sealed record FaceVerificationRequest(string? Cnic, IReadOnlyList<string>? Frames);

/// <param name="Result">"Match", "NoMatch" or "LivenessFailed".</param>
/// <param name="Score">How alike the face and NADRA's photo are (0-1), when there was a live face to compare.</param>
/// <param name="Reference">NADRA's transaction reference on a match.</param>
public sealed record FaceVerificationResult(string Result, double? Score, string? Reference);

/// <param name="Result">"NoMatch", "LivenessFailed" or "Match".</param>
/// <param name="Minutes">How long it holds (default 60).</param>
public sealed record FaceOutcome(string? Result, int? Minutes);

/// <summary>
/// Mock NADRA face verification (M10.F3), as NADRA now offers alongside fingerprints: a live selfie matched
/// against the photo on the citizen's record.
/// <list type="bullet">
/// <item>POST   /nadra/v1/face-verifications        {cnic, frames} → Match / NoMatch / LivenessFailed</item>
/// <item>PUT    /admin/nadra/faces/{cnic}           plant the next answers for a CNIC (control API)</item>
/// <item>DELETE /admin/nadra/faces/{cnic}           remove it</item>
/// </list>
/// <para>
/// The mock cannot see faces. It checks liveness the simple way (three to ten frames, at least two of them
/// different: a still photo held up to the camera fails) and otherwise answers Match, unless an answer was
/// planted for the CNIC: scenario S6 plants NoMatch for the victims, because the fraudster is the one in front
/// of the camera. CNICs starting 73333 never match and 72222 is unavailable, as in Identity's built-in stand-in.
/// The frames are only compared and never kept. Faults: "nadra".
/// </para>
/// </summary>
public static class FaceEndpoints
{
    public const string NoMatchPrefix = "73333";
    public const int MinFrames = 3;
    public const int MaxFrames = 10;
    public const int MaxFrameBytes = 512 * 1024;

    private static readonly string[] Answers = ["Match", "NoMatch", "LivenessFailed"];

    public static IEndpointRouteBuilder MapFaceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/nadra/v1").WithTags("NADRA").RequireClientKey();
        group.MapPost("/face-verifications", (FaceVerificationRequest request, HttpContext context, FaultInjector faults, MockDatabase database, TimeProvider clock) =>
        {
            if (NadraEndpoints.NormalizeCnic(request.Cnic) is not { } cnic)
            {
                return Task.FromResult(Error.Validation("nadra.invalid_cnic", "A CNIC is 13 digits (xxxxx-xxxxxxx-x).").ToProblem());
            }

            if (Frames(request.Frames) is not { } frames)
            {
                return Task.FromResult(Error.Validation(
                    "nadra.invalid_frames", $"Send {MinFrames} to {MaxFrames} camera frames, each a base64 image of at most {MaxFrameBytes / 1024} KB.").ToProblem());
            }

            return faults.RunAsync(context, [Providers.Nadra], async () =>
            {
                if (cnic.StartsWith(NadraEndpoints.UnavailablePrefix, StringComparison.Ordinal))
                {
                    return Error.Unavailable("provider.unavailable", "NADRA is unavailable.").ToProblem();
                }

                // A still photo, or the same frame sent again: nobody is moving in front of the camera.
                if (frames.Select(frame => Convert.ToHexString(SHA256.HashData(frame))).Distinct(StringComparer.Ordinal).Count() < 2)
                {
                    return Results.Ok(new FaceVerificationResult("LivenessFailed", null, null));
                }

                var planted = await PlantedAsync(database, cnic, clock.GetUtcNow(), context.RequestAborted);
                var result = planted ?? (cnic.StartsWith(NoMatchPrefix, StringComparison.Ordinal) ? "NoMatch" : "Match");
                return Results.Ok(result switch
                {
                    "Match" => new FaceVerificationResult("Match", 0.97, "NADRA-F-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6))),
                    "NoMatch" => new FaceVerificationResult("NoMatch", 0.18, null),
                    _ => new FaceVerificationResult("LivenessFailed", null, null),
                });
            }, FaultOperations.Lookup);
        });

        var admin = endpoints.MapGroup("/admin/nadra/faces").WithTags("Control: NADRA").RequireAdminKey();

        admin.MapPut("/{cnic}", async (string cnic, FaceOutcome outcome, MockDatabase database, TimeProvider clock, CancellationToken cancellationToken) =>
        {
            if (NadraEndpoints.NormalizeCnic(cnic) is not { } normalized)
            {
                return Error.Validation("nadra.invalid_cnic", "A CNIC is 13 digits.").ToProblem();
            }

            var minutes = outcome.Minutes ?? 60;
            if (!Answers.Contains(outcome.Result, StringComparer.Ordinal) || minutes is < 1 or > 1440)
            {
                return Error.Validation("nadra.invalid_outcome", "result is Match, NoMatch or LivenessFailed; minutes 1-1440.").ToProblem();
            }

            await using var connection = await database.OpenAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO mock.face_outcomes (cnic, result, until_at) VALUES (@Cnic, @Result, @Until)
                ON CONFLICT (cnic) DO UPDATE SET result = EXCLUDED.result, until_at = EXCLUDED.until_at
                """,
                new { Cnic = normalized, outcome.Result, Until = clock.GetUtcNow().AddMinutes(minutes).UtcDateTime },
                cancellationToken: cancellationToken));
            return Results.Ok(new FaceOutcome(outcome.Result, minutes));
        });

        admin.MapDelete("/{cnic}", async (string cnic, MockDatabase database, CancellationToken cancellationToken) =>
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM mock.face_outcomes WHERE cnic = @Cnic", new { Cnic = NadraEndpoints.NormalizeCnic(cnic) ?? "" }, cancellationToken: cancellationToken));
            return Results.NoContent();
        });

        return endpoints;
    }

    private static List<byte[]>? Frames(IReadOnlyList<string>? frames)
    {
        if (frames is not { Count: >= MinFrames and <= MaxFrames })
        {
            return null;
        }

        var decoded = new List<byte[]>(frames.Count);
        foreach (var frame in frames)
        {
            // A data URL from a browser canvas is fine too.
            var base64 = frame?.Split(',', 2) is [var head, var body] && head.StartsWith("data:", StringComparison.Ordinal) ? body : frame;
            var buffer = new byte[MaxFrameBytes];
            if (string.IsNullOrEmpty(base64) || !Convert.TryFromBase64String(base64, buffer, out var length) || length == 0)
            {
                return null;
            }

            decoded.Add(buffer[..length]);
        }

        return decoded;
    }

    private static async Task<string?> PlantedAsync(MockDatabase database, string cnic, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT result FROM mock.face_outcomes WHERE cnic = @Cnic AND until_at > @Now",
            new { Cnic = cnic, Now = now.UtcDateTime },
            cancellationToken: cancellationToken));
    }
}
