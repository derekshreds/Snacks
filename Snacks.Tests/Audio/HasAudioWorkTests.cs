using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Audio;

/// <summary>
///     Mux-pass eligibility: <see cref="TranscodingService.HasAudioWork"/> returns false only when
///     the planner would emit nothing but copies of every kept source. These tests drive the
///     edge cases that decide between "skip the encode and remux" and "do the encode."
/// </summary>
public sealed class HasAudioWorkTests
{
    private static AudioStreamSummary Sum(string codec, int channels, string lang = "eng", string? title = null) =>
        new() { CodecName = codec, Channels = channels, Language = lang, Title = title };


    // ---------------------------------------------------------------------
    //  Empty inputs.
    // ---------------------------------------------------------------------

    [Fact]
    public void No_audio_streams_returns_false()
    {
        var opts = new EncoderOptions { PreserveOriginalAudio = true, AudioOutputs = new() };
        TranscodingService.HasAudioWork(opts, Array.Empty<AudioStreamSummary>()).Should().BeFalse();
    }


    // ---------------------------------------------------------------------
    //  Language filter.
    // ---------------------------------------------------------------------

    [Fact]
    public void Language_filter_dropping_a_track_counts_as_work()
    {
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = true,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "en" },
        };
        var streams = new[] { Sum("ac3", 6, "eng"), Sum("ac3", 6, "fre") };

        TranscodingService.HasAudioWork(opts, streams).Should().BeTrue();
    }


    [Fact]
    public void Language_filter_keeping_every_track_does_not_count_as_work()
    {
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = true,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "en", "fr" },
        };
        var streams = new[] { Sum("ac3", 6, "eng"), Sum("ac3", 6, "fre") };

        TranscodingService.HasAudioWork(opts, streams).Should().BeFalse();
    }


    // ---------------------------------------------------------------------
    //  Undetermined chip — the gate must agree with the planner's claims.
    // ---------------------------------------------------------------------

    [Fact]
    public void Und_chip_keeping_an_untagged_track_is_not_work()
    {
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = true,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "en", "und" },
        };
        var streams = new[] { Sum("ac3", 6, "eng"), Sum("aac", 2, lang: null!) };

        TranscodingService.HasAudioWork(opts, streams).Should().BeFalse();
    }


    [Fact]
    public void Untagged_track_without_und_chip_still_counts_as_drop_work()
    {
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = true,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "en" },
        };
        var streams = new[] { Sum("ac3", 6, "eng"), Sum("aac", 2, lang: null!) };

        TranscodingService.HasAudioWork(opts, streams).Should().BeTrue();
    }


    [Fact]
    public void Und_chip_position_change_counts_as_reorder_work()
    {
        var streams = new[] { Sum("ac3", 6, "eng"), Sum("aac", 2, "und") };

        var undFirst = new EncoderOptions
        {
            PreserveOriginalAudio = true,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "und", "en" },
        };
        var enFirst = new EncoderOptions
        {
            PreserveOriginalAudio = true,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "en", "und" },
        };

        // File order is [eng, und]: chip order [und, en] must re-mux, [en, und] is a no-op.
        TranscodingService.HasAudioWork(undFirst, streams).Should().BeTrue();
        TranscodingService.HasAudioWork(enFirst,  streams).Should().BeFalse();
    }


    [Fact]
    public void Preserve_off_groups_undetermined_siblings_like_the_planner()
    {
        // "mul" and a missing tag both land in the und claim — one bucket with two
        // tracks, whose sibling drop is real work. Raw-tag grouping would see two
        // singletons and wrongly report no work.
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = false,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "und" },
        };
        var streams = new[] { Sum("ac3", 6, "mul"), Sum("aac", 2, lang: null!) };

        TranscodingService.HasAudioWork(opts, streams).Should().BeTrue();
    }


    // ---------------------------------------------------------------------
    //  PreserveOriginalAudio.
    // ---------------------------------------------------------------------

    [Fact]
    public void Preserve_off_with_no_extra_outputs_and_single_track_per_language_is_not_work()
    {
        // The empty-language safeguard in FfprobeService.MapAudio copies the
        // highest-channel kept track unchanged when no profiles produce output —
        // so a single-track-per-language source produces an output identical to
        // the input. Treating that as work would burn a no-op encode.
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = false,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "en" },
        };
        TranscodingService.HasAudioWork(opts, new[] { Sum("ac3", 6, "eng") }).Should().BeFalse();
    }


    // ---------------------------------------------------------------------
    //  Profile-driven re-encode detection.
    // ---------------------------------------------------------------------

    /// <summary>Rows: (profile codec, profile layout, source codec, source channels, expected work?).</summary>
    public static IEnumerable<object[]> ProfileWorkRows() => new[]
    {
        // Profile codec+channels match a source exactly → dedup-to-copy → no work.
        new object[] { "ac3",  "5.1",    "ac3", 6, false },
        new object[] { "aac",  "Stereo", "aac", 2, false },
        // Profile differs → re-encode required → work.
        new object[] { "aac",  "Stereo", "ac3", 6, true  },
        new object[] { "opus", "5.1",    "ac3", 6, true  },
        new object[] { "ac3",  "Stereo", "ac3", 6, true  },   // same codec, different channels
        // Source layout (no -ac) matches any track of that codec.
        new object[] { "aac",  "Source", "aac", 2, false },
        new object[] { "aac",  "Source", "ac3", 6, true  },
    };

    /// <summary>Rows: (source kb/s, source profile, re-encode above bitrate, AAC profiles, expected work?).</summary>
    [Theory]
    [InlineData(256L,  "LC",     false, null, false)]   // default: matching AAC copies at any bitrate
    [InlineData(256L,  "LC",     true,  null, true )]   // opt-in: known and above 128 × 1.05
    [InlineData(130L,  "LC",     true,  null, false)]
    [InlineData(null,  "LC",     true,  null, false)]   // unknown bitrate (rows stored before bitrates) copies
    [InlineData(128L,  "HE-AAC", false, "LC", true )]   // profile not in the list
    [InlineData(128L,  "LC",     false, "LC", false)]
    public void Matching_track_copy_rules_decide_work(long? sourceKbps, string profile, bool reencodeAbove, string? aacProfile, bool expected)
    {
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio             = true,
            AudioOutputs                      = new() { new AudioOutputProfile { Codec = "aac", Layout = "Stereo", BitrateKbps = 128 } },
            AudioLanguagesToKeep              = new() { "en" },
            ReencodeMatchingAudioAboveBitrate = reencodeAbove,
            CopyAacProfiles                   = aacProfile == null ? new() : new() { aacProfile },
        };
        var source = new AudioStreamSummary { CodecName = "aac", Channels = 2, Language = "eng", BitrateKbps = sourceKbps, Profile = profile };

        TranscodingService.HasAudioWork(opts, new[] { source }).Should().Be(expected);
    }

    [Fact]
    public void Audio_summaries_keep_bitrate_and_profile_from_the_probe()
    {
        var probe = new Snacks.Tests.Fixtures.ProbeBuilder().Video()
            .Audio(codec: "aac", channels: 2, profile: "LC", bitRate: 128_400)
            .Audio(codec: "aac", channels: 2, profile: "HE-AAC", bpsTag: 64_000)
            .Audio(codec: "ac3", channels: 6)
            .Build();

        var json = MuxStreamSummary.Serialize(TranscodingService.ProjectAudioSummaries(probe));
        var back = MuxStreamSummary.DeserializeAudio(json);

        back.Select(s => (s.BitrateKbps, s.Profile)).Should().Equal((128L, "LC"), (64L, "HE-AAC"), ((long?)null, (string?)null));
        MuxStreamSummary.DeserializeAudio("""[{"l":"eng","c":"aac","ch":2}]""").Single().BitrateKbps.Should().BeNull("rows stored before bitrates read as unknown");
    }

    [Fact]
    public void Matching_audio_choices_reach_workers_through_clone()
    {
        var clone = new EncoderOptions { ReencodeMatchingAudioAboveBitrate = true, CopyAacProfiles = new() { "LC" } }.Clone();

        clone.ReencodeMatchingAudioAboveBitrate.Should().BeTrue();
        clone.CopyAacProfiles.Should().Equal("LC");
        new EncoderOptions().ReencodeMatchingAudioAboveBitrate.Should().BeFalse();
        new EncoderOptions().CopyAacProfiles.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(ProfileWorkRows))]
    public void Profile_dedup_decides_work(string profileCodec, string profileLayout, string sourceCodec, int sourceChannels, bool expected)
    {
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = true,
            AudioOutputs          = new() { new AudioOutputProfile { Codec = profileCodec, Layout = profileLayout } },
            AudioLanguagesToKeep  = new() { "en" },
        };

        TranscodingService.HasAudioWork(opts, new[] { Sum(sourceCodec, sourceChannels, "eng") })
            .Should().Be(expected);
    }


    // ---------------------------------------------------------------------
    //  Commentary tracks must always be dropped — that's intended behavior
    //  baked into the planner. HasAudioWork has to agree, otherwise files
    //  with commentary tracks slip through the no-op skip gate
    //  (WouldEncodeBeNoOp returns true → file is marked Skipped → commentary
    //  stays in the source forever).
    // ---------------------------------------------------------------------

    [Fact]
    public void Commentary_track_is_audio_work_so_skip_gate_does_not_keep_it()
    {
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = true,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "en" },
        };

        var streams = new[]
        {
            Sum("ac3", 6, "eng"),
            Sum("aac", 2, "eng", title: "Director's Commentary"),
        };

        TranscodingService.HasAudioWork(opts, streams).Should().BeTrue();
    }


    /// <summary>
    ///     The commentary detector matches loosely on the substring "comm" so real-world
    ///     titles like "Comm Track" or "Filmmaker Commentary" don't slip through. Pinning
    ///     the variants we know exist in user libraries.
    /// </summary>
    [Theory]
    [InlineData("Director's Commentary")]
    [InlineData("Filmmaker Commentary")]
    [InlineData("Comm Track")]
    [InlineData("commentary")]
    [InlineData("COMMENTARY")]
    [InlineData("Cast & Crew Comm")]
    public void Commentary_detection_matches_common_title_variants(string title)
    {
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = true,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "en" },
        };

        TranscodingService.HasAudioWork(opts, new[] { Sum("aac", 2, "eng", title: title) })
            .Should().BeTrue();
    }


    [Fact]
    public void Non_commentary_tracks_with_titles_do_not_count_as_work()
    {
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = true,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new() { "en" },
        };

        // Title doesn't match "comm" → no work signal from commentary detection.
        TranscodingService.HasAudioWork(opts, new[] { Sum("ac3", 6, "eng", title: "Main Theatrical Mix") })
            .Should().BeFalse();
    }


    // ---------------------------------------------------------------------
    //  Preserve=off interaction with AudioOutputs. The historical "Preserve=off
    //  ⇒ work" rule over-reported when the planner's empty-language safeguard
    //  (FfprobeService.MapAudio) would have copied the highest-channel kept
    //  track unchanged. These tests pin the corrected behavior:
    //    • non-empty AudioOutputs ⇒ work when the plan drops, encodes or reorders a
    //      track; a plan that copies every source track in order is no work
    //    • empty AudioOutputs + 1 track per language ⇒ no work (safeguard copies)
    //    • empty AudioOutputs + multi-track per language ⇒ work (siblings dropped)
    // ---------------------------------------------------------------------

    [Fact]
    public void Preserve_off_with_audio_outputs_that_encode_is_work()
    {
        // The planner encodes the 5.1 AC3 track to stereo AAC: the output differs from the source.
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = false,
            AudioOutputs          = new() { new AudioOutputProfile { Codec = "aac", Layout = "stereo", BitrateKbps = 192 } },
            AudioLanguagesToKeep  = new(),
        };

        TranscodingService.HasAudioWork(opts, new[] { Sum("ac3", 6, "eng") }).Should().BeTrue();
    }


    [Fact]
    public void Preserve_off_empty_outputs_single_track_per_language_is_not_work()
    {
        // Empty-language safeguard in MapAudio kicks in: highest-channel kept track
        // gets copied unchanged. Output == source for this case.
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = false,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new(),
        };

        TranscodingService.HasAudioWork(opts, new[] { Sum("ac3", 6, "eng") }).Should().BeFalse();
    }


    [Fact]
    public void Preserve_off_empty_outputs_multi_track_per_language_is_work()
    {
        // 5.1 + stereo English. Safeguard picks one (5.1) and drops the other.
        // That drop is a real change → work.
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = false,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new(),
        };

        TranscodingService.HasAudioWork(opts, new[]
        {
            Sum("ac3", 6, "eng"),
            Sum("aac", 2, "eng"),
        }).Should().BeTrue();
    }


    [Fact]
    public void Preserve_off_empty_outputs_multi_languages_each_single_is_not_work()
    {
        // One French + one English: each language bucket has a single track,
        // safeguard copies both. No drops.
        var opts = new EncoderOptions
        {
            PreserveOriginalAudio = false,
            AudioOutputs          = new(),
            AudioLanguagesToKeep  = new(),
        };

        TranscodingService.HasAudioWork(opts, new[]
        {
            Sum("ac3", 6, "eng"),
            Sum("ac3", 6, "fre"),
        }).Should().BeFalse();
    }


    // ---------------------------------------------------------------------
    //  Preserve=off + outputs: work only when the planned audio differs from
    //  the source's. A plan that copies every track in order is no work, so
    //  Hybrid / MuxOnly / Process Item don't queue a copy-only remux.
    // ---------------------------------------------------------------------

    private static EncoderOptions AacStereoOnly(params string[] keep) => new()
    {
        PreserveOriginalAudio = false,
        AudioOutputs          = new() { new AudioOutputProfile { Codec = "aac", Layout = "Stereo", BitrateKbps = 128 } },
        AudioLanguagesToKeep  = keep.ToList(),
    };

    [Fact]
    public void A_plan_that_copies_every_track_unchanged_is_not_work()
    {
        TranscodingService.HasAudioWork(AacStereoOnly("en"), new[] { Sum("aac", 2, "eng") }).Should().BeFalse();
        TranscodingService.HasAudioWork(AacStereoOnly("en", "fr"), new[] { Sum("aac", 2, "eng"), Sum("aac", 2, "fre") }).Should().BeFalse();
        TranscodingService.HasAudioWork(AacStereoOnly(), new[] { Sum("aac", 2, "eng") }).Should().BeFalse();
    }

    [Fact]
    public void A_dropped_commentary_track_is_work()
    {
        TranscodingService.HasAudioWork(AacStereoOnly("en"), new[] { Sum("aac", 2, "eng"), Sum("aac", 2, "eng", title: "Director's Commentary") })
            .Should().BeTrue();
    }

    [Fact]
    public void A_surround_track_encoded_to_stereo_is_work()
    {
        TranscodingService.HasAudioWork(AacStereoOnly("en"), new[] { Sum("ac3", 6, "eng") }).Should().BeTrue();
    }

    [Fact]
    public void A_copied_track_beside_a_dropped_or_encoded_one_is_work()
    {
        // English AAC stereo copies; the English 5.1 sibling is dropped.
        TranscodingService.HasAudioWork(AacStereoOnly("en"), new[] { Sum("aac", 2, "eng"), Sum("ac3", 6, "eng") }).Should().BeTrue();
        // English copies; French 5.1 is encoded to stereo.
        TranscodingService.HasAudioWork(AacStereoOnly("en", "fr"), new[] { Sum("aac", 2, "eng"), Sum("ac3", 6, "fre") }).Should().BeTrue();
        // A track MP4 cannot carry is encoded even though nothing else changes.
        var mp4 = AacStereoOnly("en");
        mp4.AudioOutputs[0].Codec = "opus";
        mp4.Format = "mp4";
        TranscodingService.HasAudioWork(mp4, new[] { Sum("opus", 2, "eng") }).Should().BeTrue();
    }

    [Fact]
    public void A_copy_only_audio_plan_still_lets_a_container_change_queue_a_remux()
    {
        var opts = AacStereoOnly("en");
        opts.Format       = "mp4";
        opts.EncodingMode = EncodingMode.Hybrid;
        opts.TargetBitrate = 3500;
        opts.SubtitleLanguagesToKeep = new();
        var mf = new MediaFile
        {
            FilePath     = "/lib/Movie.mkv",
            Codec        = "hevc",
            IsHevc       = true,
            Bitrate      = 3000,
            Height       = 1080,
            AudioStreams = MuxStreamSummary.Serialize(new[] { Sum("aac", 2, "eng") }),
        };

        TranscodingService.HasAudioWork(opts, new[] { Sum("aac", 2, "eng") }).Should().BeFalse();
        TranscodingService.WouldSkipUnderOptions(mf, opts, forceMux: true).Should().BeFalse("the mkv → mp4 container change is still work");
        TranscodingService.WouldSkipUnderOptions(mf, opts, forceMux: false).Should().BeTrue("nothing else to do: no copy-only remux is queued");
    }
}
