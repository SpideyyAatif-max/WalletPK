using WalletPK.Identity.Domain.Users;

namespace WalletPK.Identity.Application.Abstractions;

/// <summary>
/// The networks' SIM-swap API (M10.F4, CAMARA "retrieve-date"): when the user's number last moved to a new SIM.
/// A signal, not a gate: when the network does not answer, the answer is "not known" and the new-phone
/// cooling-off still applies.
/// </summary>
public interface ISimSwapClient
{
    /// <returns>When the SIM last changed; null when the network knows of no change or could not be asked.</returns>
    Task<DateTimeOffset?> LatestSimChangeAsync(PhoneNumber phoneNumber, CancellationToken cancellationToken);
}
