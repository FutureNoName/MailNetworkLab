using System.Diagnostics;

namespace MailNetworkLab.Network;

/// <summary>Application-stream impairment, independent per half of a local socket.</summary>
internal sealed class ShapedStream(Stream inner, Shape upload, Shape download, Action<string> log) : Stream
{
    private readonly DirectionBudget _upload = new(upload, "upload", log);
    private readonly DirectionBudget _download = new(download, "download", log);

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        var allowed = await _upload.PermitAsync(buffer.Length, cancellationToken).ConfigureAwait(false);
        var bytes = await inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
        await _upload.AccountAsync(bytes, cancellationToken).ConfigureAwait(false);
        return bytes;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (!buffer.IsEmpty)
        {
            var allowed = await _download.PermitAsync(Math.Min(4096, buffer.Length), cancellationToken).ConfigureAwait(false);
            await _download.AccountAsync(allowed, cancellationToken).ConfigureAwait(false);
            await inner.WriteAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
            buffer = buffer[allowed..];
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private sealed class DirectionBudget(Shape shape, string name, Action<string> log)
    {
        private long _total;
        private long _start;

        public async ValueTask<int> PermitAsync(int requested, CancellationToken cancellation)
        {
            if (shape.StallAfter is not int limit)
            {
                return requested;
            }

            var remaining = limit - (int)_total;
            if (remaining == 0)
            {
                log($"{name}-stall-after-{_total}");
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
            }

            return Math.Min(requested, remaining);
        }

        public async ValueTask AccountAsync(int transferred, CancellationToken cancellation)
        {
            if (transferred == 0)
            {
                return;
            }

            if (_total == 0)
            {
                _start = Stopwatch.GetTimestamp();
            }

            _total += transferred;
            var target = TimeSpan.FromMilliseconds(shape.DelayMs) +
                (shape.BytesPerSecond == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds((double)_total / shape.BytesPerSecond));
            var wait = target - Stopwatch.GetElapsedTime(_start);
            if (wait >= TimeSpan.FromMilliseconds(1))
            {
                await Task.Delay(wait, cancellation).ConfigureAwait(false);
            }
        }
    }
}
