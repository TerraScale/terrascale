using System.Buffers;
using System.IO.Compression;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge;

internal sealed class AppEdgeCompressionFeature(
    HttpContext context,
    IHttpResponseBodyFeature original,
    ThresholdCompressionKind kind,
    int minimumBytes) : IHttpResponseBodyFeature, IAsyncDisposable
{
    private enum State : byte
    {
        Buffering,
        Passthrough,
        Compressing,
    }

    private readonly int _minimumBytes = minimumBytes;
    private State _state;
    private byte[]? _buffer;
    private int _bufferedLength;
    private EdgeStream? _stream;
    private EdgePipeWriter? _writer;
    private Stream? _compressor;
    private PipeWriter? _compressorWriter;
    private bool _finished;

    public IHttpResponseBodyFeature Original => original;

    public Stream Stream => _state == State.Passthrough ? original.Stream : _stream ??= new EdgeStream(this);

    public PipeWriter Writer => _state == State.Passthrough ? original.Writer : _writer ??= new EdgePipeWriter(this);

    public void DisableBuffering()
    {
        if (_state == State.Buffering)
        {
            SwitchToPassthroughSync();
        }

        original.DisableBuffering();
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_state == State.Buffering)
        {
            if (IsEligible(requireKnownLarge: true))
            {
                await SwitchToCompressingAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await SwitchToPassthroughAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await original.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        if (_state == State.Buffering)
        {
            await SwitchToPassthroughAsync(cancellationToken).ConfigureAwait(false);
        }

        await original.SendFileAsync(path, offset, count, cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteAsync()
    {
        await FinishAsync(context.RequestAborted).ConfigureAwait(false);
        await original.CompleteAsync().ConfigureAwait(false);
    }

    public async ValueTask FinishAsync(CancellationToken cancellationToken)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        if (_state == State.Buffering)
        {
            if (_bufferedLength == 0)
            {
                ReleaseBuffer();
                return;
            }

            if (_bufferedLength >= _minimumBytes && IsEligible(requireKnownLarge: false))
            {
                await SwitchToCompressingAsync(cancellationToken).ConfigureAwait(false);
                await FinishCompressorAsync().ConfigureAwait(false);
                return;
            }

            if (!context.Response.HasStarted && context.Response.ContentLength is null)
            {
                context.Response.ContentLength = _bufferedLength;
            }

            await SwitchToPassthroughAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_state == State.Compressing)
        {
            await FinishCompressorAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        ReleaseBuffer();
        if (_compressorWriter is { } writer)
        {
            _compressorWriter = null;
            try
            {
                await writer.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        if (_compressor is { } stream)
        {
            _compressor = null;
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    private bool IsEligible(bool requireKnownLarge)
    {
        var response = context.Response;
        if (response.HasStarted)
        {
            return false;
        }

        var status = response.StatusCode;
        if (status < StatusCodes.Status200OK
            || status is StatusCodes.Status204NoContent or StatusCodes.Status205ResetContent or StatusCodes.Status304NotModified)
        {
            return false;
        }

        if (response.Headers.ContainsKey("Content-Encoding") || response.Headers.ContainsKey("Content-Range"))
        {
            return false;
        }

        if (response.ContentLength is { } contentLength)
        {
            if (contentLength < _minimumBytes)
            {
                return false;
            }
        }
        else if (requireKnownLarge)
        {
            return false;
        }

        return ThresholdCompressionMiddleware.IsCompressibleMimeType(response.ContentType)
            && !ThresholdCompressionMiddleware.IsEventStreamMimeType(response.ContentType);
    }

    private Memory<byte> ReserveBuffer(int sizeHint)
    {
        var needed = Math.Max(sizeHint, 1);
        if (_buffer is null)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(4096, needed));
        }
        else if (_buffer.Length - _bufferedLength < needed)
        {
            var next = ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, _bufferedLength + needed));
            _buffer.AsSpan(0, _bufferedLength).CopyTo(next);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = next;
        }

        return _buffer.AsMemory(_bufferedLength);
    }

    private void AppendBuffer(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        data.CopyTo(ReserveBuffer(data.Length).Span);
        _bufferedLength += data.Length;
    }

    private void ReleaseBuffer()
    {
        if (_buffer is { } rented)
        {
            _buffer = null;
            _bufferedLength = 0;
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void SwitchToPassthroughSync()
    {
        _state = State.Passthrough;
        if (_buffer is { } rented && _bufferedLength > 0)
        {
            original.Stream.Write(rented.AsSpan(0, _bufferedLength));
        }

        ReleaseBuffer();
    }

    private async ValueTask SwitchToPassthroughAsync(CancellationToken cancellationToken)
    {
        _state = State.Passthrough;
        if (_buffer is { } rented && _bufferedLength > 0)
        {
            var len = _bufferedLength;
            _buffer = null;
            _bufferedLength = 0;
            try
            {
                await original.Stream.WriteAsync(rented.AsMemory(0, len), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            return;
        }

        ReleaseBuffer();
    }

    private (byte[] Buffer, int Length)? BeginCompressing()
    {
        _state = State.Compressing;
        var headers = context.Response.Headers;
        headers.ContentLength = null;
        headers.ContentEncoding = kind == ThresholdCompressionKind.Brotli ? "br" : "gzip";
        ThresholdCompressionFeature.AppendVaryAcceptEncoding(headers);
        _compressor = kind == ThresholdCompressionKind.Brotli
            ? new BrotliStream(original.Stream, CompressionLevel.Fastest, leaveOpen: true)
            : new GZipStream(original.Stream, CompressionLevel.Fastest, leaveOpen: true);
        if (_buffer is not { } rented || _bufferedLength == 0)
        {
            ReleaseBuffer();
            return null;
        }

        var pending = (rented, _bufferedLength);
        _buffer = null;
        _bufferedLength = 0;
        return pending;
    }

    private async ValueTask SwitchToCompressingAsync(CancellationToken cancellationToken)
    {
        if (BeginCompressing() is not { } pending)
        {
            return;
        }

        try
        {
            await _compressor!.WriteAsync(pending.Buffer.AsMemory(0, pending.Length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pending.Buffer);
        }
    }

    private void SwitchToCompressingSync()
    {
        if (BeginCompressing() is not { } pending)
        {
            return;
        }

        try
        {
            _compressor!.Write(pending.Buffer.AsSpan(0, pending.Length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pending.Buffer);
        }
    }

    private async ValueTask FinishCompressorAsync()
    {
        if (_compressorWriter is { } writer)
        {
            _compressorWriter = null;
            await writer.CompleteAsync().ConfigureAwait(false);
        }

        if (_compressor is { } stream)
        {
            _compressor = null;
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private PipeWriter EnsureCompressorWriter() =>
        _compressorWriter ??= PipeWriter.Create(_compressor!, new StreamPipeWriterOptions(leaveOpen: true));

    private sealed class EdgeStream(AppEdgeCompressionFeature owner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
            if (owner._state == State.Passthrough)
            {
                owner.Original.Stream.Flush();
            }
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            if (owner._state == State.Passthrough)
            {
                await owner.Original.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            if (owner._state == State.Buffering && !owner.IsEligible(requireKnownLarge: false))
            {
                await owner.SwitchToPassthroughAsync(cancellationToken).ConfigureAwait(false);
                await owner.Original.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (owner._state == State.Passthrough)
            {
                owner.Original.Stream.Write(buffer);
                return;
            }

            if (owner._state == State.Compressing)
            {
                owner._compressor!.Write(buffer);
                return;
            }

            if (!owner.IsEligible(requireKnownLarge: false))
            {
                owner.SwitchToPassthroughSync();
                owner.Original.Stream.Write(buffer);
                return;
            }

            if (owner._bufferedLength + buffer.Length >= owner._minimumBytes)
            {
                owner.SwitchToCompressingSync();
                owner._compressor!.Write(buffer);
                return;
            }

            owner.AppendBuffer(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (owner._state == State.Passthrough)
            {
                await owner.Original.Stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (owner._state == State.Compressing)
            {
                await owner._compressor!.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!owner.IsEligible(requireKnownLarge: false))
            {
                await owner.SwitchToPassthroughAsync(cancellationToken).ConfigureAwait(false);
                await owner.Original.Stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (owner._bufferedLength + buffer.Length >= owner._minimumBytes)
            {
                await owner.SwitchToCompressingAsync(cancellationToken).ConfigureAwait(false);
                await owner._compressor!.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                return;
            }

            owner.AppendBuffer(buffer.Span);
        }
    }

    private sealed class EdgePipeWriter(AppEdgeCompressionFeature owner) : PipeWriter
    {
        public override bool CanGetUnflushedBytes => true;

        public override long UnflushedBytes => owner._state switch
        {
            State.Passthrough => owner.Original.Writer.CanGetUnflushedBytes ? owner.Original.Writer.UnflushedBytes : 0,
            State.Compressing => owner._compressorWriter is { CanGetUnflushedBytes: true } writer ? writer.UnflushedBytes : 0,
            _ => owner._bufferedLength
        };

        public override void Advance(int bytes)
        {
            switch (owner._state)
            {
                case State.Passthrough:
                    owner.Original.Writer.Advance(bytes);
                    break;
                case State.Compressing:
                    owner.EnsureCompressorWriter().Advance(bytes);
                    break;
                default:
                    owner._bufferedLength += bytes;
                    break;
            }
        }

        public override void CancelPendingFlush()
        {
            if (owner._state == State.Passthrough)
            {
                owner.Original.Writer.CancelPendingFlush();
            }
            else if (owner._state == State.Compressing && owner._compressorWriter is not null)
            {
                owner._compressorWriter.CancelPendingFlush();
            }
        }

        public override void Complete(Exception? exception = null)
        {
            if (owner._state == State.Passthrough)
            {
                owner.Original.Writer.Complete(exception);
            }
            else if (owner._state == State.Compressing && owner._compressorWriter is not null)
            {
                owner._compressorWriter.Complete(exception);
            }
        }

        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            if (owner._state == State.Passthrough)
            {
                return await owner.Original.Writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (owner._state == State.Compressing)
            {
                return await owner.EnsureCompressorWriter().FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!owner.IsEligible(requireKnownLarge: false))
            {
                await owner.SwitchToPassthroughAsync(cancellationToken).ConfigureAwait(false);
                return await owner.Original.Writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (owner._bufferedLength >= owner._minimumBytes)
            {
                await owner.SwitchToCompressingAsync(cancellationToken).ConfigureAwait(false);
            }

            return new FlushResult(isCanceled: false, isCompleted: false);
        }

        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (owner._state == State.Buffering && !owner.IsEligible(requireKnownLarge: false))
            {
                owner.SwitchToPassthroughSync();
            }

            return owner._state switch
            {
                State.Passthrough => owner.Original.Writer.GetMemory(sizeHint),
                State.Compressing => owner.EnsureCompressorWriter().GetMemory(sizeHint),
                _ => owner.ReserveBuffer(sizeHint),
            };
        }

        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    }
}
