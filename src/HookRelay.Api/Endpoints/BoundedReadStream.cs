namespace HookRelay.Api.Endpoints;

internal sealed class RequestBodyTooLargeException : Exception;

internal sealed class BoundedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly long _maxBytes;
    private long _totalBytesRead;

    public BoundedReadStream(Stream inner, long maxBytes)
    {
        _inner = inner;
        _maxBytes = maxBytes;
    }

    public override bool CanRead => _inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _totalBytesRead;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var remaining = _maxBytes - _totalBytesRead;
        var toRead = (int)Math.Min(count, remaining + 1);
        var read = _inner.Read(buffer, offset, toRead);
        _totalBytesRead += read;
        if (_totalBytesRead > _maxBytes)
        {
            throw new RequestBodyTooLargeException();
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        var remaining = _maxBytes - _totalBytesRead;
        var toRead = (int)Math.Min(buffer.Length, remaining + 1);
        var read = await _inner.ReadAsync(buffer[..toRead], cancellationToken);
        _totalBytesRead += read;
        if (_totalBytesRead > _maxBytes)
        {
            throw new RequestBodyTooLargeException();
        }

        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

