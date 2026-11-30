using System.Security.Cryptography;
using System.Text.Json;
using AirlineDemo.Api.Evidence;

namespace AirlineDemo.Api.Tests;

[Collection("IsolatedPdfParser")]
public sealed class DemoMaterialsTests
{
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AirlineDemo.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }

    [Theory]
    [InlineData("case-a", "cp-case-a")]
    [InlineData("case-b", "cp-case-b")]
    [InlineData("case-c", "cp-case-c")]
    public void GivenDemoPdfs_WhenProcessed_CompletePackagePreservesFixtureTextAndHashes(string folder, string caseId)
    {
        var root = Root();
        var materials = Path.Combine(root, "docs", "demo", "materials");
        var documents = Directory.GetFiles(Path.Combine(materials, "uploads", folder), "*.pdf")
            .Order(StringComparer.Ordinal)
            .Select(file => new EvidenceDocument(Path.GetFileName(file), File.ReadAllBytes(file))).ToArray();
        Assert.Equal(8, documents.Length);
        Assert.Null(EvidenceIntake.Validate(documents));
        var basis = new EvidenceBasisStore();
        var outcome = EvidenceIntake.ProcessPackage(caseId, documents, basis, IsolatedPdfParserOptions.Default);
        Assert.Equal("complete", outcome.State);
        Assert.All(outcome.Documents, document => Assert.Equal("accepted", document.Status));

        using var provenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(materials, "provenance.json")));
        foreach (var document in documents)
        {
            var sourcePath = $"{folder}/{Path.GetFileNameWithoutExtension(document.FileName)}.txt";
            var source = File.ReadAllBytes(Path.Combine(root, "backend", "AirlineDemo.Api", "Fixtures",
                "aircraft-case-pack", sourcePath));
            var parsed = basis.Latest($"{caseId}/{document.FileName}");
            Assert.NotNull(parsed);
            Assert.Equal(1, parsed.Version);
            Assert.Contains("SYNTHETIC EVIDENCE COPY - NOT AN OPERATIONAL RECORD", parsed.Text);
            foreach (var line in System.Text.Encoding.UTF8.GetString(source).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                Assert.Contains(
                    line.TrimEnd('\r')
                        .Replace("{{DATE:P0D}}", "intake date", StringComparison.Ordinal)
                        .Replace("{{DATE:-P36D}}", "36 days before intake", StringComparison.Ordinal),
                    parsed.Text,
                    StringComparison.Ordinal);
            var entry = Assert.Single(provenance.RootElement.GetProperty("documents").EnumerateArray(),
                item => item.GetProperty("source").GetString() == sourcePath);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant(), entry.GetProperty("sourceSha256").GetString());
            Assert.Equal(Convert.ToHexString(SHA256.HashData(document.Content)).ToLowerInvariant(), entry.GetProperty("pdfSha256").GetString());
        }
    }

    [Fact]
    public void GivenPrintableHandouts_WhenParsed_AllPagesContainReadableText()
    {
        var materials = Path.Combine(Root(), "docs", "demo", "materials");
        var files = Directory.GetFiles(Path.Combine(materials, "briefings"), "*.pdf")
            .Concat(Directory.GetFiles(Path.Combine(materials, "mockups"), "*.pdf"))
            .Append(Path.Combine(materials, "presenter-runbook.pdf")).ToArray();
        Assert.Equal(8, files.Length);
        foreach (var file in files)
        {
            var outcome = IsolatedPdfParser.Parse(File.ReadAllBytes(file));
            Assert.Equal(EvidenceProcessingState.Complete, outcome.State);
            Assert.All(outcome.Text.Split(EvidenceIntake.PageSeparator), page => Assert.Contains("SYNTHETIC", page));
        }
    }
}
