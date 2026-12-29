using System.IO.Compression;
using System.Text;
using FluentAssertions;
using InControl.Core.Storage;
using Xunit;

namespace InControl.Core.Tests.Storage;

public class SafeZipExtractorTests : IDisposable
{
    private readonly string _testDir;

    public SafeZipExtractorTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"SafeZipTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, recursive: true);
    }

    [Fact]
    public async Task ExtractToDirectoryAsync_ValidArchive_ExtractsAllFiles()
    {
        var zipPath = CreateZip(("a.txt", "hello"), ("sub/b.txt", "world"));
        var dest = Path.Combine(_testDir, "out");

        await SafeZipExtractor.ExtractToDirectoryAsync(zipPath, dest);

        (await File.ReadAllTextAsync(Path.Combine(dest, "a.txt"))).Should().Be("hello");
        (await File.ReadAllTextAsync(Path.Combine(dest, "sub", "b.txt"))).Should().Be("world");
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("sub/../../escape.txt")]
    [InlineData("..\\escape.txt")]
    [InlineData("/rooted.txt")]
    [InlineData("C:\\rooted.txt")]
    public async Task ExtractToDirectoryAsync_PathTraversalEntry_ThrowsInvalidDataException(string maliciousEntry)
    {
        var zipPath = CreateZip((maliciousEntry, "pwned"));
        var dest = Path.Combine(_testDir, "safe-dest");

        var act = () => SafeZipExtractor.ExtractToDirectoryAsync(zipPath, dest);

        await act.Should().ThrowAsync<InvalidDataException>();
        File.Exists(Path.Combine(_testDir, "escape.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task ExtractToDirectoryAsync_ZipBombExceedingPerEntryCap_ThrowsInvalidDataException()
    {
        // Highly compressible payload (512 KB of zeros compresses to < 1 KB).
        var payload = new string('0', 512 * 1024);
        var zipPath = CreateZip(("bomb.txt", payload));
        var dest = Path.Combine(_testDir, "bomb-out");
        var options = new SafeZipOptions
        {
            MaxEntryBytes = 64 * 1024,
            MaxTotalBytes = 1024 * 1024,
            MaxEntryCount = 10
        };

        var act = () => SafeZipExtractor.ExtractToDirectoryAsync(zipPath, dest, options);

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*exceeds maximum allowed uncompressed size*");
    }

    [Fact]
    public async Task ExtractToDirectoryAsync_CumulativeBytesExceedingTotalCap_ThrowsInvalidDataException()
    {
        var chunk = new string('A', 40 * 1024);
        var zipPath = CreateZip(("1.txt", chunk), ("2.txt", chunk), ("3.txt", chunk));
        var dest = Path.Combine(_testDir, "total-out");
        var options = new SafeZipOptions
        {
            MaxEntryBytes = 64 * 1024,
            MaxTotalBytes = 100 * 1024,
            MaxEntryCount = 10
        };

        var act = () => SafeZipExtractor.ExtractToDirectoryAsync(zipPath, dest, options);

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*total uncompressed size*");
    }

    [Fact]
    public async Task ExtractToDirectoryAsync_EntryCountExceedingCap_ThrowsInvalidDataException()
    {
        var zipPath = CreateZip(("1.txt", "a"), ("2.txt", "b"), ("3.txt", "c"), ("4.txt", "d"));
        var dest = Path.Combine(_testDir, "count-out");
        var options = new SafeZipOptions
        {
            MaxEntryBytes = 1024,
            MaxTotalBytes = 10240,
            MaxEntryCount = 3
        };

        var act = () => SafeZipExtractor.ExtractToDirectoryAsync(zipPath, dest, options);

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*exceeding the maximum allowed*");
    }

    [Fact]
    public async Task ReadEntryTextBoundedAsync_RespectsByteLimit()
    {
        var zipPath = CreateZip(("small.txt", "ok"), ("large.txt", new string('x', 4096)));

        using var archive = ZipFile.OpenRead(zipPath);
        var smallText = await SafeZipExtractor.ReadEntryTextBoundedAsync(archive.GetEntry("small.txt")!, maxBytes: 100);
        smallText.Should().Be("ok");

        var act = () => SafeZipExtractor.ReadEntryTextBoundedAsync(archive.GetEntry("large.txt")!, maxBytes: 1024);
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task ReadEntryBytesBoundedAsync_HandlesNegativeAndZeroLimits()
    {
        var zipPath = CreateZip(("empty.txt", ""), ("nonempty.txt", "a"));

        using var archive = ZipFile.OpenRead(zipPath);
        var negAct = () => SafeZipExtractor.ReadEntryBytesBoundedAsync(archive.GetEntry("empty.txt")!, maxBytes: -1);
        await negAct.Should().ThrowAsync<ArgumentOutOfRangeException>();

        var empty = await SafeZipExtractor.ReadEntryBytesBoundedAsync(archive.GetEntry("empty.txt")!, maxBytes: 0);
        empty.Should().BeEmpty();

        var overflowAct = () => SafeZipExtractor.ReadEntryBytesBoundedAsync(archive.GetEntry("nonempty.txt")!, maxBytes: 0);
        await overflowAct.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData(0, 1024, 10)]
    [InlineData(1024, 0, 10)]
    [InlineData(1024, 1024, 0)]
    public async Task ExtractToDirectoryAsync_InvalidOptions_ThrowsArgumentOutOfRangeException(
        long maxEntryBytes,
        long maxTotalBytes,
        int maxEntryCount)
    {
        var zipPath = CreateZip(("a.txt", "ok"));
        var dest = Path.Combine(_testDir, "bad-opts");
        var options = new SafeZipOptions
        {
            MaxEntryBytes = maxEntryBytes,
            MaxTotalBytes = maxTotalBytes,
            MaxEntryCount = maxEntryCount
        };

        var act = () => SafeZipExtractor.ExtractToDirectoryAsync(zipPath, dest, options);
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ExtractToDirectoryAsync_HandlesExplicitDirectoryAndRootDirectoryEntries()
    {
        var zipPath = Path.Combine(_testDir, "dirs.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            archive.CreateEntry("./");
            archive.CreateEntry("empty-dir/");
            var fileEntry = archive.CreateEntry("empty-dir/file.txt");
            using var writer = new StreamWriter(fileEntry.Open(), new UTF8Encoding(false));
            await writer.WriteAsync("inside");
        }

        var dest = Path.Combine(_testDir, "dirs-out");
        await SafeZipExtractor.ExtractToDirectoryAsync(zipPath, dest);

        Directory.Exists(Path.Combine(dest, "empty-dir")).Should().BeTrue();
        (await File.ReadAllTextAsync(Path.Combine(dest, "empty-dir", "file.txt"))).Should().Be("inside");
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("bad\0name.txt")]
    [InlineData(".")]
    public async Task ExtractToDirectoryAsync_RejectsInvalidOrRootResolvingEntries(string invalidEntryName)
    {
        var zipPath = CreateZip((invalidEntryName, "payload"));
        var dest = Path.Combine(_testDir, "invalid-entry-out");

        var act = () => SafeZipExtractor.ExtractToDirectoryAsync(zipPath, dest);
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    private string CreateZip(params (string Name, string Content)[] entries)
    {
        var path = Path.Combine(_testDir, $"{Guid.NewGuid():N}.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }

        return path;
    }
}
