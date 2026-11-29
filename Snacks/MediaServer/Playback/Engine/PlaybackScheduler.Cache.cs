using System.Diagnostics;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Engine;

// Part of PlaybackScheduler: the transcode cache — trims and the pins of what live sessions use.
internal sealed partial class PlaybackScheduler
{
    /******************************************************************
     *  Cache
     ******************************************************************/

    /// <summary> Asks the loop to trim the cache (off the loop) when it is over its limit. </summary>
    public void RequestTrim()
    {
        lock (_gate)
        {
            if (!Cache.IsOverLimit) return;
            _trimRequested = true;
            _lastTrim      = double.MinValue;
        }
        Wake();
    }

    /// <summary> Marks a set a PATCH replaced: no encode-ahead of its own any more (it still answers requests). </summary>
    /// <param name="set"> The replaced set. </param>
    public void Retire(PlaybackStreamSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        lock (_gate) set.Retired = true;
        Wake();
    }

    /// <summary> Evicts least-recently-used unpinned files when the cache is over its limit. </summary>
    internal void TrimCache()
    {
        TranscodeCachePins pins;
        lock (_gate)
        {
            _trimRequested = false;
            _lastTrim      = Now;
            pins           = BuildPinsLocked(Now);
        }
        var victims = Cache.Trim(pins);
        lock (_gate)
        {
            // Still over the limit (pinned segments): try again once pins move — closes and progress reports request a trim
            // — and at least every few seconds meanwhile, never only on the next write.
            var over = Cache.IsOverLimit;
            _trimRequested  = _trimRequested || over;
            _trimRetryAfter = over ? 5 : 1;
        }
        if (victims.Count == 0) return;
        lock (_gate)
        {
            foreach (var victim in victims)
            {
                if (victim.Rendition == null || _registry.ByDirectory(victim.Rendition) is not { } state) continue;
                if (victim.Segment is { } n) { if (n < state.Count) state.MarkMissing(n); }
                else if (!TranscodeCache.IsProducerInitName(Path.GetFileName(victim.Path)))
                {
                    state.InitReady = false;
                    state.InitTrack = null;
                }
            }
            _counters.Evicted += victims.Count;
        }
    }

    /// <summary> Pins: every open rendition (its init), the window of every set that opened it, and waited-for segments. </summary>
    private TranscodeCachePins BuildPinsLocked(double now)
    {
        var pins = new TranscodeCachePins();
        foreach (var state in _registry.All)
        {
            var ranges = new List<(int, int)>();
            foreach (var set in _sets.Values)
            {
                if (!set.States.ContainsKey(state.Key)) continue;
                var (low, high) = WindowLocked(set, now);
                var plan = state.Descriptor.Plan;
                ranges.Add((plan.SegmentAt(Math.Max(0, low)), plan.SegmentAt(high)));
            }
            foreach (var n in state.Waiters.Keys) ranges.Add((n, n));
            pins.Renditions[state.DirectoryName] = ranges;
        }
        return pins;
    }
}
