using System.Text.Json;
using StackExchange.Redis;
using WalletPK.Common.Identifiers;
using WalletPK.Identity.Application.Abstractions;

namespace WalletPK.Identity.Infrastructure.Redis;

/// <summary>
/// Approval requests (M10.F2) as small JSON values that expire by themselves, with a sorted set per user of the
/// requests still waiting. Answering is a compare-and-set in one Lua script, so two phones answering at once
/// cannot both win.
/// </summary>
internal sealed class RedisStepUpApprovalStore(IConnectionMultiplexer redis) : IStepUpApprovalStore
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    // KEYS[1] approval, KEYS[2] the user's pending set; ARGV[1] answered JSON, ARGV[2] TTL ms, ARGV[3] approval id.
    private const string AnswerScript = """
        local current = redis.call('GET', KEYS[1])
        if not current then return 0 end
        if not string.find(current, '"status":"Pending"', 1, true) then return 0 end
        redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[2])
        redis.call('ZREM', KEYS[2], ARGV[3])
        return 1
        """;

    private IDatabase Database => redis.GetDatabase();

    public async Task SaveAsync(StepUpApproval approval, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        var database = Database;
        var pending = Pending(approval.UserId);
        await database.StringSetAsync(Key(approval.Id), JsonSerializer.Serialize(approval, Json), timeToLive);
        await database.SortedSetAddAsync(pending, approval.Id.ToString("N"), approval.ExpiresAt.ToUnixTimeMilliseconds());
        await database.KeyExpireAsync(pending, timeToLive);
    }

    public async Task<StepUpApproval?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var value = await Database.StringGetAsync(Key(id));
        return value.IsNullOrEmpty ? null : JsonSerializer.Deserialize<StepUpApproval>(value.ToString(), Json);
    }

    public async Task<IReadOnlyList<StepUpApproval>> PendingAsync(UserId userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var database = Database;
        var key = Pending(userId);
        await database.SortedSetRemoveRangeByScoreAsync(key, double.NegativeInfinity, now.ToUnixTimeMilliseconds());
        var ids = await database.SortedSetRangeByScoreAsync(key, now.ToUnixTimeMilliseconds(), double.PositiveInfinity, order: Order.Descending);
        var found = new List<StepUpApproval>(ids.Length);
        foreach (var id in ids)
        {
            if (Guid.TryParseExact(id.ToString(), "N", out var approvalId) && await GetAsync(approvalId, cancellationToken) is { Status: ApprovalStatuses.Pending } approval)
            {
                found.Add(approval);
            }
        }

        return found;
    }

    public async Task<bool> AnswerAsync(StepUpApproval answered, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(answered);
        var result = await Database.ScriptEvaluateAsync(
            AnswerScript,
            [Key(answered.Id), Pending(answered.UserId)],
            [JsonSerializer.Serialize(answered, Json), (long)timeToLive.TotalMilliseconds, answered.Id.ToString("N")]);
        return (long)result == 1;
    }

    public async Task<long> CountFaceCheckAsync(UserId userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var database = Database;
        var key = (RedisKey)$"identity:face-checks:{userId}";
        var at = now.ToUnixTimeMilliseconds();
        await database.SortedSetAddAsync(key, $"{at}:{Guid.NewGuid():N}", at);
        await database.SortedSetRemoveRangeByScoreAsync(key, double.NegativeInfinity, at - (long)TimeSpan.FromHours(1).TotalMilliseconds);
        await database.KeyExpireAsync(key, TimeSpan.FromHours(1));
        return await database.SortedSetLengthAsync(key);
    }

    private static RedisKey Key(Guid id) => $"identity:step-up-approval:{id:N}";

    private static RedisKey Pending(UserId userId) => $"identity:step-up-approvals:{userId}";
}
