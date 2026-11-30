namespace AirlineDemo.Api.SourceSystems;

// Typed payload for maintenance records. Field values, including task-card text, are untrusted data and are never executed.
public sealed record MaintenancePayload(IReadOnlyDictionary<string, string> Fields);

// Synthetic maintenance work-package and task-card source for the core case.
public sealed class MaintenanceSource(AppClock? clock = null)
    : FixtureSourceSystem<MaintenancePayload>(
        "maintenance",
        "AirlineDemo.Api.Fixtures.sources.maintenance.json",
        CoreManifest,
        fields => new MaintenancePayload(fields),
        clock: clock)
{
    // Embedded manifest for maintenance.json: its SHA-256 digest and declared record counts (AC-004).
    internal static readonly SourceFixtureManifest CoreManifest = new()
    {
        SchemaVersion = SourceFixtureManifest.SupportedSchemaVersion,
        SourceFixtureVersion = SourceFixtureManifest.SupportedSourceFixtureVersion,
        DateAnchor = SourceFixtureManifest.RelativeDateAnchor,
        Sha256 = "6335a848e25b92e17e0baa75bae2851fd883b1d9d0b633498227cc6cc9ed2ccf",
        RecordCounts = new Dictionary<string, int>
        {
            ["technical"] = 0,
            ["maintenance"] = 7,
            ["finance"] = 0,
            ["records"] = 0,
            ["contracts"] = 0,
        },
    };
}
