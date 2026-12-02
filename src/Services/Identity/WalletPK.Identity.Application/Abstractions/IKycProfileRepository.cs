using WalletPK.Common.Identifiers;
using WalletPK.Identity.Domain.Kyc;

namespace WalletPK.Identity.Application.Abstractions;

public interface IKycProfileRepository
{
    Task<KycProfile?> GetByUserIdAsync(UserId userId, CancellationToken cancellationToken);

    /// <summary>True when any account already uses the CNIC with this blind-index hash.</summary>
    Task<bool> ExistsByCnicLookupAsync(string cnicLookupHash, CancellationToken cancellationToken);

    /// <summary>The profile whose CNIC has this blind index (staff search).</summary>
    Task<KycProfile?> GetByCnicLookupAsync(string cnicLookupHash, CancellationToken cancellationToken);

    /// <summary>Profiles whose name contains <paramref name="name"/>, ignoring case (staff search).</summary>
    Task<IReadOnlyList<KycProfile>> SearchByNameAsync(string name, int limit, CancellationToken cancellationToken);

    void Add(KycProfile profile);
}
