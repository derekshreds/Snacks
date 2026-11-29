using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Playback.Timeline;

/// <summary>
///     Markers from chapter titles, shared by the session's <c>markers</c> and the motion-preview window: a
///     chapter titled <c>Intro</c>, <c>Opening</c> or <c>OP</c> (alone or followed by more words) is the intro; one titled
///     <c>Credits</c>, <c>End Credits</c>, <c>Ending</c> or <c>ED</c> starts the credits. Matching is anchored at the start of the
///     title so "Bed" or "Shopping" never match.
/// </summary>
public static partial class ChapterMarkers
{
    /// <summary> Whether a chapter titled <paramref name="title"/> is the intro. </summary>
    /// <param name="title"> The chapter title. </param>
    public static bool IsIntro(string? title) => IntroTitle().IsMatch(title ?? "");

    /// <summary> Whether a chapter titled <paramref name="title"/> starts the credits. </summary>
    /// <param name="title"> The chapter title. </param>
    public static bool IsCredits(string? title) => CreditsTitle().IsMatch(title ?? "");

    [GeneratedRegex(@"^\s*(intro|introduction|opening|op)(\s|$|[:\-–—])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IntroTitle();

    [GeneratedRegex(@"^\s*(credits|end credits|closing credits|ending|ed)(\s|$|[:\-–—])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreditsTitle();
}
