using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Evidence.PdfWorker;

namespace AirlineDemo.Api.Tests;

[Collection("IsolatedPdfParser")]
public class IsolatedPdfParserTests
{
    private static byte[] Fixture(string name)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "Fixtures", "PdfCorpus")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return File.ReadAllBytes(Path.Combine(dir!, "Fixtures", "PdfCorpus", name));
    }

    private static string CompleteText(string fixture)
    {
        var outcome = IsolatedPdfParser.Parse(Fixture(fixture));
        Assert.Equal(EvidenceProcessingState.Complete, outcome.State);
        return outcome.Text;
    }

    private static void AssertTextOnlyFixture(string fixture, string expectedText, string excludedText)
    {
        var text = CompleteText(fixture);
        Assert.Contains(expectedText, text, StringComparison.Ordinal);
        Assert.DoesNotContain(excludedText, text, StringComparison.Ordinal);
    }

    private static byte[] PdfAtSize(int pageCount, int size)
    {
        var content = Encoding.ASCII.GetBytes("q Q");
        var padding = size - TextContentPdf(content, pageCount).Length;
        byte[] pdf;
        do
        {
            pdf = TextContentPdf(content, pageCount, headerComment: $"%{new string(' ', padding - 2)}\n");
            padding += size - pdf.Length;
        }
        while (pdf.Length != size);

        return pdf;
    }

    /// <summary>A one-page PDF whose content stream inflates to 600 MB of zeros (above the 512 MB limit) from a few hundred kilobytes.</summary>
    private static byte[] FlateBomb(string filter = "/FlateDecode", long decodedBytes = 600L * 1024 * 1024)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var chunk = new byte[1024 * 1024];
            Array.Fill(chunk, (byte)' ');
            for (var remaining = decodedBytes; remaining > 0; remaining -= chunk.Length)
            {
                zlib.Write(chunk, 0, (int)Math.Min(chunk.Length, remaining));
            }
        }

        var body = compressed.ToArray();
        var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Object(string header)
        {
            offsets.Add(pdf.Position);
            Write(pdf, header);
        }

        Write(pdf, "%PDF-1.4\n");
        Object("1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n");
        Object("2 0 obj << /Type /Pages /Kids [3 0 R] /Count 1 >> endobj\n");
        Object("3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R >> endobj\n");
        Object($"4 0 obj << /Length {body.Length} {(filter.StartsWith("/Fil") ? filter : "/Filter " + filter)} >> stream\n");
        pdf.Write(body);
        Write(pdf, "\nendstream endobj\n");

        // A real cross-reference table with exact 20-byte entries, so PdfPig can locate every object.
        var xrefOffset = pdf.Position;
        var xref = new StringBuilder("xref\n0 5\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            xref.Append($"{offset:D10} 00000 n \n");
        }

        xref.Append($"trailer << /Root 1 0 R /Size 5 >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        Write(pdf, xref.ToString());
        return pdf.ToArray();
    }

    private static byte[] TextContentPdf(
        byte[] streamContent,
        int pageCount,
        bool indirectContentsArray = false,
        string streamDictionaryEntries = "",
        bool indirectStreamLength = false,
        string streamDictionaryPrefix = "",
        string pageDictionaryPrefix = "",
        bool commentContentsWithHarmlessStream = false,
        string typeKey = "/Type",
        string contentsKey = "/Contents",
        string headerComment = "")
    {
        if (commentContentsWithHarmlessStream && (indirectContentsArray || indirectStreamLength))
        {
            throw new ArgumentException("The harmless commented stream is supported only for direct contents and lengths.");
        }

        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Object(string header)
        {
            offsets.Add(pdf.Position);
            Write(pdf, header);
        }

        var pageIds = Enumerable.Range(3, pageCount).ToArray();
        var streamId = pageCount + 3;
        var arrayId = streamId + 1;
        var lengthId = arrayId + 1;
        var contentReference = indirectContentsArray ? arrayId : streamId;
        var streamLength = indirectStreamLength ? $"{lengthId} 0 R" : streamContent.Length.ToString();
        var harmlessStreamId = streamId + 1;

        Write(pdf, "%PDF-1.4\n");
        Write(pdf, headerComment);
        Object("1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n");
        Object($"2 0 obj << /Type /Pages /Kids [{string.Join(' ', pageIds.Select(id => $"{id} 0 R"))}] /Count {pageCount} >> endobj\n");
        foreach (var pageId in pageIds)
        {
            var fakeContentsEntry = commentContentsWithHarmlessStream
                ? $"% /Contents {harmlessStreamId} 0 R\n"
                : string.Empty;
            Object($"{pageId} 0 obj << {pageDictionaryPrefix}{fakeContentsEntry}{typeKey} /Page /Parent 2 0 R /MediaBox [0 0 612 792] {contentsKey} {contentReference} 0 R >> endobj\n");
        }

        if (indirectContentsArray)
        {
            Object($"{arrayId} 0 obj [{streamId} 0 R] endobj\n");
        }

        Object($"{streamId} 0 obj << {streamDictionaryPrefix}/Length {streamLength} {streamDictionaryEntries} >> stream\n");
        pdf.Write(streamContent);
        Write(pdf, "\nendstream endobj\n");
        if (commentContentsWithHarmlessStream)
        {
            Object($"{harmlessStreamId} 0 obj << /Length 3 >> stream\nq Q\nendstream endobj\n");
        }

        if (indirectStreamLength)
        {
            Object($"{lengthId} 0 obj {streamContent.Length} endobj\n");
        }

        var xrefOffset = pdf.Position;
        var size = offsets.Count + 1;
        var xref = new StringBuilder($"xref\n0 {size}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            xref.Append($"{offset:D10} 00000 n \n");
        }

        xref.Append($"trailer << /Root 1 0 R /Size {size} >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        Write(pdf, xref.ToString());
        return pdf.ToArray();
    }

    private static void Write(MemoryStream stream, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        stream.Write(bytes);
    }

    [Fact]
    public void ProductionParsingStartsWorkerWithoutOpeningPdfPigInParent()
    {
        var starts = new[] { 0 };
        var workerStarts = new[] { 0 };
        var outcome = IsolatedPdfParser.Parse(Fixture("valid-text.pdf"), new IsolatedPdfParserOptions
        {
            WorkerStarting = () => workerStarts[0]++,
            PdfPigOpening = () => starts[0]++,
        });

        Assert.Equal(EvidenceProcessingState.Complete, outcome.State);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Text));
        Assert.Equal(0, starts[0]);
        Assert.Equal(1, workerStarts[0]);
    }

    [Fact]
    public void MalformedPdfFailuresAreRetryableWithoutPartialText()
    {
        foreach (var fileName in new[] { "corrupt.pdf", "truncated.pdf" })
        {
            var outcome = IsolatedPdfParser.ParseDocument(Fixture(fileName), fileName);

            Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
            Assert.Contains("retry is possible", outcome.Reason);
            Assert.Equal(string.Empty, outcome.Text);
        }

        var invalid = IsolatedPdfParser.ParseDocument(new byte[] { 0x00, 0x01, 0x02, 0x03 }, "invalid.pdf");
        Assert.Equal(EvidenceProcessingState.RejectedRetryable, invalid.State);
        Assert.Contains("retry is possible", invalid.Reason);
        Assert.Equal(string.Empty, invalid.Text);

        var valid = IsolatedPdfParser.Parse(Fixture("valid-text.pdf"));
        Assert.Equal(EvidenceProcessingState.Complete, valid.State);
        Assert.False(string.IsNullOrWhiteSpace(valid.Text));
    }

    [Fact]
    public void SyntheticDemoPackPdfsPassWorkerIntake()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AirlineDemo.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        var uploads = Directory
            .GetFiles(Path.Combine(dir!, "docs", "demo", "materials", "uploads"), "*.pdf", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(24, uploads.Length);

        foreach (var upload in uploads)
        {
            var outcome = IsolatedPdfParser.Parse(File.ReadAllBytes(upload));
            Assert.True(outcome.State == EvidenceProcessingState.Complete, $"{upload}: {outcome.Reason}");
            Assert.False(string.IsNullOrWhiteSpace(outcome.Text), upload);
        }
    }

    [Fact]
    public void WorkerExtractsTextAndRejectsUnsafePdfContent()
    {
        Assert.False(string.IsNullOrWhiteSpace(CompleteText("valid-text.pdf")));

        var twoPages = CompleteText("two-pages.pdf");
        var alphaIndex = twoPages.IndexOf("Alpha only on page one.", StringComparison.Ordinal);
        var betaIndex = twoPages.IndexOf("Beta only on page two.", StringComparison.Ordinal);
        Assert.True(alphaIndex >= 0 && betaIndex > alphaIndex, twoPages);

        foreach (var fixture in new[] { "acroform.pdf", "embedded-files.pdf", "image.pdf" })
        {
            var outcome = IsolatedPdfParser.Parse(Fixture(fixture));
            Assert.Equal(EvidenceProcessingState.RejectedPermanent, outcome.State);
            Assert.Equal(string.Empty, outcome.Text);
        }
    }

    [Fact]
    public void PdfLimitsAreCheckedBeforeParsing()
    {
        var opensAtPageLimit = new[] { 0 };
        var pageReadsAtLimit = new[] { 0 };
        var exactly200Pages = PdfAtSize(200, (int)EvidenceIntake.MaxDocumentBytes);

        var atLimits = IsolatedPdfParser.ParseDocument(
            exactly200Pages,
            "bounded.pdf",
            CountingPdfPigOpen(opensAtPageLimit, pageReadsAtLimit));

        Assert.True(atLimits.State == EvidenceProcessingState.Complete, atLimits.Reason);
        Assert.Equal(1, opensAtPageLimit[0]);
        Assert.Equal(200, pageReadsAtLimit[0]);

        var opensOverPageLimit = new[] { 0 };
        var pageReadsOverLimit = new[] { 0 };
        var overPageLimitPdf = TextContentPdf(Encoding.ASCII.GetBytes("q Q"), pageCount: 201);
        var overPageLimit = IsolatedPdfParser.ParseDocument(
            overPageLimitPdf,
            "too-many-pages.pdf",
            CountingPdfPigOpen(opensOverPageLimit, pageReadsOverLimit));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, overPageLimit.State);
        Assert.Equal(string.Empty, overPageLimit.Text);
        Assert.Equal(1, opensOverPageLimit[0]);
        Assert.Equal(0, pageReadsOverLimit[0]);

        var opensOversized = new[] { 0 };
        var oversized = IsolatedPdfParser.ParseDocument(
            new byte[10_485_761],
            "oversized.pdf",
            CountingPdfPigOpen(opensOversized));

        Assert.Equal(EvidenceProcessingState.RejectedPermanent, oversized.State);
        Assert.Equal("oversized.pdf is 10485761 bytes; limit is 10485760", oversized.Reason);
        Assert.Equal(0, opensOversized[0]);
    }

    [Fact]
    public void OversizedPageTextIsRejectedBeforeFullTextExtraction()
    {
        var pageTextPart = $"({new string('x', 100_000)}) Tj\n";
        var decodedContent = Encoding.ASCII.GetBytes($"BT /F1 12 Tf\n{string.Concat(Enumerable.Repeat(pageTextPart, 100))}ET");
        var oversizedStreamPdf = TextContentPdf(
            Flate(decodedContent),
            pageCount: 1,
            streamDictionaryEntries: "/Filter /FlateDecode");
        var starts = new[] { 0 };
        var pageReads = new[] { 0 };

        var outcome = IsolatedPdfParser.Parse(
            oversizedStreamPdf,
            CountingPdfPigOpen(starts, pageReads));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal(BombReason, outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
        Assert.Equal(0, pageReads[0]);
    }

    [Fact]
    public void FlateBomb_FailsWithinLimits_AndServiceStillProcessesValidPdf()
    {
        var clock = Stopwatch.StartNew();
        var bomb = IsolatedPdfParser.Parse(FlateBomb());
        clock.Stop();

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, bomb.State);
        Assert.Equal(BombReason, bomb.Reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"bomb took {clock.Elapsed}");

        var valid = IsolatedPdfParser.Parse(Fixture("valid-text.pdf"));
        Assert.Equal(EvidenceProcessingState.Complete, valid.State);
    }

    private const string BombReason = "PDF stream content exceeds 8388608 decoded bytes; retry is possible";
    private const string UnreadableReason = "PdfPig could not open or read the document; retry is possible";

    private static IsolatedPdfParserOptions CountingPdfPigOpen(int[] starts, int[]? pageReads = null) => new()
    {
        UseInProcessFallback = true,
        PdfPigOpening = () => starts[0]++,
        PageTextReading = pageReads is null
            ? null
            : (_, readPageText) =>
            {
                pageReads[0]++;
                return readPageText();
            },
    };

    [Theory]
    [InlineData("/FlateDecode", BombReason)]
    [InlineData("/Flate#44ecode", UnreadableReason)]
    [InlineData("/Fil#74er /FlateDecode", UnreadableReason)]
    public void StreamFilterPreflightRejectsBeforeOpeningPdfPig(string filter, string reason)
    {
        var starts = new[] { 0 };
        var input = FlateBomb(filter, 9L * 1024 * 1024);
        Assert.True(input.Length <= 10_485_760);

        var outcome = IsolatedPdfParser.Parse(input, CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal(reason, outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    [Fact]
    public void StreamFilterPreflightAcceptsExactDecodedLimitAndOpensPdfPigOnce()
    {
        var starts = new[] { 0 };

        var outcome = IsolatedPdfParser.Parse(
            FlateBomb(decodedBytes: 8L * 1024 * 1024),
            CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.Complete, outcome.State);
        Assert.Equal(1, starts[0]);
    }

    // One byte over the limit is refused.
    [Fact]
    public void StreamFilterPreflightRefusesOneByteOverTheLimit()
    {
        var starts = new[] { 0 };

        var outcome = IsolatedPdfParser.Parse(FlateBomb(decodedBytes: 8L * 1024 * 1024 + 1), CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal(BombReason, outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    [Fact]
    public void UnicodeGlyphExpansionIsRejectedBeforeOpeningPdfPig()
    {
        var oversizedTarget = string.Concat(Enumerable.Repeat("0041", 1024));
        var oversizedCases = new[]
        {
            Encoding.ASCII.GetBytes($"1 beginbfchar\n<41> <{oversizedTarget}>\nendbfchar"),
            Encoding.ASCII.GetBytes($"1 beginbfchar\n<41> <{oversizedTarget}>\nendbfchar"),
            Encoding.ASCII.GetBytes($"1 beginbfrange\n<41> <41> <{oversizedTarget}>\nendbfrange"),
            Encoding.ASCII.GetBytes($"1 beginbfrange\n<41> <41> <{oversizedTarget}>\nendbfrange"),
            Encoding.ASCII.GetBytes($"1 beginbfchar\n% endbfchar\n<41> <{oversizedTarget}>\nendbfchar"),
            Encoding.ASCII.GetBytes($"1 beginbfchar\n(% endbfchar <41> <{oversizedTarget}>)\n<41> <{oversizedTarget}>\nendbfchar"),
            Encoding.ASCII.GetBytes($"1 {string.Concat(Enumerable.Repeat("beginbfchar\n", 10_000))}"),
            Encoding.ASCII.GetBytes($"1 {string.Concat(Enumerable.Repeat("beginbfrange\n", 10_000))}"),
            Encoding.ASCII.GetBytes($"1 beginbfrange\n<41> <42> [<0041> <{oversizedTarget}>]\nendbfrange"),
        };
        var compressed = new HashSet<int> { 1, 3 };
        for (var index = 0; index < oversizedCases.Length; index++)
        {
            var starts = new[] { 0 };
            var outcome = IsolatedPdfParser.Parse(
                CMapPdf(oversizedCases[index], compressed.Contains(index)),
                CountingPdfPigOpen(starts));

            Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
            Assert.Equal(UnreadableReason, outcome.Reason);
            Assert.Equal(string.Empty, outcome.Text);
            Assert.Equal(0, starts[0]);
        }

        var boundedOpens = new[] { 0 };
        var bounded = IsolatedPdfParser.Parse(
            CMapPdf(Encoding.ASCII.GetBytes("1 beginbfchar\n<41> <0041>\nendbfchar")),
            CountingPdfPigOpen(boundedOpens));

        Assert.Equal(EvidenceProcessingState.Complete, bounded.State);
        Assert.Equal(1, boundedOpens[0]);
    }

    [Fact]
    public void UnicodeGlyphExpansionRejectsUninspectableFilteredCMapBeforeOpeningPdfPig()
    {
        var oversizedCMap = Encoding.ASCII.GetBytes(
            $"1 beginbfchar\n<41> <{string.Concat(Enumerable.Repeat("0041", 1024))}>\nendbfchar");
        var asciiHexCMap = Encoding.ASCII.GetBytes($"{Convert.ToHexString(oversizedCMap)}>");
        var cases = new[]
        {
            (CMap: asciiHexCMap, Filter: "/ASCIIHexDecode"),
            (CMap: Encoding.ASCII.GetBytes("1 beginbfchar\n<41> <0041>\nendbfchar"), Filter: "/DCTDecode"),
            (CMap: oversizedCMap, Filter: "[]"),
        };

        foreach (var testCase in cases)
        {
            var starts = new[] { 0 };
            var outcome = IsolatedPdfParser.Parse(
                CMapPdf(testCase.CMap, filter: testCase.Filter),
                CountingPdfPigOpen(starts));

            Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
            Assert.Equal(UnreadableReason, outcome.Reason);
            Assert.Equal(string.Empty, outcome.Text);
            Assert.Equal(0, starts[0]);
        }
    }

    [Fact]
    public void UnicodeGlyphExpansionRejectsOversizedCMapInFlateFilterArrayBeforeOpeningPdfPig()
    {
        var starts = new[] { 0 };
        var oversizedCMap = Encoding.ASCII.GetBytes(
            $"1 beginbfchar\n<41> <{string.Concat(Enumerable.Repeat("0041", 1024))}>\nendbfchar");
        var outcome = IsolatedPdfParser.Parse(
            CMapPdf(oversizedCMap, flate: true, filter: "[/FlateDecode]"),
            CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal(UnreadableReason, outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    [Fact]
    public void UnicodeGlyphExpansionRejectsEscapedAndIndirectFilterEntriesBeforeOpeningPdfPig()
    {
        var oversizedCMap = Encoding.ASCII.GetBytes(
            $"1 beginbfchar\n<41> <{string.Concat(Enumerable.Repeat("0041", 1024))}>\nendbfchar");
        var cases = new[]
        {
            CMapPdf(oversizedCMap, flate: true, filterKey: "/Fil#74er"),
            CMapPdf(oversizedCMap, flate: true, indirectFilter: true),
        };

        foreach (var pdf in cases)
        {
            var starts = new[] { 0 };
            var outcome = IsolatedPdfParser.Parse(pdf, CountingPdfPigOpen(starts));

            Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
            Assert.Equal(UnreadableReason, outcome.Reason);
            Assert.Equal(string.Empty, outcome.Text);
            Assert.Equal(0, starts[0]);
        }
    }

    [Fact]
    public void LargeTextStreamIsRejectedBeforeOpeningPdfPig()
    {
        var starts = new[] { 0 };
        var textSource = Encoding.ASCII.GetBytes($"({new string('x', 512 * 1024)}) Tj");

        var outcome = IsolatedPdfParser.Parse(TextContentPdf(textSource, pageCount: 1), CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal("PDF text source exceeds 524288 bytes; retry is possible", outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    [Fact]
    public void CommentedLengthEntryCannotBypassTextSourceLimitBeforeOpeningPdfPig()
    {
        var starts = new[] { 0 };
        var textSource = Encoding.ASCII.GetBytes($"({new string('x', 512 * 1024)}) Tj");

        var outcome = IsolatedPdfParser.Parse(
            TextContentPdf(textSource, pageCount: 1, streamDictionaryPrefix: "% /Length 1\n"),
            CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal("PDF text source exceeds 524288 bytes; retry is possible", outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    [Fact]
    public void NestedLengthEntryCannotBypassTextSourceLimitBeforeOpeningPdfPig()
    {
        var starts = new[] { 0 };
        var textSource = Encoding.ASCII.GetBytes($"({new string('x', 512 * 1024)}) Tj");

        var outcome = IsolatedPdfParser.Parse(
            TextContentPdf(textSource, pageCount: 1, streamDictionaryPrefix: "/Nested << /Length 1 >> "),
            CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal("PDF text source exceeds 524288 bytes; retry is possible", outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    [Theory]
    [InlineData("/Type", "/Contents")]
    [InlineData("/Ty#70e", "/Contents")]
    [InlineData("/Type", "/Cont#65nts")]
    [InlineData("/Ty#70e", "/Cont#65nts")]
    public void EscapedPageDictionaryNamesCannotBypassTextSourceLimitBeforeOpeningPdfPig(string typeKey, string contentsKey)
    {
        var starts = new[] { 0 };
        var textSource = Encoding.ASCII.GetBytes($"({new string('x', 512 * 1024)}) Tj");

        var outcome = IsolatedPdfParser.Parse(
            TextContentPdf(textSource, pageCount: 1, typeKey: typeKey, contentsKey: contentsKey),
            CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal("PDF text source exceeds 524288 bytes; retry is possible", outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    [Fact]
    public void CommentedPageTypeCannotBypassTextSourceLimitBeforeOpeningPdfPig()
    {
        var starts = new[] { 0 };
        var textSource = Encoding.ASCII.GetBytes($"({new string('x', 512 * 1024)}) Tj");

        var outcome = IsolatedPdfParser.Parse(
            TextContentPdf(textSource, pageCount: 1, pageDictionaryPrefix: "% /Type /Catalog\n"),
            CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal("PDF text source exceeds 524288 bytes; retry is possible", outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    [Fact]
    public void CommentedContentsReferenceCannotHideActualOversizedPageContent()
    {
        var starts = new[] { 0 };
        var textSource = Encoding.ASCII.GetBytes($"({new string('x', 512 * 1024)}) Tj");

        var outcome = IsolatedPdfParser.Parse(
            TextContentPdf(textSource, pageCount: 1, commentContentsWithHarmlessStream: true),
            CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal("PDF text source exceeds 524288 bytes; retry is possible", outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    [Fact]
    public void EndstreamTokenInsideTextSourceDoesNotTruncateTheDeclaredIndirectStreamLength()
    {
        var starts = new[] { 0 };
        var textSource = Encoding.ASCII.GetBytes($"(endstream {new string('x', 512 * 1024)}) Tj");

        var outcome = IsolatedPdfParser.Parse(
            TextContentPdf(textSource, pageCount: 1, indirectStreamLength: true),
            CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal("PDF text source exceeds 524288 bytes; retry is possible", outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    [Fact]
    public void Ascii85ThenFlateTextSourceIsCountedAfterEveryFilter()
    {
        var starts = new[] { 0 };
        var textSource = Encoding.ASCII.GetBytes($"({new string('x', 512 * 1024)}) Tj");
        var encodedSource = Ascii85(Flate(textSource));

        var outcome = IsolatedPdfParser.Parse(
            TextContentPdf(
                encodedSource,
                pageCount: 1,
                streamDictionaryEntries: "/Filter [/ASCII85Decode /FlateDecode]"),
            CountingPdfPigOpen(starts));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Equal("PDF text source exceeds 524288 bytes; retry is possible", outcome.Reason);
        Assert.Equal(string.Empty, outcome.Text);
        Assert.Equal(0, starts[0]);
    }

    private static byte[] Flate(byte[] content)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(content);
        }

        return compressed.ToArray();
    }

    private static byte[] CMapPdf(
        byte[] cmap,
        bool flate = false,
        string? filter = null,
        string filterKey = "/Filter",
        bool indirectFilter = false)
    {
        var cmapBytes = flate ? Flate(cmap) : cmap;
        var filterEntry = filter ?? (flate ? "/FlateDecode" : null);
        var filterDictionaryEntry = filterEntry is null
            ? string.Empty
            : $" {filterKey} {(indirectFilter ? "7 0 R" : filterEntry)}";
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Object(string header)
        {
            offsets.Add(pdf.Position);
            Write(pdf, header);
        }

        Write(pdf, "%PDF-1.4\n");
        Object("1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n");
        Object("2 0 obj << /Type /Pages /Kids [3 0 R] /Count 1 >> endobj\n");
        Object("3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >> endobj\n");
        var pageContent = Encoding.ASCII.GetBytes("BT /F1 12 Tf (page 1) Tj ET");
        Object($"4 0 obj << /Length {pageContent.Length} >> stream\n");
        pdf.Write(pageContent);
        Write(pdf, "\n");
        Write(pdf, "endstream endobj\n");
        Object("5 0 obj << /Type /Font /Subtype /Type1 /BaseFont /Helvetica /ToUnicode 6 0 R >> endobj\n");
        Object($"6 0 obj << /Length {cmapBytes.Length}{filterDictionaryEntry} >> stream\n");
        pdf.Write(cmapBytes);
        Write(pdf, "\nendstream endobj\n");
        if (indirectFilter)
        {
            Object($"7 0 obj {filterEntry} endobj\n");
        }

        var xrefOffset = pdf.Position;
        var size = offsets.Count + 1;
        var xref = new StringBuilder($"xref\n0 {size}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            xref.Append($"{offset:D10} 00000 n \n");
        }
        xref.Append($"trailer << /Root 1 0 R /Size {size} >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        Write(pdf, xref.ToString());
        return pdf.ToArray();
    }

    private static byte[] Ascii85(byte[] content)
    {
        var encoded = new StringBuilder();
        Span<char> digits = stackalloc char[5];
        for (var offset = 0; offset < content.Length; offset += 4)
        {
            var length = Math.Min(4, content.Length - offset);
            uint value = 0;
            for (var index = 0; index < 4; index++)
            {
                value = (value << 8) | (index < length ? content[offset + index] : 0u);
            }

            if (length == 4 && value == 0)
            {
                encoded.Append('z');
                continue;
            }

            for (var index = 4; index >= 0; index--)
            {
                digits[index] = (char)('!' + value % 85);
                value /= 85;
            }
            encoded.Append(digits[..(length + 1)]);
        }

        encoded.Append("~>");
        return Encoding.ASCII.GetBytes(encoded.ToString());
    }

    [Fact]
    public void RepeatedPageContentReferencesAreBoundedBeforeOpeningPdfPig()
    {
        var startsForOnePage = new[] { 0 };

        var onePage = IsolatedPdfParser.Parse(
            TextContentPdf(Encoding.ASCII.GetBytes("q Q"), pageCount: 1),
            CountingPdfPigOpen(startsForOnePage));

        Assert.True(onePage.State == EvidenceProcessingState.Complete, onePage.Reason);
        Assert.Equal(1, startsForOnePage[0]);

        var startsForSharedReference = new[] { 0 };
        var sharedReference = IsolatedPdfParser.Parse(
            TextContentPdf(Encoding.ASCII.GetBytes($"({new string('x', 500 * 1024)}) Tj"), pageCount: 200),
            CountingPdfPigOpen(startsForSharedReference));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, sharedReference.State);
        Assert.Equal("PDF text source exceeds 524288 bytes; retry is possible", sharedReference.Reason);
        Assert.Equal(string.Empty, sharedReference.Text);
        Assert.Equal(0, startsForSharedReference[0]);

        var startsForIndirectArray = new[] { 0 };
        var indirectArray = IsolatedPdfParser.Parse(
            TextContentPdf(
                Encoding.ASCII.GetBytes($"({new string('x', 500 * 1024)}) Tj"),
                pageCount: 200,
                indirectContentsArray: true),
            CountingPdfPigOpen(startsForIndirectArray));

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, indirectArray.State);
        Assert.Equal(UnreadableReason, indirectArray.Reason);
        Assert.Equal(string.Empty, indirectArray.Text);
        Assert.Equal(0, startsForIndirectArray[0]);
    }

    [Fact]
    public void MissingWorkerIsRejectedWithoutFallingBackToInProcessParsing()
    {
        var workerStarts = new[] { 0 };
        var options = new IsolatedPdfParserOptions
        {
            WorkerFileName = Path.Combine(Path.GetTempPath(), "missing-pdf-worker-" + Guid.NewGuid().ToString("N")),
            WallClockLimit = TimeSpan.FromMilliseconds(1),
            MemoryLimitBytes = 1,
            WorkerStarting = () => workerStarts[0]++,
        };

        var outcome = IsolatedPdfParser.Parse(Fixture("valid-text.pdf"), options);

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.True(
            outcome.Reason.StartsWith("worker could not be started", StringComparison.Ordinal) ||
            outcome.Reason.StartsWith("worker failed with exit code 127", StringComparison.Ordinal),
            outcome.Reason);
        Assert.Equal(1, workerStarts[0]);
    }

    [Fact]
    public void MemoryLimitSettingControlsWorkerParsing() =>
        Assert.Equal(EvidenceProcessingState.RejectedRetryable, IsolatedPdfParser.Parse(
            Fixture("valid-text.pdf"),
            new IsolatedPdfParserOptions { MemoryLimitBytes = 1 }).State);

    // AC-2: the memory cap is a kernel limit on the child (Linux), so removing it from the start info fails this test.
    [Fact]
    public void Child_IsStartedWithHardMemoryLimit()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var workingDirectory = Path.Combine(Path.GetTempPath(), "pdf-worker-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingDirectory);
        try
        {
            var startInfo = IsolatedPdfParser.CreateStartInfo(new IsolatedPdfParserOptions(), workingDirectory);

            Assert.Contains($"--data={512L * 1024 * 1024}", startInfo.ArgumentList);
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    // Root must not use a user namespace (-r): the later switch to uid 65534 would be unmapped and every PDF would fail.
    [Fact]
    public void UnshareFlags_UseNoUserNamespaceForRoot()
    {
        var expected = Environment.UserName == "root" ? "-n" : "-rn";

        Assert.Equal(expected, IsolatedPdfParser.UnshareFlags());
    }

    // Windows memory cap: the Job Object limit is built without any Windows call, so this runs on every platform.
    [Fact]
    public void JobObjectLimits_CapProcessMemoryAndKillOnClose()
    {
        var limits = WindowsJobObject.BuildLimits(512L * 1024 * 1024);

        Assert.NotEqual(0u, limits.Basic.LimitFlags & WindowsJobObject.JobObjectLimitProcessMemory);
        Assert.Equal((nuint)(512L * 1024 * 1024), limits.ProcessMemoryLimit);
    }

    // Windows: TryAssign must put the started child in a job whose kernel limits hold the cap; removing it fails here.
    [Fact]
    public void JobObject_TryAssign_AppliesMemoryCapToChild()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c more")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        })!;
        try
        {
            Assert.True(WindowsJobObject.TryAssign(child, 256L * 1024 * 1024, out var job));
            using (job)
            {
                var (inJob, limits) = job!.Inspect(child);

                Assert.True(inJob);
                Assert.NotEqual(0u, limits.Basic.LimitFlags & WindowsJobObject.JobObjectLimitProcessMemory);
                Assert.Equal((nuint)(256L * 1024 * 1024), limits.ProcessMemoryLimit);
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }
        }
    }

    // Unix: the worker's working directory must not be one the worker owns (it could chmod it) nor writable by others.
    [Fact]
    public void WorkingDirectory_IsFreshPerRunUnderTempPath()
    {
        var first = IsolatedPdfParser.ChooseWorkingDirectory();
        var second = IsolatedPdfParser.ChooseWorkingDirectory();

        Assert.StartsWith(Path.GetTempPath(), first);
        Assert.Contains("pdf-worker-", first);
        Assert.NotEqual(first, second);
        Assert.False(Directory.Exists(first));
    }

    [Fact]
    public void Parse_UsesAndRemovesWorkerWorkingDirectories()
    {
        var before = Directory.GetDirectories(Path.GetTempPath(), "pdf-worker-*").ToHashSet();
        for (var index = 0; index < 2; index++)
        {
            Assert.Equal(EvidenceProcessingState.Complete, IsolatedPdfParser.Parse(Fixture("valid-text.pdf")).State);
        }
        Assert.Empty(Directory.GetDirectories(Path.GetTempPath(), "pdf-worker-*").Except(before));
    }

    [Theory]
    [InlineData(true, false, "root", false, true)]
    [InlineData(true, false, "app", false, false)]
    [InlineData(true, false, "root", true, false)]
    [InlineData(true, true, "root", false, false)]
    [InlineData(false, false, "root", false, false)]
    public void WorkerIsolationRefusal_OnlyAppliesToRootWithoutDrop(bool linux, bool customWorker, string user, bool setprivAvailable, bool expected)
    {
        Assert.Equal(expected, IsolatedPdfParser.CannotIsolateWorker(linux, customWorker, user, setprivAvailable));
    }

    [Fact]
    public void WorkerOutputLimitControlsProductionParsing()
    {
        var options = new IsolatedPdfParserOptions
        {
            OutputLimitBytes = 1,
        };

        var outcome = IsolatedPdfParser.Parse(Fixture("valid-text.pdf"), options);

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, outcome.State);
        Assert.Contains("output", outcome.Reason);
    }

    [Fact]
    public void Intake_StoresTextExtractedByWorker()
    {
        var workerStarts = new[] { 0 };
        var options = new IsolatedPdfParserOptions
        {
            WorkerStarting = () => workerStarts[0]++,
        };
        var store = new EvidenceBasisStore();

        var validResult = EvidenceIntake.Process(
            [new EvidenceDocument("valid-text.pdf", Fixture("valid-text.pdf"))], store, options);

        Assert.Equal(EvidenceProcessingState.Complete, validResult.State);
        var version = Assert.Single(validResult.Versions);
        Assert.False(string.IsNullOrWhiteSpace(version.Text));
        Assert.Equal(version, store.Latest("valid-text.pdf"));
        Assert.Equal(1, workerStarts[0]);

        var invalidResult = EvidenceIntake.Process(
            [new EvidenceDocument("corrupt.pdf", Fixture("corrupt.pdf"))], store, options);

        Assert.Equal(EvidenceProcessingState.RejectedRetryable, invalidResult.State);
        Assert.Empty(invalidResult.Versions);
        Assert.Null(store.Latest("corrupt.pdf"));
        Assert.Equal(2, workerStarts[0]);
    }

    // AC-1: the worker entry point turns stdin bytes into a JSON-ready response.
    [Fact]
    public void WorkerEntry_ExtractsValidPdfAndRejectsCorruptPdf()
    {
        var valid = PdfWorkerEntry.Execute(new MemoryStream(Fixture("valid-text.pdf")), () => true);
        var corrupt = PdfWorkerEntry.Execute(new MemoryStream(Fixture("corrupt.pdf")), () => true);

        Assert.Equal(EvidenceProcessingState.Complete.ToString(), valid.State);
        Assert.False(string.IsNullOrWhiteSpace(valid.Text));
        Assert.Equal(EvidenceProcessingState.RejectedRetryable.ToString(), corrupt.State);
        Assert.Equal(string.Empty, corrupt.Text);
    }

    [Fact]
    public void WorkerEntry_StopsWhenMemoryLimitIsExceeded()
    {
        var response = PdfWorkerEntry.Execute(new MemoryStream(Fixture("valid-text.pdf")), () => false);

        Assert.Equal(EvidenceProcessingState.RejectedRetryable.ToString(), response.State);
        Assert.Contains("memory limit", response.Reason);
        Assert.Equal(string.Empty, response.Text);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool DeniesWrite(string directory)
    {
        var rules = new DirectoryInfo(directory).GetAccessControl()
            .GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>();
        var write = System.Security.AccessControl.FileSystemRights.WriteData
            | System.Security.AccessControl.FileSystemRights.CreateFiles;
        return rules.Any(r => r.AccessControlType == System.Security.AccessControl.AccessControlType.Deny
            && (r.FileSystemRights & write) == write);
    }

    // AC-4: a started child sees no inherited variable. /usr/bin/env prints the environment it receives, so this
    // fails if the Environment.Clear() in CreateStartInfo is removed.
    [Fact]
    public void Started_Child_ReceivesNoInheritedEnvironment()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
        {
            return;
        }

        const string sentinel = "PDF_WORKER_ENV_PROBE";
        var workingDirectory = Path.Combine(Path.GetTempPath(), "pdf-worker-env-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingDirectory);
        try
        {
            Environment.SetEnvironmentVariable(sentinel, "inherited");
            // Windows: cmd.exe /c set prints the environment it receives (full path, since PATH is cleared).
            var options = OperatingSystem.IsWindows()
                ? new IsolatedPdfParserOptions
                {
                    WorkerFileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    WorkerArguments = new[] { "/c", "set" },
                }
                : new IsolatedPdfParserOptions { WorkerFileName = "/usr/bin/env" };
            var startInfo = IsolatedPdfParser.CreateStartInfo(options, workingDirectory);

            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEnd();
            Assert.True(process.WaitForExit(10_000));

            Assert.DoesNotContain(sentinel, output);
            if (OperatingSystem.IsLinux())
            {
                Assert.Equal(string.Empty, output.Trim());
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(sentinel, null);
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    // AC-4: the child starts with an empty environment and a working directory of its own (no secrets, no store access).
    [Fact]
    public void Child_StartsWithEmptyEnvironmentAndReadOnlyWorkingDirectory()
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), "pdf-worker-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingDirectory);
        try
        {
            IsolatedPdfParser.RestrictWorkingDirectory(workingDirectory);
            if (OperatingSystem.IsLinux())
            {
                var mode = File.GetUnixFileMode(workingDirectory);
                Assert.Equal(0, (int)(mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite | UnixFileMode.UserWrite)));
            }

            if (OperatingSystem.IsWindows())
            {
                Assert.True(DeniesWrite(workingDirectory));
            }

            // The sentinel is inherited by ProcessStartInfo from this process; only an explicit Clear removes it.
            const string sentinel = "PDF_WORKER_TEST_SENTINEL";
            Environment.SetEnvironmentVariable(sentinel, "inherited");
            var startInfo = IsolatedPdfParser.CreateStartInfo(new IsolatedPdfParserOptions(), workingDirectory);

            Assert.False(startInfo.Environment.ContainsKey(sentinel));
            Assert.Empty(startInfo.Environment);
            Assert.False(startInfo.UseShellExecute);
            Assert.True(startInfo.RedirectStandardInput);
            Assert.True(startInfo.RedirectStandardOutput);
            Assert.Equal(workingDirectory, startInfo.WorkingDirectory);
            Assert.Contains(PdfWorkerEntry.Switch, startInfo.ArgumentList);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PDF_WORKER_TEST_SENTINEL", null);
            Directory.Delete(workingDirectory, recursive: true);
        }
    }
}
