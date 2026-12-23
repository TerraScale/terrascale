using System.Buffers;
using System.IO.Compression;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;

namespace TerraScale.Server.Infrastructure;

internal sealed class ThresholdCompressionFeature : IHttpResponseBodyFeature, IAsyncDisposable, IDisposable
{
    private const int InitialBufferSize = 4096;

    private static readonly StreamPipeWriterOptions CompressorWriterOptions = new(leaveOpen: true, minimumBufferSize: 16384);

    private enum FeatureState : byte
    {
        Buffering,
        Passthrough,
        Compressing,
    }

    private HttpContext _context;
    private IHttpResponseBodyFeature _original;
    private ThresholdCompressionKind _kind;
    private int _minimumBytes;
    private FeatureState _state;
    private byte[]? _buffer;
    private int _bufferedLength;
    private int _unflushedLength;
    private ThresholdPipeWriter? _writer;
    private ThresholdStream? _stream;
    private Stream? _compressorStream;
    private PipeWriter? _compressorWriter;
    private bool _isEventStream;
    private bool _finished;

    internal ThresholdCompressionFeature(
        HttpContext context,
        IHttpResponseBodyFeature original,
        ThresholdCompressionKind kind,
        int minimumBytes = ThresholdCompressionMiddleware.MinimumBytes)
    {
        _context = context;
        _original = original;
        _kind = kind;
        _minimumBytes = minimumBytes;
    }

    internal void Init(HttpContext context, IHttpResponseBodyFeature original, ThresholdCompressionKind kind, int minimumBytes)
    {
        _context = context;
        _original = original;
        _kind = kind;
        _minimumBytes = minimumBytes;
        _state = FeatureState.Buffering;
        _bufferedLength = 0;
        _unflushedLength = 0;
        _isEventStream = false;
        _finished = false;
    }

    internal bool TryReset()
    {
        ReleaseBuffer();
        if (_compressorStream is not null || _compressorWriter is not null)
        {
            return false;
        }

        _state = FeatureState.Buffering;
        _bufferedLength = 0;
        _unflushedLength = 0;
        _isEventStream = false;
        _finished = false;
        _context = null!;
        _original = null!;
        return true;
    }

    internal ThresholdCompressionKind Kind => _kind;

    internal int MinimumBytes => _minimumBytes;

    public Stream Stream
    {
        get
        {
            if (_state == FeatureState.Passthrough)
            {
                return _original.Stream;
            }

            if (_state == FeatureState.Buffering
                && _bufferedLength == 0
                && _context.Response.ContentLength is { } contentLength
                && contentLength < _minimumBytes)
            {
                _state = FeatureState.Passthrough;
                return _original.Stream;
            }

            return _stream ??= new ThresholdStream(this);
        }
    }

    public PipeWriter Writer
    {
        get
        {
            if (_state == FeatureState.Passthrough)
            {
                return _original.Writer;
            }

            if (_state == FeatureState.Buffering
                && _bufferedLength == 0
                && _context.Response.ContentLength is { } contentLength
                && contentLength < _minimumBytes)
            {
                _state = FeatureState.Passthrough;
                return _original.Writer;
            }

            return _writer ??= new ThresholdPipeWriter(this);
        }
    }

    public void DisableBuffering()
    {
        if (_state == FeatureState.Buffering && !IsCompressibleEventStream())
        {
            SwitchToPassthroughSync();
        }

        _original.DisableBuffering();
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_state == FeatureState.Buffering)
        {
            if (IsCompressible(requireKnownLargeLength: true) || IsCompressibleEventStream())
            {
                await SwitchToCompressingAsync(cancellationToken);
            }
            else
            {
                await SwitchToPassthroughAsync(cancellationToken);
            }
        }

        await _original.StartAsync(cancellationToken);
    }

    public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        if (_state == FeatureState.Buffering)
        {
            await SwitchToPassthroughAsync(cancellationToken);
        }

        await _original.SendFileAsync(path, offset, count, cancellationToken);
    }

    public async Task CompleteAsync()
    {
        await FinishAsync(_context.RequestAborted);
        await _original.CompleteAsync();
    }

    public ValueTask FinishAsync(CancellationToken cancellationToken)
    {
        if (_finished)
        {
            return ValueTask.CompletedTask;
        }

        _finished = true;
        if (_state == FeatureState.Buffering)
        {
            if (_bufferedLength == 0)
            {
                ReleaseBuffer();
                return ValueTask.CompletedTask;
            }

            if ((_bufferedLength >= _minimumBytes || IsCompressibleEventStream())
                && IsCompressible(requireKnownLargeLength: false))
            {
                return FinishBufferedCompressionAsync(cancellationToken);
            }

            if (!_context.Response.HasStarted && _context.Response.ContentLength is null)
            {
                _context.Response.ContentLength = _bufferedLength;
            }

            SwitchToPassthroughSync();
            return ValueTask.CompletedTask;
        }

        return _state == FeatureState.Compressing
            ? FinishActiveCompressionAsync()
            : ValueTask.CompletedTask;
    }

    private async ValueTask FinishBufferedCompressionAsync(CancellationToken cancellationToken)
    {
        await SwitchToCompressingAsync(cancellationToken);
        await FinishActiveCompressionAsync();
    }

    private async ValueTask FinishActiveCompressionAsync()
    {
        if (_compressorWriter is not null)
        {
            await _compressorWriter.CompleteAsync();
            _compressorWriter = null;
        }

        if (_compressorStream is not null)
        {
            await _compressorStream.DisposeAsync();
            _compressorStream = null;
        }
    }

    public ValueTask DisposeAsync()
    {
        ReleaseBuffer();
        if (_compressorWriter is null && _compressorStream is null)
        {
            return ValueTask.CompletedTask;
        }

        return DisposeCompressorAsync();
    }

    private async ValueTask DisposeCompressorAsync()
    {
        if (_compressorWriter is { } writer)
        {
            _compressorWriter = null;
            try { await writer.CompleteAsync(); } catch { }
        }

        if (_compressorStream is { } stream)
        {
            _compressorStream = null;
            try { await stream.DisposeAsync(); } catch { }
        }
    }

    public void Dispose()
    {
        ReleaseBuffer();
        _compressorStream?.Dispose();
        _compressorStream = null;
    }

    private bool IsCompressible(bool requireKnownLargeLength)
    {
        var response = _context.Response;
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
        else if (requireKnownLargeLength)
        {
            return false;
        }

        return ThresholdCompressionMiddleware.IsCompressibleMimeType(response.ContentType);
    }

    private bool IsCompressibleEventStream() =>
        ThresholdCompressionMiddleware.IsEventStreamMimeType(_context.Response.ContentType)
        && IsCompressible(requireKnownLargeLength: false);

    private Memory<byte> GetBufferMemory(int sizeHint)
    {
        var required = Math.Max(sizeHint, 1);
        if (_buffer is null)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(InitialBufferSize, required));
        }
        else if (_buffer.Length - _bufferedLength < required)
        {
            var nextSize = Math.Max(_buffer.Length * 2, _bufferedLength + required);
            var grown = ArrayPool<byte>.Shared.Rent(nextSize);
            _buffer.AsSpan(0, _bufferedLength).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = grown;
        }

        return _buffer.AsMemory(_bufferedLength);
    }

    private void AdvanceBuffer(int bytes) { _bufferedLength += bytes; _unflushedLength += bytes; }

    private void AppendToBuffer(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        data.CopyTo(GetBufferMemory(data.Length).Span);
        _bufferedLength += data.Length;
    }

    private void ReleaseBuffer()
    {
        if (_buffer is { } buffer)
        {
            _buffer = null;
            _bufferedLength = 0;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void SwitchToPassthroughSync()
    {
        _state = FeatureState.Passthrough;
        if (_buffer is { } buffer && _bufferedLength > 0)
        {
            var remaining = buffer.AsSpan(0, _bufferedLength);
            var writer = _original.Writer;
            while (!remaining.IsEmpty)
            {
                var dest = writer.GetSpan(remaining.Length);
                var toCopy = Math.Min(remaining.Length, dest.Length);
                remaining[..toCopy].CopyTo(dest);
                writer.Advance(toCopy);
                remaining = remaining[toCopy..];
            }
        }

        ReleaseBuffer();
    }

    private async ValueTask SwitchToPassthroughAsync(CancellationToken cancellationToken)
    {
        _state = FeatureState.Passthrough;
        if (_buffer is { } buffer && _bufferedLength > 0)
        {
            var length = _bufferedLength;
            _buffer = null;
            _bufferedLength = 0;
            try
            {
                await _original.Writer.WriteAsync(buffer.AsMemory(0, length), cancellationToken);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return;
        }

        ReleaseBuffer();
    }

    private async ValueTask SwitchToCompressingAsync(CancellationToken cancellationToken)
    {
        if (PrepareCompressing() is not { } pending)
        {
            return;
        }

        try
        {
            await _compressorStream!.WriteAsync(pending.Buffer.AsMemory(0, pending.Length), cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pending.Buffer);
        }
    }

    private void SwitchToCompressingSync()
    {
        if (PrepareCompressing() is not { } pending)
        {
            return;
        }

        try
        {
            _compressorStream!.Write(pending.Buffer.AsSpan(0, pending.Length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pending.Buffer);
        }
    }

    private (byte[] Buffer, int Length)? PrepareCompressing()
    {
        _state = FeatureState.Compressing;
        _isEventStream = ThresholdCompressionMiddleware.IsEventStreamMimeType(_context.Response.ContentType);
        var headers = _context.Response.Headers;
        headers.ContentLength = null;
        headers.ContentEncoding = _kind == ThresholdCompressionKind.Brotli ? "br" : "gzip";
        AppendVaryAcceptEncoding(headers);
        _compressorStream = _kind == ThresholdCompressionKind.Brotli
            ? new BrotliStream(_original.Stream, CompressionLevel.Fastest, leaveOpen: true)
            : new GZipStream(_original.Stream, CompressionLevel.Fastest, leaveOpen: true);
        if (_buffer is not { } buffer || _bufferedLength == 0)
        {
            ReleaseBuffer();
            return null;
        }

        var pending = (buffer, _bufferedLength);
        _buffer = null;
        _bufferedLength = 0;
        return pending;
    }

    internal static void AppendVaryAcceptEncoding(IHeaderDictionary headers)
    {
        var vary = headers.Vary;
        if (vary.Count == 0)
        {
            headers.Vary = "Accept-Encoding";
            return;
        }

        for (var i = 0; i < vary.Count; i++)
        {
            if (vary[i] is { } existing && existing.Contains("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        headers.AppendCommaSeparatedValues("Vary", "Accept-Encoding");
    }

    private PipeWriter EnsureCompressorWriter() =>
        _compressorWriter ??= PipeWriter.Create(_compressorStream!, CompressorWriterOptions);

    private sealed class ThresholdPipeWriter(ThresholdCompressionFeature owner) : PipeWriter
    {
        public override bool CanGetUnflushedBytes => true;

        public override long UnflushedBytes => owner._state switch
        {
            FeatureState.Passthrough => owner._original.Writer.CanGetUnflushedBytes ? owner._original.Writer.UnflushedBytes : 0,
            FeatureState.Compressing => owner._compressorWriter is { CanGetUnflushedBytes: true } cw ? cw.UnflushedBytes : 0,
            _ => owner._unflushedLength,
        };

        public override void Advance(int bytes)
        {
            switch (owner._state)
            {
                case FeatureState.Passthrough:
                    owner._original.Writer.Advance(bytes);
                    return;
                case FeatureState.Compressing:
                    owner.EnsureCompressorWriter().Advance(bytes);
                    return;
                case FeatureState.Buffering:
                    owner.AdvanceBuffer(bytes);
                    return;
            }
        }

        public override void CancelPendingFlush()
        {
            if (owner._state == FeatureState.Passthrough)
            {
                owner._original.Writer.CancelPendingFlush();
            }
            else if (owner._state == FeatureState.Compressing && owner._compressorWriter is not null)
            {
                owner._compressorWriter.CancelPendingFlush();
            }
        }

        public override void Complete(Exception? exception = null)
        {
            if (owner._state == FeatureState.Passthrough)
            {
                owner._original.Writer.Complete(exception);
            }
            else if (owner._state == FeatureState.Compressing && owner._compressorWriter is not null)
            {
                owner._compressorWriter.Complete(exception);
            }
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            if (owner._state == FeatureState.Passthrough)
            {
                return owner._original.Writer.CompleteAsync(exception);
            }

            if (owner._state == FeatureState.Compressing && owner._compressorWriter is not null)
            {
                return owner._compressorWriter.CompleteAsync(exception);
            }

            return ValueTask.CompletedTask;
        }

        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (owner._state == FeatureState.Buffering && !owner.IsCompressible(requireKnownLargeLength: false))
            {
                owner.SwitchToPassthroughSync();
            }

            return owner._state switch
            {
                FeatureState.Passthrough => owner._original.Writer.GetMemory(sizeHint),
                FeatureState.Compressing => owner.EnsureCompressorWriter().GetMemory(sizeHint),
                FeatureState.Buffering => owner.GetBufferMemory(sizeHint),
                _ => owner._original.Writer.GetMemory(sizeHint),
            };
        }

        public override Span<byte> GetSpan(int sizeHint = 0)
        {
            if (owner._state == FeatureState.Buffering && !owner.IsCompressible(requireKnownLargeLength: false))
            {
                owner.SwitchToPassthroughSync();
            }

            return owner._state switch
            {
                FeatureState.Passthrough => owner._original.Writer.GetSpan(sizeHint),
                FeatureState.Compressing => owner.EnsureCompressorWriter().GetSpan(sizeHint),
                FeatureState.Buffering => owner.GetBufferMemory(sizeHint).Span,
                _ => owner._original.Writer.GetSpan(sizeHint),
            };
        }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            owner._unflushedLength = 0;
            if (owner._state == FeatureState.Passthrough)
            {
                return owner._original.Writer.FlushAsync(cancellationToken);
            }

            if (owner._state == FeatureState.Compressing)
            {
                return FlushActiveCompressorAsync(cancellationToken);
            }

            if (!owner.IsCompressible(requireKnownLargeLength: false))
            {
                if (owner._bufferedLength == 0)
                {
                    owner.SwitchToPassthroughSync();
                    return owner._original.Writer.FlushAsync(cancellationToken);
                }

                return FlushPassthroughAsync(cancellationToken);
            }

            if (owner._bufferedLength >= owner.MinimumBytes || owner.IsCompressibleEventStream())
            {
                return FlushCompressingAsync(cancellationToken);
            }

            return cancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled<FlushResult>(cancellationToken)
                : ValueTask.FromResult(new FlushResult(isCanceled: false, isCompleted: false));
        }

        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            owner._unflushedLength = 0;
            if (owner._state == FeatureState.Passthrough)
            {
                return owner._original.Writer.WriteAsync(source, cancellationToken);
            }

            if (owner._state == FeatureState.Compressing)
            {
                return owner.EnsureCompressorWriter().WriteAsync(source, cancellationToken);
            }

            if (!owner.IsCompressible(requireKnownLargeLength: false))
            {
                if (owner._bufferedLength == 0)
                {
                    owner.SwitchToPassthroughSync();
                    return owner._original.Writer.WriteAsync(source, cancellationToken);
                }

                return WritePassthroughAsync(source, cancellationToken);
            }

            if (owner._bufferedLength + source.Length >= owner.MinimumBytes)
            {
                return WriteCompressingAsync(source, cancellationToken);
            }

            owner.AppendToBuffer(source.Span);
            return ValueTask.FromResult(new FlushResult(isCanceled: false, isCompleted: false));
        }

        private async ValueTask<FlushResult> FlushPassthroughAsync(CancellationToken cancellationToken)
        {
            await owner.SwitchToPassthroughAsync(cancellationToken);
            return await owner._original.Writer.FlushAsync(cancellationToken);
        }

        private async ValueTask<FlushResult> FlushActiveCompressorAsync(CancellationToken cancellationToken)
        {
            var result = await owner.EnsureCompressorWriter().FlushAsync(cancellationToken);
            if (owner._isEventStream && owner._compressorStream is not null)
            {
                await owner._compressorStream.FlushAsync(cancellationToken);
            }

            return result;
        }

        private async ValueTask<FlushResult> FlushCompressingAsync(CancellationToken cancellationToken)
        {
            await owner.SwitchToCompressingAsync(cancellationToken);
            if (owner._isEventStream && owner._compressorStream is not null)
            {
                await owner._compressorStream.FlushAsync(cancellationToken);
            }

            return new FlushResult(isCanceled: false, isCompleted: false);
        }

        private async ValueTask<FlushResult> WritePassthroughAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken)
        {
            await owner.SwitchToPassthroughAsync(cancellationToken);
            return await owner._original.Writer.WriteAsync(source, cancellationToken);
        }

        private async ValueTask<FlushResult> WriteCompressingAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken)
        {
            await owner.SwitchToCompressingAsync(cancellationToken);
            return await owner.EnsureCompressorWriter().WriteAsync(source, cancellationToken);
        }
    }

    private sealed class ThresholdStream(ThresholdCompressionFeature owner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            if (owner._state == FeatureState.Passthrough) { owner._original.Stream.Flush(); }
            else if (owner._state == FeatureState.Compressing && owner._isEventStream) { owner._compressorStream!.Flush(); }
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            if (owner._state == FeatureState.Passthrough)
            {
                await owner._original.Stream.FlushAsync(cancellationToken);
                return;
            }

            if (owner._state == FeatureState.Compressing)
            {
                if (owner._isEventStream) { await owner._compressorStream!.FlushAsync(cancellationToken); }
                return;
            }

            if (!owner.IsCompressible(requireKnownLargeLength: false))
            {
                await owner.SwitchToPassthroughAsync(cancellationToken);
                await owner._original.Stream.FlushAsync(cancellationToken);
                return;
            }

            if (owner._bufferedLength >= owner.MinimumBytes || owner.IsCompressibleEventStream())
            {
                await owner.SwitchToCompressingAsync(cancellationToken);
                if (owner._isEventStream) { await owner._compressorStream!.FlushAsync(cancellationToken); }
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (owner._state == FeatureState.Passthrough)
            {
                owner._original.Stream.Write(buffer);
                return;
            }

            if (owner._state == FeatureState.Compressing)
            {
                owner._compressorStream!.Write(buffer);
                return;
            }

            if (!owner.IsCompressible(requireKnownLargeLength: false))
            {
                owner.SwitchToPassthroughSync();
                owner._original.Stream.Write(buffer);
                return;
            }

            if (owner._bufferedLength + buffer.Length >= owner.MinimumBytes)
            {
                owner.SwitchToCompressingSync();
                owner._compressorStream!.Write(buffer);
                return;
            }

            owner.AppendToBuffer(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (owner._state == FeatureState.Passthrough)
            {
                return owner._original.Stream.WriteAsync(buffer, cancellationToken);
            }

            if (owner._state == FeatureState.Compressing)
            {
                return owner._compressorStream!.WriteAsync(buffer, cancellationToken);
            }

            if (!owner.IsCompressible(requireKnownLargeLength: false))
            {
                if (owner._bufferedLength == 0)
                {
                    owner.SwitchToPassthroughSync();
                    return owner._original.Stream.WriteAsync(buffer, cancellationToken);
                }

                return WritePassthroughAsync(buffer, cancellationToken);
            }

            if (owner._bufferedLength + buffer.Length >= owner.MinimumBytes)
            {
                return WriteCompressingAsync(buffer, cancellationToken);
            }

            owner.AppendToBuffer(buffer.Span);
            return ValueTask.CompletedTask;
        }

        private async ValueTask WritePassthroughAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            await owner.SwitchToPassthroughAsync(cancellationToken);
            await owner._original.Stream.WriteAsync(buffer, cancellationToken);
        }

        private async ValueTask WriteCompressingAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            await owner.SwitchToCompressingAsync(cancellationToken);
            await owner._compressorStream!.WriteAsync(buffer, cancellationToken);
        }
    }
}
