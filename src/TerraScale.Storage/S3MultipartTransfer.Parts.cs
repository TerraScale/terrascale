using System.Buffers;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace TerraScale.Storage;

internal sealed partial class S3MultipartTransfer
{
    private sealed class RunningDigest(IncrementalHash sha, bool trackCrc)
    {
        private uint _crc;

        public uint? Crc => trackCrc ? _crc : null;

        public void Append(ReadOnlySpan<byte> data)
        {
            sha.AppendData(data);
            if (trackCrc)
            {
                _crc = Crc32C.Append(_crc, data);
            }
        }

        public string ShaHex() => Convert.ToHexStringLower(sha.GetCurrentHash());
    }

    private sealed class PartUploadState(CancellationTokenSource uploadCts)
    {
        private readonly Lock _lock = new();
        private readonly List<MultipartPartUploaded> _parts = [];
        private StorageError? _failure;
        private Exception? _exception;

        public StorageError? Failure
        {
            get
            {
                lock (_lock)
                {
                    return _failure;
                }
            }
        }

        public Exception? Exception
        {
            get
            {
                lock (_lock)
                {
                    return _exception;
                }
            }
        }

        public bool Record(MultipartPartOutcome outcome) => outcome switch
        {
            MultipartPartUploaded ok => Add(ok),
            StorageError error => Reject(error),
        };

        public void Fail(Exception exception)
        {
            lock (_lock)
            {
                _exception ??= exception;
            }

            uploadCts.Cancel();
        }

        private bool Add(MultipartPartUploaded part)
        {
            lock (_lock)
            {
                _parts.Add(part);
            }

            return true;
        }

        private bool Reject(StorageError error)
        {
            lock (_lock)
            {
                _failure ??= error;
            }

            uploadCts.Cancel();
            return false;
        }

        public List<MultipartPartUploaded>? OrderedParts(int expectedCount)
        {
            lock (_lock)
            {
                if (expectedCount <= 0 || _parts.Count != expectedCount)
                {
                    return null;
                }

                _parts.Sort(static (left, right) => left.PartNumber.CompareTo(right.PartNumber));
                for (var i = 0; i < _parts.Count; i++)
                {
                    if (_parts[i].PartNumber != i + 1)
                    {
                        return null;
                    }
                }

                return [.. _parts];
            }
        }
    }

    private sealed class StreamPartProducer(
        Stream source,
        int partSize,
        long maxBytes,
        RunningDigest digest,
        byte[] first,
        int firstLength,
        byte[] next,
        int nextLength)
    {
        private byte[]? _first = first;
        private byte[]? _next = next;
        private int _nextLength = nextLength;

        public async ValueTask<ProducedParts> ProduceAsync(ChannelWriter<PooledPart> writer, CancellationToken cancellationToken)
        {
            await writer.WriteAsync(new PooledPart(1, _first!, firstLength), cancellationToken).ConfigureAwait(false);
            _first = null;
            var partCount = 1;
            long total = firstLength;
            while (_next is { } buffer)
            {
                var fill = await FillAsync(source, buffer, _nextLength, partSize, maxBytes, total + _nextLength, cancellationToken)
                    .ConfigureAwait(false);
                if (fill.ExceededLimit)
                {
                    return new ProducedParts(partCount, total, StorageError.TooLarge(maxBytes));
                }

                if (partCount == MaxMultipartParts)
                {
                    return new ProducedParts(partCount, total, StorageError.TooLarge((long)partSize * MaxMultipartParts));
                }

                var length = _nextLength + fill.BytesRead;
                digest.Append(buffer.AsSpan(0, length));
                await writer.WriteAsync(new PooledPart(partCount + 1, buffer, length), cancellationToken).ConfigureAwait(false);
                _next = null;
                partCount++;
                total += length;
                if (fill.ReachedEof)
                {
                    break;
                }

                _next = ArrayPool<byte>.Shared.Rent(partSize);
                _nextLength = await source.ReadAsync(_next.AsMemory(0, partSize), cancellationToken).ConfigureAwait(false);
                if (_nextLength == 0)
                {
                    break;
                }

                if (_nextLength > maxBytes - total)
                {
                    return new ProducedParts(partCount, total, StorageError.TooLarge(maxBytes));
                }
            }

            return new ProducedParts(partCount, total, null);
        }

        public void Release()
        {
            if (_first is { } pendingFirst)
            {
                ArrayPool<byte>.Shared.Return(pendingFirst);
                _first = null;
            }

            if (_next is { } pendingNext)
            {
                ArrayPool<byte>.Shared.Return(pendingNext);
                _next = null;
            }
        }
    }

    private sealed class FilePartProducer(SafeFileHandle handle, long fileLength, int partSize, RunningDigest digest)
    {
        public async ValueTask<ProducedParts> ProduceAsync(ChannelWriter<PooledPart> writer, CancellationToken cancellationToken)
        {
            var partCount = 0;
            long offset = 0;
            while (offset < fileLength)
            {
                var target = (int)Math.Min(partSize, fileLength - offset);
                byte[]? buffer = ArrayPool<byte>.Shared.Rent(target);
                int read;
                try
                {
                    read = await ReadFileRangeAsync(handle, buffer, offset, target, cancellationToken).ConfigureAwait(false);
                    if (read != target)
                    {
                        return new ProducedParts(partCount, offset, StorageError.Io("Source file ended before its original length."));
                    }

                    digest.Append(buffer.AsSpan(0, read));
                    await writer.WriteAsync(new PooledPart(partCount + 1, buffer, read), cancellationToken).ConfigureAwait(false);
                    buffer = null;
                }
                finally
                {
                    if (buffer is not null)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }

                partCount++;
                offset += read;
            }

            return new ProducedParts(partCount, offset, null);
        }
    }
}
