using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.Json;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.MediaServer.Events;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary> Pure rules of the session layer: ids, markers, labels, the decider's no-index rule. </summary>
public sealed class PlaybackSessionRuleTests
{
    [Fact]
    public void Session_ids_are_ps_plus_22_base62_characters_and_only_that_shape_is_looked_up()
    {
        var ids = Enumerable.Range(0, 2000).Select(_ => PlaybackSession.NewId()).ToList();
        ids.Should().OnlyHaveUniqueItems();
        ids.Should().AllSatisfy(id =>
        {
            id.Should().MatchRegex("^ps_[A-Za-z0-9]{22}$");
            PlaybackSession.IsValidId(id).Should().BeTrue();
        });
        // Every one of the 62 symbols occurs (22 × log2 62 ≈ 131 bits per id).
        string.Concat(ids.Select(id => id[3..])).Distinct().Count().Should().Be(62);
        foreach (var bad in new[] { null, "", "ps_", "ps_short", "ps_" + new string('a', 23), "px_" + new string('a', 22), "ps_" + new string('-', 22), "ps_" + new string('a', 21) + "/" })
            PlaybackSession.IsValidId(bad).Should().BeFalse(bad);
    }

    [Theory]
    [InlineData("Intro", "Credits", true, true)]
    [InlineData("Opening", "Ending", true, true)]
    [InlineData("OP", "ED", true, true)]
    [InlineData("Intro: cold open", "End Credits", true, true)]
    [InlineData("Shopping", "Bed time", false, false)]
    [InlineData("Introspection", "Credited scene", false, false)]
    [InlineData("Chapter 1", "Chapter 9", false, false)]
    public void Markers_come_from_chapter_titles_matched_at_the_start(string first, string last, bool intro, bool credits)
    {
        var markers = PlaybackSessionService.Markers([new ChapterView(0, 30, first), new ChapterView(30, 170, "Main"), new ChapterView(170, 180, last)]);
        (markers.IntroStartSeconds != null).Should().Be(intro);
        (markers.CreditsStartSeconds != null).Should().Be(credits);
        if (intro) (markers.IntroStartSeconds, markers.IntroEndSeconds).Should().Be((0d, 30d));
        if (credits) markers.CreditsStartSeconds.Should().Be(170);
    }

    [Theory]
    [InlineData("eng", null, 2, 1, "English · Stereo")]
    [InlineData("spa", "Castellano", 6, 2, "Spanish · 5.1")]
    [InlineData(null, "Commentary", 2, 3, "Commentary · Stereo")]
    [InlineData(null, null, 8, 4, "Track 4 · 7.1")]
    [InlineData("ger", null, 1, 5, "German · Mono")]
    public void Audio_labels_name_the_language_and_layout(string? language, string? title, int channels, int index, string expected)
        => PlaybackSessionService.AudioLabel(language, title, channels, index).Should().Be(expected);

    [Fact]
    public void Without_a_keyframe_index_a_copyable_file_is_transcoded_on_a_fixed_plan()
    {
        var source = new PlaybackSource
        {
            FileId = 1, Container = "matroska", DurationSeconds = 60, Bitrate = 4_000_000, VideoCodec = "h264", VideoProfile = "High", VideoLevel = 40,
            Width = 1920, Height = 1080, BitDepth = 8, PixelFormat = "yuv420p", FrameRate = 24,
            Audio = [new Snacks.MediaServer.Library.Probing.StoredAudioStream { Index = 1, Codec = "ac3", Channels = 6, Default = true }],
        };
        var profile = DeviceProfile.Normalize(new DeviceProfileRequest
        {
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] },
        }, out _)!;
        var capabilities = new PlaybackCapabilities { H264Encoder = "libx264" };
        PlaybackDecider.Decide(source, profile, new PlaybackOptions(), capabilities).Method.Should().Be(PlaybackMethod.DirectStream);
        var noIndex = PlaybackDecider.Decide(source, profile, new PlaybackOptions { CopyRefusal = CopyRefusal.IndexPending }, capabilities);
        noIndex.Method.Should().Be(PlaybackMethod.Transcode);
        noIndex.Reason.Should().Contain("keyframe index");
        // The whole transcoded ladder (no Original: a fixed plan cannot carry a copy).
        noIndex.Variants.Select(v => v.Id).Should().Equal("1080", "720", "480");
        noIndex.Variants.Should().OnlyContain(v => v.Codec == "h264" && !v.IsOriginal);
    }

    [Fact]
    public async Task A_session_ended_frame_still_reaches_a_stream_whose_credential_check_fails_and_comes_before_auth_revoked()
    {
        var clock = new ManualTimeProvider();
        var body = new CaptureStream();
        var connection = new PlayerEventConnection(1, new PlayerPrincipal
        {
            AuthClass = PlayerAuthClass.Access, UserId = 7, DeviceId = 3, AccessTokenId = 11, Policy = PlayerViewerPolicy.Unrestricted,
        }, PlayerTokenFormat.NewAccessToken(), 8, DateTime.UtcNow);
        var revoked = PlayerEventFrames.Event(PlayerEventNames.AuthRevoked, "{\"reason\":\"profile\"}");
        var rechecks = 0;
        var pingChecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = connection.RunAsync(body, TimeSpan.FromSeconds(25), clock, (_, _) =>
        {
            if (Interlocked.Increment(ref rechecks) > 1) return Task.FromResult<string?>(revoked);
            pingChecked.TrySetResult();
            return Task.FromResult<string?>(null);
        }, TimeSpan.FromSeconds(30), CancellationToken.None);
        (await body.WaitForAsync(t => t.Length > 0, TimeSpan.FromSeconds(5))).Should().BeTrue();

        // Hold the writer inside a blocked ping write (its credential check passed), so the frames below are all taken
        // together with the re-check: otherwise a busy machine lets the writer take items.changed alone, before the
        // re-check is requested, and write it legitimately (that would make this test flaky in the full run).
        body.Block();
        clock.Advance(TimeSpan.FromSeconds(25));
        await pingChecked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        connection.Post(PlayerEventFrames.Event(PlayerEventNames.ItemsChanged, "{\"ids\":[1]}"));
        connection.Post(PlayerEventFrames.Event(PlayerEventNames.SessionEnded, "{\"sessionId\":\"ps_x\",\"reason\":\"revoked\"}"), survivesRevocation: true);
        connection.RequestRecheck();
        body.Release();

        (await run.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(PlayerEventEnd.Revoked);
        var events = body.Frames.Where(f => f.Event != null).Select(f => f.Event).ToList();
        events.Should().Equal(PlayerEventNames.SessionEnded, PlayerEventNames.AuthRevoked);
    }

    /******************************************************************
     *  The copy refusal, worded
     ******************************************************************/

    private static KeyframeIndex Index(double[] keyframes, long[]? offsets = null) => new()
    {
        FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = keyframes,
        ByteOffsets = offsets, EndByteOffset = offsets == null ? null : offsets[^1] + 1000,
    };

    [Fact]
    public void The_copy_limit_names_which_span_breaks_it_and_by_how_much()
    {
        // Keyframes inside the file 30 s apart.
        var screen = Index([0, 30, 35, 40]);
        PlaybackSessionService.CopyLimit(SegmentPlanner.Plan(screen, 45, SegmentPlanMode.Copy), screen)
                              .Should().Be((CopyRefusal.KeyframesTooFarApart, 30.0));
        // Regular keyframes, but the timeline runs 27 s past the last one (audio on after the video, or a long last GOP).
        var tail = Index(Enumerable.Range(0, 10).Select(i => i * 2.0).ToArray());
        var tailPlan = SegmentPlanner.Plan(tail, 45, SegmentPlanMode.Copy);
        var lastStart = tailPlan.Boundaries[Enumerable.Range(0, tailPlan.Count).Last(n => tailPlan.ChunkStart[n])];
        lastStart.Should().BeOneOf([16.0, 18.0], "precondition: the last copy segment starts at one of the last keyframes");
        PlaybackSessionService.CopyLimit(tailPlan, tail).Should().Be((CopyRefusal.EndsFarPastLastKeyframe, 45 - lastStart));
        // Both: the inner span is named (it is the one a viewer would wait on).
        var both = Index([0, 25, 30]);
        PlaybackSessionService.CopyLimit(SegmentPlanner.Plan(both, 60, SegmentPlanMode.Copy), both).Refusal.Should().Be(CopyRefusal.KeyframesTooFarApart);
        // Too many bytes in 5 s.
        var heavy = Index([0, 5, 10, 15], [0, 200L << 20, 210L << 20, 220L << 20]);
        PlaybackSessionService.CopyLimit(SegmentPlanner.Plan(heavy, 20, SegmentPlanMode.Copy), heavy)
                              .Should().Be((CopyRefusal.SegmentTooLarge, (double)(200L << 20)));
        // Fits.
        var regular = Index(Enumerable.Range(0, 120).Select(i => i * 5.0).ToArray());
        PlaybackSessionService.CopyLimit(SegmentPlanner.Plan(regular, 600, SegmentPlanMode.Copy), regular).Should().Be((CopyRefusal.None, 0.0));
    }

    // The packet scan's audio tally gives a copied track without a stream bitrate its measured rate.
    [Fact]
    public void A_copied_audio_track_without_a_stream_bitrate_takes_its_scans_rate_with_the_framing()
    {
        var source = DeciderTestSupport.H264(640, 360, 300_000) with
        {
            Audio = [new StoredAudioStream { Index = 1, Codec = "aac", Profile = "LC", Channels = 2, Default = true },
                     new StoredAudioStream { Index = 2, Codec = "aac", Profile = "LC", Channels = 2, Bitrate = 128_000 },
                     new StoredAudioStream { Index = 3, Codec = "ac3", Channels = 6 }],
        };
        PlaybackSessionService.UnratedCopiedAudio(source).Should().Equal([1], "only an AAC track without a reported rate is tallied");
        PlaybackSessionService.UnratedCopiedAudio(source with { Container = "mpegts" }).Should().BeNull("MPEG-TS audio is encoded, never copied");

        // 12 s of 64 kb/s AAC at 48 kHz: 96 000 bytes in 563 packets.
        var index = new KeyframeIndex { Keyframes = [0], AudioStreams = new() { [1] = new AudioStreamTally(96_000, 563, 12.0), [3] = new AudioStreamTally(999_000, 375, 12.0) } };
        var measured = PlaybackSessionService.WithMeasuredAudio(source, index)!;
        var rate = measured.Audio.Single(a => a.Index == 1).Bitrate!.Value;
        rate.Should().BeInRange(64_000 + 563 * 16 * 8 / 12, 64_000 + 563 * 16 * 8 / 12 + 3 * 1024 * 8 / 12 + 1, "the bytes, 16 framing bytes a packet and 1 KB a segment");
        measured.Audio.Single(a => a.Index == 2).Bitrate.Should().Be(128_000, "a reported rate is kept");
        measured.Audio.Single(a => a.Index == 3).Bitrate.Should().BeGreaterThan(999_000 * 8 / 12, "any tallied track without a rate is measured (framing included)");
        PlaybackSessionService.WithMeasuredAudio(source, new KeyframeIndex { Keyframes = [0] }).Should().BeNull("nothing tallied: the 160 kb/s fallback stays");

        var copy = PlaybackDecider.Decide(measured, DeciderTestSupport.Profile(), new PlaybackOptions(), DeciderTestSupport.MacHevc);
        copy.Audio.Single(a => a.StreamIndex == 1).Spec.Should().Match<AudioRenditionSpec>(s => s.Mode == AudioRenditionMode.Copy && s.Bitrate == rate);
    }

    [Fact]
    public void Copy_segments_minutes_long_are_not_direct_streamed()
    {
        // One keyframe every 5 minutes would make 5-minute copy segments (multi-GB, beyond the MSE quota).
        static Snacks.MediaServer.Playback.Keyframes.KeyframeIndex Index(double[] keyframes, long[]? offsets = null) => new()
        {
            FileId = 1, Size = 1, Mtime = 1, Source = Snacks.MediaServer.Playback.Keyframes.KeyframeIndexSource.PacketScan, Keyframes = keyframes,
            ByteOffsets = offsets, EndByteOffset = offsets == null ? null : offsets[^1] + 1000,
        };
        var screen = Index([0, 300, 600]);
        var plan = Snacks.MediaServer.Playback.Planning.SegmentPlanner.Plan(screen, 900, Snacks.MediaServer.Playback.Planning.SegmentPlanMode.Copy);
        PlaybackSessionService.TooLongToCopy(plan, screen).Should().BeTrue();
        var regular = Index(Enumerable.Range(0, 120).Select(i => i * 5.0).ToArray());
        PlaybackSessionService.TooLongToCopy(Snacks.MediaServer.Playback.Planning.SegmentPlanner.Plan(regular, 600, Snacks.MediaServer.Playback.Planning.SegmentPlanMode.Copy), regular).Should().BeFalse();
        var heavy = Index([0, 5, 10, 15], [0, 200L << 20, 210L << 20, 220L << 20]);
        PlaybackSessionService.TooLongToCopy(Snacks.MediaServer.Playback.Planning.SegmentPlanner.Plan(heavy, 20, Snacks.MediaServer.Playback.Planning.SegmentPlanMode.Copy), heavy)
                              .Should().BeTrue("a 200 MB segment is too large to copy");
        // The fallback: fixed boundaries that seek from the keyframe at or before each one.
        var fixedPlan = Snacks.MediaServer.Playback.Planning.SegmentPlanner.Plan(screen, 900, Snacks.MediaServer.Playback.Planning.SegmentPlanMode.Fixed);
        fixedPlan.SeekFrom.Should().NotBeNull();
        fixedPlan.SeekFrom![fixedPlan.SegmentAt(450)].Should().Be(300);
    }

    [Fact]
    public void A_slow_encode_gets_a_stall_allowance_scaled_to_its_segments()
    {
        // A fixed 30 s would kill a 10 s segment encoding at 0.3× realtime on every try.
        var options = new Snacks.MediaServer.Playback.Engine.PlaybackEngineOptions();
        options.StallTimeoutFor(4, null).Should().Be(30);
        options.StallTimeoutFor(10, 0.3).Should().BeApproximately(100, 0.001);
        options.StallTimeoutFor(10, 0.02).Should().Be(options.MaxStallTimeout.TotalSeconds, "capped");
    }

    private const string Pin = "4826";

    /******************************************************************
     *  The rule (no host): every change kind × where the session is
     ******************************************************************/

    /// <summary> A change as <c>PlayerRevocations</c> publishes it. </summary>
    private static PlayerCredentialChange UserChanged(int user, int[] devices, PlayerCredentialCause cause, bool signedOut, bool? hasPin, bool householdEnded = false)
        => new(PlayerCredentialChangeKind.UserChanged, user, null, devices)
        {
            Cause = cause, DevicesSignedOut = signedOut, HasPin = hasPin, HouseholdUseEnded = householdEnded,
        };

    [Fact]
    public void Every_credential_change_that_ends_a_session_says_whether_the_sessions_token_went_with_it()
    {
        // The mapping itself, per change kind — the session's own profile, another profile on a reset or revoked
        // device, a device's other profiles at a switch; never a session the change does not concern.
        PlaybackSession Session(int user, int device) => PlaybackLeaseEdgeTests.SessionFor(user, device);
        var own = Session(1, 10);
        var otherOnDevice = Session(2, 10);
        var elsewhere = Session(3, 30);
        var bump = new PlayerCredentialChange(PlayerCredentialChangeKind.UserChanged, 1, null, [10]) { Cause = PlayerCredentialCause.Access, DevicesSignedOut = false };
        PlaybackSessionManager.TokenRevokedBy(bump, own).Should().BeTrue("the profile's version moved");
        PlaybackSessionManager.TokenRevokedBy(bump, otherOnDevice).Should().BeTrue("its device's tokens were reset");
        PlaybackSessionManager.TokenRevokedBy(bump, elsewhere).Should().BeFalse("not concerned");
        var bare = new PlayerCredentialChange(PlayerCredentialChangeKind.UserChanged, 1, null, []) { Cause = PlayerCredentialCause.Access };
        PlaybackSessionManager.TokenRevokedBy(bare, otherOnDevice).Should().BeFalse("no device of it was reset: another profile's token stands");
        var device = new PlayerCredentialChange(PlayerCredentialChangeKind.DeviceRevoked, 1, 10, [10]);
        PlaybackSessionManager.TokenRevokedBy(device, otherOnDevice).Should().BeTrue("every token minted on the revoked device");
        PlaybackSessionManager.TokenRevokedBy(device, elsewhere).Should().BeFalse();
        var switched = new PlayerCredentialChange(PlayerCredentialChangeKind.DeviceProfileSwitched, 1, 10, [10]) { Cause = PlayerCredentialCause.Access, DevicesSignedOut = false };
        PlaybackSessionManager.TokenRevokedBy(switched, otherOnDevice).Should().BeTrue("the switch deleted the device's tokens for the profiles it left");
        PlaybackSessionManager.TokenRevokedBy(switched, own).Should().BeFalse("the profile switched to keeps its token");
        PlaybackSessionManager.TokenRevokedBy(new PlayerCredentialChange(PlayerCredentialChangeKind.UserDeleted, 3, null, [30]), elsewhere).Should().BeTrue();
    }

    [Fact]
    public void Pin_required_is_said_only_for_a_change_to_the_sessions_own_profile()
    {
        PlaybackSession Session(int user, int device) => PlaybackLeaseEdgeTests.SessionFor(user, device);
        var own = Session(1, 10);
        var otherOnDevice = Session(2, 10);
        // The PIN change as PlayerAdminService publishes it — MutateAsync(revokeDevices: false): no device in it, none signed out. (A change
        // that lists device 10 with DevicesSignedOut left at its default, true, signs the session's own device out, where no PIN can help
        // any more — that one says nothing of the PIN; see the last line.)
        var pinSet = new PlayerCredentialChange(PlayerCredentialChangeKind.UserChanged, 1, null, []) { Cause = PlayerCredentialCause.Access, DevicesSignedOut = false, HasPin = true };
        PlaybackSessionManager.PinRequiredBy(pinSet, own).Should().BeTrue("the profile has a PIN now");
        PlaybackSessionManager.PinRequiredBy(pinSet, otherOnDevice).Should().BeNull("another profile's PIN did not change");
        var pinRemoved = pinSet with { HasPin = false };
        PlaybackSessionManager.PinRequiredBy(pinRemoved, own).Should().BeFalse("no PIN now: a silent sign-in");
        var signedOutOwn = new PlayerCredentialChange(PlayerCredentialChangeKind.UserChanged, 1, null, [10]) { Cause = PlayerCredentialCause.Access, HasPin = true };
        PlaybackSessionManager.PinRequiredBy(signedOutOwn, own).Should().BeNull("the session's device was signed out — signedOut says so, not a PIN");
        PlaybackSessionManager.SignedOutBy(signedOutOwn, own).Should().Be(PlaybackSessionManager.SignedOutDevice);
        PlaybackSessionManager.PinRequiredBy(new PlayerCredentialChange(PlayerCredentialChangeKind.DeviceRevoked, 1, 10, [10]), own).Should().BeNull();
        PlaybackSessionManager.PinRequiredBy(new PlayerCredentialChange(PlayerCredentialChangeKind.DeviceProfileSwitched, 2, 10, [10]), own).Should().BeNull();
        PlaybackSessionManager.PinRequiredBy(new PlayerCredentialChange(PlayerCredentialChangeKind.UserDeleted, 1, null, [10]), own).Should().BeNull();
    }

    // The scan wait's default is tested by its behaviour in PlaybackSessionApiTests
    // (A_first_direct_stream_play_does_not_wait_for_a_video_scan_it_predicts_takes_2_s_and_plans_from_the_container).

    /******************************************************************
     *  Culture-invariant stamps
     ******************************************************************/

    [Theory]
    [InlineData("fi-FI")]
    [InlineData("th-TH")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public void Wire_stamps_are_the_same_text_under_any_culture(string name)
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new UtcDateTimeConverter());
        options.Converters.Add(new NullableUtcDateTimeConverter());
        var instant = new DateTime(2026, 11, 8, 12, 34, 56, 789, DateTimeKind.Utc);
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
            JsonSerializer.Serialize(instant, options).Should().Be("\"2026-11-08T12:34:56.789Z\"", name);
            JsonSerializer.Serialize<DateTime?>(instant, options).Should().Be("\"2026-11-08T12:34:56.789Z\"", name);
            JsonSerializer.Deserialize<DateTime>("\"2026-11-08T12:34:56.789Z\"", options).Should().Be(instant, $"{name}: what it writes it reads");
            UtcDateTimeConverter.Format(DateTime.SpecifyKind(instant, DateTimeKind.Unspecified)).Should().Be("2026-11-08T12:34:56.789Z", "an unspecified kind is UTC");
            JsonSerializer.Serialize(new Snacks.MediaServer.Api.Playback.ProgressView(instant, instant, true, instant), PlayerJson.Options)
                .Should().Be("{\"expiresAt\":\"2026-11-08T12:34:56.789Z\",\"serverTime\":\"2026-11-08T12:34:56.789Z\",\"stored\":true,\"lastPlayedAt\":\"2026-11-08T12:34:56.789Z\"}", name);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Every_credential_end_says_signedOut_exactly_when_no_token_can_be_minted_on_the_sessions_device()
    {
        // K = profile 1, its own device 10; P's household device 20; Q = household profile 2. The changes are shaped as the admin service
        // publishes them: PIN and limits (MutateAsync / UpdateAsync: no device, not signed out), password and sign out everywhere
        // (MutateAsync revokeDevices: its own live devices, signed out), disable (UpdateAsync: its own devices signed out, household use
        // ended), the household flag removed (UpdateAsync: its own devices reset, household use ended), delete, a device's sign-out, a switch.
        PlaybackSession Session(int user, int device) => PlaybackLeaseEdgeTests.SessionFor(user, device);
        var kOwn = Session(1, 10);
        var kBorrowed = Session(1, 20);
        var qOnK = Session(2, 10);
        var elsewhere = Session(3, 30);

        var rows = new (string Label, PlayerCredentialChange Change, PlaybackSession Session, string? SignedOut, bool? Pin)[]
        {
            ("PIN set, own device", UserChanged(1, [], PlayerCredentialCause.Access, false, true), kOwn, null, true),
            ("PIN set, household device", UserChanged(1, [], PlayerCredentialCause.Access, false, true), kBorrowed, null, true),
            ("PIN removed", UserChanged(1, [], PlayerCredentialCause.Access, false, false), kOwn, null, false),
            ("limits, PIN profile", UserChanged(1, [], PlayerCredentialCause.Access, false, true), kOwn, null, true),
            ("household flag removed, own device", UserChanged(1, [10], PlayerCredentialCause.Access, false, false, householdEnded: true), kOwn, null, false),
            ("household flag removed, on P's device", UserChanged(1, [10], PlayerCredentialCause.Access, false, true, householdEnded: true), kBorrowed, PlaybackSessionManager.SignedOutProfile, null),
            ("household flag removed, Q on K's device", UserChanged(1, [10], PlayerCredentialCause.Access, false, true, householdEnded: true), qOnK, PlaybackSessionManager.SignedOutProfile, null),
            ("household flag added, own device", UserChanged(1, [10], PlayerCredentialCause.Access, false, true), kOwn, null, true),
            ("household flag added, Q on K's device", UserChanged(1, [10], PlayerCredentialCause.Access, false, true), qOnK, null, null),
            ("disabled, own device", UserChanged(1, [10], PlayerCredentialCause.Access, true, true, householdEnded: true), kOwn, PlaybackSessionManager.SignedOutDevice, null),
            ("disabled, on P's device", UserChanged(1, [10], PlayerCredentialCause.Access, true, true, householdEnded: true), kBorrowed, PlaybackSessionManager.SignedOutProfile, null),
            ("disabled, Q on K's device", UserChanged(1, [10], PlayerCredentialCause.Access, true, true, householdEnded: true), qOnK, PlaybackSessionManager.SignedOutDevice, null),
            ("password, own device", UserChanged(1, [10], PlayerCredentialCause.Revocation, true, true), kOwn, PlaybackSessionManager.SignedOutDevice, null),
            ("password, on P's device", UserChanged(1, [10], PlayerCredentialCause.Revocation, true, true), kBorrowed, null, true),
            ("password, Q on K's device", UserChanged(1, [10], PlayerCredentialCause.Revocation, true, true), qOnK, PlaybackSessionManager.SignedOutDevice, null),
            ("sign out everywhere, own device", UserChanged(1, [10], PlayerCredentialCause.Revocation, true, false), kOwn, PlaybackSessionManager.SignedOutDevice, null),
            ("device sign-out", new PlayerCredentialChange(PlayerCredentialChangeKind.DeviceRevoked, 1, 10, [10]), qOnK, PlaybackSessionManager.SignedOutDevice, null),
            ("device sign-out, own profile", new PlayerCredentialChange(PlayerCredentialChangeKind.DeviceRevoked, 1, 10, [10]), kOwn, PlaybackSessionManager.SignedOutDevice, null),
            ("deleted, own device", new PlayerCredentialChange(PlayerCredentialChangeKind.UserDeleted, 1, null, [10]), kOwn, PlaybackSessionManager.SignedOutDevice, null),
            ("deleted, on P's device", new PlayerCredentialChange(PlayerCredentialChangeKind.UserDeleted, 1, null, [10]), kBorrowed, PlaybackSessionManager.SignedOutProfile, null),
            ("deleted, Q on K's device", new PlayerCredentialChange(PlayerCredentialChangeKind.UserDeleted, 1, null, [10]), qOnK, PlaybackSessionManager.SignedOutDevice, null),
            ("profile switch", new PlayerCredentialChange(PlayerCredentialChangeKind.DeviceProfileSwitched, 2, 10, [10]) { Cause = PlayerCredentialCause.Access, DevicesSignedOut = false }, kOwn, null, null),
        };
        foreach (var (label, change, session, signedOut, pin) in rows)
        {
            PlaybackSessionManager.Concerns(change, session).Should().BeTrue($"{label}: the change ends this session");
            PlaybackSessionManager.TokenRevokedBy(change, session).Should().BeTrue($"{label}: tokenRevoked");
            PlaybackSessionManager.SignedOutBy(change, session).Should().Be(signedOut, $"{label}: signedOut");
            PlaybackSessionManager.PinRequiredBy(change, session).Should().Be(pin, $"{label}: pinRequired");
            if (signedOut != null) PlaybackSessionManager.PinRequiredBy(change, session).Should().BeNull($"{label}: never pinRequired beside signedOut");
        }
        // Not concerned: nothing is said (and the session does not end).
        foreach (var (label, change, _, _, _) in rows)
        {
            if (PlaybackSessionManager.Concerns(change, elsewhere)) continue;
            PlaybackSessionManager.SignedOutBy(change, elsewhere).Should().BeNull($"{label}: a session the change does not concern");
        }
    }

    [Fact]
    public void The_end_record_keeps_signedOut_only_beside_tokenRevoked_true_and_then_drops_pinRequired()
    {
        var session = PlaybackLeaseEdgeTests.SessionFor(1, 10);
        session.TryEnd(PlaybackEndReason.Revoked, tokenRevoked: true, pinRequired: true, signedOut: PlaybackSessionManager.SignedOutDevice).Should().BeTrue();
        session.EndSignedOut.Should().Be("device");
        session.EndPinRequired.Should().BeNull("no PIN can help a signed-out device");
        var kept = PlaybackLeaseEdgeTests.SessionFor(1, 10);
        kept.TryEnd(PlaybackEndReason.Revoked, tokenRevoked: false, pinRequired: true, signedOut: PlaybackSessionManager.SignedOutDevice).Should().BeTrue();
        kept.EndSignedOut.Should().BeNull("only beside tokenRevoked: true");
        kept.EndPinRequired.Should().BeNull();
    }
}

/// <summary>
///     The media server's lease table inside a running host: nothing is leased while the module is off,
///     leases are counted per path (case-folded like the file system), a wait completes the moment the last lease goes or
///     after the shorter of its bound and <c>PlaybackLeaseWaitSeconds</c>, and an exceeded wait is reported.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class PlaybackLeaseRegistryTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    [Fact]
    public async Task Leases_count_per_path_and_waits_are_signalled_or_bounded()
    {
        await using var h = await AccountsHarness.StartAsync();
        var registry = h.Services.GetRequiredService<PlaybackLeaseRegistry>();
        h.Services.GetRequiredService<IPlaybackLeaseRegistry>().Should().BeSameAs(registry);
        var path = Path.Combine(Path.GetTempPath(), "Lease Probe (2001)", "Lease Probe (2001).mkv");

        // Nothing leased: no wait at all (completes synchronously).
        registry.IsLeased(path).Should().BeFalse();
        var free = registry.WaitForReleaseAsync(path, TimeSpan.FromMinutes(5));
        free.IsCompletedSuccessfully.Should().BeTrue();
        (await free).Should().BeTrue();

        // Two leases (two sessions of one file): leased until both go; the wait ends at once when they do.
        var one = registry.Acquire(path, 100, 1);
        var two = registry.Acquire(path.ToUpperInvariant(), 100, 1);
        registry.IsLeased(path).Should().BeTrue();
        // The upper-case spelling holds its own lease either way: on Windows and macOS it is the same file (one key, two
        // leases); on Linux it is another file (two keys, one lease each).
        registry.IsLeased(path.ToUpperInvariant()).Should().BeTrue();
        registry.LeasesOf(path).Should().HaveCount(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? 2 : 1);
        registry.LeasesOf(path.ToUpperInvariant()).Should().HaveCount(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? 2 : 1);
        var watch = Stopwatch.StartNew();
        var waiting = registry.WaitForReleaseAsync(path, TimeSpan.FromMinutes(5));
        one.Dispose();
        one.Dispose();   // harmless twice
        await Task.Delay(150);
        waiting.IsCompleted.Should().Be(!(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()));
        two.Dispose();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        registry.IsLeased(path).Should().BeFalse();

        // A lease that stays: the wait gives up after the caller's bound (shorter than the setting), reports it, and then
        // gives the readers a short grace to let go (here they never do).
        var overridden = new List<string>();
        registry.Overridden += overridden.Add;
        registry.OverrideGrace = TimeSpan.FromMilliseconds(200);
        using (registry.Acquire(path, 100, 1))
        {
            watch.Restart();
            (await registry.WaitForReleaseAsync(path, TimeSpan.FromMilliseconds(300))).Should().BeFalse();
            watch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(480)).And.BeLessThan(TimeSpan.FromSeconds(3));
            overridden.Should().Equal(PlaybackLeaseRegistry.KeyOf(path));

            // The media server turned off: nothing counts as leased, nobody waits.
            await h.SetEnabledAsync(false);
            registry.IsLeased(path).Should().BeFalse();
            (await registry.WaitForReleaseAsync(path, TimeSpan.FromMinutes(5)).WaitAsync(TimeSpan.FromSeconds(1))).Should().BeTrue();
        }
    }

    [FfmpegFact]
    public async Task Turning_the_module_off_stops_index_builds_and_subtitle_conversions()
    {
        // Packet scans and WebVTT conversions must not keep running after the module is turned off.
        if (OperatingSystem.IsWindows()) return;
        var bin = media.NewDirectory("slow-tools");
        foreach (var tool in new[] { "ffprobe", "ffmpeg" })
        {
            var script = Path.Combine(bin, tool);
            await File.WriteAllTextAsync(script, "#!/bin/sh\nexec sleep 30\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var metadata = media.NewDirectory("off-metadata");
        await using var h = await AccountsHarness.StartAsync(services: s =>
        {
            s.AddSingleton(new Snacks.MediaServer.Playback.Keyframes.KeyframeIndexOptions { MetadataPathOverride = metadata });
            s.AddSingleton(new Snacks.MediaServer.Playback.Subtitles.VttOptions { MetadataPathOverride = metadata });
            new TestPlaybackBinaries { Ffprobe = Path.Combine(bin, "ffprobe") }.For<Snacks.MediaServer.Playback.Keyframes.KeyframeIndexService>(s);
            new TestPlaybackBinaries { Ffmpeg = Path.Combine(bin, "ffmpeg") }.For<Snacks.MediaServer.Playback.Subtitles.VttService>(s);
        });
        var keyframes = h.Services.GetRequiredService<Snacks.MediaServer.Playback.Keyframes.KeyframeIndexService>();
        var vtt = h.Services.GetRequiredService<Snacks.MediaServer.Playback.Subtitles.VttService>();
        var path = media.Get("hevc-opengop.mkv");
        var info = new FileInfo(path);
        var version = new Snacks.MediaServer.Playback.Keyframes.SourceVersion(41, info.Length, info.LastWriteTimeUtc.Ticks);
        var build = keyframes.GetAsync(new Snacks.MediaServer.Playback.Keyframes.KeyframeSource(version, path, "matroska", "hevc"), CancellationToken.None);
        var file = new Snacks.MediaServer.Data.LibraryFile { Id = 41, Path = path, Directory = Path.GetDirectoryName(path)!, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks,
                                                            SubtitleStreamsJson = "[{\"id\":\"e9\",\"source\":\"embedded\",\"index\":9,\"codec\":\"subrip\"}]" };
        var track = new Snacks.MediaServer.Library.Probing.StoredSubtitleStream { Id = "e9", Source = "embedded", Index = 9, Codec = "subrip" };
        var conversion = vtt.GetPathAsync(file, track, CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => keyframes.BuildsInFlight == 1 && vtt.Running == 1, "a build and a conversion run");

        await h.SetEnabledAsync(false);
        await EngineTestSupport.WaitUntilAsync(() => keyframes.BuildsInFlight == 0 && vtt.Running == 0 && vtt.InFlight == 0, "both stopped with the module");
        await FluentActions.Awaiting(() => build).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => conversion).Should().ThrowAsync<Exception>();
    }

    [FfmpegFact]
    public async Task Each_background_reader_holds_one_revocable_lease_only_while_its_process_runs()
    {
        // The packet scan, the open-GOP head probe and subtitle extraction read files outside any session. Each takes a reader
        // lease (revoked when the transcoder starts waiting to replace the file) for exactly as long as its process runs —
        // asserted per reader, not only as a count of leases held together.
        if (OperatingSystem.IsWindows()) return;
        var ffprobe = media.Tool("reader-tools", "ffprobe", "exec sleep 30");
        var ffmpeg  = media.Tool("reader-tools-ffmpeg", "ffmpeg", "exec sleep 30");
        var metadata = media.NewDirectory("reader-metadata");
        await using var h = await AccountsHarness.StartAsync(services: s =>
        {
            s.AddSingleton(new KeyframeIndexOptions { MetadataPathOverride = metadata });
            s.AddSingleton(new VttOptions { MetadataPathOverride = metadata });
            new TestPlaybackBinaries { Ffprobe = ffprobe }.For<KeyframeIndexService>(s);
            new TestPlaybackBinaries { Ffmpeg = ffmpeg }.For<VttService>(s);
        });
        var registry  = h.Services.GetRequiredService<PlaybackLeaseRegistry>();
        var keyframes = h.Services.GetRequiredService<KeyframeIndexService>();
        var vtt       = h.Services.GetRequiredService<VttService>();

        async Task CheckAsync(string label, string path, Func<CancellationToken, Task> read)
        {
            using var stop = new CancellationTokenSource();
            var running = read(stop.Token);
            await EngineTestSupport.WaitUntilAsync(() => registry.LeasesOf(path).Count == 1, $"the {label} leases the file");
            registry.ReadersOf(path).Should().Be(1, $"the {label}'s lease is a revocable reader lease, not a playback's");
            registry.IsLeased(path).Should().BeTrue();
            // A transcoder replace starts waiting: the reader is revoked, its process killed, and its lease goes with it.
            (await registry.WaitForReleaseAsync(path, TimeSpan.FromMinutes(2)).WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue($"only the {label} held the file");
            try { await running.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception ex) when (ex is OperationCanceledException or SubtitleUnavailableException) { /* stopped on purpose */ }
            registry.LeasesOf(path).Should().BeEmpty($"the {label}'s lease ends with its process");
            await stop.CancelAsync();
        }

        // 1. Packet scan (a TS file: no container index).
        var ts = Path.Combine(media.NewDirectory("reader-scan"), "Scanned Reader (2017).ts");
        await File.WriteAllBytesAsync(ts, new byte[4096]);
        var tsInfo = new FileInfo(ts);
        await CheckAsync("packet scan", ts, ct => keyframes.ScanAsync(new KeyframeSource(new SourceVersion(71, tsInfo.Length, tsInfo.LastWriteTimeUtc.Ticks), ts, "mpegts", "h264"), ct));

        // 2. Open-GOP head probe (a Matroska file with Cues: the index is read from the container, then the head is probed).
        var mkv = Path.Combine(media.NewDirectory("reader-probe"), "Probed Reader (2017).mkv");
        File.Copy(media.Get("h264.mkv"), mkv);
        var mkvInfo = new FileInfo(mkv);
        await CheckAsync("open-GOP probe", mkv, ct => keyframes.GetAsync(new KeyframeSource(new SourceVersion(72, mkvInfo.Length, mkvInfo.LastWriteTimeUtc.Ticks), mkv, "matroska", "h264"), ct));

        // 3. Subtitle extraction.
        var sub = Path.Combine(media.NewDirectory("reader-vtt"), "Subtitled Reader (2017).mkv");
        await File.WriteAllBytesAsync(sub, new byte[4096]);
        var subInfo = new FileInfo(sub);
        var file = new LibraryFile { Id = 73, Path = sub, Directory = Path.GetDirectoryName(sub)!, Size = subInfo.Length, Mtime = subInfo.LastWriteTimeUtc.Ticks,
                                     SubtitleStreamsJson = "[{\"id\":\"e4\",\"source\":\"embedded\",\"index\":4,\"codec\":\"subrip\"}]" };
        await CheckAsync("subtitle extraction", sub, ct => vtt.GetPathAsync(file, new StoredSubtitleStream { Id = "e4", Source = "embedded", Index = 4, Codec = "subrip" }, ct));
        vtt.Running.Should().Be(0);
    }
}

/// <summary> Lease-wait edge cases and the per-profile rate limits. </summary>
[Collection("EnvConfigOverrides")]
public sealed class PlaybackLeaseEdgeTests
{
    [Fact]
    public async Task A_path_that_cannot_be_normalized_never_throws_into_the_transcoder()
    {
        // string.Normalize throws on an unpaired surrogate (NTFS allows it); the transcoder calls IsLeased outside any guard,
        // so a throw would fail its replace before "Parking original".
        await using var h = await AccountsHarness.StartAsync();
        var registry = h.Services.GetRequiredService<PlaybackLeaseRegistry>();
        var path = Path.Combine(Path.GetTempPath(), "Bad \uD800 Name (2001)", "Bad \uD800 Name (2001).mkv");
        FluentActions.Invoking(() => "x\uD800".Normalize(System.Text.NormalizationForm.FormC)).Should().Throw<ArgumentException>("the premise");
        registry.IsLeased(path).Should().BeFalse();
        (await registry.WaitForReleaseAsync(path, TimeSpan.FromSeconds(1))).Should().BeTrue();
        using (registry.Acquire(path, 1, 1))
        {
            registry.IsLeased(path).Should().BeTrue("the key falls back to the raw path, consistently");
        }
        registry.IsLeased(path).Should().BeFalse();
    }

    [Fact]
    public async Task A_lease_taken_while_the_transcoder_waits_keeps_it_waiting_within_the_bound()
    {
        // The wait must not return on the old entry's release while a new session holds the path.
        await using var h = await AccountsHarness.StartAsync();
        var registry = h.Services.GetRequiredService<PlaybackLeaseRegistry>();
        registry.OverrideGrace = TimeSpan.FromMilliseconds(50);
        var path = Path.Combine(Path.GetTempPath(), "Relay (2003)", "Relay (2003).mkv");
        var first = registry.Acquire(path, 1, 1);
        var waiting = registry.WaitForReleaseAsync(path, TimeSpan.FromSeconds(30));
        var second = registry.Acquire(path, 1, 1);                         // a new session started meanwhile
        first.Dispose();
        await Task.Delay(200);
        waiting.IsCompleted.Should().BeFalse("the path is still leased");
        second.Dispose();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
    }

    [Fact]
    public void Creates_and_patches_are_rate_limited_per_profile()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var limiter = new PlaybackRateLimiter(clock);
        for (var i = 0; i < 20; i++) limiter.TryTake(7, PlaybackRateKind.Create, out _).Should().BeTrue($"burst {i}");
        limiter.TryTake(7, PlaybackRateKind.Create, out var wait).Should().BeFalse();
        wait.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(1));
        limiter.TryTake(8, PlaybackRateKind.Create, out _).Should().BeTrue("another profile has its own bucket");
        limiter.TryTake(7, PlaybackRateKind.Patch, out _).Should().BeTrue("PATCHes have their own bucket");
        clock.Advance(TimeSpan.FromSeconds(1));
        limiter.TryTake(7, PlaybackRateKind.Create, out _).Should().BeTrue("refilled");
    }

    [Fact]
    public void Progress_reports_are_saved_at_most_every_two_seconds_in_one_state()
    {
        var session = SessionFor();
        var now = DateTime.UtcNow;
        session.ShouldSaveProgress(now, Snacks.MediaServer.Playback.Engine.PlaybackClientState.Playing).Should().BeTrue();
        session.ShouldSaveProgress(now.AddSeconds(1), Snacks.MediaServer.Playback.Engine.PlaybackClientState.Playing).Should().BeFalse();
        session.ShouldSaveProgress(now.AddSeconds(1.2), Snacks.MediaServer.Playback.Engine.PlaybackClientState.Paused).Should().BeTrue("a state change is saved at once");
        session.ShouldSaveProgress(now.AddSeconds(3.5), Snacks.MediaServer.Playback.Engine.PlaybackClientState.Paused).Should().BeTrue();
    }

    [Fact]
    public void The_start_timeline_counts_each_503_by_kind_until_the_videos_first_byte_and_no_more()
    {
        // Every 503 of the session's master, video and audio requests before the video's first byte, by kind.
        var timeline = new PlaybackStartTimeline(null, "ps_x", Snacks.MediaServer.Playback.Decisions.PlaybackMethod.Transcode,
                                                 System.Diagnostics.Stopwatch.GetTimestamp(), System.Diagnostics.Stopwatch.GetTimestamp());
        timeline.CapacityAnswer(StartRequest.Master);
        timeline.CapacityAnswer(StartRequest.Audio);
        timeline.CapacityAnswer(StartRequest.Video);
        timeline.CapacityAnswer(StartRequest.Video);
        timeline.Describe().Should().EndWith("503s before it 4 (master 1, video 2, audio 1)");
        timeline.Written.Should().BeFalse();
        timeline.FirstByte("local");
        timeline.Written.Should().BeTrue("the video's first byte writes the line");
        timeline.CapacityAnswer(StartRequest.Audio);
        timeline.Describe().Should().Contain("from local").And.EndWith("503s before it 4 (master 1, video 2, audio 1)", "a 503 after the first byte is no start's");
    }

    internal static PlaybackSession SessionFor(int userId = 1, int deviceId = 1)
    {
        var file = new Snacks.MediaServer.Data.LibraryFile { Id = 1, Path = "/x.mkv" };
        var playback = new SessionPlayback
        {
            File = file, Source = PlaybackSource.From(file), Decision = new PlaybackDecision { Method = PlaybackMethod.DirectPlay },
            Profile = DeviceProfile.Normalize(new DeviceProfileRequest
            {
                DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4"], VideoCodecs = ["h264"], AudioCodecs = ["aac"] },
                Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] },
                MaxWidth = 1920, MaxHeight = 1080, MaxAudioChannels = 2,
            }, out _)!,
            Options = new PlaybackOptions(), Lease = new NullPlaybackLeaseRegistry().Acquire("/x.mkv", 1, 1),
        };
        var principal = new PlayerPrincipal { AuthClass = PlayerAuthClass.Access, UserId = userId, DeviceId = deviceId };
        return new PlaybackSession(PlaybackSession.NewId(), principal, "Device", new PlaybackItem(1, Snacks.MediaServer.Data.CatalogItemType.Movie, "Title", 100), playback,
                                   DateTime.UtcNow, DateTime.UtcNow.AddMinutes(1));
    }
}
