namespace TerraScale.Server.Infrastructure;

public sealed partial class StalledWorkWatchdog
{
    private sealed class TrackedRequest(HttpContext context, string requestId, string method, long started)
    {
        private volatile bool _responseStarted;
        private volatile bool _bodyDone;
        private volatile bool _forwarded;

        public HttpContext Context { get; } = context;
        public string RequestId { get; } = requestId;
        public string Method { get; } = method;
        public long Started { get; } = started;
        public bool Reported { get; set; }

        public bool ResponseStarted
        {
            get => _responseStarted;
            set => _responseStarted = value;
        }

        public bool BodyDone
        {
            get => _bodyDone;
            set => _bodyDone = value;
        }

        public bool Forwarded
        {
            get => _forwarded;
            set => _forwarded = value;
        }
    }

    private sealed class BodyWatch(Stream inner, long? length, TrackedRequest tracked) : Stream
    {
        private long _read;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Note(inner.Read(buffer, offset, count), count);

        public override int Read(Span<byte> buffer) => Note(inner.Read(buffer), buffer.Length);

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Note(await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken), count);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Note(await inner.ReadAsync(buffer, cancellationToken), buffer.Length);

        public override void Flush() => inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Note(int read, int requested)
        {
            _read += read;
            if ((read == 0 && requested > 0) || (length is { } expected && _read >= expected))
            {
                tracked.BodyDone = true;
            }

            return read;
        }
    }
}
