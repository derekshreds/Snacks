using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Probing;

namespace Snacks.MediaServer.Playback.Subtitles;

/// <summary>
///     The server's default subtitle choice for a new session (<c>subtitleId: null</c>), from the profile's
///     preferences (<c>/me/preferences</c>: <c>subtitleLanguage</c>, else <c>audioLanguage</c>; <c>subtitleMode</c>
///     <c>foreign</c> | <c>always</c> | <c>forced</c> | <c>never</c>; <c>subtitleType</c> <c>regular</c> | <c>sdh</c> |
///     <c>forced</c>; <c>autoForcedSubtitles</c>) and the language of the audio track that plays.
///     Pure. Image tracks (PGS) are candidates only when the caller can burn them in (<c>burnable</c>); a text
///     track wins a tie over an image one (it plays without a transcode).
/// </summary>
public static class SubtitleDefaults
{
    /// <summary> Picks a subtitle id, or <see langword="null"/> for none. </summary>
    /// <param name="tracks"> The version's subtitle tracks. </param>
    /// <param name="audioLanguage"> Language of the audio track that plays (as tagged), if known. </param>
    /// <param name="preferredSubtitleLanguage"> <c>subtitleLanguage</c> preference. </param>
    /// <param name="preferredAudioLanguage"> <c>audioLanguage</c> preference (stands in when no subtitle language is set). </param>
    /// <param name="mode"> <c>subtitleMode</c> preference (unknown values behave like <c>foreign</c>). </param>
    /// <param name="allowImageBased"> Whether every image track may be chosen (shorthand for a <paramref name="burnable"/> that accepts all). </param>
    /// <param name="burnable"> Which image tracks may be chosen: those the server can burn in; null = none (unless <paramref name="allowImageBased"/>). </param>
    /// <param name="allowForced">
    ///     <c>autoForcedSubtitles</c> preference: false keeps every forced track out of the choice (in <c>forced</c> mode, and in
    ///     <c>foreign</c> mode under audio in the wanted language, that means none).
    /// </param>
    /// <param name="type">
    ///     <c>subtitleType</c> preference: the kind of track picked first when a full track is shown — <c>regular</c> (the
    ///     default), <c>sdh</c> or <c>forced</c> — then the other kinds in the same language (regular, SDH, forced, in that
    ///     order). Unknown values behave like <c>regular</c>.
    /// </param>
    /// <remarks>
    ///     <list type="bullet">
    ///         <item><c>never</c>: none.</item>
    ///         <item><c>always</c>: a full track in the wanted language (no language wanted: the audio's).</item>
    ///         <item><c>foreign</c> (default): when the audio is not in the wanted language, a full track in the wanted
    ///               language; otherwise only a forced track (translations of foreign-language parts).</item>
    ///         <item><c>forced</c>: only a forced track in the wanted language (the audio's when no language is wanted).</item>
    ///     </list>
    ///     A full track is picked by <paramref name="type"/>: the preferred kind in the wanted language, else the other kinds
    ///     in that language. A wanted language that has no track means none: never another language in its place.
    ///     Ties: text before image, then tracks flagged default, then listing order.
    /// </remarks>
    public static string? Choose(IReadOnlyList<StoredSubtitleStream> tracks, string? audioLanguage, string? preferredSubtitleLanguage,
                                 string? preferredAudioLanguage, string? mode, bool allowImageBased = false, Func<StoredSubtitleStream, bool>? burnable = null,
                                 string? type = null, bool allowForced = true)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        var candidates = tracks.Where(t => allowForced || !t.Forced)
                               .Where(t => t.ImageBased ? allowImageBased || burnable?.Invoke(t) == true : VttService.IsConvertible(t)).ToList();
        if (candidates.Count == 0 || mode == "never") return null;

        var wanted = Language(preferredSubtitleLanguage) ?? Language(preferredAudioLanguage);
        var audio  = Language(audioLanguage);
        switch (mode)
        {
            case "always":
                // No language set ("Same as audio", "Original language"): the language of the audio that plays — never the
                // file's default track in some other language.
                return Full(candidates, wanted ?? audio, type)?.Id;
            case "forced":
                // Only in the language the viewer reads (the audio's only when they named none): never a foreign one.
                return Best(candidates, wanted ?? audio, forced: true)?.Id;
            default: // "foreign"
                if (wanted != null && audio != null && audio != wanted)
                    return Full(candidates, wanted, type)?.Id;
                return Best(candidates, wanted ?? audio, forced: true)?.Id;
        }
    }

    /// <summary> A track of the kinds in the preferred <paramref name="type"/>'s order, all in <paramref name="language"/>. </summary>
    private static StoredSubtitleStream? Full(List<StoredSubtitleStream> tracks, string? language, string? type)
    {
        if (language == null) return null;
        Func<StoredSubtitleStream, bool> regular = t => !t.Forced && !t.HearingImpaired;
        Func<StoredSubtitleStream, bool> sdh = t => !t.Forced && t.HearingImpaired;
        Func<StoredSubtitleStream, bool> forced = t => t.Forced;
        var kinds = type switch
        {
            "sdh"    => new[] { sdh, regular, forced },
            "forced" => new[] { forced, regular, sdh },
            _        => new[] { regular, sdh, forced },
        };
        foreach (var kind in kinds)
        {
            var pick = tracks.Where(t => kind(t) && Language(t.Language) == language)
                             .OrderBy(t => t.ImageBased)
                             .ThenByDescending(t => t.Default)
                             .FirstOrDefault();
            if (pick != null) return pick;
        }
        return null;
    }

    private static StoredSubtitleStream? Best(List<StoredSubtitleStream> tracks, string? language, bool forced)
    {
        if (language == null) return null;
        return tracks.Where(t => t.Forced == forced && Language(t.Language) == language)
                     .OrderBy(t => t.ImageBased)
                     .ThenByDescending(t => t.Default)
                     .ThenBy(t => t.HearingImpaired)
                     .FirstOrDefault();
    }

    /// <summary> ISO 639-2/B code of a tag's primary language (<c>en</c>, <c>eng</c>, <c>pt-BR</c> → <c>eng</c>/<c>por</c>). </summary>
    internal static string? Language(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var primary = tag.Trim().Split('-', '_')[0];
        return SubtitleLanguages.TryNormalize(primary, out var code) && code != "und" ? code : null;
    }
}
