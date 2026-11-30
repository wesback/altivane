namespace AirlineDemo.Api.Investigation;

public sealed record DocumentWitness(string DocumentId, int Page, string Quote);

public sealed record SourceRecordWitness(string SourceId, string RecordId, int RecordVersion);

/// <summary>A claim and the document pages and source records cited as its basis.</summary>
public sealed record InvestigationClaim(
    string Text,
    IReadOnlyList<DocumentWitness> Witnesses,
    IReadOnlyList<SourceRecordWitness>? SourceWitnesses = null)
{
    internal IReadOnlyCollection<SourceRecordWitness>? VerifiedSourceBasis { get; init; }
}
