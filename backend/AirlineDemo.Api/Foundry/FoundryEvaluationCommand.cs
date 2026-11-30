using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirlineDemo.Api.Foundry;

/// <summary>Validates machine-produced specialist result evidence without invoking a model or starting the API.</summary>
internal static class FoundryEvaluationCommand
{
    internal const string Switch = "--evaluate-specialist-results";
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
            if (args.Length != 4 || args[0] != "--expected" || args[2] != "--results"
                || string.IsNullOrWhiteSpace(args[1]) || string.IsNullOrWhiteSpace(args[3]))
                throw new ArgumentException("Expected --expected <identity.json> --results <evidence.json>.");

            var expected = await ReadAsync<FoundryEvaluationFixtureIdentity>(args[1]);
            var results = await ReadAsync<FoundryEvaluationRunEvidence>(args[3]);
            if (expected.Cases.Any(item => item is null) || results.Rows.Any(item => item is null))
                throw new JsonException("Evaluation rows cannot be null.");
            var assessment = FoundryEvaluationResultGate.Assess(expected, results);
            await output.WriteLineAsync(JsonSerializer.Serialize(assessment, JsonOptions));
            return assessment.Status == "passed" ? 0 : 1;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException
            or UnauthorizedAccessException or JsonException)
        {
            await error.WriteLineAsync($"Specialist result validation rejected: {exception.GetType().Name}.");
            return 2;
        }
    }

    private static async Task<T> ReadAsync<T>(string path)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length is 0 or > MaximumInputBytes)
            throw new JsonException("Evaluation input size is outside its bound.");
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions)
            ?? throw new JsonException("Evaluation input is empty.");
    }
}
