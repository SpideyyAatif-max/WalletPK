using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using WalletPK.Common.Identifiers;
using WalletPK.Ledger.Application.Invariants;
using WalletPK.Ledger.Infrastructure.Invariants;
using WalletPK.Ledger.IntegrationTests.Infrastructure;
using static WalletPK.Ledger.IntegrationTests.Infrastructure.LedgerTestKit;

namespace WalletPK.Ledger.IntegrationTests;

/// <summary>M14.C6: every invariant run is kept, so staff can see whether (and when) the books ever stopped balancing.</summary>
[Collection(LedgerCollection.Name)]
public class InvariantHistoryTests(LedgerApiFactory factory)
{
    private async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Cancel);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, path);
        return await JsonAsync(response);
    }

    [Fact]
    public async Task Each_run_is_kept_with_why_it_ran_and_a_broken_one_shows_up_in_the_history()
    {
        await factory.SealAuditAsync();
        var staffId = UserId.New();
        using var ops = factory.CreateClientFor(staffId, phoneNumber: null, role: "ops");

        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var fresh = await GetAsync(ops, "/api/ledger/invariants?fresh=true");
        fresh.GetProperty("healthy").GetBoolean().ShouldBeTrue();
        fresh.GetProperty("trigger").GetString().ShouldBe("on-demand");
        fresh.GetProperty("requestedBy").GetString().ShouldBe($"user:{staffId.Value}");
        var reused = await GetAsync(ops, "/api/ledger/invariants");
        reused.GetProperty("id").GetGuid().ShouldBe(fresh.GetProperty("id").GetGuid(), "a dashboard's read within 10 s reuses the last run");
        factory.Clock.Advance(TimeSpan.FromSeconds(1));
        var simulation = await GetAsync(ops, "/api/ledger/invariants?trigger=simulation");
        simulation.GetProperty("trigger").GetString().ShouldBe("simulation");
        simulation.GetProperty("id").GetGuid().ShouldNotBe(fresh.GetProperty("id").GetGuid(), "a scenario's check always runs afresh");

        // A balance "fixed" by hand: the next check fails and the history keeps it.
        var wallet = await factory.CustomerAsync(rupees: 100);
        await factory.ExecuteSqlAsync("UPDATE accounts SET balance = balance + 100 WHERE id = @id", ("id", wallet.WalletId.Value));
        JsonElement broken;
        try
        {
            factory.Clock.Advance(TimeSpan.FromSeconds(1));
            broken = await GetAsync(ops, "/api/ledger/invariants?fresh=true");
        }
        finally
        {
            await factory.ExecuteSqlAsync("UPDATE accounts SET balance = balance - 100 WHERE id = @id", ("id", wallet.WalletId.Value));

            // Leave a healthy run as the latest: the test clock stands still, so a later plain read in another
            // test would otherwise reuse the broken one.
            factory.Clock.Advance(TimeSpan.FromSeconds(1));
            (await GetAsync(ops, "/api/ledger/invariants?fresh=true")).GetProperty("healthy").GetBoolean().ShouldBeTrue();
        }

        broken.GetProperty("healthy").GetBoolean().ShouldBeFalse();
        var brokenId = broken.GetProperty("id").GetGuid();

        var page = await GetAsync(ops, "/api/ledger/invariants/history?limit=200");
        var ids = page.GetProperty("items").EnumerateArray().Select(run => run.GetProperty("id").GetGuid()).ToList();
        ids.ShouldContain(fresh.GetProperty("id").GetGuid());
        ids.ShouldContain(simulation.GetProperty("id").GetGuid());
        ids.IndexOf(brokenId).ShouldBeLessThan(ids.IndexOf(fresh.GetProperty("id").GetGuid()), "newest first");
        var stats = page.GetProperty("stats");
        stats.GetProperty("violationsLastDay").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        stats.GetProperty("lastViolationAt").GetDateTimeOffset().ShouldBeGreaterThanOrEqualTo(broken.GetProperty("checkedAt").GetDateTimeOffset());

        var failures = await GetAsync(ops, "/api/ledger/invariants/history?failuresOnly=true&limit=200");
        var listed = failures.GetProperty("items").EnumerateArray().Single(run => run.GetProperty("id").GetGuid() == brokenId);
        listed.GetProperty("failed").EnumerateArray().Select(name => name.GetString()).ShouldBe(["balances_match_entries", "last_balance_after_matches", "trial_balance_zero"], ignoreOrder: true);
        failures.GetProperty("items").EnumerateArray().ShouldAllBe(run => !run.GetProperty("healthy").GetBoolean());

        var detail = await GetAsync(ops, $"/api/ledger/invariants/history/{brokenId}");
        detail.GetProperty("checks").GetArrayLength().ShouldBe(10);
        detail.GetProperty("checks").EnumerateArray().Single(check => check.GetProperty("name").GetString() == "balances_match_entries").GetProperty("passed").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task The_history_pages_and_refuses_bad_requests_and_customers()
    {
        using var ops = factory.CreateClientFor(UserId.New(), phoneNumber: null, role: "finance");
        using var customer = factory.CreateClientFor(UserId.New(), NewPhone());
        for (var run = 0; run < 3; run++)
        {
            factory.Clock.Advance(TimeSpan.FromMinutes(1));
            await GetAsync(ops, "/api/ledger/invariants?fresh=true");
        }

        var first = await GetAsync(ops, "/api/ledger/invariants/history?limit=2");
        first.GetProperty("items").GetArrayLength().ShouldBe(2);
        var before = first.GetProperty("nextBefore").GetDateTimeOffset();
        var second = await GetAsync(ops, $"/api/ledger/invariants/history?limit=2&before={Uri.EscapeDataString(before.ToString("O"))}");
        second.GetProperty("items").GetArrayLength().ShouldBeGreaterThanOrEqualTo(1);
        second.GetProperty("items").EnumerateArray().ShouldAllBe(run => run.GetProperty("checkedAt").GetDateTimeOffset() < before);

        (await ops.GetAsync(new Uri("/api/ledger/invariants?trigger=scheduled", UriKind.Relative), Cancel)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, "only the schedule runs as scheduled");
        (await ops.GetAsync(new Uri($"/api/ledger/invariants/history/{Guid.NewGuid()}", UriKind.Relative), Cancel)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await customer.GetAsync(new Uri("/api/ledger/invariants/history", UriKind.Relative), Cancel)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Healthy_runs_staff_asked_for_are_forgotten_first_and_violations_are_kept()
    {
        var now = DateTimeOffset.UtcNow;
        InvariantReport Report(int daysAgo, bool healthy) => new(
            now.AddDays(-daysAgo).AddMinutes(Random.Shared.Next(1, 600)),
            healthy,
            5,
            [new InvariantCheck("debits_equal_credits", "Debits equal credits.", healthy, healthy ? 0 : 1, healthy ? "OK." : "Off by Rs. 1.")]);

        var (dashboard, broken, scheduled, ancient) = await factory.InScopeAsync(async services =>
        {
            var history = services.GetRequiredService<IInvariantHistory>();
            return (
                await history.AddAsync(Report(8, healthy: true), InvariantTriggers.OnDemand, "user:test", Cancel),
                await history.AddAsync(Report(8, healthy: false), InvariantTriggers.OnDemand, "user:test", Cancel),
                await history.AddAsync(Report(8, healthy: true), InvariantTriggers.Scheduled, null, Cancel),
                await history.AddAsync(Report(120, healthy: false), InvariantTriggers.Scheduled, null, Cancel));
        });

        await factory.InScopeAsync(services => services.GetRequiredService<InvariantService>().PruneAsync(Cancel));

        var kept = await factory.InScopeAsync(async services =>
        {
            var history = services.GetRequiredService<IInvariantHistory>();
            var found = new Dictionary<Guid, bool>();
            foreach (var run in new[] { dashboard, broken, scheduled, ancient })
            {
                found[run.Id] = await history.FindAsync(run.Id, Cancel) is not null;
            }

            return found;
        });
        kept[dashboard.Id].ShouldBeFalse("a healthy check from a dashboard is kept a week");
        kept[broken.Id].ShouldBeTrue("a violation is kept as long as anything");
        kept[scheduled.Id].ShouldBeTrue("scheduled runs are kept 90 days");
        kept[ancient.Id].ShouldBeFalse("nothing is kept past 90 days");
    }
}
