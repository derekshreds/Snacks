using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Extras;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     The background media-job queue — one entry per content key whoever asks how often,
///     a priority only ever raised, priority then arrival order, a bound per class (no caller grows it without limit). Pure.
/// </summary>
public sealed class MediaJobQueueTests
{
    private static string Key(int n) => n.ToString("x64");

    [Fact]
    public void A_key_is_queued_once_whatever_the_number_of_requests()
    {
        var queue = new MediaJobQueue();
        queue.Enqueue(Key(1), 1, MediaAssetKind.Trickplay, MediaJobPriority.Backfill).Should().Be(MediaJobEnqueueResult.Added);
        for (var i = 0; i < 100; i++)
            queue.Enqueue(Key(1), 1, MediaAssetKind.Trickplay, MediaJobPriority.Backfill).Should().Be(MediaJobEnqueueResult.Duplicate);
        queue.Count.Should().Be(1);
        queue.CountOf(MediaJobPriority.Backfill).Should().Be(1);
    }

    [Fact]
    public void A_priority_is_only_ever_raised_and_order_is_priority_then_arrival()
    {
        var queue = new MediaJobQueue();
        queue.Enqueue(Key(1), 1, MediaAssetKind.Trickplay, MediaJobPriority.Backfill);
        queue.Enqueue(Key(2), 2, MediaAssetKind.Trickplay, MediaJobPriority.Backfill);
        queue.Enqueue(Key(3), 3, MediaAssetKind.Trickplay, MediaJobPriority.HomeCandidate);
        queue.Enqueue(Key(4), 4, MediaAssetKind.Preview, MediaJobPriority.Interactive);
        queue.Entries.Select(e => e.AssetId).Should().Equal(4, 3, 1, 2);

        queue.Enqueue(Key(2), 2, MediaAssetKind.Trickplay, MediaJobPriority.Playing).Should().Be(MediaJobEnqueueResult.Raised);
        queue.Enqueue(Key(2), 2, MediaAssetKind.Trickplay, MediaJobPriority.Backfill).Should().Be(MediaJobEnqueueResult.Duplicate, "never lowered");
        queue.Find(Key(2))!.Priority.Should().Be(MediaJobPriority.Playing);
        queue.Entries.Select(e => e.AssetId).Should().Equal(2, 4, 3, 1);
        (queue.CountOf(MediaJobPriority.Backfill), queue.CountOf(MediaJobPriority.Playing)).Should().Be((1, 1), "the raise moved its count");

        queue.Enqueue(Key(1), 1, MediaAssetKind.Trickplay, MediaJobPriority.HomeCandidate).Should().Be(MediaJobEnqueueResult.Raised);
        queue.Entries.Select(e => e.AssetId).Should().Equal([2, 4, 3, 1], "raised to the back of the better class");
        queue.Best.Should().Be(MediaJobPriority.Playing);
        queue.HasBetterThan(MediaJobPriority.Interactive).Should().BeTrue();
        queue.HasBetterThan(MediaJobPriority.Playing).Should().BeFalse();
    }

    [Fact]
    public void Each_class_is_bounded_and_a_full_class_refuses_new_keys_only()
    {
        var queue = new MediaJobQueue(new Dictionary<MediaJobPriority, int>
        {
            [MediaJobPriority.Playing] = 2, [MediaJobPriority.Interactive] = 2, [MediaJobPriority.HomeCandidate] = 2,
            [MediaJobPriority.Recent] = 2, [MediaJobPriority.Backfill] = 2,
        });
        queue.Enqueue(Key(1), 1, MediaAssetKind.Trickplay, MediaJobPriority.Interactive);
        queue.Enqueue(Key(2), 2, MediaAssetKind.Trickplay, MediaJobPriority.Interactive);
        queue.Enqueue(Key(3), 3, MediaAssetKind.Trickplay, MediaJobPriority.Interactive).Should().Be(MediaJobEnqueueResult.Full);
        queue.Contains(Key(3)).Should().BeFalse();
        queue.Enqueue(Key(3), 3, MediaAssetKind.Trickplay, MediaJobPriority.Backfill).Should().Be(MediaJobEnqueueResult.Added, "another class has room");
        queue.Enqueue(Key(3), 3, MediaAssetKind.Trickplay, MediaJobPriority.Interactive).Should().Be(MediaJobEnqueueResult.Raised,
            "a raise of a key already counted is never refused");
        queue.Count.Should().Be(3);
        for (var i = 10; i < 1000; i++) queue.Enqueue(Key(i), i, MediaAssetKind.Trickplay, MediaJobPriority.Backfill);
        queue.Count.Should().Be(5, "a thousand requests of a flooding caller fill only their own class");
    }

    [Fact]
    public void Peek_filters_and_remove_takes_an_entry_out()
    {
        var queue = new MediaJobQueue();
        queue.Enqueue(Key(1), 1, MediaAssetKind.Trickplay, MediaJobPriority.Backfill);
        queue.Enqueue(Key(2), 2, MediaAssetKind.Trickplay, MediaJobPriority.Playing);
        queue.Peek(e => e.Priority == MediaJobPriority.Playing)!.AssetId.Should().Be(2);
        queue.Peek(e => e.Priority == MediaJobPriority.Interactive).Should().BeNull();
        queue.Remove(Key(2)).Should().BeTrue();
        queue.Remove(Key(2)).Should().BeFalse();
        queue.Peek()!.AssetId.Should().Be(1);
        queue.RemoveWhere(e => e.Kind == MediaAssetKind.Trickplay).Should().ContainSingle();
        (queue.Count, queue.Best).Should().Be((0, null));
    }

    [Fact]
    public void Lower_moves_an_entry_down_only_and_keeps_the_counts_right()
    {
        // A playing title's queued set is lowered to Interactive once its session ended.
        var queue = new MediaJobQueue();
        queue.Enqueue(Key(1), 1, MediaAssetKind.Trickplay, MediaJobPriority.Playing);
        queue.Enqueue(Key(2), 2, MediaAssetKind.Trickplay, MediaJobPriority.Interactive);
        queue.Lower(Key(1), MediaJobPriority.Interactive).Should().BeTrue();
        queue.Peek()!.AssetId.Should().Be(2, "lowered to the back of its new class");
        (queue.CountOf(MediaJobPriority.Playing), queue.CountOf(MediaJobPriority.Interactive)).Should().Be((0, 2));
        queue.Lower(Key(1), MediaJobPriority.Playing).Should().BeFalse("Lower never raises");
        queue.Lower(Key(9), MediaJobPriority.Backfill).Should().BeFalse("not queued");
        queue.HasBetterThan(MediaJobPriority.Interactive).Should().BeFalse();
    }
}
