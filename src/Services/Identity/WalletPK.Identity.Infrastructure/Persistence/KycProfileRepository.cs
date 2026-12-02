using Microsoft.EntityFrameworkCore;
using WalletPK.Common.Identifiers;
using WalletPK.Identity.Application.Abstractions;
using WalletPK.Identity.Domain.Kyc;

namespace WalletPK.Identity.Infrastructure.Persistence;

internal sealed class KycProfileRepository(IdentityDbContext dbContext) : IKycProfileRepository
{
    public Task<KycProfile?> GetByUserIdAsync(UserId userId, CancellationToken cancellationToken) =>
        dbContext.KycProfiles.FirstOrDefaultAsync(profile => profile.Id == userId, cancellationToken);

    public Task<bool> ExistsByCnicLookupAsync(string cnicLookupHash, CancellationToken cancellationToken) =>
        dbContext.KycProfiles.AnyAsync(profile => profile.CnicLookupHash == cnicLookupHash, cancellationToken);

    public Task<KycProfile?> GetByCnicLookupAsync(string cnicLookupHash, CancellationToken cancellationToken) =>
        dbContext.KycProfiles.AsNoTracking().FirstOrDefaultAsync(profile => profile.CnicLookupHash == cnicLookupHash, cancellationToken);

    public async Task<IReadOnlyList<KycProfile>> SearchByNameAsync(string name, int limit, CancellationToken cancellationToken)
    {
        var pattern = "%" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
        return await dbContext.KycProfiles.AsNoTracking()
            .Where(profile => EF.Functions.ILike(profile.FullName, pattern))
            .OrderBy(profile => profile.FullName)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public void Add(KycProfile profile) => dbContext.KycProfiles.Add(profile);
}
