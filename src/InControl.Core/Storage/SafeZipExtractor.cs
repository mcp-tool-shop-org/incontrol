using System.IO.Compression;
using System.Text;

namespace InControl.Core.Storage;

/// <summary>
/// Resource limits enforced during archive extraction and bounded entry reads.
/// </summary>
public sealed record SafeZipOptions
{
    /// <summary>
    /// Maximum actual decompressed bytes allowed for any single entry.
    /// </summary>
    public long MaxEntryBytes { get; init; } = 50L * 1024 * 1024;

    /// <summary>
    /// Maximum cumulative actual decompressed bytes allowed across the entire archive.
    /// </summary>
    public long MaxTotalBytes { get; init; } = 200L * 1024 * 1024;

    /// <summary>
    /// Maximum number of entries allowed in the archive.
    /// </summary>
    public int MaxEntryCount { get; init; } = 2000;

    /// <summary>
    /// Default limits for plugin package extraction.
    /// </summary>
    public static SafeZipOptions PluginDefault { get; } = new()
    {
        MaxEntryBytes = 50L * 1024 * 1024,
        MaxTotalBytes = 100L * 1024 * 1024,
        MaxEntryCount = 1000
    };

    /// <summary>
    /// Default limits for state backup restoration.
    /// </summary>
    public static SafeZipOptions BackupDefault { get; } = new()
    {
        MaxEntryBytes = 50L * 1024 * 1024,
        MaxTotalBytes = 500L * 1024 * 1024,
        MaxEntryCount = 10_000
    };

    /// <summary>
    /// Default limits for session archive import.
    /// </summary>
    public static SafeZipOptions SessionImportDefault { get; } = new()
    {
        MaxEntryBytes = 25L * 1024 * 1024,
        MaxTotalBytes = 250L * 1024 * 1024,
        MaxEntryCount = 10_000
    };
}

/// <summary>
/// Safe ZIP extraction and bounded entry reading utilities.
/// Enforces canonical destination containment, entry count caps, and actual streamed
/// decompressed byte caps without trusting ZIP header uncompressed-length fields.
/// </summary>
public static class SafeZipExtractor
{
    private const int CopyBufferSize = 81920;

    /// <summary>
    /// Extracts a ZIP archive on disk into <paramref name="destinationDirectory"/> while enforcing
    /// canonical path containment and actual streamed decompressed byte limits.
    /// </summary>
    public static async Task ExtractToDirectoryAsync(
        string archivePath,
        string destinationDirectory,
        SafeZipOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        using var archive = ZipFile.OpenRead(archivePath);
        await ExtractToDirectoryAsync(archive, destinationDirectory, options, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Extracts an opened <see cref="ZipArchive"/> into <paramref name="destinationDirectory"/> while
    /// enforcing canonical path containment and actual streamed decompressed byte limits.
    /// </summary>
    public static async Task ExtractToDirectoryAsync(
        ZipArchive archive,
        string destinationDirectory,
        SafeZipOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        var opts = ValidateOptions(options ?? new SafeZipOptions());

        if (archive.Entries.Count > opts.MaxEntryCount)
        {
            throw new InvalidDataException(
                $"Archive contains {archive.Entries.Count} entries, exceeding the maximum allowed {opts.MaxEntryCount}.");
        }

        var destRoot = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destRoot);
        var destRootWithSep = EnsureTrailingSeparator(destRoot);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        long totalBytesWritten = 0;
        var buffer = new byte[CopyBufferSize];

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            var normalizedEntry = NormalizeAndValidateRelativeEntryPath(entry.FullName);
            var targetPath = Path.GetFullPath(Path.Combine(destRoot, normalizedEntry));

            if (string.Equals(targetPath, destRoot, comparison))
            {
                if (IsDirectoryEntry(entry))
                {
                    continue;
                }

                throw new InvalidDataException(
                    $"Archive entry '{entry.FullName}' resolves to the destination root.");
            }

            if (!targetPath.StartsWith(destRootWithSep, comparison))
            {
                throw new InvalidDataException(
                    $"Archive entry '{entry.FullName}' escapes the destination directory.");
            }

            if (IsDirectoryEntry(entry))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            long entryBytesWritten = 0;
            await using var source = entry.Open();
            await using var target = new FileStream(
                targetPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                CopyBufferSize,
                FileOptions.Asynchronous);

            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                entryBytesWritten += read;
                if (entryBytesWritten > opts.MaxEntryBytes)
                {
                    throw new InvalidDataException(
                        $"Archive entry '{entry.FullName}' exceeds maximum allowed uncompressed size of {opts.MaxEntryBytes} bytes.");
                }

                totalBytesWritten += read;
                if (totalBytesWritten > opts.MaxTotalBytes)
                {
                    throw new InvalidDataException(
                        $"Archive exceeds maximum allowed total uncompressed size of {opts.MaxTotalBytes} bytes.");
                }

                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Reads a ZIP entry as UTF-8 text while capping actual streamed decompressed bytes.
    /// </summary>
    public static async Task<string> ReadEntryTextBoundedAsync(
        ZipArchiveEntry entry,
        long maxBytes,
        Encoding? encoding = null,
        CancellationToken ct = default)
    {
        var (text, _) = await ReadEntryTextWithCountBoundedAsync(entry, maxBytes, encoding, ct).ConfigureAwait(false);
        return text;
    }

    /// <summary>
    /// Reads a ZIP entry as text while capping actual streamed decompressed bytes and returning
    /// the exact decompressed byte count read.
    /// </summary>
    public static async Task<(string Text, long BytesRead)> ReadEntryTextWithCountBoundedAsync(
        ZipArchiveEntry entry,
        long maxBytes,
        Encoding? encoding = null,
        CancellationToken ct = default)
    {
        var bytes = await ReadEntryBytesBoundedAsync(entry, maxBytes, ct).ConfigureAwait(false);
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, encoding ?? Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        return (text, bytes.LongLength);
    }

    /// <summary>
    /// Reads a ZIP entry's raw decompressed bytes while capping actual streamed bytes read.
    /// </summary>
    public static async Task<byte[]> ReadEntryBytesBoundedAsync(
        ZipArchiveEntry entry,
        long maxBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (maxBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "Maximum bytes cannot be negative.");
        }

        await using var source = entry.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[Math.Min(CopyBufferSize, (int)Math.Min(maxBytes + 1, int.MaxValue))];
        if (buffer.Length == 0)
        {
            buffer = new byte[1];
        }

        long totalRead = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new InvalidDataException(
                    $"Archive entry '{entry.FullName}' exceeds maximum allowed uncompressed size of {maxBytes} bytes.");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static SafeZipOptions ValidateOptions(SafeZipOptions options)
    {
        if (options.MaxEntryBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxEntryBytes must be positive.");
        }

        if (options.MaxTotalBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTotalBytes must be positive.");
        }

        if (options.MaxEntryCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxEntryCount must be positive.");
        }

        return options;
    }

    private static bool IsDirectoryEntry(ZipArchiveEntry entry) =>
        string.IsNullOrEmpty(entry.Name)
        && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'));

    private static string NormalizeAndValidateRelativeEntryPath(string entryFullName)
    {
        if (string.IsNullOrWhiteSpace(entryFullName))
        {
            throw new InvalidDataException("Archive contains an entry with an empty path.");
        }

        if (entryFullName.Contains('\0'))
        {
            throw new InvalidDataException("Archive entry path contains a NUL character.");
        }

        // Normalize archive slashes and reject rooted or drive-qualified paths up front.
        var normalizedEntry = entryFullName.Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);

        if (Path.IsPathRooted(normalizedEntry)
            || normalizedEntry.StartsWith(Path.DirectorySeparatorChar)
            || (normalizedEntry.Length >= 2 && normalizedEntry[1] == ':'))
        {
            throw new InvalidDataException($"Archive entry '{entryFullName}' uses a rooted path outside the destination.");
        }

        return normalizedEntry;
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
}
