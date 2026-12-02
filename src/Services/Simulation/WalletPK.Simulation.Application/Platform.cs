using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Application;

/// <summary>A virtual user signed in on its phone.</summary>
public sealed class Session(VirtualUser user)
{
    public VirtualUser User { get; } = user;

    public string AccessToken { get; set; } = "";

    public string RefreshToken { get; set; } = "";

    public DateTimeOffset ExpiresAt { get; set; }

    internal SemaphoreSlim Renewal { get; } = new(1, 1);
}

/// <summary>Why a virtual user could not be set up.</summary>
public sealed class PlatformException(string message) : Exception(message);

/// <summary>
/// WalletPK as a phone sees it: every call goes through the gateway with the user's own token, a fresh
/// Idempotency-Key per payment and an MPIN confirmation where the platform asks for one. Sessions are kept and
/// renewed with the refresh token before they expire.
/// </summary>
public sealed partial class Platform(IGateway gateway, TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();

    public IGateway Gateway => gateway;

    // ---- Accounts ----

    /// <summary>Signs a new user up (phone, OTP, MPIN), signs in on its phone and verifies its CNIC (KYC L1, unless <paramref name="kyc"/> is false).</summary>
    public async Task<Session> SignUpAsync(VirtualUser user, Random random, CancellationToken cancellationToken, bool kyc = true)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(random);
        await Expect(Anonymous(user, HttpMethod.Post, "/api/identity/auth/register", new { phoneNumber = user.Phone }), cancellationToken, "start sign-up");
        var code = await OtpAsync(user, cancellationToken);
        var ticket = await Expect(Anonymous(user, HttpMethod.Post, "/api/identity/auth/register/verify-otp", new { phoneNumber = user.Phone, code }), cancellationToken, "verify the OTP");
        await Expect(Anonymous(user, HttpMethod.Post, "/api/identity/auth/register/set-mpin",
            new { registrationToken = ticket.String("registrationToken"), mpin = user.Mpin, confirmMpin = user.Mpin }), cancellationToken, "set the MPIN");

        var session = await LogInAsync(user, user.InstallationId, cancellationToken);
        if (!kyc)
        {
            return session;
        }

        user.Cnic = TestData.Cnic(random);
        var verified = await SendAsync(session, HttpMethod.Post, "/api/identity/kyc",
            new { cnic = user.Cnic, fullName = user.Name, dateOfBirth = TestData.DateOfBirth(random) }, cancellationToken: cancellationToken);
        if (!verified.Ok)
        {
            throw new PlatformException($"KYC was refused: {verified}.");
        }

        // The token carries the KYC tier: a fresh one has L1.
        await RenewAsync(session, cancellationToken, force: true);
        return session;
    }

    /// <summary>Signs in from <paramref name="installationId"/>, answering the new-device challenge with the texted code.</summary>
    public async Task<Session> LogInAsync(VirtualUser user, string installationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var request = Anonymous(user, HttpMethod.Post, "/api/identity/auth/login",
            new { phoneNumber = user.Phone, mpin = user.Mpin, installationId, deviceName = "WalletPK simulator" });
        var login = await gateway.SendAsync(request, cancellationToken);

        // A new device is verified with a texted code, and a phone that was just sent one must wait before the
        // next (the screen counts down). A SIM swap right after sign-up (scenario S6) meets that wait.
        for (var attempt = 0; attempt < 3 && login.Code == "otp.resend_too_soon"; attempt++)
        {
            var seconds = Digits().Match(login.String("detail") ?? "") is { Success: true } match ? int.Parse(match.Value, CultureInfo.InvariantCulture) : 30;
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60) + 0.5), timeProvider, cancellationToken);
            login = await gateway.SendAsync(request, cancellationToken);
        }

        if (login.Status == 202 && login.String("challengeId") is { } challenge)
        {
            var code = await OtpAsync(user, cancellationToken);
            login = await Expect(Anonymous(user, HttpMethod.Post, "/api/identity/auth/login/verify-device", new { challengeId = challenge, code }), cancellationToken, "verify the device");
        }
        else if (!login.Ok)
        {
            throw new PlatformException($"Could not sign in {user.Phone}: {login}.");
        }

        var session = new Session(user);
        Apply(session, login);
        user.UserId ??= Guid.TryParse(login.String("userId"), out var id) ? id : null;
        if (installationId == user.InstallationId)
        {
            _sessions[user.Id] = session;
        }

        return session;
    }

    /// <summary>The user's session, signing in when there is none.</summary>
    public async Task<Session> SessionAsync(VirtualUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return _sessions.TryGetValue(user.Id, out var session) ? session : await LogInAsync(user, user.InstallationId, cancellationToken);
    }

    /// <summary>Forgets the user's session: the next call signs in again (after a role change, for one).</summary>
    public void Forget(VirtualUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        _sessions.TryRemove(user.Id, out _);
    }

    /// <summary>
    /// Runs <paramref name="send"/> (a call that texts the user a code) and returns the code in the text it
    /// sent, not an older one still on top of the inbox.
    /// </summary>
    public async Task<(ApiCall Sent, string? Code)> TextedCodeAsync(VirtualUser user, Func<Task<ApiCall>> send, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(send);
        var before = await NewestTextAsync(user, cancellationToken);
        var sent = await send();
        if (!sent.Ok)
        {
            return (sent, null);
        }

        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (await NewestTextAsync(user, cancellationToken) is { } text && text != before && SixDigits().Match(text) is { Success: true } match)
            {
                return (sent, match.Value);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeProvider, cancellationToken);
        }

        return (sent, null);
    }

    private async Task<string?> NewestTextAsync(VirtualUser user, CancellationToken cancellationToken)
    {
        var inbox = await gateway.SendAsync(Anonymous(user, HttpMethod.Get, $"/api/identity/dev/sms?phoneNumber={Uri.EscapeDataString(user.Phone)}", null), cancellationToken);
        return inbox.Ok && inbox.Body is { ValueKind: JsonValueKind.Array } messages && messages.GetArrayLength() > 0 ? messages[0].GetRawText() : null;
    }

    /// <summary>The code in the newest text to the user's phone (development SMS inbox).</summary>
    private async Task<string> OtpAsync(VirtualUser user, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var inbox = await gateway.SendAsync(Anonymous(user, HttpMethod.Get, $"/api/identity/dev/sms?phoneNumber={Uri.EscapeDataString(user.Phone)}", null), cancellationToken);
            if (inbox.Ok && inbox.Body is { ValueKind: JsonValueKind.Array } messages && messages.GetArrayLength() > 0
                && SixDigits().Match(messages[0].GetRawText()) is { Success: true } match)
            {
                return match.Value;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeProvider, cancellationToken);
        }

        throw new PlatformException($"No code was texted to {user.Phone} (is the platform in Development?).");
    }

    // ---- Calls ----

    /// <summary>A call as the signed-in user; renews the token first when it is about to run out.</summary>
    public async Task<ApiCall> SendAsync(
        Session session, HttpMethod method, string path, object? body = null, string? idempotencyKey = null,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.ExpiresAt - timeProvider.GetUtcNow() < TimeSpan.FromSeconds(60))
        {
            await RenewAsync(session, cancellationToken);
        }

        var call = await gateway.SendAsync(new GatewayRequest(method, path, body, session.AccessToken, session.User.Phone, idempotencyKey, headers), cancellationToken);
        if (call.Status == 401)
        {
            await RenewAsync(session, cancellationToken, force: true);
            call = await gateway.SendAsync(new GatewayRequest(method, path, body, session.AccessToken, session.User.Phone, idempotencyKey, headers), cancellationToken);
        }

        return call;
    }

    /// <summary>A payment confirmed with the MPIN (proposal 12.1): the confirmation is bound to the Idempotency-Key.</summary>
    public async Task<(ApiCall Confirmation, ApiCall? Payment)> ConfirmedAsync(
        Session session, HttpMethod method, string path, object body, string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var confirmation = await SendAsync(session, HttpMethod.Post, "/api/identity/mpin/confirm", new { mpin = session.User.Mpin, idempotencyKey }, cancellationToken: cancellationToken);
        if (!confirmation.Ok || confirmation.String("confirmationToken") is not { } token)
        {
            return (confirmation, null);
        }

        var payment = await SendAsync(session, method, path, body, idempotencyKey, new Dictionary<string, string> { ["X-Mpin-Confirmation"] = token }, cancellationToken);
        return (confirmation, payment);
    }

    private async Task RenewAsync(Session session, CancellationToken cancellationToken, bool force = false)
    {
        await session.Renewal.WaitAsync(cancellationToken);
        try
        {
            if (!force && session.ExpiresAt - timeProvider.GetUtcNow() >= TimeSpan.FromSeconds(60))
            {
                return;
            }

            var refreshed = await gateway.SendAsync(Anonymous(session.User, HttpMethod.Post, "/api/identity/auth/refresh", new { refreshToken = session.RefreshToken }), cancellationToken);
            if (refreshed.Ok)
            {
                Apply(session, refreshed);
                return;
            }

            var fresh = await LogInAsync(session.User, session.User.InstallationId, cancellationToken);
            session.AccessToken = fresh.AccessToken;
            session.RefreshToken = fresh.RefreshToken;
            session.ExpiresAt = fresh.ExpiresAt;
            _sessions[session.User.Id] = session;
        }
        finally
        {
            session.Renewal.Release();
        }
    }

    private void Apply(Session session, ApiCall tokens)
    {
        session.AccessToken = tokens.String("accessToken") ?? throw new PlatformException("The sign-in gave no access token.");
        session.RefreshToken = tokens.String("refreshToken") ?? "";
        session.ExpiresAt = timeProvider.GetUtcNow().AddSeconds(tokens.Long("expiresIn") ?? 900);
    }

    private static GatewayRequest Anonymous(VirtualUser user, HttpMethod method, string path, object? body) =>
        new(method, path, body, Client: user.Phone);

    private async Task<ApiCall> Expect(GatewayRequest request, CancellationToken cancellationToken, string step)
    {
        var call = await gateway.SendAsync(request, cancellationToken);
        return call.Ok ? call : throw new PlatformException($"Could not {step} for {request.Client}: {call}.");
    }

    // ---- Reading answers ----

    /// <summary>Money as the platform serialises it ({minorUnits, currency}).</summary>
    public static long Paisa(JsonElement element, string property) =>
        element.TryGetProperty(property, out var money) && money.ValueKind == JsonValueKind.Object && money.TryGetProperty("minorUnits", out var units)
            ? units.GetInt64()
            : 0;

    /// <summary>The wallet's available balance.</summary>
    public async Task<long?> AvailableAsync(Session session, CancellationToken cancellationToken)
    {
        var wallet = await SendAsync(session, HttpMethod.Get, "/api/wallets/me", cancellationToken: cancellationToken);
        return wallet.Ok ? Paisa(wallet.Json, "available") : null;
    }

    /// <summary>
    /// Funds the wallet (development top-up: money in from the bank float). The Ledger opens a wallet when it
    /// hears of the sign-up, a moment after it, so a brand-new user may have none yet: wait for it (a fresh
    /// Idempotency-Key each try, since the 404 answer is kept for the key).
    /// </summary>
    public async Task<ApiCall> FundAsync(Session session, long amountPaisa, CancellationToken cancellationToken)
    {
        var deadline = timeProvider.GetUtcNow().AddSeconds(30);
        while (true)
        {
            var funded = await SendAsync(session, HttpMethod.Post, "/api/wallets/me/dev/top-up", new { amountPaisa }, NewKey(), cancellationToken: cancellationToken);
            if (funded.Code != "wallet.not_found" || timeProvider.GetUtcNow() >= deadline)
            {
                return funded;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), timeProvider, cancellationToken);
        }
    }

    public static string NewKey() => Guid.NewGuid().ToString();

    public static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\b\d{6}\b")]
    private static partial Regex SixDigits();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();
}
