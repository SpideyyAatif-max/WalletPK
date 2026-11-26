using WalletPK.Observability;
using WalletPK.Simulation.Api;
using WalletPK.Simulation.Api.Endpoints;
using WalletPK.Simulation.Infrastructure;
using WalletPK.Web;
using WalletPK.Web.Authentication;

// WalletPK Simulation and Chaos service (M13): virtual users with behaviour profiles drive the real gateway at a
// controlled rate, faults are switched on in the providers and the platform's own containers, and scenarios
// S1–S8 run with pass/fail reports. A development and demonstration tool: it signs users up with the
// platform's development endpoints, and is never deployed to production.
var builder = WebApplication.CreateBuilder(args);

builder.AddWalletPkObservability("simulation");
builder.Services.AddWalletPkWeb();
builder.Services.AddSimulationServices();

builder.Services.AddWalletPkJwtBearer();
builder.Services.AddAuthorizationBuilder().AddWalletPkPolicies();

var app = builder.Build();

app.UseWalletPkWeb();
app.UseWalletPkObservability();

app.UseAuthentication();
app.UseAuthorization();

await app.MigrateDatabaseIfConfiguredAsync();

app.MapSimulationEndpoints();

await app.RunAsync();

/// <summary>Exposed for integration tests (WebApplicationFactory).</summary>
public partial class Program;
