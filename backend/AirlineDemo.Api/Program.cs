using AirlineDemo.Api;
using AirlineDemo.Api.Admission;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Diagnostics;
using AirlineDemo.Api.Dashboard;
using AirlineDemo.Api.Decisions;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Evaluation;
using AirlineDemo.Api.Finance;
using AirlineDemo.Api.Foundry;
using AirlineDemo.Api.Fixtures;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.Security;
using AirlineDemo.Api.SourceSystems;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Runs;
using AirlineDemo.Api.Workspace;
using AirlineDemo.Api.Reviews;
using AirlineDemo.Api.Requests;
using AirlineDemo.Api.Projection;

if (args.Length > 0 && args[0] == AirlineDemo.Api.Evidence.PdfWorker.PdfWorkerEntry.Switch)
{
    Environment.Exit(AirlineDemo.Api.Evidence.PdfWorker.PdfWorkerEntry.Run());
}

if (args.Length > 0 && args[0] == FoundryEvaluationCommand.Switch)
{
    Environment.ExitCode = await FoundryEvaluationCommand.RunAsync(args[1..], Console.Out, Console.Error);
    return;
}
if (args.Length > 0 && args[0] == ManagedSupervisorEvaluationCommand.Switch)
{
    Environment.ExitCode = await ManagedSupervisorEvaluationCommand.RunAsync(args[1..], Console.Out, Console.Error);
    return;
}
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHostedService<TransportSecurityStartupValidator>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AppClock>();
Func<Azure.Core.TokenCredential> credentialFactory = () => new Azure.Identity.DefaultAzureCredential();
builder.Services.AddSingleton(credentialFactory);
builder.Services.AddAirlineDiagnostics(builder.Configuration, credentialFactory);
builder.Services.AddSingleton<DemoSessionStore>();
builder.Services.AddSingleton<PasscodeThrottle>();
builder.Services.AddCaseStateStore(builder.Configuration);
builder.Services.AddManagedFoundry();
builder.Services.AddManagedSupervisor();
builder.Services.AddManagedWorkflowRunStore(builder.Configuration);
builder.Services.AddSingleton<IManagedRequestTokenizer, ModelManagedRequestTokenizer>();
builder.Services.AddCasePackRequestLimiter(builder.Configuration);
builder.Services.AddSourceReadBudget(builder.Configuration);
builder.Services.AddSingleton<AssessmentStore>();
builder.Services.AddSingleton<AssessmentApiRecordStore>();
builder.Services.AddSingleton<MockRequestInbox>();
builder.Services.AddSingleton<AssessmentExecutionService>();
builder.Services.AddSingleton(_ => VerifiedSyntheticJourney.LoadVerifiedPacket());
builder.Services.AddEvidenceBlobStore(builder.Configuration);
builder.Services.AddSingleton<IAircraftCasePackSnapshotStore, InMemoryAircraftCasePackSnapshotStore>();
builder.Services.AddSingleton<IAircraftCasePackCaseStager, AircraftCasePackCaseStager>();
builder.Services.AddSingleton<IAircraftCasePackDocumentReferenceStager, AircraftCasePackDocumentReferenceStager>();
builder.Services.AddSingleton(sp => new AircraftCasePackLoader(
    System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "aircraft-case-pack"),
    sp.GetRequiredService<AppClock>()));
builder.Services.AddSingleton<AircraftCasePackPublisher>();
builder.Services.AddSingleton<DemoRunReset>();
builder.Services.AddSingleton<MockResponseService>();
builder.Services.AddSingleton<SourceModeStore>();
builder.Services.AddFoundryAssurance(builder.Configuration);
builder.Services.AddSingleton<ArrivalJourneyService>();
builder.Services.AddSingleton<GovernedSourceReader>();
builder.Services.AddSingleton<SourceSummaryService>();
builder.Services.AddSingleton<IDecisionDossierService, DecisionDossierService>();
builder.Services.AddSingleton<EvidenceBasisStore>();
builder.Services.AddSingleton<EvidencePackageStore>();
builder.Services.AddSingleton<IArrCaseHistorySource>(sp =>
    new ArrCaseHistorySource(sp.GetRequiredService<ICaseStateStore>()));
builder.Services.AddSingleton<WorkloadAdmissionLimits>();
var approvedModelManifestPath = builder.Configuration["Investigation:ManifestPath"];
if (!string.IsNullOrEmpty(approvedModelManifestPath))
{
    var manifest = ApprovedModelManifest.Load(approvedModelManifestPath).RequireUsable();
    manifest.RequireConfigurationMatches(
        builder.Configuration["ModelGateway:ModelDeploymentName"],
        builder.Configuration["ModelGateway:DeploymentName"],
        builder.Configuration["ModelGateway:Model"],
        builder.Configuration["ModelGateway:ModelVersion"]);
    builder.Services.AddSingleton(manifest);
}
builder.Services.AddSingleton(sp => FinanceDemoData.CreateStore(sp.GetRequiredService<AppClock>()));
// Source implementations are registered here; fixtures are validated before the app accepts requests.
builder.Services.AddSingleton<ISourceSystem<TechnicalPayload>, TechnicalSource>();
builder.Services.AddSingleton<ISourceSystem<FinancePayload>, FinanceSource>();
builder.Services.AddSingleton<ISourceSystem<MaintenancePayload>, MaintenanceSource>();
builder.Services.AddSingleton<ISourceSystem<RecordsPayload>, RecordsSource>();
builder.Services.AddSingleton<ISourceSystem<ContractsPayload>, ContractsSource>();
builder.Services.AddSingleton(IsolatedPdfParserOptions.Default);
builder.Services.AddAgents();
DemoFixture.LoadEmbedded();
TransportSecurity.ValidateDeploymentConfiguration(builder.Configuration, builder.Environment);
await using var app = builder.Build();
SourceFixtureLoader.Load(
    System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "sources"),
    app.Logger,
    app.Environment.EnvironmentName);
await app.Services.GetRequiredService<AircraftCasePackPublisher>().PublishAsync(
    app.Services.GetRequiredService<AircraftCasePackLoader>(), 0);
DemoCaseSeeder.Seed(app.Configuration, app.Services.GetRequiredService<ICaseStateStore>());
ArrivalJourneyService.EnrollOptInCase(app.Configuration, app.Services.GetRequiredService<ICaseStateStore>(), app.Services.GetRequiredService<TimeProvider>());
Func<string, Task<GatheredSourceBasis>> gatherSourceBasis = caseId => EvidenceIntake.GatherSourceBasisAsync(caseId,
        app.Services.GetRequiredService<ISourceSystem<TechnicalPayload>>(),
        app.Services.GetRequiredService<ISourceSystem<MaintenancePayload>>(),
        app.Services.GetRequiredService<ISourceSystem<FinancePayload>>(),
        app.Services.GetRequiredService<ISourceSystem<RecordsPayload>>(),
        app.Services.GetRequiredService<ISourceSystem<ContractsPayload>>());
await DemoJourneySeeder.SeedAsync(app.Configuration, app.Services.GetRequiredService<ICaseStateStore>(),
    app.Services.GetRequiredService<EvidencePackageStore>(), gatherSourceBasis);
await DemoJourneySeeder.SeedSourceEvidenceAsync(app.Configuration, app.Services.GetRequiredService<ICaseStateStore>(),
    gatherSourceBasis);

app.UseTransportSecurityHeaders();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
app.MapDemoAuth();
app.MapCaseEndpoints();
app.MapCasePackEndpoints();
app.MapDashboardEndpoints();
app.MapWorkspaceEndpoints();
app.MapReadinessSummaryEndpoints();
app.MapTechnicalReviewEndpoints();
app.MapDecisionDossierEndpoints();
app.MapComplianceEvidenceEndpoints();
app.MapEvidenceEndpoints();
app.MapAssessmentEndpoints();
app.MapMockResponseEndpoints();
app.MapFinanceEndpoints();
app.MapAgentEndpoints();
app.MapReleaseEndpoints();
app.MapCaseHistoryEndpoints();
app.MapDemoRunReset();
app.MapSourceModeEndpoints();
app.MapArrivalJourneyEndpoints();
app.MapSourceReadEndpoints();
app.MapSourceSummaryEndpoints();
app.MapSyntheticRecordsResponseEndpoints();
app.MapManagedSpecialistEndpoints();
app.MapGuardrailProbeEndpoints();
app.MapStaticClient();

TransportSecurity.ValidateDeploymentConfiguration(app.Configuration, app.Environment);
app.Run();

public partial class Program
{

    internal sealed class TransportSecurityStartupValidator(
        IConfiguration configuration,
        IHostEnvironment environment) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            TransportSecurity.ValidateDeploymentConfiguration(configuration, environment);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

}
