using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using InControl.Core.Errors;
using InControl.Services.Storage;
using Xunit;

namespace InControl.Services.Tests.Storage;

public class FileStoreTests : IDisposable
{
    private readonly string _testRoot;
    private readonly FileStore _store;
    private readonly Mock<ILogger<FileStore>> _loggerMock;

    public FileStoreTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), $"InControlTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testRoot);

        _loggerMock = new Mock<ILogger<FileStore>>();
        _store = new FileStore(_loggerMock.Object, _testRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Fact]
    public void AppDataPath_ReturnsConfiguredRoot()
    {
        _store.AppDataPath.Should().Be(_testRoot);
    }

    [Fact]
    public void IsPathAllowed_AllowsPathsWithinRoot()
    {
        var path = Path.Combine(_testRoot, "subdir", "file.txt");

        _store.IsPathAllowed(path).Should().BeTrue();
    }

    [Fact]
    public void IsPathAllowed_RejectsPathsOutsideRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "outside.txt");

        _store.IsPathAllowed(path).Should().BeFalse();
    }

    [Fact]
    public void IsPathAllowed_RejectsSiblingDirectoryExtendingRoot()
    {
        var root = Path.GetFullPath(_testRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var inside = root + Path.DirectorySeparatorChar + "inside.txt";
        var siblingRoot = root + "extra";
        Directory.CreateDirectory(siblingRoot);

        try
        {
            var outside = Path.Combine(siblingRoot, "secret.txt");

            outside.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                .Should().BeFalse();
            inside.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                .Should().BeTrue();
            _store.IsPathAllowed(outside).Should().BeFalse();
            _store.IsPathAllowed(inside).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(siblingRoot))
            {
                Directory.Delete(siblingRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void IsPathAllowed_RejectsTraversalAttempts()
    {
        var path = Path.Combine(_testRoot, "..", "escaped.txt");

        _store.IsPathAllowed(path).Should().BeFalse();
    }

    [Fact]
    public async Task WriteTextAsync_CreatesFile()
    {
        var result = await _store.WriteTextAsync("test.txt", "Hello, World!");

        result.IsSuccess.Should().BeTrue();
        var fullPath = _store.GetFullPath("test.txt");
        File.Exists(fullPath).Should().BeTrue();
        File.ReadAllText(fullPath).Should().Be("Hello, World!");
    }

    [Fact]
    public async Task WriteTextAsync_CreatesDirectories()
    {
        var result = await _store.WriteTextAsync("subdir/nested/test.txt", "Content");

        result.IsSuccess.Should().BeTrue();
        var fullPath = _store.GetFullPath("subdir/nested/test.txt");
        File.Exists(fullPath).Should().BeTrue();
    }

    [Fact]
    public async Task WriteTextAsync_RejectsPathTraversal()
    {
        var result = await _store.WriteTextAsync("../escape.txt", "Malicious");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(ErrorCode.PathNotAllowed);
    }

    [Fact]
    public async Task WriteTextAsync_RejectsAbsolutePaths()
    {
        var result = await _store.WriteTextAsync("/etc/passwd", "Malicious");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(ErrorCode.PathNotAllowed);
    }

    [Fact]
    public async Task ReadTextAsync_ReturnsContent()
    {
        await _store.WriteTextAsync("read-test.txt", "Expected content");

        var result = await _store.ReadTextAsync("read-test.txt");

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be("Expected content");
    }

    [Fact]
    public async Task ReadTextAsync_ReturnsErrorForMissingFile()
    {
        var result = await _store.ReadTextAsync("nonexistent.txt");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(ErrorCode.FileNotFound);
    }

    [Fact]
    public async Task ReadTextAsync_RejectsPathTraversal()
    {
        var result = await _store.ReadTextAsync("../../etc/passwd");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(ErrorCode.PathNotAllowed);
    }

    [Fact]
    public async Task WriteBytesAsync_WritesData()
    {
        var data = new byte[] { 1, 2, 3, 4, 5 };

        var result = await _store.WriteBytesAsync("binary.dat", data);

        result.IsSuccess.Should().BeTrue();
        var read = await File.ReadAllBytesAsync(_store.GetFullPath("binary.dat"));
        read.Should().BeEquivalentTo(data);
    }

    [Fact]
    public async Task ReadBytesAsync_ReturnsData()
    {
        var data = new byte[] { 10, 20, 30 };
        await _store.WriteBytesAsync("binary-read.dat", data);

        var result = await _store.ReadBytesAsync("binary-read.dat");

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeEquivalentTo(data);
    }

    [Fact]
    public async Task DeleteAsync_RemovesFile()
    {
        await _store.WriteTextAsync("to-delete.txt", "Temporary");

        var result = await _store.DeleteAsync("to-delete.txt");

        result.IsSuccess.Should().BeTrue();
        File.Exists(_store.GetFullPath("to-delete.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteAsync_SucceedsForNonexistentFile()
    {
        var result = await _store.DeleteAsync("never-existed.txt");

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task DeleteAsync_RejectsPathTraversal()
    {
        var result = await _store.DeleteAsync("../important.txt");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(ErrorCode.PathNotAllowed);
    }

    [Fact]
    public async Task ExistsAsync_ReturnsTrueForExistingFile()
    {
        await _store.WriteTextAsync("exists.txt", "I exist");

        var exists = await _store.ExistsAsync("exists.txt");

        exists.Should().BeTrue();
    }

    [Fact]
    public async Task ExistsAsync_ReturnsFalseForMissingFile()
    {
        var exists = await _store.ExistsAsync("missing.txt");

        exists.Should().BeFalse();
    }

    [Fact]
    public async Task ExistsAsync_ReturnsFalseForTraversalPath()
    {
        var exists = await _store.ExistsAsync("../escape.txt");

        exists.Should().BeFalse();
    }

    [Fact]
    public async Task ListFilesAsync_ReturnsMatchingFiles()
    {
        await _store.WriteTextAsync("list/file1.txt", "A");
        await _store.WriteTextAsync("list/file2.txt", "B");
        await _store.WriteTextAsync("list/file3.json", "C");

        var result = await _store.ListFilesAsync("list", "*.txt");

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().HaveCount(2);
        result.Value.Should().Contain(f => f.Contains("file1.txt"));
        result.Value.Should().Contain(f => f.Contains("file2.txt"));
    }

    [Fact]
    public async Task ListFilesAsync_ReturnsEmptyForNonexistentDirectory()
    {
        var result = await _store.ListFilesAsync("nonexistent");

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeEmpty();
    }

    [Fact]
    public async Task ListFilesAsync_RejectsPathTraversal()
    {
        var result = await _store.ListFilesAsync("../");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(ErrorCode.PathNotAllowed);
    }

    [Fact]
    public void GetFullPath_ReturnsResolvedPath()
    {
        var fullPath = _store.GetFullPath("subdir/file.txt");

        fullPath.Should().StartWith(_testRoot);
        fullPath.Should().EndWith("file.txt");
    }

    [Fact]
    public async Task WriteTextAsync_HandlesEmptyPath()
    {
        var result = await _store.WriteTextAsync("", "Content");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(ErrorCode.InvalidArgument);
    }

    [Fact]
    public async Task WriteTextAsync_WhenTheFileCannotBeReplaced_LeavesItWhole()
    {
        if (!OperatingSystem.IsWindows())
        {
            // POSIX rename replaces an open file atomically without error; mandatory share-lock conflicts are Windows-only.
            return;
        }

        await _store.WriteTextAsync("keep.txt", "original content");
        var path = _store.GetFullPath("keep.txt");

        // An open reader blocks the swap. The old file must stay whole and the failure must be
        // reported. An in-place truncate would have rewritten it under the reader.
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var before = reader.Length;

        var result = await _store.WriteTextAsync("keep.txt", "new");

        result.IsFailure.Should().BeTrue();
        reader.Length.Should().Be(before);
        (await _store.ReadTextAsync("keep.txt")).Value.Should().Be("original content");
        Directory.GetFiles(_testRoot).Select(Path.GetFileName).Should().Equal("keep.txt");
    }

    [Fact]
    public async Task WriteBytesAsync_WhenTheFileCannotBeReplaced_LeavesItWhole()
    {
        if (!OperatingSystem.IsWindows())
        {
            // POSIX rename replaces an open file atomically without error; mandatory share-lock conflicts are Windows-only.
            return;
        }

        await _store.WriteBytesAsync("keep.bin", [1, 2, 3, 4, 5, 6]);
        var path = _store.GetFullPath("keep.bin");

        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        var result = await _store.WriteBytesAsync("keep.bin", [9]);

        result.IsFailure.Should().BeTrue();
        reader.Length.Should().Be(6);
        (await _store.ReadBytesAsync("keep.bin")).Value.Should().Equal(1, 2, 3, 4, 5, 6);
    }

    [Fact]
    public async Task WriteTextAsync_LeavesNoTempFileBehind()
    {
        await _store.WriteTextAsync("once.json", "{}");
        await _store.WriteTextAsync("once.json", "{\"a\":1}");

        Directory.GetFiles(_testRoot).Select(Path.GetFileName).Should().Equal("once.json");
    }

    [Fact]
    public async Task WriteTextAsync_WhenTheWriteFails_KeepsTheOldFileAndLeavesNoTempFile()
    {
        await _store.WriteTextAsync("stay.txt", "old");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await _store.WriteTextAsync("stay.txt", "new", cts.Token);

        result.IsFailure.Should().BeTrue();
        (await _store.ReadTextAsync("stay.txt")).Value.Should().Be("old");
        Directory.GetFiles(_testRoot).Select(Path.GetFileName).Should().Equal("stay.txt");
    }

    [Fact]
    public async Task WriteTextAsync_HandlesWhitespacePath()
    {
        var result = await _store.WriteTextAsync("   ", "Content");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(ErrorCode.InvalidArgument);
    }

    [Fact]
    public async Task WriteTextAsync_StreamsUtf8BomAndLargeUnicodeContentAccurately()
    {
        // Empty text still emits exact UTF-8 BOM.
        (await _store.WriteTextAsync("empty.txt", string.Empty)).IsSuccess.Should().BeTrue();
        var emptyBytes = await File.ReadAllBytesAsync(_store.GetFullPath("empty.txt"));
        emptyBytes.Should().Equal(0xEF, 0xBB, 0xBF);

        // Multi-chunk (>64 KB) text with multi-byte Unicode / surrogate pairs round-trips identically with BOM.
        var segment = "Hello 世界 🚀 — streaming UTF-8 test!\n";
        var large = string.Concat(Enumerable.Repeat(segment, 3000));
        (await _store.WriteTextAsync("large.txt", large)).IsSuccess.Should().BeTrue();

        var rawBytes = await File.ReadAllBytesAsync(_store.GetFullPath("large.txt"));
        rawBytes[..3].Should().Equal(0xEF, 0xBB, 0xBF);
        (await _store.ReadTextAsync("large.txt")).Value.Should().Be(large);
    }
}
