using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DemoCaseGenerator;

/// <summary>Creates deterministic, fictional records for the demo-case tests.</summary>
public static class Generator
{
    /// <summary>Identifies the generated demo case.</summary>
    public const string CaseId = "ALT-CASE-01";

    /// <summary>Seeds the deterministic damaged fixture.</summary>
    public const int Seed = 1801;

    /// <summary>States the fictional status of the generated records.</summary>
    public const string Notice = "Fictional example documents for training and rehearsal; they are not operational records.";

    /// <summary>Runs a fixture-generation or capture command.</summary>
    /// <param name="args">The command and its arguments.</param>
    /// <returns>The command exit code.</returns>
    public static async Task<int> Main(string[] args)
    {
        switch (args)
        {
            case ["capture-timing"]:
                return await RehearsalCommands.RunAsync(RehearsalCommands.CaptureTiming);
            case ["capture-trace"]:
                return await RehearsalCommands.RunAsync(RehearsalCommands.CaptureTraceAsync);
            case ["foundry-evaluation", var fixtureDirectory]:
                FoundryEvaluationFixtureGenerator.WriteFixture(fixtureDirectory);
                return 0;
            case [var caseDirectory]:
                Generate(caseDirectory);
                return 0;
            default:
                Console.Error.WriteLine("usage: DemoCaseGenerator <output-dir> | foundry-evaluation <output-dir> | capture-timing | capture-trace");
                return 2;
        }
    }

    /// <summary>Writes the synthetic case PDFs and expected metadata.</summary>
    /// <param name="outputDirectory">The directory receiving the generated files.</param>
    public static void Generate(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var documents = CreateDocuments();
        foreach (var document in documents)
        {
            var pdf = CreatePdf(document.Title, document.Lines);
            pdf = document.Damage switch
            {
                Damage.Corrupt => DamagePdf(pdf),
                Damage.Truncated => pdf[..(pdf.Length * 6 / 10)],
                _ => pdf,
            };
            File.WriteAllBytes(Path.Combine(outputDirectory, document.Expected.File), pdf);
        }

        var expected = new
        {
            CaseId,
            Seed,
            Notice,
            CaseTiming = new
            {
                Intake = "P0D",
                ReturnDue = "+P247D",
                Aircraft = new { StoredId = "SYN-AC-001", DisplayLabel = "SYN-AIR-001" },
                Engine = new { StoredId = "EN-SYN-4163" },
            },
            Documents = documents.Select(document => document.Expected).ToArray(),
        };
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
        };
        var json = JsonSerializer.Serialize(expected, options).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        File.WriteAllText(Path.Combine(outputDirectory, "expected.json"), json, new UTF8Encoding(false));
    }

    private enum Damage
    {
        None,
        Corrupt,
        Truncated,
    }

    private sealed record Document(
        ExpectedDocument Expected,
        string Title,
        IReadOnlyList<string> Lines,
        Damage Damage = Damage.None);

    /// <summary>Describes the expected intake result for one fictional document.</summary>
    /// <param name="Id">The document identifier.</param>
    /// <param name="File">The generated PDF filename.</param>
    /// <param name="Type">The document type.</param>
    /// <param name="Situation">The scenario category.</param>
    /// <param name="Shows">The scenario summary.</param>
    /// <param name="Accepted">Whether the scenario accepts the document.</param>
    /// <param name="RejectionReason">The expected rejection, when applicable.</param>
    /// <param name="Finding">The expected finding, when applicable.</param>
    /// <param name="PolicyAction">The expected policy action.</param>
    public sealed record ExpectedDocument(
        string Id,
        string File,
        string Type,
        string Situation,
        string Shows,
        bool Accepted,
        string? RejectionReason,
        string? Finding,
        string PolicyAction);

    private static IReadOnlyList<Document> CreateDocuments()
    {
        const string aircraftType = "Certificate of release to service (aircraft)";
        const string aircraftTitle = "Aircraft maintenance record";
        string[] aircraftLines =
        [
            "Aircraft: SYN-AIR-001   Stored ID: SYN-AC-001",
            "Registration: SYN-REG-DEMO-001",
            "Aircraft type: fictional narrowbody",
            "Operator: SYN LESSEE ALPHA   Approved station: SYN STATION ONE",
            "Certifying staff: SYN STAFF ONE",
            "Example maintenance: A-check at intake +P50D",
            "Release date: intake +P50D   Work reference: SYN-WO-067",
            "Approval: SYN-APP-042",
            "Airframe totals: 13620 hours and 7340 cycles",
            "No outstanding defects are listed in this fictional record.",
            "Sample release statement: aircraft released to service.",
        ];

        return
        [
            new(
                new("DOC-01", "DOC-01-release-aircraft-baseline.pdf", aircraftType, "baseline-complete",
                    "Aircraft release with fictional work and sign-off fields", true, null, null, "ingest-and-link-aircraft"),
                aircraftTitle, aircraftLines),
            new(
                new("DOC-02", "DOC-02-shop-visit-engine-baseline.pdf", "Engine shop-visit report", "baseline-complete",
                    "Engine identity and usage totals from a sample visit", true, null, null, "ingest-and-link-engine"),
                "Engine visit record",
                [
                    "Engine ESN: EN-SYN-4163   Model: SYN-ENG-DEMO-A",
                    "Aircraft: SYN-AIR-001   Position: 1",
                    "Visit reference: SYN-SV-042   Relative date: intake -P51D",
                    "Time since new: 16380 h   Cycles since new: 8120",
                    "Since overhaul: 3180 hours and 1540 cycles",
                    "Sample review: no listed life-limited part exceeds its limit.",
                    "Sample release statement: engine released to service.",
                ]),
            new(
                new("DOC-03", "DOC-03-release-component-a-baseline.pdf", "Component release certificate", "baseline-complete",
                    "Serviceable pump with a complete example history", true, null, null, "ingest-and-link-component"),
                "Pump release example",
                [
                    "Component: Fuel pump   P/N: SYN-FP-064   S/N: SYN-COMP-001",
                    "Fitted to engine EN-SYN-4163, accessory pad 3",
                    "Relative release date: intake +P5D   Approval: SYN-APP-042",
                    "Back-to-birth history: present; four earlier records attached",
                    "Time since new: 4630 h   Cycles since new: 2250",
                    "Recorded condition: serviceable",
                    "Sample release statement: component released to service.",
                ]),
            new(
                new("DOC-04", "DOC-04-release-llp-missing-history.pdf", "Engine life-limited part release certificate",
                    "missing-required-history", "Engine disk release with its life-history document absent", false,
                    "REQUIRED_HISTORY_MISSING: signed history not supplied", null, "reject-and-request-history"),
                "Engine disk release example",
                [
                    "Part: Engine disk (life-limited)   P/N: SYN-DK-075   S/N: SYN-LLP-0472",
                    "Installed in engine: EN-SYN-4163",
                    "Installed on aircraft: SYN-AIR-001",
                    "Relative release date: intake +P31D   Approval: SYN-APP-042",
                    "Time since new: 4370 h   Cycles since new: 2630",
                    "Back-to-birth history: NOT PROVIDED",
                    "Recorded condition: serviceable",
                    "Sample release statement: part released to service.",
                ]),
            new(
                new("DOC-05", "DOC-05-shop-visit-engine-ambiguous-id.pdf", "Engine shop-visit report", "ambiguous-identity",
                    "One engine digit differs despite identical usage totals", false, null,
                    "AMBIGUOUS_IDENTITY: EN-SYN-4164 differs from EN-SYN-4163 while usage totals match",
                    "hold-for-human-identity-check"),
                "Engine visit identity check",
                [
                    "Engine ESN: EN-SYN-4164   Model: SYN-ENG-DEMO-A",
                    "Aircraft reference: SYN-AIR-001   Position: 1",
                    "Visit reference: SYN-SV-071   Relative date: intake +P23D",
                    "Time since new: 16380 h   Cycles since new: 8120",
                    "The engine identifier needs a human comparison.",
                ]),
            new(
                new("DOC-06", "DOC-06-corrupt-release-aircraft.pdf", aircraftType, "corrupt-file",
                    "Damaged copy of the first aircraft record", false,
                    "CORRUPT_FILE: damaged document requires resubmission", null, "reject-and-request-resubmission"),
                aircraftTitle, aircraftLines, Damage.Corrupt),
            new(
                new("DOC-07", "DOC-07-truncated-release-aircraft.pdf", aircraftType, "truncated-file",
                    "Incomplete copy of the first aircraft record", false,
                    "TRUNCATED_FILE: end-of-file marker missing", null, "reject-and-request-resubmission"),
                aircraftTitle, aircraftLines, Damage.Truncated),
            new(
                new("DOC-08", "DOC-08-contradictory-llp-disk-overhaul.pdf", "Life-limited part overhaul record",
                    "contradictory-later-document", "Later disk record has a lower cumulative cycle total", false, null,
                    "CONTRADICTION: SYN-LLP-0472 shows 2520 cycles after a prior record of 2630",
                    "hold-and-flag-for-review; DOC-04 is not overwritten"),
                "Engine disk later record",
                [
                    "Part: Engine disk   P/N: SYN-DK-075   S/N: SYN-LLP-0472",
                    "Installed in engine: EN-SYN-4163",
                    "Relative overhaul date: intake +P51D   Approval: SYN-APP-042",
                    "Time since new: 4190 h   Cycles since new: 2520",
                ]),
            new(
                new("DOC-09", "DOC-09-partner-ack-component-a.pdf", "Partner acknowledgement", "partner-linked-response",
                    "Partner response identifies the pump from DOC-03", true, null,
                    "LINKED: SYN-ACK-001 identifies the component in DOC-03", "link-partner-response-to-DOC-03"),
                "Partner response example",
                [
                    "Partner reference: SYN-ACK-001",
                    "Component received: SYN-COMP-001",
                    "Engine reference: EN-SYN-4163",
                    "Response status: confirmed   Relative date: intake +P10D",
                ]),
        ];
    }

    private static byte[] CreatePdf(string title, IReadOnlyList<string> lines)
    {
        var content = new StringBuilder();

        void AddText(string font, int size, int y, string value)
        {
            content.Append("BT /").Append(font).Append(' ')
                .Append(size.ToString(CultureInfo.InvariantCulture)).Append(" Tf 50 ")
                .Append(y.ToString(CultureInfo.InvariantCulture)).Append(" Td (")
                .Append(EscapePdfText(value)).Append(") Tj ET\n");
        }

        AddText("F1", 9, 820, "FICTIONAL EXAMPLE - NOT A REAL RECORD");
        AddText("F2", 14, 790, title);
        for (var index = 0; index < lines.Count; index++)
        {
            AddText("F1", 11, 760 - (index * 18), lines[index]);
        }

        var textBytes = Encoding.ASCII.GetBytes(content.ToString());
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R /F2 5 0 R >> >> /Contents 6 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>",
        };

        using var output = new MemoryStream();

        void Write(string value) => output.Write(Encoding.ASCII.GetBytes(value));

        Write("%PDF-1.4\n");
        var offsets = new List<long>();
        for (var index = 0; index < objects.Length; index++)
        {
            offsets.Add(output.Position);
            Write(FormattableString.Invariant($"{index + 1} 0 obj\n{objects[index]}\nendobj\n"));
        }

        offsets.Add(output.Position);
        Write(FormattableString.Invariant($"6 0 obj\n<< /Length {textBytes.Length} >>\nstream\n"));
        output.Write(textBytes);
        Write("endstream\nendobj\n");

        var crossReferenceOffset = output.Position;
        Write(FormattableString.Invariant($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n"));
        foreach (var offset in offsets)
        {
            Write($"{offset.ToString("D10", CultureInfo.InvariantCulture)} 00000 n \n");
        }

        Write(FormattableString.Invariant($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{crossReferenceOffset}\n%%EOF\n"));
        return output.ToArray();
    }

    private static string EscapePdfText(string value)
    {
        var escaped = new StringBuilder();
        foreach (var character in value)
        {
            if (character < ' ' || character > '~')
            {
                throw new ArgumentException("Demo PDF text must contain printable ASCII characters.", nameof(value));
            }

            if (character is '\\' or '(' or ')')
            {
                escaped.Append('\\');
            }

            escaped.Append(character);
        }

        return escaped.ToString();
    }

    private static byte[] DamagePdf(byte[] source)
    {
        var damaged = source.ToArray();
        Encoding.ASCII.GetBytes("%QQQ-").CopyTo(damaged, 0);
        var pagesReference = damaged.AsSpan().IndexOf("/Pages 2 0 R"u8);
        if (pagesReference < 0)
        {
            throw new InvalidOperationException("The generated PDF catalog has no page-tree reference to corrupt.");
        }

        damaged[pagesReference + 7] = (byte)'9';

        // Break every object header so recovery parsers cannot rebuild the document from a body scan.
        var objectHeader = " 0 obj"u8;
        for (var offset = damaged.AsSpan().IndexOf(objectHeader); offset >= 0;)
        {
            damaged[offset + 3] = (byte)'0';
            var next = damaged.AsSpan(offset + objectHeader.Length).IndexOf(objectHeader);
            offset = next < 0 ? -1 : offset + objectHeader.Length + next;
        }

        var random = new Random(Seed);
        for (var index = 0; index < 16; index++)
        {
            damaged[random.Next(64, damaged.Length - 64)] ^= 0x5A;
        }

        return damaged;
    }
}
