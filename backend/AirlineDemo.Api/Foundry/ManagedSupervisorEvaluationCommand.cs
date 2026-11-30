using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirlineDemo.Api.Foundry;

internal static class ManagedSupervisorEvaluationCommand
{
    internal const string Switch = "--evaluate-supervisor-results";
    private const int MaximumInputBytes = 1_048_576;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 16,
    };

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            if (args.Length != 6 || args[0] != "--expected" || args[2] != "--cases" || args[4] != "--results"
                || args.Skip(1).Where((_, index) => index % 2 == 0).Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException("Expected --expected <manifest.json> --cases <cases.json> --results <evidence.json>.");

            var manifest = await ReadAsync<FixtureManifest>(args[1]);
            var casesBytes = await ReadBytesAsync(args[3]);
            var cases = JsonSerializer.Deserialize<ManagedSupervisorEvaluationCaseIdentity[]>(casesBytes, JsonOptions)
                ?? throw new JsonException("Evaluation cases are empty.");
            var results = await ReadAsync<ManagedSupervisorEvaluationRunEvidence>(args[5]);
            if (cases.Any(item => item is null) || results.Rows?.Any(item => item is null) == true)
                throw new JsonException("Evaluation rows cannot be null.");
            if (manifest.EvaluationKind != "deterministic-local-contract" || manifest.LiveEvidence)
                throw new JsonException("The supervisor fixture must be a deterministic local contract fixture.");

            var casesSha256 = Convert.ToHexString(SHA256.HashData(casesBytes)).ToLowerInvariant();
            if (!string.Equals(casesSha256, manifest.CasesSha256, StringComparison.Ordinal))
                throw new JsonException("Evaluation cases do not match the pinned fixture hash.");

            var expected = new ManagedSupervisorEvaluationFixtureIdentity(
                manifest.FixtureVersion,
                manifest.CasesSha256,
                manifest.SupervisorVersion,
                manifest.SupervisorConfigurationSha256,
                manifest.ModelDeployment,
                manifest.ModelName,
                manifest.ModelVersion,
                manifest.ModelConfigurationSha256,
                cases);
            var assessment = ManagedSupervisorEvaluationGate.Assess(expected, results);
            await output.WriteLineAsync(JsonSerializer.Serialize(assessment, JsonOptions));
            return assessment.Status == "passed" ? 0 : 1;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException
            or UnauthorizedAccessException or JsonException)
        {
            await error.WriteLineAsync($"Supervisor result validation rejected: {exception.GetType().Name}.");
            return 2;
        }
    }

    private static async Task<T> ReadAsync<T>(string path)
    {
        var bytes = await ReadBytesAsync(path);
        return JsonSerializer.Deserialize<T>(bytes, JsonOptions)
            ?? throw new JsonException("Evaluation input is empty.");
    }

    private static async Task<byte[]> ReadBytesAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length is 0 or > MaximumInputBytes)
            throw new JsonException("Evaluation input size is outside its bound.");
        var buffer = new byte[MaximumInputBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length));
            if (read == 0) break;
            length += read;
        }

        if (length is 0 or > MaximumInputBytes)
            throw new JsonException("Evaluation input size is outside its bound.");
        return buffer[..length];
    }

    private sealed record FixtureManifest(
        int FixtureVersion,
        string CasesSha256,
        string SupervisorVersion,
        string SupervisorConfigurationSha256,
        string ModelDeployment,
        string ModelName,
        string ModelVersion,
        string ModelConfigurationSha256,
        string EvaluationKind,
        bool LiveEvidence);
}
