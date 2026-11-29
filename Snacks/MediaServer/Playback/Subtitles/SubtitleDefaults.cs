using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Probing;

namespace Snacks.MediaServer.Playback.Subtitles;

/// <summary>
///     The server's default subtitle choice for a new session (<c>subtitleId: null</c>), from the profile's
///     preferences (<c>/me/preferences</c>: <c>subtitleLanguage</c>, else <c>audioLanguage</c>; <c>subtitleMode</c>
///     <c>foreign</c> | <c>always</c> | <c>forced</c> | <c>never</c>) and the language of the audio track that plays.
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
    /// <remarks>
    ///     <list type="bullet">
    ///         <item><c>never</c>: none.</item>
    ///         <item><c>always</c>: a full track in the wanted language (else the track flagged default).</item>
    ///         <item><c>foreign</c> (default): when the audio is not in the wanted language, a full track in the wanted
    ///               language; otherwise only a forced track (translations of foreign-language parts).</item>
    ///         <item><c>forced</c>: only a forced track in the wanted (else the audio's) language.</item>
    ///     </list>
    ///     Ties: text before image, then tracks flagged default, then not hearing-impaired, then listing order.
    /// </remarks>
    public static string? Choose(IReadOnlyList<StoredSubtitleStream> tracks, string? audioLanguage, string? preferredSubtitleLanguage,
                                 string? preferredAudioLanguage, string? mode, bool allowImageBased = false, Func<StoredSubtitleStream, bool>? burnable = null)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        var candidates = tracks.Where(t => t.ImageBased ? allowImageBased || burnable?.Invoke(t) == true : VttService.IsConvertible(t)).ToList();
        if (candidates.Count == 0 || mode == "never") return null;

        var wanted = Language(preferredSubtitleLanguage) ?? Language(preferredAudioLanguage);
        var audio  = Language(audioLanguage);
        switch (mode)
        {
            case "always":
                return Best(candidates, wanted, forced: false)?.Id
                    ?? (wanted == null ? candidates.Where(t => t.Default && !t.Forced).Select(t => t.Id).FirstOrDefault() : null)
                    ?? Best(candidates, wanted, forced: true)?.Id;
            case "forced":
                return Best(candidates, wanted ?? audio, forced: true)?.Id ?? (wanted != null && audio != null ? Best(candidates, audio, forced: true)?.Id : null);
            default: // "foreign"
                if (wanted != null && audio != null && audio != wanted)
                    return Best(candidates, wanted, forced: false)?.Id ?? Best(candidates, wanted, forced: true)?.Id;
                return Best(candidates, wanted ?? audio, forced: true)?.Id;
        }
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
