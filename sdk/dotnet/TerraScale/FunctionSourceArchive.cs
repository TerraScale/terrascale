#if NET11_0_OR_GREATER
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace TerraScale;

public readonly union FunctionSourceArchiveOutcome(FunctionSourceArchive, FunctionSourceArchiveInvalid);

public sealed record FunctionSourceArchiveInvalid(string Message);

public sealed record FunctionSourceArchive(ReadOnlyMemory<byte> Bytes, int FileCount, long SourceBytes)
{
    public const int MaxFiles = 2000;
    public const long MaxCompressedBytes = 10L * 1024 * 1024;

    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    public static FunctionSourceArchiveOutcome Pack(IReadOnlyList<FunctionSourceEntry> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count is 0)
        {
            return new FunctionSourceArchiveInvalid("Add at least one source file.");
        }

        if (files.Count > MaxFiles)
        {
            return new FunctionSourceArchiveInvalid($"A function can have at most {MaxFiles} source files.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (PathProblem(file.Path) is { } problem)
            {
                return new FunctionSourceArchiveInvalid(problem);
            }

            if (!seen.Add(file.Path))
            {
                return new FunctionSourceArchiveInvalid($"{file.Path} is listed twice.");
            }
        }

        using var output = new MemoryStream();
        long sourceBytes = 0;
        using (var zstd = new ZstandardStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var tar = new TarWriter(zstd, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var file in files.OrderBy(static file => file.Path, StringComparer.Ordinal))
            {
                var bytes = Encoding.UTF8.GetBytes(file.Text);
                sourceBytes += bytes.Length;
                var entry = new PaxTarEntry(TarEntryType.RegularFile, file.Path, new Dictionary<string, string>(StringComparer.Ordinal))
                {
                    ModificationTime = Epoch,
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                    Uid = 0,
                    Gid = 0,
                    DataStream = new MemoryStream(bytes, writable: false),
                };
                tar.WriteEntry(entry);
            }
        }

        if (output.Length > MaxCompressedBytes)
        {
            return new FunctionSourceArchiveInvalid($"The sources are {output.Length / 1024 / 1024} MiB compressed; the limit is {MaxCompressedBytes / 1024 / 1024} MiB.");
        }

        return new FunctionSourceArchive(output.ToArray(), files.Count, sourceBytes);
    }

    public static string? PathProblem(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length is 0 or > 256)
        {
            return "A source path has 1 to 256 characters.";
        }

        if (path.StartsWith('/') || path.Contains('\\', StringComparison.Ordinal) || path.Contains("//", StringComparison.Ordinal) || path.EndsWith('/'))
        {
            return $"{path} must be a relative path with / between folders.";
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment is "." or ".." || segment.Any(static c => char.IsControl(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|'))
            {
                return $"{path} contains a folder or file name that is not allowed.";
            }
        }

        return null;
    }
}
#endif
