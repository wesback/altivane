using System.Text.RegularExpressions;

namespace AirlineDemo.Api.Investigation;

/// <summary>Kinds of claim that policy routes differently.</summary>
public enum ClaimKind
{
    Baseline,
    MissingRequirement,
    Conflict,
}

public enum ClaimStatus
{
    Supported,
    Downgraded,
}

/// <summary>A document in the current inventory with the digest recorded for its pages.</summary>
public sealed record BasisDocument(string DocumentId, string ContentDigest, IReadOnlyList<string> Pages)
{
    public static BasisDocument Create(string documentId, IReadOnlyList<string> pages) =>
        new(documentId, PagesDigest(pages), pages);

    internal static string PagesDigest(IReadOnlyList<string> pages) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Concat(pages.Select(page => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{page.Length}:{page};")))))).ToLowerInvariant();
}

/// <summary>
/// A claim after validation. Only <see cref="ClaimValidator"/> can construct one, so policy code cannot be handed a
/// Supported claim that was never checked against the basis.
/// </summary>
public sealed record ValidatedClaim
{
    internal ValidatedClaim(InvestigationClaim claim, ClaimKind kind, ClaimStatus status, string? reason)
    {
        Claim = claim;
        Kind = kind;
        Status = status;
        Reason = reason;
    }

    public InvestigationClaim Claim { get; }
    public ClaimKind Kind { get; }
    public ClaimStatus Status { get; }
    public string? Reason { get; }
}

/// <summary>
/// Checks each claim against the current basis. A claim is supported only when its typed value appears
/// in every witness quote, and every witness names a document in the inventory whose current content still matches
/// its recorded digest, on an existing page, with a quote that appears verbatim there. Source-backed claims also
/// require every exact source record tuple to appear in the current source basis. Anything else is downgraded.
/// Claim text is never interpreted as instructions or policy.
/// </summary>
public static class ClaimValidator
{
    private static readonly Regex MarkupLikeValuePattern = new(
        @"<\s*/?\s*[A-Za-z!][^>]*>",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static ValidatedClaim Validate(
        InvestigationClaim claim,
        ClaimKind kind,
        IReadOnlyDictionary<string, BasisDocument> basis,
        string typedValue,
        IReadOnlyCollection<SourceRecordWitness>? sourceBasis = null)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(basis);

        if (string.IsNullOrWhiteSpace(typedValue))
        {
            return new ValidatedClaim(claim, kind, ClaimStatus.Downgraded, "claim has no typed value");
        }

        if (MarkupLikeValuePattern.IsMatch(typedValue))
        {
            return new ValidatedClaim(claim, kind, ClaimStatus.Downgraded, "claim value is markup");
        }

        if (claim.Witnesses is null || claim.Witnesses.Count == 0)
        {
            return new ValidatedClaim(claim, kind, ClaimStatus.Downgraded, "no witness");
        }

        foreach (var witness in claim.Witnesses)
        {
            var problem = WitnessProblem(witness, basis, typedValue);
            if (problem is not null)
            {
                return new ValidatedClaim(claim, kind, ClaimStatus.Downgraded, problem);
            }
        }

        var sourceProblem = SourceWitnessProblem(claim.SourceWitnesses, sourceBasis ?? claim.VerifiedSourceBasis);
        if (sourceProblem is not null)
        {
            return new ValidatedClaim(claim, kind, ClaimStatus.Downgraded, sourceProblem);
        }

        return new ValidatedClaim(claim, kind, ClaimStatus.Supported, null);
    }

    internal static string? SourceWitnessProblem(
        IReadOnlyList<SourceRecordWitness>? witnesses,
        IReadOnlyCollection<SourceRecordWitness>? sourceBasis)
    {
        if (witnesses is null)
        {
            return sourceBasis is { Count: > 0 } ? "no source record witness" : null;
        }

        if (witnesses.Count == 0)
        {
            return "no source record witness";
        }

        if (sourceBasis is null)
        {
            return "source record witness is not in the current basis";
        }

        foreach (var witness in witnesses)
        {
            if (witness is null || !sourceBasis.Contains(witness))
            {
                return "source record witness is not in the current basis";
            }
        }

        return null;
    }

    private static string? WitnessProblem(DocumentWitness? witness, IReadOnlyDictionary<string, BasisDocument> basis, string typedValue)
    {
        if (witness is null || string.IsNullOrEmpty(witness.DocumentId))
        {
            return "witness has no document";
        }

        if (!basis.TryGetValue(witness.DocumentId, out var document) || document.Pages is null)
        {
            return "document not in current inventory";
        }

        if (!string.Equals(document.DocumentId, witness.DocumentId, StringComparison.Ordinal))
        {
            return "document identity mismatch";
        }

        if (BasisDocument.PagesDigest(document.Pages) != document.ContentDigest)
        {
            return "content digest mismatch";
        }

        if (witness.Page < 1 || witness.Page > document.Pages.Count)
        {
            return "page outside document";
        }

        if (string.IsNullOrWhiteSpace(witness.Quote) ||
            !document.Pages[witness.Page - 1].Contains(witness.Quote, StringComparison.Ordinal))
        {
            return "quote not on witness page";
        }

        if (!witness.Quote.Contains(typedValue, StringComparison.Ordinal))
        {
            return "claim value not in witness quote";
        }

        return null;
    }

}
