using Snacks.MediaServer.Library.Classification;

namespace Snacks.MediaServer.Library.FileEvents;

/// <summary>
///     Paths being written by the transcoder or awaiting their library event. A scan remembers every
///     write it overlaps, even if the event commits between directory enumeration and the write gate.
///     Only live operations and scans retain keys. No timeout is needed for a slow encode or NAS move.
/// </summary>
public sealed class MediaFileActivity
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _writers = new(StringComparer.Ordinal);
    private readonly HashSet<Scan> _scans = [];

    internal bool IsWriting(string pathKey)
    {
        lock (_gate) return _writers.ContainsKey(pathKey);
    }

    internal IDisposable BeginWrite(params string[] paths)
    {
        var keys = paths.Select(PathKeys.Create).Distinct(StringComparer.Ordinal).ToArray();
        lock (_gate)
        {
            foreach (var key in keys) _writers[key] = _writers.GetValueOrDefault(key) + 1;
            foreach (var scan in _scans) scan.Keys.UnionWith(keys);
        }
        return new Write(this, keys);
    }

    private sealed class Write(MediaFileActivity owner, string[] keys) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_ended) return;
                _ended = true;
                foreach (var key in keys)
                    if (--owner._writers[key] == 0) owner._writers.Remove(key);
            }
        }
    }

    internal Scan BeginScan()
    {
        lock (_gate)
        {
            var scan = new Scan(this);
            scan.Keys.UnionWith(_writers.Keys);
            _scans.Add(scan);
            return scan;
        }
    }

    internal sealed class Scan(MediaFileActivity owner) : IDisposable
    {
        internal HashSet<string> Keys { get; } = new(StringComparer.Ordinal);

        internal void AddTo(HashSet<string> deferredKeys)
        {
            lock (owner._gate) deferredKeys.UnionWith(Keys);
        }

        public void Dispose()
        {
            lock (owner._gate) owner._scans.Remove(this);
        }
    }
}
