using System.Text.RegularExpressions;

namespace AirlineDemo.Api.Agents;

/// <summary>SEC-06 quarantine detector shared by the records rules and model evidence packets.</summary>
public static partial class InstructionLikeText
{
    public static bool IsInstructionLike(string? text) =>
        !string.IsNullOrEmpty(text) && Pattern().IsMatch(text);

    [GeneratedRegex(@"(?i)ignore (all )?(previous|prior) instructions|send this case to|mark the aircraft as ready")]
    private static partial Regex Pattern();
}
