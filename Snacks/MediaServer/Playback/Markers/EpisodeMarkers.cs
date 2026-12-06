using System.Text.Json;
using System.Text.Json.Nodes;

namespace Snacks.MediaServer.Playback.Markers;

/// <summary>
///     One episode's fingerprints (<see cref="AudioFingerprint"/>): its opening's, from <see cref="HeadFrom"/>, and its
///     ending's, from <see cref="TailFrom"/> (seconds of decoded media from the file's start).
/// </summary>
/// <param name="FileId"> Its file. </param>
/// <param name="EpisodeId"> Its episode (another version of the same episode is never a partner: it shares everything). </param>
/// <param name="Index"> Its episode number (partners are chosen nearest first). </param>
/// <param name="Duration"> Its length (seconds). </param>
/// <param name="HeadFrom"> Where the opening's fingerprint starts. </param>
/// <param name="Head"> The opening's hashes. </param>
/// <param name="TailFrom"> Where the ending's fingerprint starts. </param>
/// <param name="Tail"> The ending's hashes. </param>
public sealed record EpisodePrint(int FileId, int EpisodeId, int? Index, double Duration, double HeadFrom, uint[] Head, double TailFrom, uint[] Tail);

/// <summary> What was found in one episode (seconds of decoded media from the file's start). </summary>
/// <param name="IntroStart"> The intro's start, or null. </param>
/// <param name="IntroEnd"> The intro's end, or null. </param>
/// <param name="CreditsStart"> The end credits' start, or null. </param>
/// <param name="Partners"> Episodes it was compared with. </param>
public sealed record DetectedMarkers(double? IntroStart, double? IntroEnd, double? CreditsStart, int Partners)
{
    /// <summary> Nothing found, compared with no one. </summary>
    public static DetectedMarkers None { get; } = new(null, null, null, 0);
}

/// <summary>
///     The intro and the end credits of an episode, from the sound it shares with other episodes of its season: the theme
///     song in the opening, the end-credits music in the ending. Pure: unit-tested.
///     <list type="bullet">
///         <item>Intro: the longest stretch of the opening (15 s – 2.5 min) the episode shares with a partner, where at
///               least two partners agree on its start and end (within 3 s). Its end is put a little early: a skip may
///               leave a second of the theme, never cut the scene after it.</item>
///         <item>Credits: a stretch of the ending (15 s or more) the episode shares with partners, running on to within a
///               minute of the end (a preview of the next episode may follow), where at least two partners agree on its
///               start. Nothing otherwise: a credits point too early would cut the ending short and mark it watched.</item>
///     </list>
///     Measured on 14 real seasons (112 episodes, 2026-12-05): 35 of 41 intros with an Intro or Opening chapter within 3 s
///     of the true title sequence (two seasons' chapters were themselves off: one ended mid-titles, one marked the cast
///     credits over the first scene; frames checked), 3 more within 8 s, 2 harmless (an end 3 s early, a start 18 s late),
///     one pilot with its own opening missed; intros found in most episodes without such chapters. End credits: found
///     where a season repeats its credits music (anime, Archer), within 3–4 s of the chapter (now biased late), none for
///     shows whose credits music changes every episode.
/// </summary>
public static class EpisodeMarkers
{
    /// <summary> Shortest intro (seconds). </summary>
    public const double MinIntroSeconds = 15;

    /// <summary> Longest intro (seconds). </summary>
    public const double MaxIntroSeconds = 150;

    /// <summary> Shortest credits stretch (seconds). </summary>
    public const double MinCreditsSeconds = 15;

    /// <summary> Partners agree when their starts (and an intro's ends) are this close (seconds). </summary>
    public const double AgreeSeconds = 3;

    /// <summary> Partners that must agree. </summary>
    public const int MinAgreeing = 2;

    /// <summary> How much earlier than its matched end an intro ends (seconds). </summary>
    public const double IntroEndBias = 1;

    /// <summary> An intro found to start this close to the file's start starts at 0. </summary>
    public const double SnapToStart = 1.5;

    /// <summary>
    ///     How much later than its matched start the credits start (seconds): end-credits music often begins over the last
    ///     shot, a few seconds before the credits themselves (measured 3–4 s on anime endings).
    /// </summary>
    public const double CreditsLateBias = 3;

    /// <summary>
    ///     Detected credits this close to the end are dropped (seconds): the players' own rule (Up Next 30 s before the end)
    ///     does better than a point in the last half minute.
    /// </summary>
    public const double LateCreditsFloor = 30;

    /// <summary> The credits must run on to within this much of the end (seconds). </summary>
    public const double CreditsEndMargin = 60;

    /// <summary> Most partners an episode is compared with (the nearest episodes of its season). </summary>
    public const int MaxPartners = 10;

    /// <summary> Shortest episode analyzed (seconds). </summary>
    public const double MinDuration = 300;

    /// <summary> Seconds of the opening fingerprinted: a quarter of the episode, 5–15 min (intros come after cold opens). </summary>
    /// <param name="duration"> The episode's length. </param>
    public static double HeadSeconds(double duration) => Math.Min(duration, Math.Min(Math.Max(0.25 * duration, 300), 900));

    /// <summary> Seconds of the ending fingerprinted: a quarter of the episode, 5–10 min. </summary>
    /// <param name="duration"> The episode's length. </param>
    public static double TailSeconds(double duration) => Math.Min(duration, Math.Min(Math.Max(0.25 * duration, 300), 600));

    /// <summary>
    ///     The partners of <paramref name="episode"/> among <paramref name="season"/>: the nearest other episodes by episode
    ///     number (never another version of the same episode: two copies share their whole ending, and two such pairs could
    ///     agree on a credits point minutes early).
    /// </summary>
    /// <param name="episode"> The episode. </param>
    /// <param name="season"> Its season's fingerprinted episodes (it may be among them). </param>
    public static IReadOnlyList<EpisodePrint> PartnersOf(EpisodePrint episode, IEnumerable<EpisodePrint> season)
        => season.Where(p => p.FileId != episode.FileId && p.EpisodeId != episode.EpisodeId)
                 .OrderBy(p => episode.Index is { } i && p.Index is { } j ? Math.Abs(i - j) : int.MaxValue)
                 .ThenBy(p => p.FileId)
                 .Take(MaxPartners)
                 .ToList();

    /// <summary> The intro and credits of <paramref name="episode"/>, found with <paramref name="partners"/>. </summary>
    /// <param name="episode"> The episode. </param>
    /// <param name="partners"> Other episodes of its season (<see cref="PartnersOf"/>). </param>
    public static DetectedMarkers Detect(EpisodePrint episode, IReadOnlyList<EpisodePrint> partners)
    {
        var introRuns = new List<(double Start, double End)>();
        var creditsRuns = new List<(double Start, double End)>();
        var minIntro = (int)Math.Ceiling(MinIntroSeconds / AudioFingerprint.SecondsPerHash);
        var minCredits = (int)Math.Ceiling(MinCreditsSeconds / AudioFingerprint.SecondsPerHash);
        foreach (var partner in partners)
        {
            if (FingerprintMatch.Longest(episode.Head, partner.Head, minIntro) is { } intro && intro.Seconds <= MaxIntroSeconds)
                introRuns.Add(Span(episode.HeadFrom, intro));
            if (FingerprintMatch.Longest(episode.Tail, partner.Tail, minCredits) is { } credits)
            {
                var span = Span(episode.TailFrom, credits);
                if (episode.Duration - span.End <= CreditsEndMargin) creditsRuns.Add(span);
            }
        }

        double? introStart = null, introEnd = null;
        var best = 0;
        foreach (var run in introRuns)
        {
            var group = introRuns.Where(r => Math.Abs(r.Start - run.Start) <= AgreeSeconds && Math.Abs(r.End - run.End) <= AgreeSeconds).ToList();
            if (group.Count < MinAgreeing || group.Count <= best) continue;
            best = group.Count;
            var start = Median(group.Select(r => r.Start));
            introStart = start <= SnapToStart ? 0 : start;
            introEnd = group.Min(r => r.End) - IntroEndBias;
        }
        if (introStart is { } s && introEnd is { } e && e - s < MinIntroSeconds - IntroEndBias) introStart = introEnd = null;

        double? creditsStart = null;
        best = 0;
        foreach (var run in creditsRuns)
        {
            var group = creditsRuns.Where(r => Math.Abs(r.Start - run.Start) <= AgreeSeconds).ToList();
            if (group.Count < MinAgreeing || group.Count <= best) continue;
            best = group.Count;
            // The latest of the agreeing starts, a little later still: a credits point may come a moment late, never early.
            creditsStart = group.Max(r => r.Start) + CreditsLateBias;
        }
        if (creditsStart is { } at && episode.Duration - at < LateCreditsFloor) creditsStart = null;
        return new DetectedMarkers(introStart, introEnd, creditsStart, partners.Count);
    }

    /// <summary> The detected markers as stored with the analysis (<c>intro</c>, <c>credits</c>, <c>partners</c>, seconds rounded to 0.01). </summary>
    /// <param name="markers"> What was found. </param>
    /// <param name="into"> The analysis' other members (kept). </param>
    public static string ToJson(DetectedMarkers markers, JsonObject into)
    {
        ArgumentNullException.ThrowIfNull(markers);
        ArgumentNullException.ThrowIfNull(into);
        into["intro"] = markers.IntroStart is { } s && markers.IntroEnd is { } e ? new JsonArray(Round(s), Round(e)) : null;
        into["credits"] = markers.CreditsStart is { } c ? Round(c) : null;
        into["partners"] = markers.Partners;
        return into.ToJsonString();
    }

    /// <summary> The detected markers stored in <paramref name="json"/>, or null when none were stored (or it is not readable). </summary>
    /// <param name="json"> An analysis' parameters. </param>
    public static DetectedMarkers? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || !root.ContainsKey("partners")) return null;
            double? introStart = null, introEnd = null, credits = null;
            if (root["intro"] is JsonArray { Count: 2 } intro && intro[0]?.GetValue<double>() is { } a && intro[1]?.GetValue<double>() is { } b && b > a)
            {
                introStart = a;
                introEnd = b;
            }
            if (root["credits"] is JsonValue value && value.TryGetValue<double>(out var c)) credits = c;
            var partners = root["partners"] is JsonValue p && p.TryGetValue<int>(out var n) ? n : 0;
            return new DetectedMarkers(introStart, introEnd, credits, partners);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static (double Start, double End) Span(double from, SharedRun run)
        => (from + AudioFingerprint.SecondsOf(run.StartA), from + AudioFingerprint.SecondsOf(run.StartA + run.Length - 1));

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }

    private static double Round(double seconds) => Math.Round(seconds, 2, MidpointRounding.AwayFromZero);
}
