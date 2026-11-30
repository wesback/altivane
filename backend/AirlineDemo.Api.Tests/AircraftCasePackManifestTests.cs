using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AirlineDemo.Api.Fixtures;

namespace AirlineDemo.Api.Tests;

public sealed class AircraftCasePackManifestTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static (AircraftCasePackManifest Manifest, Dictionary<string, byte[]> Files) Pack(string version = "1.0.2", string dateAnchor = "relative", int caseCount = 3, int[]? counts = null, string text = "fixture")
    {
        counts ??= Enumerable.Repeat(9, caseCount).ToArray();
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var caseIds = new[] { "cp-case-a", "cp-case-b", "cp-case-c", "cp-case-d" };
        var cases = Enumerable.Range(0, caseCount).Select(i =>
        {
            var id = caseIds[i];
            var docs = Enumerable.Range(0, counts[i]).Select(j =>
            {
                var path = $"{id}/doc-{j + 1}.txt";
                files.Add(path, Encoding.UTF8.GetBytes(text));
                return new AircraftCasePackDocument(path, true, "generator-v1");
            }).ToList();
            var components = new List<AircraftCasePackComponent>
            {
                new($"{id}-component-1", [docs[0].Path]),
                new($"{id}-component-2", [docs[1].Path])
            };
            var labelPrefix = $"SYN-CP-{char.ToUpperInvariant(id[^1])}";
            var registration = $"{labelPrefix}-REG";
            var serialNumbers = new AircraftCasePackSerialNumber[]
            {
                new("aircraft", $"{labelPrefix}-AIR-001", true),
                new("engine", $"{labelPrefix}-ENG-001", true),
                new("component", $"{labelPrefix}-CMP-001", true, components[0].ComponentId),
                new("component", $"{labelPrefix}-CMP-002", true, components[1].ComponentId)
            };
            return new AircraftCasePackCase(id, true, "generator-v1", 1, 1, components, docs,
                new(registration, true), serialNumbers);
        }).ToList();
        foreach (var caseRecord in cases)
        {
            var casePath = $"case-{caseRecord.CaseId[^1]}.json";
            files.Add(casePath, JsonSerializer.SerializeToUtf8Bytes(caseRecord, WebJson));
        }
        var manifest = new AircraftCasePackManifest
        {
            SchemaVersion = 1, PackVersion = version, DateAnchor = dateAnchor, ProductOwnerReviewReference = "review-123",
            Cases = cases, Files = files.Keys.Order(StringComparer.Ordinal).ToList()
        };
        return (manifest with { Sha256 = AircraftCasePackManifest.ComputeSha256(manifest, files) }, files);
    }
    private static JsonObject Json((AircraftCasePackManifest Manifest, Dictionary<string, byte[]> Files) pack) =>
        JsonNode.Parse(JsonSerializer.Serialize(pack.Manifest, WebJson))!.AsObject();
    private static string FixtureRoot([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "AirlineDemo.Api", "Fixtures", "aircraft-case-pack"));

    private static void RefreshHash(JsonObject json, IReadOnlyDictionary<string, byte[]> files)
    {
        var manifest = JsonSerializer.Deserialize<AircraftCasePackManifest>(json.ToJsonString(), WebJson)!;
        json["sha256"] = AircraftCasePackManifest.ComputeSha256(manifest, files);
    }

    [Fact]
    public void ProductionFixtureHasSupportedIdentityVersionAndHash()
    {
        var root = FixtureRoot();
        var manifestPath = Path.Combine(root, "manifest.json");
        var rawManifest = File.ReadAllText(manifestPath);
        var declaredManifest = JsonSerializer.Deserialize<AircraftCasePackManifest>(rawManifest, WebJson)!;
        var files = declaredManifest.Files.ToDictionary(
            path => path,
            path => File.ReadAllBytes(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))),
            StringComparer.Ordinal);

        var result = AircraftCasePackManifest.Parse(rawManifest, files);

        Assert.Empty(result.Errors);
        Assert.NotNull(result.Manifest);
        var manifest = result.Manifest!;
        Assert.Equal("1.0.5", manifest.PackVersion);
        Assert.Equal(manifest.Sha256, AircraftCasePackManifest.ComputeSha256(manifest, files));
        Assert.Equal("relative", manifest.DateAnchor);
        Assert.Equal("synthetic-review-pending", manifest.ProductOwnerReviewReference);

        var unsupportedVersion = manifest with { PackVersion = "1.0.1", Sha256 = "" };
        unsupportedVersion = unsupportedVersion with
        {
            Sha256 = AircraftCasePackManifest.ComputeSha256(unsupportedVersion, files)
        };
        Assert.Equal(
            ["packVersion: fictional identity labels require version 1.0.2 or later"],
            AircraftCasePackManifest.Validate(unsupportedVersion, files));
    }

    [Fact]
    public void AC003_FictionalIdentityContractAcceptsAndRejectsTableCases()
    {
        var root = FixtureRoot();
        var manifestJson = File.ReadAllText(Path.Combine(root, "manifest.json"));
        var fixtureManifest = JsonSerializer.Deserialize<AircraftCasePackManifest>(manifestJson, WebJson)!;
        var fixtureFiles = fixtureManifest.Files.ToDictionary(path => path,
            path => File.ReadAllBytes(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))),
            StringComparer.Ordinal);
        var fixtureResult = AircraftCasePackManifest.Parse(manifestJson, fixtureFiles);
        Assert.NotNull(fixtureResult.Manifest);
        foreach (var caseRecord in fixtureResult.Manifest.Cases)
        {
            var letter = caseRecord.CaseId[^1];
            var fixtureCase = JsonSerializer.Deserialize<AircraftCasePackCase>(
                File.ReadAllText(Path.Combine(root, $"case-{letter}.json")), WebJson)!;
            Assert.Equal(JsonSerializer.Serialize(caseRecord, WebJson), JsonSerializer.Serialize(fixtureCase, WebJson));
        }

        var rows = new (string Name, Action<JsonObject> Change, string Error)[]
        {
            ("valid canonical identities", _ => { }, ""),
            ("missing registration", j => j["cases"]![0]!.AsObject().Remove("aircraftRegistration"), "aircraftRegistration"),
            ("false registration marker", j => j["cases"]![0]!["aircraftRegistration"]!["synthetic"] = false, "aircraftRegistration"),
            ("missing registration marker", j => j["cases"]![0]!["aircraftRegistration"]!.AsObject().Remove("synthetic"), "aircraftRegistration"),
            ("unknown registration", j => j["cases"]![0]!["aircraftRegistration"]!["value"] = "N12345", "aircraftRegistration"),
            ("other case registration", j => j["cases"]![0]!["aircraftRegistration"]!["value"] = "SYN-CP-B-REG", "aircraftRegistration"),
            ("false serial marker", j => j["cases"]![0]!["serialNumbers"]![0]!["synthetic"] = false, "serialNumbers"),
            ("missing serial marker", j => j["cases"]![0]!["serialNumbers"]![0]!.AsObject().Remove("synthetic"), "serialNumbers"),
            ("missing serial kind", j => j["cases"]![0]!["serialNumbers"]![1]!.AsObject().Remove("kind"), "serialNumbers"),
            ("duplicate serial kind", j => j["cases"]![0]!["serialNumbers"]![1]!["kind"] = "aircraft", "serialNumbers"),
            ("duplicate serial value", j => j["cases"]![0]!["serialNumbers"]![1]!["value"] = j["cases"]![0]!["serialNumbers"]![0]!["value"]!.GetValue<string>(), "serialNumbers"),
            ("component ID outside case", j => j["cases"]![0]!["serialNumbers"]![2]!["componentId"] = "ENG-CP-B-001", "serialNumbers"),
            ("serial count other than four", j => j["cases"]![0]!["serialNumbers"]!.AsArray().RemoveAt(3), "serialNumbers")
        };
        foreach (var row in rows)
        {
            var pack = Pack();
            var json = Json(pack);
            row.Change(json);
            RefreshHash(json, pack.Files);
            var result = AircraftCasePackManifest.Parse(json.ToJsonString(), pack.Files);
            if (row.Name == "valid canonical identities")
                Assert.NotNull(result.Manifest);
            else
            {
                Assert.Null(result.Manifest);
                Assert.Contains(row.Error, string.Join(";", result.Errors));
            }
        }
    }

    [Fact]
    public void AC018_IdentityChangesRequireNewPackVersionAndHash()
    {
        var oldVersion = Pack("1.0.1");
        Assert.Contains(AircraftCasePackManifest.Validate(oldVersion.Manifest, oldVersion.Files),
            error => error == "packVersion: fictional identity labels require version 1.0.2 or later");

        var updated = Pack("1.0.2");
        Assert.Empty(AircraftCasePackManifest.Validate(updated.Manifest, updated.Files));
        Assert.Equal("1.0.2", updated.Manifest.PackVersion);
        Assert.Equal(AircraftCasePackManifest.ComputeSha256(updated.Manifest, updated.Files), updated.Manifest.Sha256);

        var changedIdentity = Json(updated);
        changedIdentity["cases"]![0]!["serialNumbers"]![0]!["value"] = "SYN-CP-A-AIR-002";
        RefreshHash(changedIdentity, updated.Files);
        var changedResult = AircraftCasePackManifest.Parse(changedIdentity.ToJsonString(), updated.Files);
        Assert.Null(changedResult.Manifest);
        Assert.Contains(changedResult.Errors, error => error.Contains("fictional identity", StringComparison.Ordinal));
    }

    [Fact]
    public void ManifestContractAcceptsAndRejectsTableCases()
    {
        var documentBoundaries = new[] { 8, 12 };
        foreach (var count in documentBoundaries)
        {
            var boundaryPack = Pack(counts: Enumerable.Repeat(count, 3).ToArray());
            Assert.Empty(AircraftCasePackManifest.Validate(boundaryPack.Manifest, boundaryPack.Files));
        }
        var rows = new (string Name, Action<JsonObject> Change, bool Valid, string? Error)[]
        {
            ("integer schema version 1", _ => { }, true, null), ("relative anchor", j => j["dateAnchor"] = "relative", true, null),
            ("missing schema version", j => j.Remove("schemaVersion"), false, "schemaVersion"), ("string schema version", j => j["schemaVersion"] = "1", false, "schemaVersion"),
            ("version 2", j => j["schemaVersion"] = 2, false, "schemaVersion"), ("blank pack version", j => j["packVersion"] = " ", false, "packVersion"),
            ("two aircraft", j => j["cases"]![0]!["aircraftCount"] = 2, false, "aircraftCount"),
            ("no engine", j => j["cases"]![0]!["engineCount"] = 0, false, "engineCount"), ("absolute anchor", j => j["dateAnchor"] = "absolute", false, "dateAnchor"),
            ("timestamp anchor", j => j["dateAnchor"] = "2026-02-28T00:00:00Z", false, "dateAnchor"), ("offset anchor", j => j["dateAnchor"] = "2026-02-28+00:00", false, "dateAnchor"),
            ("two cases", j => j["cases"]!.AsArray().RemoveAt(2), false, "cases"),
            ("four cases", j => j["cases"]!.AsArray().Add(JsonNode.Parse(JsonSerializer.Serialize(Pack(caseCount: 4).Manifest.Cases[3], WebJson))), false, "cases"),
            ("seven documents", j => { var a = j["cases"]![0]!["documents"]!.AsArray(); while (a.Count > 7) a.RemoveAt(a.Count - 1); }, false, "documents"),
            ("thirteen documents", j => { var a = j["cases"]![0]!["documents"]!.AsArray(); while (a.Count < 13) a.Add(JsonNode.Parse($$"""{"path":"case-1/extra-{{a.Count}}.txt","synthetic":true,"generatorReference":"generator-v1"}""")); }, false, "documents"),
            ("total below range", j => { foreach (var c in j["cases"]!.AsArray()) while (c!["documents"]!.AsArray().Count > 7) c["documents"]!.AsArray().RemoveAt(7); }, false, "total"),
            ("total above range", j => { foreach (var c in j["cases"]!.AsArray()) { var a = c!["documents"]!.AsArray(); while (a.Count < 13) a.Add(a[a.Count - 1]!.DeepClone()); } }, false, "total"),
            ("one component", j => j["cases"]![0]!["components"]!.AsArray().RemoveAt(1), false, "components"),
            ("three components", j => j["cases"]![0]!["components"]!.AsArray().Add(j["cases"]![0]!["components"]![0]!.DeepClone()), false, "components"),
            ("component without mapping", j => j["cases"]![0]!["components"]![0]!["evidenceDocumentPaths"] = new JsonArray(), false, "evidenceDocumentPaths")
        };
        foreach (var row in rows)
        {
            var pack = Pack();
            var json = Json(pack);
            row.Change(json);
            try { RefreshHash(json, pack.Files); } catch (JsonException) { }
            var result = AircraftCasePackManifest.Parse(json.ToJsonString(), pack.Files);
            Assert.True(row.Valid == (result.Manifest is not null), row.Name + ": " + string.Join(";", result.Errors));
            Assert.Equal(row.Valid, result.Errors.Count == 0);
            if (row.Error is not null) Assert.Contains(row.Error, string.Join(";", result.Errors));
        }
    }
    [Theory]
    [InlineData("cp-case-a,cp-case-b,cp-case-c", "relative", null)]
    [InlineData("cp-case-c,cp-case-a,cp-case-b", "relative", null)]
    [InlineData("cp-case-a,cp-case-b", "relative", "cases")]
    [InlineData("cp-case-a,cp-case-b,cp-case-b", "relative", "cases[2].caseId")]
    [InlineData("cp-case-a,cp-case-b,cp-case-d", "relative", "cases[2].caseId")]
    [InlineData("cp-case-a,cp-case-b,cp-case-c", "absolute", "dateAnchor")]
    public void AC001_ManifestRequiresFixedCaseIdsAndRelativeAnchor(string caseIds, string dateAnchor, string? expectedError)
    {
        var pack = Pack();
        var ids = caseIds.Split(',');
        var manifest = pack.Manifest with
        {
            Cases = ids.Select((id, index) => pack.Manifest.Cases.SingleOrDefault(item => item.CaseId == id)
                ?? pack.Manifest.Cases[index] with { CaseId = id }).ToList(),
            DateAnchor = dateAnchor,
            Sha256 = ""
        };
        manifest = manifest with { Sha256 = AircraftCasePackManifest.ComputeSha256(manifest, pack.Files) };

        var errors = AircraftCasePackManifest.Validate(manifest, pack.Files);

        if (expectedError is null)
            Assert.Empty(errors);
        else
            Assert.Contains(errors, error => error.StartsWith(expectedError, StringComparison.Ordinal));
    }
    [Fact]
    public void ManifestProvenanceRequiresMarkersAndReferences()
    {
        var baseline = Pack();
        Assert.Empty(AircraftCasePackManifest.Validate(baseline.Manifest, baseline.Files));
        var rows = new List<(string Field, Action<JsonObject> Change)>
        {
            ("productOwnerReviewReference", j => j["productOwnerReviewReference"] = ""), ("productOwnerReviewReference", j => j.Remove("productOwnerReviewReference")),
            ("cases[1].synthetic", j => j["cases"]![1]!["synthetic"] = false), ("cases[1].generatorReference", j => j["cases"]![1]!["generatorReference"] = " "),
            ("cases[1].synthetic", j => j["cases"]![1]!.AsObject().Remove("synthetic")), ("cases[1].generatorReference", j => j["cases"]![1]!.AsObject().Remove("generatorReference"))
        };
        for (var i = 0; i < 3; i++)
        {
            var index = i;
            rows.Add(($"cases[{i}].synthetic", j => j["cases"]![index]!["synthetic"] = false));
            rows.Add(($"cases[{i}].generatorReference", j => j["cases"]![index]!["generatorReference"] = ""));
        }
        for (var i = 0; i < 9; i++)
        {
            var index = i;
            rows.Add(($"cases[0].documents[{i}].synthetic", j => j["cases"]![0]!["documents"]![index]!["synthetic"] = false));
            rows.Add(($"cases[0].documents[{i}].generatorReference", j => j["cases"]![0]!["documents"]![index]!["generatorReference"] = " "));
        }
        rows.Add(("cases[0].documents[0].synthetic", j => j["cases"]![0]!["documents"]![0]!.AsObject().Remove("synthetic")));
        rows.Add(("cases[0].documents[0].generatorReference", j => j["cases"]![0]!["documents"]![0]!.AsObject().Remove("generatorReference")));
        foreach (var row in rows)
        {
            var json = Json(baseline); row.Change(json); RefreshHash(json, baseline.Files);
            var result = AircraftCasePackManifest.Parse(json.ToJsonString(), baseline.Files);
            Assert.Null(result.Manifest); Assert.Contains(row.Field, string.Join(";", result.Errors));
        }
    }
    [Fact]
    public void ManifestHashAndVersionComparisonUseCanonicalContent()
    {
        var prior = Pack();
        Assert.Equal("be48092631f7e0e86891c4c3375be04a8b4198791b32709d7c516a0f5d00fe81", prior.Manifest.Sha256);
        var changedFiles = new Dictionary<string, byte[]>(prior.Files) { [prior.Files.Keys.First()] = Encoding.UTF8.GetBytes("fixturE") };
        var changedWithOldHash = prior.Manifest;
        Assert.NotEmpty(AircraftCasePackManifest.Compare(prior.Manifest, changedWithOldHash, prior.Files, changedFiles));
        var changedSameVersion = changedWithOldHash with { Sha256 = AircraftCasePackManifest.ComputeSha256(changedWithOldHash, changedFiles) };
        Assert.Contains(AircraftCasePackManifest.Compare(prior.Manifest, changedSameVersion, prior.Files, changedFiles),
            e => e.Contains("packVersion", StringComparison.Ordinal));
        var changedVersion = changedSameVersion with { PackVersion = "1.0.3", Sha256 = "" };
        changedVersion = changedVersion with { Sha256 = AircraftCasePackManifest.ComputeSha256(changedVersion, changedFiles) };
        Assert.Empty(AircraftCasePackManifest.Compare(prior.Manifest, changedVersion, prior.Files, changedFiles));
    }
    [Fact]
    public void ManifestHashUsesDeterministicManifestListedContent()
    {
        const string expectedHash = "be48092631f7e0e86891c4c3375be04a8b4198791b32709d7c516a0f5d00fe81";
        var pack = Pack();
        var json = Json(pack);
        var reversedJson = new JsonObject();
        foreach (var property in json.Reverse())
            reversedJson[property.Key] = property.Value?.DeepClone();

        var parsed = AircraftCasePackManifest.Parse(json.ToJsonString(), pack.Files);
        var reversed = AircraftCasePackManifest.Parse(reversedJson.ToJsonString(), pack.Files);
        Assert.NotNull(parsed.Manifest);
        Assert.NotNull(reversed.Manifest);
        Assert.Equal(expectedHash, AircraftCasePackManifest.ComputeSha256(parsed.Manifest, pack.Files));
        Assert.Equal(expectedHash, AircraftCasePackManifest.ComputeSha256(reversed.Manifest, pack.Files));

        var listedPath = pack.Manifest.Files[0];
        var changedContent = pack.Files[listedPath].ToArray();
        changedContent[0] ^= 1;
        var changedFiles = new Dictionary<string, byte[]>(pack.Files, StringComparer.Ordinal)
        {
            [listedPath] = changedContent
        };
        Assert.NotEqual(expectedHash, AircraftCasePackManifest.ComputeSha256(parsed.Manifest, changedFiles));

        var filesWithUnlistedContent = new Dictionary<string, byte[]>(pack.Files, StringComparer.Ordinal)
        {
            ["unlisted.txt"] = Encoding.UTF8.GetBytes("unlisted")
        };
        Assert.Equal(expectedHash, AircraftCasePackManifest.ComputeSha256(parsed.Manifest, filesWithUnlistedContent));

        var changedSha = parsed.Manifest with { Sha256 = new string('0', 64) };
        Assert.Equal(expectedHash, AircraftCasePackManifest.ComputeSha256(changedSha, pack.Files));

        json["sha256"] = new string('0', 64);
        var mismatchingHash = AircraftCasePackManifest.Parse(json.ToJsonString(), pack.Files);
        Assert.Null(mismatchingHash.Manifest);
        Assert.Contains("sha256: does not match manifest and file contents", mismatchingHash.Errors);
    }
    [Fact]
    public void ManifestParsingFailsClosedForInvalidInputs()
    {
        var pack = Pack();
        var rows = new (string Name, Action<JsonObject>? Change, string Field)[]
        {
            ("missing packVersion", j => j.Remove("packVersion"), "packVersion"), ("wrong packVersion type", j => j["packVersion"] = 4, "packVersion"),
            ("missing cases", j => j.Remove("cases"), "cases"), ("wrong files type", j => j["files"] = "not-an-array", "files"),
            ("bad anchor", j => j["dateAnchor"] = "absolute", "dateAnchor"), ("timestamp", j => j["dateAnchor"] = "2026-02-28T00:00:00Z", "dateAnchor"),
            ("offset", j => j["dateAnchor"] = "2026-02-28+01:00", "dateAnchor"), ("short hash", j => j["sha256"] = new string('a', 63), "sha256"),
            ("long hash", j => j["sha256"] = new string('a', 65), "sha256"), ("uppercase hash", j => j["sha256"] = new string('A', 64), "sha256"),
            ("non-hex hash", j => j["sha256"] = new string('g', 64), "sha256"), ("malformed JSON", null, "input")
        };
        foreach (var row in rows)
        {
            string raw;
            if (row.Change is null) raw = "{ not json";
            else
            {
                var json = Json(pack);
                row.Change(json);
                if (!row.Name.Contains("hash", StringComparison.Ordinal))
                    try { RefreshHash(json, pack.Files); } catch (JsonException) { }
                raw = json.ToJsonString();
            }
            var result = AircraftCasePackManifest.Parse(raw, pack.Files); Assert.True(result.Manifest is null, row.Name);
            Assert.Contains(row.Field, string.Join(";", result.Errors));
        }
    }
}
