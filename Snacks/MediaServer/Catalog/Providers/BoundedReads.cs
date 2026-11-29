namespace Snacks.MediaServer.Catalog.Providers;

/// <summary> A response or file exceeded the size allowed for it. </summary>
internal sealed class ResponseTooLargeException() : Exception("The response exceeds the allowed size.");

/// <summary> Size-bounded reads of HTTP bodies, streams and files. </summary>
internal static class BoundedReads
{
    /// <summary> Reads <paramref name="content"/> fully, failing as soon as it exceeds <paramref name="maxBytes"/>. </summary>
    /// <param name="content"> The HTTP body. </param>
    /// <param name="maxBytes"> Byte limit. </param>
    /// <param name="cancellationToken"> Cancels the read. </param>
    /// <exception cref="ResponseTooLargeException"> The body is larger than allowed. </exception>
    public static async Task<byte[]> ReadAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maxBytes) throw new ResponseTooLargeException();
        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(input, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary> Reads <paramref name="input"/> to the end, failing as soon as it exceeds <paramref name="maxBytes"/>. </summary>
    /// <param name="input"> The stream. </param>
    /// <param name="maxBytes"> Byte limit. </param>
    /// <param name="cancellationToken"> Cancels the read. </param>
    public static async Task<byte[]> ReadAsync(Stream input, int maxBytes, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > maxBytes) throw new ResponseTooLargeException();
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}

/// <summary> A read-only stream that throws <see cref="ResponseTooLargeException"/> once more than a limit was read (streaming JSON parse). </summary>
/// <param name="inner"> The wrapped stream (not owned). </param>
/// <param name="maxBytes"> Byte limit. </param>
internal sealed class LimitedReadStream(Stream inner, long maxBytes) : Stream
{
    private long _read;

    /// <summary> Bytes read so far. </summary>
    public long BytesRead => _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Count(int read)
    {
        _read += read;
        if (_read > maxBytes) throw new ResponseTooLargeException();
        return read;
    }
}
