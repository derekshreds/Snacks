using System.Text.Json.Nodes;
using FluentAssertions;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Playback.Markers;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary> Intro and end-credits detection from shared sound: fingerprints, matching, the season rules and the session's choice. </summary>
public sealed class EpisodeMarkerTests
{
    private const double Hz = AudioFingerprint.SampleRate;

    /// <summary> <paramref name="seconds"/> of deterministic noise (a seeded generator: the same seed, the same sound). </summary>
    private static short[] Noise(int seed, double seconds)
    {
        var random = new Random(seed);
        var samples = new short[(int)(seconds * Hz)];
        for (var i = 0; i < samples.Length; i++) samples[i] = (short)random.Next(-8000, 8000);
        return samples;
    }

    private static short[] Concat(params short[][] parts) => parts.SelectMany(p => p).ToArray();

    [Fact]
    public void A_sound_found_again_at_another_time_is_one_shared_stretch_and_different_sounds_share_none()
    {
        var theme = Noise(42, 30);
        var a = AudioFingerprint.Compute(Concat(Noise(1, 20), theme, Noise(2, 40)));
        var b = AudioFingerprint.Compute(Concat(Noise(3, 55), theme, Noise(4, 10)));
        var minimum = (int)(15 / AudioFingerprint.SecondsPerHash);

        var run = FingerprintMatch.Longest(a, b, minimum);
        run.Should().NotBeNull();
        AudioFingerprint.SecondsOf(run!.Value.StartA).Should().BeApproximately(20, 0.6);
        AudioFingerprint.SecondsOf(run.Value.StartB).Should().BeApproximately(55, 0.6);
        run.Value.Seconds.Should().BeApproximately(30, 1);

        FingerprintMatch.Longest(AudioFingerprint.Compute(Noise(5, 60)), AudioFingerprint.Compute(Noise(6, 60)), minimum).Should().BeNull();
        AudioFingerprint.Compute(Noise(7, 0.2)).Should().BeEmpty("too little sound for two frames");
    }

    [Fact]
    public void A_shared_stretch_survives_a_quieter_copy_and_short_gaps()
    {
        var theme = Noise(42, 30);
        var quieter = theme.Select(s => (short)(s / 3)).ToArray();
        // A second of speech-like noise over the middle of one copy.
        var spoken = (short[])theme.Clone();
        var over = Noise(9, 1);
        for (var i = 0; i < over.Length; i++) spoken[(int)(14 * Hz) + i] = over[i];
        var run = FingerprintMatch.Longest(AudioFingerprint.Compute(quieter), AudioFingerprint.Compute(spoken), (int)(15 / AudioFingerprint.SecondsPerHash));
        run.Should().NotBeNull();
        run!.Value.Seconds.Should().BeGreaterThan(28);
    }

    /// <summary> Hashes: <paramref name="count"/> random ones (a seed each), with <paramref name="shared"/> copied in at <paramref name="at"/>. </summary>
    private static uint[] Hashes(int seed, int count, params (int At, uint[] Shared)[] shared)
    {
        var random = new Random(seed);
        var hashes = new uint[count];
        for (var i = 0; i < count; i++) hashes[i] = (uint)random.NextInt64(0, uint.MaxValue);
        foreach (var (at, block) in shared) Array.Copy(block, 0, hashes, at, block.Length);
        return hashes;
    }

    private static uint[] Block(int seed, double seconds) => Hashes(seed, (int)(seconds / AudioFingerprint.SecondsPerHash));

    private static int At(double seconds) => (int)Math.Round(seconds / AudioFingerprint.SecondsPerHash) - 1;

    /// <summary> An episode of 600 s: its head (0–300 s) with the theme at <paramref name="themeAt"/>, its tail (300–600 s) with the credits block ending at the end. </summary>
    private static EpisodePrint Episode(int id, uint[] theme, double themeAt, uint[]? credits = null, int? episodeId = null, double creditsEndGap = 0)
    {
        var head = Hashes(id * 10, 3000, (At(themeAt), theme));
        var tail = credits == null ? Hashes(id * 10 + 1, 3000)
            : Hashes(id * 10 + 1, 3000, (3000 - credits.Length - (int)(creditsEndGap / AudioFingerprint.SecondsPerHash), credits));
        return new EpisodePrint(id, episodeId ?? id, id, 600, 0, head, 300, tail);
    }

    [Fact]
    public void The_intro_is_where_two_partners_agree_ended_a_moment_early_and_the_credits_a_moment_late()
    {
        var theme = Block(100, 40);
        var credits = Block(200, 50);
        var season = new[] { Episode(1, theme, 70, credits), Episode(2, theme, 20, credits), Episode(3, theme, 130, credits) };
        var markers = EpisodeMarkers.Detect(season[0], EpisodeMarkers.PartnersOf(season[0], season));

        markers.Partners.Should().Be(2);
        markers.IntroStart.Should().BeApproximately(70, 0.2);
        markers.IntroEnd.Should().BeApproximately(70 + 40 - EpisodeMarkers.IntroEndBias, 0.3);
        markers.CreditsStart.Should().BeApproximately(550 + EpisodeMarkers.CreditsLateBias, 0.3);
    }

    [Fact]
    public void One_partner_alone_is_not_enough_and_an_intro_too_long_or_credits_far_from_the_end_are_none()
    {
        var theme = Block(100, 40);
        var credits = Block(200, 50);
        var pair = new[] { Episode(1, theme, 70, credits), Episode(2, theme, 20, credits) };
        var alone = EpisodeMarkers.Detect(pair[0], EpisodeMarkers.PartnersOf(pair[0], pair));
        alone.IntroStart.Should().BeNull("one partner cannot be agreed with");
        alone.CreditsStart.Should().BeNull();

        var long_ = Block(101, 180);
        var longSeason = new[] { Episode(1, long_, 10), Episode(2, long_, 30), Episode(3, long_, 50) };
        EpisodeMarkers.Detect(longSeason[0], EpisodeMarkers.PartnersOf(longSeason[0], longSeason)).IntroStart.Should().BeNull("three minutes is not an intro");

        // Shared music that stops two minutes before the end is not the credits (an ending cut short is worse than none).
        var early = new[] { Episode(1, theme, 70, credits, creditsEndGap: 120), Episode(2, theme, 20, credits, creditsEndGap: 120), Episode(3, theme, 130, credits, creditsEndGap: 120) };
        EpisodeMarkers.Detect(early[0], EpisodeMarkers.PartnersOf(early[0], early)).CreditsStart.Should().BeNull();
    }

    [Fact]
    public void Another_version_of_the_same_episode_is_never_a_partner()
    {
        // Episode 1 in three versions: they share their whole ending, and would agree on credits from the tail's start.
        var tail = Block(300, 290);
        EpisodePrint Version(int file) => new(file, 7, 1, 600, 0, Hashes(file, 3000), 300, Hashes(file + 50, 3000, (3000 - tail.Length, tail)));
        var season = new[] { Version(1), Version(2), Version(3) };
        EpisodeMarkers.PartnersOf(season[0], season).Should().BeEmpty();
        EpisodeMarkers.Detect(season[0], EpisodeMarkers.PartnersOf(season[0], season)).CreditsStart.Should().BeNull();
    }

    [Fact]
    public void Partners_are_the_nearest_episodes_and_at_most_ten()
    {
        var season = Enumerable.Range(1, 30).Select(i => new EpisodePrint(i, i, i, 600, 0, [], 300, [])).ToList();
        var partners = EpisodeMarkers.PartnersOf(season[14], season);
        partners.Should().HaveCount(EpisodeMarkers.MaxPartners);
        partners.Select(p => p.Index!.Value).Should().OnlyContain(i => Math.Abs(i - 15) <= 5);
    }

    [Fact]
    public void Windows_are_a_quarter_of_the_episode_within_their_bounds()
    {
        EpisodeMarkers.HeadSeconds(2400).Should().Be(600);
        EpisodeMarkers.HeadSeconds(5000).Should().Be(900);
        EpisodeMarkers.HeadSeconds(1300).Should().Be(325);
        EpisodeMarkers.HeadSeconds(800).Should().Be(300);
        EpisodeMarkers.TailSeconds(5000).Should().Be(600);
        EpisodeMarkers.TailSeconds(1300).Should().Be(325);
    }

    [Fact]
    public void Markers_are_stored_with_the_analysis_and_read_back()
    {
        var json = EpisodeMarkers.ToJson(new DetectedMarkers(12.344, 70.5, 1320.256, 6), new JsonObject { ["v"] = 1, ["start"] = 0.5 });
        JsonNode.Parse(json)!["v"]!.GetValue<int>().Should().Be(1, "the analysis' own members are kept");
        EpisodeMarkers.FromJson(json).Should().Be(new DetectedMarkers(12.34, 70.5, 1320.26, 6));
        EpisodeMarkers.FromJson(EpisodeMarkers.ToJson(DetectedMarkers.None, new JsonObject())).Should().Be(DetectedMarkers.None);
        EpisodeMarkers.FromJson("""{"v":1}""").Should().BeNull("not matched yet");
        EpisodeMarkers.FromJson("{nope").Should().BeNull();
        EpisodeMarkers.FromJson(null).Should().BeNull();
    }

    [Fact]
    public void A_session_takes_an_Opening_chapter_then_the_detected_intro_then_an_Intro_chapter_and_credits_chapters_first()
    {
        var detected = new DetectedMarkers(100, 130, 1300, 5);
        var cold = new ChapterView(0, 109, "Intro");
        var opening = new ChapterView(109, 199, "Opening");
        var credits = new ChapterView(1325, 1420, "Ending");

        PlaybackSessionService.Markers([cold, opening, credits], detected).Should().Be(new MarkersView(109, 199, 1325), "chapters named Opening and Ending are exact");
        PlaybackSessionService.Markers([cold], detected).Should().Be(new MarkersView(100, 130, 1300), "two episodes agreeing beat a chapter called Intro");
        PlaybackSessionService.Markers([cold, opening]).Should().Be(new MarkersView(109, 199, null), "an Opening chapter beats an Intro one before it");
        PlaybackSessionService.Markers([cold]).Should().Be(new MarkersView(0, 109, null));
        PlaybackSessionService.Markers([], detected, shift: 2.5).Should().Be(new MarkersView(97.5, 127.5, 1297.5), "on the playback's timeline");
        PlaybackSessionService.Markers([], new DetectedMarkers(null, null, null, 3)).Should().Be(new MarkersView(null, null, null));
    }
}
