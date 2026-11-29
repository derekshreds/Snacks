using System.Buffers;

namespace Snacks.MediaServer.Playback.Fmp4;

/// <summary>
///     The sample bytes of the segment a <see cref="BoxSplitter"/> is assembling: pooled 1 MiB chunks in memory up to a
///     limit, then a temporary spill file — so memory per run is bounded by the limit, never by the segment's size.
/// </summary>
internal sealed class SegmentPayloadBuffer : IDisposable
{
    private const int ChunkSize = 1 << 20;

    private readonly List<byte[]> _chunks = [];
    private readonly long         _memoryLimit;
    private readonly string       _spillDirectory;
    private int                   _lastChunkUsed;
    private FileStream?           _spill;
    private string?               _spillPath;

    public SegmentPayloadBuffer(long memoryLimit, string spillDirectory)
    {
        _memoryLimit    = Math.Max(ChunkSize, memoryLimit);
        _spillDirectory = spillDirectory;
    }

    /// <summary> Bytes held. </summary>
    public long Length { get; private set; }

    /// <summary> Whether part of the payload lives in a spill file. </summary>
    public bool Spilled => _spill != null;

    /// <summary> Appends <paramref name="data"/>. </summary>
    public async ValueTask AppendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (_spill == null && Length + data.Length > _memoryLimit) OpenSpill();
        if (_spill != null)
        {
            await _spill.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            Length += data.Length;
            return;
        }
        var span = data.Span;
        while (span.Length > 0)
        {
            if (_chunks.Count == 0 || _lastChunkUsed == ChunkSize)
            {
                _chunks.Add(ArrayPool<byte>.Shared.Rent(ChunkSize));
                _lastChunkUsed = 0;
            }
            var take = Math.Min(span.Length, ChunkSize - _lastChunkUsed);
            span[..take].CopyTo(_chunks[^1].AsSpan(_lastChunkUsed));
            _lastChunkUsed += take;
            Length         += take;
            span            = span[take..];
        }
    }

    /// <summary> Copies the whole payload to <paramref name="destination"/> (memory part first, then the spill file). </summary>
    public async Task CopyToAsync(Stream destination, CancellationToken cancellationToken)
    {
        for (var i = 0; i < _chunks.Count; i++)
        {
            var used = i == _chunks.Count - 1 ? _lastChunkUsed : ChunkSize;
            await destination.WriteAsync(_chunks[i].AsMemory(0, used), cancellationToken).ConfigureAwait(false);
        }
        if (_spill != null)
        {
            await _spill.FlushAsync(cancellationToken).ConfigureAwait(false);
            _spill.Position = 0;
            await _spill.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            _spill.Position = _spill.Length;
        }
    }

    /// <summary>
    ///     Copies the first <paramref name="count"/> bytes of the payload to <paramref name="destination"/> (the segment-0
    ///     anchor's filler samples repeat the first sample's bytes).
    /// </summary>
    public async Task CopyPrefixToAsync(Stream destination, long count, CancellationToken cancellationToken)
    {
        if (count < 0 || count > Length) throw new ArgumentOutOfRangeException(nameof(count));
        var left = count;
        for (var i = 0; i < _chunks.Count && left > 0; i++)
        {
            var used = i == _chunks.Count - 1 ? _lastChunkUsed : ChunkSize;
            var take = (int)Math.Min(used, left);
            await destination.WriteAsync(_chunks[i].AsMemory(0, take), cancellationToken).ConfigureAwait(false);
            left -= take;
        }
        if (left == 0) return;
        if (_spill == null) throw new InvalidOperationException("The payload is shorter than its length.");
        await _spill.FlushAsync(cancellationToken).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            _spill.Position = 0;
            while (left > 0)
            {
                var read = await _spill.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("The spill file ended early.");
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                left -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _spill.Position = _spill.Length;
        }
    }

    /// <summary>
    ///     Copies up to <paramref name="destination"/>'s length from the start of the payload (memory part first, then the
    ///     spill file); returns the bytes copied. The segment-0 anchor reads the first sample's NAL headers with it.
    /// </summary>
    public async ValueTask<int> ReadPrefixAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        var wanted = (int)Math.Min(destination.Length, Length);
        var copied = 0;
        for (var i = 0; i < _chunks.Count && copied < wanted; i++)
        {
            var used = i == _chunks.Count - 1 ? _lastChunkUsed : ChunkSize;
            var take = Math.Min(used, wanted - copied);
            _chunks[i].AsMemory(0, take).CopyTo(destination[copied..]);
            copied += take;
        }
        if (copied == wanted || _spill == null) return copied;
        await _spill.FlushAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _spill.Position = 0;
            while (copied < wanted)
            {
                var read = await _spill.ReadAsync(destination[copied..wanted], cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                copied += read;
            }
        }
        finally
        {
            _spill.Position = _spill.Length;
        }
        return copied;
    }

    /// <summary> Forgets the payload (returns chunks, deletes the spill file). </summary>
    public void Reset()
    {
        foreach (var chunk in _chunks) ArrayPool<byte>.Shared.Return(chunk);
        _chunks.Clear();
        _lastChunkUsed = 0;
        Length         = 0;
        CloseSpill();
    }

    public void Dispose() => Reset();

    private void OpenSpill()
    {
        Directory.CreateDirectory(_spillDirectory);
        _spillPath = Path.Combine(_spillDirectory, ".splitter-" + Guid.NewGuid().ToString("N")[..12] + DirectorySegmentSink.PartialSuffix);
        _spill     = new FileStream(_spillPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
                                    FileOptions.Asynchronous | FileOptions.DeleteOnClose);
    }

    private void CloseSpill()
    {
        try { _spill?.Dispose(); } catch { /* best effort */ }
        try { if (_spillPath != null && File.Exists(_spillPath)) File.Delete(_spillPath); } catch { /* best effort */ }
        _spill     = null;
        _spillPath = null;
    }
}
