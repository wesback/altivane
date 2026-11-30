using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace AirlineDemo.Api.Tests;

public sealed partial class ProductionRealismArtifactTests
{
    [Fact]
    public void Complete_runtime_evidence_boundary_has_no_fixed_date_terms()
    {
        var root = RepositoryRoot();
        var artifacts = new[]
        {
            Path.Combine(root, "backend", "AirlineDemo.Api", "Fixtures", "aircraft-case-pack"),
            Path.Combine(root, "backend", "AirlineDemo.Api.Tests", "Fixtures", "DemoCase"),
            Path.Combine(root, "demo-data", "documents"),
            Path.Combine(root, "frontend", "public", "demo-records"),
        };
        var files = artifacts
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".pdf" or ".xlsx"
                || Path.GetFileName(path) == "expected.json")
            .Order(StringComparer.Ordinal)
            .ToArray();

        var failures = new List<string>();
        foreach (var path in files)
        {
            var relative = Path.GetRelativePath(root, path);
            foreach (var (label, text) in ReadVisibleText(path))
            {
                var fixedDates = FixedDates().Matches(text).Select(match => match.Value).Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var term in fixedDates)
                    failures.Add($"{relative} [{label}]: {term}");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static IEnumerable<(string Label, string Text)> ReadVisibleText(string path)
    {
        if (Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            using var archive = ZipFile.OpenRead(path);
            foreach (var entry in archive.Entries.Where(entry =>
                         entry.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal)
                         || entry.FullName == "docProps/core.xml"))
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                yield return (entry.FullName, reader.ReadToEnd());
            }
            yield break;
        }

        var encoding = Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            ? Encoding.Latin1
            : Encoding.UTF8;
        yield return ("content", File.ReadAllText(path, encoding));
    }

    private static string RepositoryRoot([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));

    [GeneratedRegex(@"(?:\b20(?:25|26|27)-\d{2}-\d{2}\b|\b14 Oct\b|\bOct 20(?:25|26|27)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FixedDates();
}
