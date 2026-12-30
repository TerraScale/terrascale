using System.Runtime.InteropServices;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Hosting.Runtime.Wasm.Native;

namespace TerraScale.Hosting;

public sealed partial class WasmCompileCache
{
    public const long DefaultMaxBytes = 512L * 1024 * 1024;

    private const uint FormatVersion = 1;
    private const int KeyLength = 32;
    private const int TagLength = 32;
    private const int HeaderLength = 4 + 4 + KeyLength + TagLength + 8;
    private const double TrimTargetRatio = 0.85;
    private const string KeyFileName = ".cache.key";
    private const string FileExtension = ".cwasm";
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ActiveWriteGrace = TimeSpan.FromSeconds(10);

    private static ReadOnlySpan<byte> FileMagic => "TSWC"u8;

    private readonly string cacheDirectory;
    private readonly long maxBytes;
    private readonly TimeProvider time;
    private readonly Lock initGate = new();
    private readonly Lock sweepGate = new();
    private byte[]? hmacKey;
    private long lastSweepTimestamp;

    public WasmCompileCache(string cacheDirectory, TimeProvider time, long maxBytes = DefaultMaxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        this.cacheDirectory = Path.GetFullPath(cacheDirectory);
        this.time = time;
        this.maxBytes = maxBytes;
    }

    public string CacheDirectory => cacheDirectory;

    public long MaxBytes => maxBytes;

    public string ComputeKey(ReadOnlySpan<byte> wasm, WasmtimeEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(WasmtimeConstants.Version));
        hash.AppendData("\0"u8);
        hash.AppendData(Encoding.UTF8.GetBytes(engine.ConfigFingerprint));
        hash.AppendData("\0"u8);
        hash.AppendData(Encoding.UTF8.GetBytes(engine.CpuFingerprint));
        hash.AppendData("\0"u8);
        hash.AppendData(wasm);
        Span<byte> digest = stackalloc byte[32];
        hash.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    public string GetEntryPath(string cacheKey) =>
        Path.Combine(cacheDirectory, cacheKey + FileExtension);

    internal unsafe bool TryLoad(WasmtimeEngine engine, string cacheKey, out WasmtimeModuleHandle? module)
    {
        module = null;
        if (!TryEnsureInitialized(out var key))
        {
            return false;
        }

        var path = GetEntryPath(cacheKey);
        if (!File.Exists(path))
        {
            return false;
        }

        byte* snapshot = null;
        try
        {
            using var stream = File.OpenRead(path);
            var size = stream.Length;
            if (size <= HeaderLength || size > maxBytes || size > int.MaxValue)
            {
                return false;
            }

            Span<byte> header = stackalloc byte[HeaderLength];
            stream.ReadExactly(header);
            var payloadLength = (int)size - HeaderLength;
            using var image = OperatingSystem.IsLinux() && payloadLength >= 1024 * 1024
                ? SealedImage.TryCreate(stream.SafeFileHandle, payloadLength)
                : null;
            if (image is null)
            {
                snapshot = (byte*)NativeMemory.Alloc((nuint)payloadLength);
                stream.ReadExactly(new Span<byte>(snapshot, payloadLength));
            }

            var payload = image is null ? snapshot : image.Data;
            if (!TryVerifyEnvelope(header, new ReadOnlySpan<byte>(payload, payloadLength), cacheKey, key)
                || !TryDeserialize(engine, payload, payloadLength, image?.Path, out module))
            {
                TryDeleteFile(path);
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            NativeMemory.Free(snapshot);
        }

        TryTouchFile(path);
        return true;
    }

    private static unsafe bool TryDeserialize(
        WasmtimeEngine engine,
        byte* payload,
        int payloadLength,
        string? imagePath,
        out WasmtimeModuleHandle? module)
    {
        module = null;
        var engineHandle = engine.Handle;
        var addedRef = false;
        try
        {
            engineHandle.DangerousAddRef(ref addedRef);
            var handle = engineHandle.DangerousGetHandle();
            nint modPtr;
            if (imagePath is not null)
            {
                var fileError = WasmtimeNative.ModuleDeserializeFile(handle, imagePath, out modPtr);
                if (fileError == 0 && modPtr != 0)
                {
                    module = new WasmtimeModuleHandle(modPtr);
                    return true;
                }

                if (fileError != 0)
                {
                    WasmtimeNative.ErrorDelete(fileError);
                }
            }

            var err = WasmtimeNative.ModuleDeserialize(handle, payload, (nuint)payloadLength, out modPtr);
            if (err != 0 || modPtr == 0)
            {
                if (err != 0)
                {
                    WasmtimeNative.ErrorDelete(err);
                }

                return false;
            }

            module = new WasmtimeModuleHandle(modPtr);
            return true;
        }
        finally
        {
            if (addedRef)
            {
                engineHandle.DangerousRelease();
            }
        }
    }

    internal unsafe bool TryStore(WasmtimeModuleHandle module, string cacheKey)
    {
        ArgumentNullException.ThrowIfNull(module);

        if (!TryEnsureInitialized(out var key))
        {
            return false;
        }

        var keyBytes = Convert.FromHexString(cacheKey);
        if (keyBytes.Length != KeyLength)
        {
            return false;
        }

        WasmByteVec serialized = default;
        var addedRef = false;
        try
        {
            module.DangerousAddRef(ref addedRef);
            var err = WasmtimeNative.ModuleSerialize(module.DangerousGetHandle(), out serialized);
            if (err != 0 || serialized.Data is null || serialized.Size == 0)
            {
                if (err != 0)
                {
                    WasmtimeNative.ErrorDelete(err);
                }

                return false;
            }

            if (serialized.Size + HeaderLength > (nuint)maxBytes || serialized.Size > int.MaxValue - HeaderLength)
            {
                return false;
            }

            var payloadLen = (int)serialized.Size;
            var payload = new ReadOnlySpan<byte>(serialized.Data, payloadLen);
            Span<byte> header = stackalloc byte[HeaderLength];
            FileMagic.CopyTo(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], FormatVersion);
            keyBytes.CopyTo(header[8..]);
            BinaryPrimitives.WriteInt64LittleEndian(header[^8..], payloadLen);
            ComputeMac(key, header, payload, header.Slice(8 + KeyLength, TagLength));

            var targetPath = GetEntryPath(cacheKey);
            var tempPath = Path.Combine(cacheDirectory, $".{cacheKey}.{Guid.NewGuid():N}.tmp");
            try
            {
                WriteRestrictedFile(tempPath, header, payload);
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDeleteFile(tempPath);
                return false;
            }
        }
        finally
        {
            if (serialized.Data is not null)
            {
                WasmtimeNative.ByteVecDelete(ref serialized);
            }

            if (addedRef)
            {
                module.DangerousRelease();
            }
        }

        EnforceSizeBoundNow();
        return true;
    }

    public long MeasureBytes()
    {
        if (!Directory.Exists(cacheDirectory))
        {
            return 0;
        }

        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(cacheDirectory, "*" + FileExtension))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return total;
    }

    public int EnforceSizeBoundIfDue()
    {
        var now = time.GetTimestamp();
        var last = Volatile.Read(ref lastSweepTimestamp);
        if (last != 0 && time.GetElapsedTime(last, now) < SweepInterval)
        {
            return 0;
        }

        return EnforceSizeBoundNow(respectWriteGrace: true);
    }

    public int EnforceSizeBoundNow(bool respectWriteGrace = false)
    {
        lock (sweepGate)
        {
            Volatile.Write(ref lastSweepTimestamp, time.GetTimestamp());
            if (!Directory.Exists(cacheDirectory))
            {
                return 0;
            }

            var entries = new List<CacheEntry>();
            long totalBytes = 0;
            try
            {
                foreach (var path in Directory.EnumerateFiles(cacheDirectory, "*" + FileExtension))
                {
                    try
                    {
                        var info = new FileInfo(path);
                        var length = info.Length;
                        var touched = info.LastAccessTimeUtc > info.LastWriteTimeUtc
                            ? info.LastAccessTimeUtc
                            : info.LastWriteTimeUtc;
                        entries.Add(new CacheEntry(path, length, touched, info.LastWriteTimeUtc));
                        totalBytes += length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return 0;
            }

            if (totalBytes <= maxBytes)
            {
                return 0;
            }

            entries.Sort(static (left, right) => left.TouchedUtc.CompareTo(right.TouchedUtc));
            var targetBytes = (long)(maxBytes * TrimTargetRatio);
            var graceCutoff = time.GetUtcNow().UtcDateTime - ActiveWriteGrace;
            var deleted = 0;

            for (var i = 0; i < entries.Count && totalBytes > targetBytes; i++)
            {
                var entry = entries[i];
                if (respectWriteGrace && entry.WrittenUtc > graceCutoff)
                {
                    continue;
                }

                if (TryDeleteFile(entry.Path))
                {
                    totalBytes -= entry.Bytes;
                    deleted++;
                }
            }

            return deleted;
        }
    }

    private bool TryEnsureInitialized(out byte[] key)
    {
        var existing = Volatile.Read(ref hmacKey);
        if (existing is not null)
        {
            key = existing;
            return true;
        }

        lock (initGate)
        {
            if (hmacKey is not null)
            {
                key = hmacKey;
                return true;
            }

            try
            {
                EnsureDirectory0700(cacheDirectory);
                var keyPath = Path.Combine(cacheDirectory, KeyFileName);
                byte[] loaded;
                if (File.Exists(keyPath))
                {
                    loaded = File.ReadAllBytes(keyPath);
                    if (loaded.Length != KeyLength)
                    {
                        loaded = GenerateAndWriteKey(keyPath);
                    }
                }
                else
                {
                    loaded = GenerateAndWriteKey(keyPath);
                }

                Volatile.Write(ref hmacKey, loaded);
                key = loaded;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                key = [];
                return false;
            }
        }
    }

    private byte[] GenerateAndWriteKey(string keyPath)
    {
        var generated = new byte[KeyLength];
        RandomNumberGenerator.Fill(generated);
        var tempPath = Path.Combine(cacheDirectory, $".key.{Guid.NewGuid():N}.tmp");
        try
        {
            WriteRestrictedFile(tempPath, generated);
            try
            {
                File.Move(tempPath, keyPath, overwrite: false);
                return generated;
            }
            catch (IOException) when (File.Exists(keyPath))
            {
                TryDeleteFile(tempPath);
                var raced = File.ReadAllBytes(keyPath);
                return raced.Length == KeyLength ? raced : generated;
            }
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private static bool TryVerifyEnvelope(
        ReadOnlySpan<byte> header,
        ReadOnlySpan<byte> payload,
        string expectedCacheKey,
        byte[] key)
    {
        if (!header[..4].SequenceEqual(FileMagic)
            || BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != FormatVersion
            || BinaryPrimitives.ReadInt64LittleEndian(header[^8..]) != payload.Length
            || !CryptographicOperations.FixedTimeEquals(header.Slice(8, KeyLength), Convert.FromHexString(expectedCacheKey)))
        {
            return false;
        }

        Span<byte> computedTag = stackalloc byte[TagLength];
        ComputeMac(key, header, payload, computedTag);
        return CryptographicOperations.FixedTimeEquals(computedTag, header.Slice(8 + KeyLength, TagLength));
    }

    private static void ComputeMac(byte[] key, ReadOnlySpan<byte> header, ReadOnlySpan<byte> body, Span<byte> destination)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(header[..(8 + KeyLength)]);
        hmac.AppendData(header[^8..]);
        hmac.AppendData(body);
        hmac.GetHashAndReset(destination);
    }

    private static void EnsureDirectory0700(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path, mode);
            }
            else
            {
                File.SetUnixFileMode(path, mode);
            }
        }
        else
        {
            Directory.CreateDirectory(path);
        }
    }

    private static void WriteRestrictedFile(string path, ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload = default)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        stream.Write(header);
        stream.Write(payload);
    }

    private void TryTouchFile(string path)
    {
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            File.SetLastAccessTimeUtc(path, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private readonly record struct CacheEntry(string Path, long Bytes, DateTime TouchedUtc, DateTime WrittenUtc);
}
