using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WalletPK.Simulation.IntegrationTests.Infrastructure;

namespace WalletPK.Simulation.IntegrationTests;

[Collection(SimulationCollection.Name)]
public sealed class SimulationTests(SimulationFactory factory)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object CustomersOnly = new Dictionary<string, double> { ["student"] = 1, ["salaried"] = 1 };

    [Fact]
    public async Task Staff_can_watch_but_only_admins_can_drive()
    {
        using var anonymous = factory.CreateClient();
        using var customer = factory.ClientFor("customer");
        using var ops = factory.ClientFor("ops");

        (await anonymous.GetAsync(new Uri("/api/simulation/profiles", UriKind.Relative), Cancel)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await customer.GetAsync(new Uri("/api/simulation/profiles", UriKind.Relative), Cancel)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var profiles = await ops.GetFromJsonAsync<JsonElement>(new Uri("/api/simulation/profiles", UriKind.Relative), Cancel);
        profiles.EnumerateArray().Select(profile => profile.GetProperty("name").GetString()).ShouldBe(["student", "salaried", "shopkeeper", "agent", "fraudster"], ignoreOrder: true);

        using var start = await ops.PostAsJsonAsync(new Uri("/api/simulation/traffic/start", UriKind.Relative), new { targetTps = 5, durationSeconds = 1 }, Cancel);
        start.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var fault = await ops.PutAsJsonAsync(new Uri("/api/simulation/chaos/providers/biller:KE", UriKind.Relative), new { outage = true }, Cancel);
        fault.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_pool_grows_with_real_sign_ups_through_the_gateway_one_phone_each()
    {
        using var admin = factory.ClientFor("admin");

        var users = await factory.GrowAsync(admin, 6, CustomersOnly);

        users.GetProperty("total").GetInt32().ShouldBeGreaterThanOrEqualTo(6);
        var byProfile = users.GetProperty("byProfile");
        byProfile.EnumerateObject().Select(profile => profile.Name).ShouldBeSubsetOf(["student", "salaried"]);
        factory.Platform.Calls("POST /api/identity/auth/register").ShouldBeGreaterThanOrEqualTo(6);
        factory.Platform.Calls("POST /api/identity/kyc").ShouldBeGreaterThanOrEqualTo(6);
        factory.Platform.Calls("POST /api/wallets/me/dev/top-up").ShouldBeGreaterThanOrEqualTo(6);
        factory.Platform.Clients.Count.ShouldBeGreaterThanOrEqualTo(6, "each virtual user is its own phone, rate-limited on its own");
    }

    [Fact]
    public async Task Traffic_runs_at_the_planned_rate_leaves_a_report_and_publishes_live_figures()
    {
        using var admin = factory.ClientFor("admin");
        await factory.GrowAsync(admin, 6, CustomersOnly);

        using var started = await admin.PostAsJsonAsync(new Uri("/api/simulation/traffic/start", UriKind.Relative), new
        {
            targetTps = 20,
            durationSeconds = 3,
            mix = new Dictionary<string, double> { ["CheckBalance"] = 1, ["P2PTransfer"] = 1 },
            trackCompletionRate = 1,
        }, Cancel);
        started.IsSuccessStatusCode.ShouldBeTrue(await started.Content.ReadAsStringAsync(Cancel));
        var runId = (await started.Content.ReadFromJsonAsync<JsonElement>(Cancel)).GetProperty("runId").GetString();

        static bool HasFlows(JsonElement message) => message.TryGetProperty("flows", out var live) && live.ValueKind == JsonValueKind.Array && live.GetArrayLength() > 0;
        var metrics = factory.ReadMetrics(
            read => read.Any(message => message.GetProperty("state").GetString() == "Running" && message.GetProperty("users").GetInt32() >= 6) && read.Any(HasFlows),
            TimeSpan.FromSeconds(20));
        await SimulationFactory.PollAsync(admin, "/api/simulation/traffic", traffic => traffic.GetProperty("state").GetString() == "Idle", TimeSpan.FromSeconds(60));

        metrics.ShouldContain(message => message.GetProperty("state").GetString() == "Running", "sim.metrics is published every second while traffic runs");
        var run = await SimulationFactory.PollAsync(admin, $"/api/simulation/runs/{runId}", report => report.GetProperty("status").GetString() != "Running", TimeSpan.FromSeconds(30));
        run.GetProperty("scenario").GetString().ShouldBe("traffic");
        run.GetProperty("status").GetString().ShouldBe("Completed");

        var actions = run.GetProperty("actions").EnumerateArray().ToDictionary(action => action.GetProperty("action").GetString()!, action => action);
        var balance = actions["CheckBalance"].GetProperty("total").GetInt32();
        var transfers = actions["P2PTransfer"].GetProperty("total").GetInt32();
        (balance + transfers).ShouldBeInRange(30, 75, "20 actions a second for 3 seconds");
        actions["P2PTransfer"].GetProperty("succeeded").GetInt32().ShouldBe(transfers);
        actions["MpinConfirm"].GetProperty("total").GetInt32().ShouldBe(transfers, "every transfer is confirmed with the MPIN first");
        actions["P2PTransfer.completed"].GetProperty("succeeded").GetInt32().ShouldBe(transfers);
        run.GetProperty("timeline").GetArrayLength().ShouldBeGreaterThanOrEqualTo(2);

        // M14.D4: where the money went, live (sim.metrics) and in the report, between the users' cities.
        var flows = run.GetProperty("flows").EnumerateArray().ToList();
        flows.Sum(flow => flow.GetProperty("count").GetInt64()).ShouldBe(transfers, "every accepted transfer is on the map");
        flows.ShouldAllBe(flow => flow.GetProperty("amountPaisa").GetInt64() > 0);
        metrics.Any(HasFlows).ShouldBeTrue("the live map gets the last seconds' flows");
        var cities = await admin.GetFromJsonAsync<JsonElement>(new Uri("/api/simulation/cities", UriKind.Relative), Cancel);
        cities.GetArrayLength().ShouldBe(12);
        var cityNames = cities.EnumerateArray().Select(city => city.GetProperty("name").GetString()).ToHashSet();
        flows.ShouldAllBe(flow => cityNames.Contains(flow.GetProperty("from").GetString()) && cityNames.Contains(flow.GetProperty("to").GetString()));
        cities.EnumerateArray().Sum(city => city.GetProperty("users").GetInt32()).ShouldBeGreaterThanOrEqualTo(6);

        // M14.D6: the report as a PDF.
        using var pdf = await admin.GetAsync(new Uri($"/api/simulation/runs/{runId}/report.pdf", UriKind.Relative), Cancel);
        pdf.StatusCode.ShouldBe(HttpStatusCode.OK);
        pdf.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        pdf.Content.Headers.ContentDisposition!.FileNameStar.ShouldStartWith("walletpk-traffic-");
        var bytes = await pdf.Content.ReadAsByteArrayAsync(Cancel);
        System.Text.Encoding.ASCII.GetString(bytes, 0, 5).ShouldBe("%PDF-");
    }

    [Fact]
    public async Task Traffic_can_be_paused_resumed_and_stopped()
    {
        using var admin = factory.ClientFor("admin");
        await factory.GrowAsync(admin, 6, CustomersOnly);

        using var started = await admin.PostAsJsonAsync(new Uri("/api/simulation/traffic/start", UriKind.Relative),
            new { targetTps = 5, durationSeconds = 0, mix = new Dictionary<string, double> { ["CheckBalance"] = 1 } }, Cancel);
        started.IsSuccessStatusCode.ShouldBeTrue(await started.Content.ReadAsStringAsync(Cancel));

        (await Post(admin, "/api/simulation/traffic/pause")).ShouldBe(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<JsonElement>(new Uri("/api/simulation/traffic", UriKind.Relative), Cancel)).GetProperty("state").GetString().ShouldBe("Paused");
        (await Post(admin, "/api/simulation/traffic/resume")).ShouldBe(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<JsonElement>(new Uri("/api/simulation/traffic", UriKind.Relative), Cancel)).GetProperty("state").GetString().ShouldBe("Running");

        using var again = await admin.PostAsJsonAsync(new Uri("/api/simulation/traffic/start", UriKind.Relative), new { targetTps = 5 }, Cancel);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        (await Post(admin, "/api/simulation/traffic/stop")).ShouldBe(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<JsonElement>(new Uri("/api/simulation/traffic", UriKind.Relative), Cancel)).GetProperty("state").GetString().ShouldBe("Idle");
    }

    [Fact]
    public async Task Chaos_forwards_provider_faults_and_touches_only_allowed_containers()
    {
        using var admin = factory.ClientFor("admin");

        using var fault = await admin.PutAsJsonAsync(new Uri("/api/simulation/chaos/providers/biller:KE", UriKind.Relative),
            new { timeoutRate = 1, timeoutMs = 20_000, operations = new[] { "pay" } }, Cancel);
        fault.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.Providers.Faults["biller:KE"].GetProperty("operations")[0].GetString().ShouldBe("pay");

        using var unknown = await admin.PutAsJsonAsync(new Uri("/api/simulation/chaos/providers/nope", UriKind.Relative), new { outage = true }, Cancel);
        unknown.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await Post(admin, "/api/simulation/chaos/containers/walletpk-postgres/stop")).ShouldBe(HttpStatusCode.Forbidden);
        (await Post(admin, "/api/simulation/chaos/containers/walletpk-redis/stop")).ShouldBe(HttpStatusCode.OK);
        factory.Containers.State("walletpk-redis").ShouldBe("exited");

        var chaos = await admin.GetFromJsonAsync<JsonElement>(new Uri("/api/simulation/chaos", UriKind.Relative), Cancel);
        chaos.GetProperty("events").EnumerateArray().Select(item => item.GetProperty("text").GetString()).ShouldContain(text => text!.Contains("Stopped container walletpk-redis", StringComparison.Ordinal));

        using var cleared = await admin.DeleteAsync(new Uri("/api/simulation/chaos", UriKind.Relative), Cancel);
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.Providers.Faults.ShouldBeEmpty();
        factory.Containers.State("walletpk-redis").ShouldBe("running", "putting everything back starts the stopped containers too");
    }

    [Fact]
    public async Task S3_passes_on_an_honest_platform_and_catches_a_planted_double_debit()
    {
        using var admin = factory.ClientFor("admin");

        var honest = await RunAsync(admin, "S3");
        honest.GetProperty("status").GetString().ShouldBe("Passed", honest.ToString());
        honest.GetProperty("checks").EnumerateArray().Select(check => check.GetProperty("name").GetString()).ShouldContain("Ledger balanced (debits = credits, every invariant)");
        using (var pdf = await admin.GetAsync(new Uri($"/api/simulation/runs/{honest.GetProperty("id").GetString()}/report.pdf", UriKind.Relative), Cancel))
        {
            pdf.StatusCode.ShouldBe(HttpStatusCode.OK, "a report with checks and the Ledger's invariants renders too");
            (await pdf.Content.ReadAsByteArrayAsync(Cancel)).Length.ShouldBeGreaterThan(2_000);
        }

        (await admin.GetAsync(new Uri($"/api/simulation/runs/{Guid.NewGuid()}/report.pdf", UriKind.Relative), Cancel)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        factory.Platform.DoubleDebit = true;
        try
        {
            var buggy = await RunAsync(admin, "S3");
            buggy.GetProperty("status").GetString().ShouldBe("Failed");
            var failed = buggy.GetProperty("checks").EnumerateArray().Where(check => !check.GetProperty("passed").GetBoolean()).Select(check => check.GetProperty("name").GetString()).ToList();
            failed.ShouldContain("Transfers created");
            failed.ShouldContain("Money taken from the sender (paisa)");
        }
        finally
        {
            factory.Platform.DoubleDebit = false;
        }
    }

    [Fact]
    public async Task A_cancelled_scenario_puts_back_whatever_it_broke()
    {
        using var admin = factory.ClientFor("admin");

        using var started = await admin.PostAsJsonAsync(new Uri("/api/simulation/scenarios/S7/run", UriKind.Relative), new { }, Cancel);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(Cancel));
        var id = (await started.Content.ReadFromJsonAsync<JsonElement>(Cancel)).GetProperty("id").GetString();
        await SimulationFactory.PollAsync(admin, "/api/simulation/chaos", _ => factory.Containers.State("walletpk-kafka") == "exited" && factory.Providers.Faults.ContainsKey("bank:HBL"), TimeSpan.FromSeconds(20));

        using var second = await admin.PostAsJsonAsync(new Uri("/api/simulation/scenarios/S3/run", UriKind.Relative), new { }, Cancel);
        second.StatusCode.ShouldBe(HttpStatusCode.Conflict, "one scenario at a time");

        (await Post(admin, $"/api/simulation/runs/{id}/cancel")).ShouldBe(HttpStatusCode.OK);
        var run = await SimulationFactory.PollAsync(admin, $"/api/simulation/runs/{id}", report => report.GetProperty("status").GetString() != "Running", TimeSpan.FromSeconds(20));

        run.GetProperty("status").GetString().ShouldBe("Cancelled");
        factory.Containers.State("walletpk-kafka").ShouldBe("running");
        factory.Providers.Faults.ShouldNotContainKey("bank:HBL");
        run.GetProperty("events").EnumerateArray().Select(item => item.GetProperty("text").GetString()).ShouldContain(text => text!.StartsWith("Started container walletpk-kafka", StringComparison.Ordinal), "the clean-up is in the report");
    }

    [Fact]
    public async Task Unknown_scenarios_and_bad_parameters_are_refused()
    {
        using var admin = factory.ClientFor("admin");

        using var unknown = await admin.PostAsJsonAsync(new Uri("/api/simulation/scenarios/S9/run", UriKind.Relative), new { }, Cancel);
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var bad = await admin.PostAsJsonAsync(new Uri("/api/simulation/scenarios/S3/run", UriKind.Relative), new { parameters = new { copies = 1_000_000 } }, Cancel);
        bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static async Task<JsonElement> RunAsync(HttpClient admin, string scenario)
    {
        using var started = await admin.PostAsJsonAsync(new Uri($"/api/simulation/scenarios/{scenario}/run", UriKind.Relative), new { }, Cancel);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(Cancel));
        var id = (await started.Content.ReadFromJsonAsync<JsonElement>(Cancel)).GetProperty("id").GetString();
        return await SimulationFactory.PollAsync(admin, $"/api/simulation/runs/{id}", run => run.GetProperty("status").GetString() != "Running", TimeSpan.FromSeconds(60));
    }

    private static async Task<HttpStatusCode> Post(HttpClient client, string path)
    {
        using var response = await client.PostAsync(new Uri(path, UriKind.Relative), null, Cancel);
        return response.StatusCode;
    }
}
