using FluentAssertions;
using InControl.Core.Export;
using InControl.Core.Models;
using Xunit;

namespace InControl.Core.Tests.Export;

public class SessionExporterTests : IDisposable
{
    private readonly string _testDir;
    private readonly Conversation _testConversation;

    public SessionExporterTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"export-tests-{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDir);

        _testConversation = new Conversation
        {
            Id = Guid.NewGuid(),
            Title = "Test Conversation",
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            ModifiedAt = DateTimeOffset.UtcNow,
            Model = "llama3.2",
            SystemPrompt = "You are a helpful assistant.",
            Messages =
            [
                Message.User("Hello, how are you?"),
                Message.Assistant("I'm doing well, thank you for asking!", "llama3.2"),
                Message.User("What's 2 + 2?"),
                Message.Assistant("2 + 2 equals 4.", "llama3.2")
            ]
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
        {
            Directory.Delete(_testDir, recursive: true);
        }
    }

    [Fact]
    public void ToMarkdown_IncludesTitle()
    {
        var markdown = SessionExporter.ToMarkdown(_testConversation);

        markdown.Should().Contain("# Test Conversation");
    }

    [Fact]
    public void ToMarkdown_IncludesMetadata()
    {
        var markdown = SessionExporter.ToMarkdown(_testConversation);

        markdown.Should().Contain("**Created:**");
        markdown.Should().Contain("**Modified:**");
        markdown.Should().Contain("**Model:** llama3.2");
    }

    [Fact]
    public void ToMarkdown_IncludesSystemPrompt()
    {
        var markdown = SessionExporter.ToMarkdown(_testConversation);

        markdown.Should().Contain("## System Prompt");
        markdown.Should().Contain("You are a helpful assistant.");
    }

    [Fact]
    public void ToMarkdown_IncludesAllMessages()
    {
        var markdown = SessionExporter.ToMarkdown(_testConversation);

        markdown.Should().Contain("**User**");
        markdown.Should().Contain("**Assistant**");
        markdown.Should().Contain("Hello, how are you?");
        markdown.Should().Contain("I'm doing well, thank you for asking!");
        markdown.Should().Contain("What's 2 + 2?");
        markdown.Should().Contain("2 + 2 equals 4.");
    }

    [Fact]
    public void ToMarkdown_IncludesExportFooter()
    {
        var markdown = SessionExporter.ToMarkdown(_testConversation);

        markdown.Should().Contain("*Exported from InControl");
    }

    [Fact]
    public void ToJson_ProducesValidJson()
    {
        var json = SessionExporter.ToJson(_testConversation);

        json.Should().NotBeNullOrEmpty();
        json.Should().Contain("\"version\"");
        json.Should().Contain("\"exportedAt\"");
        json.Should().Contain("\"conversation\"");
    }

    [Fact]
    public void ToJson_IncludesConversationData()
    {
        var json = SessionExporter.ToJson(_testConversation);

        json.Should().Contain("\"title\"");
        json.Should().Contain("Test Conversation");
        json.Should().Contain("\"messages\"");
    }

    [Fact]
    public async Task ExportToFileAsync_CreatesMarkdownFile()
    {
        var outputPath = Path.Combine(_testDir, "export.md");

        var result = await SessionExporter.ExportToFileAsync(
            _testConversation,
            ExportFormat.Markdown,
            outputPath);

        result.IsSuccess.Should().BeTrue();
        File.Exists(outputPath).Should().BeTrue();

        var content = await File.ReadAllTextAsync(outputPath);
        content.Should().Contain("# Test Conversation");
    }

    [Fact]
    public async Task ExportToFileAsync_CreatesJsonFile()
    {
        var outputPath = Path.Combine(_testDir, "export.json");

        var result = await SessionExporter.ExportToFileAsync(
            _testConversation,
            ExportFormat.Json,
            outputPath);

        result.IsSuccess.Should().BeTrue();
        File.Exists(outputPath).Should().BeTrue();

        var content = await File.ReadAllTextAsync(outputPath);
        content.Should().Contain("\"conversation\"");
    }

    [Fact]
    public async Task ExportToFileAsync_GeneratesFilename_WhenPathNotProvided()
    {
        var result = await SessionExporter.ExportToFileAsync(
            _testConversation,
            ExportFormat.Markdown);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBeNull();
        result.Value!.Should().EndWith(".md");
        File.Exists(result.Value).Should().BeTrue();

        // Cleanup
        File.Delete(result.Value!);
    }

    [Fact]
    public async Task ExportAllAsync_CreatesArchive()
    {
        var conversations = new[] { _testConversation };
        var outputPath = Path.Combine(_testDir, "export.zip");

        var result = await SessionExporter.ExportAllAsync(conversations, outputPath);

        result.IsSuccess.Should().BeTrue();
        File.Exists(outputPath).Should().BeTrue();
    }

    [Fact]
    public async Task ExportAllAsync_IncludesManifest()
    {
        var conversations = new[] { _testConversation };
        var outputPath = Path.Combine(_testDir, "export-manifest.zip");

        var result = await SessionExporter.ExportAllAsync(conversations, outputPath);

        result.IsSuccess.Should().BeTrue();

        using var archive = System.IO.Compression.ZipFile.OpenRead(outputPath);
        archive.Entries.Should().Contain(e => e.FullName == "manifest.json");

        var manifest = ReadManifest(archive);
        manifest.ConversationCount.Should().Be(1);
        manifest.Version.Should().Be(1);
    }

    [Fact]
    public async Task ExportAllAsync_SinglePassSequence_ManifestCountMatchesConversationEntries()
    {
        var outputPath = Path.Combine(_testDir, "export-single-pass.zip");
        var source = new SinglePassSequence(
        [
            _testConversation with { Id = Guid.NewGuid(), Title = "One" },
            _testConversation with { Id = Guid.NewGuid(), Title = "Two" },
            _testConversation with { Id = Guid.NewGuid(), Title = "Three" }
        ]);

        var result = await SessionExporter.ExportAllAsync(source, outputPath);

        result.IsSuccess.Should().BeTrue(result.Error?.Message);
        source.EnumerationCount.Should().Be(1);

        using var archive = System.IO.Compression.ZipFile.OpenRead(outputPath);
        ReadManifest(archive).ConversationCount.Should().Be(3);
        archive.Entries.Count(e => e.FullName.StartsWith("conversations/")).Should().Be(3);
    }

    [Fact]
    public async Task ExportAllAsync_EmptySequence_WritesManifestWithZeroAndNoConversations()
    {
        var outputPath = Path.Combine(_testDir, "export-empty.zip");

        var result = await SessionExporter.ExportAllAsync(Array.Empty<Conversation>(), outputPath);

        result.IsSuccess.Should().BeTrue();
        using var archive = System.IO.Compression.ZipFile.OpenRead(outputPath);
        ReadManifest(archive).ConversationCount.Should().Be(0);
        archive.Entries.Should().NotContain(e => e.FullName.StartsWith("conversations/"));
    }

    [Fact]
    public async Task ExportAllAsync_CancelledToken_ReturnsCancelledError()
    {
        var outputPath = Path.Combine(_testDir, "export-cancelled.zip");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await SessionExporter.ExportAllAsync([_testConversation], outputPath, cts.Token);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(InControl.Core.Errors.ErrorCode.Cancelled);
    }

    [Fact]
    public async Task ExportAllAsync_UnwritablePath_ReturnsFileOperationFailed()
    {
        // The "directory" is a file, so the archive cannot be created beneath it.
        var blocker = Path.Combine(_testDir, "blocker");
        await File.WriteAllTextAsync(blocker, "x");

        var result = await SessionExporter.ExportAllAsync(
            [_testConversation], Path.Combine(blocker, "sub", "export.zip"));

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(InControl.Core.Errors.ErrorCode.FileOperationFailed);
    }

    private static ExportManifest ReadManifest(System.IO.Compression.ZipArchive archive)
    {
        var entry = archive.GetEntry("manifest.json");
        entry.Should().NotBeNull();
        using var reader = new StreamReader(entry!.Open());
        var json = reader.ReadToEnd();
        return System.Text.Json.JsonSerializer.Deserialize<ExportManifest>(
            json,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    /// <summary>A sequence that fails the second time it is enumerated.</summary>
    private sealed class SinglePassSequence(IReadOnlyList<Conversation> items) : IEnumerable<Conversation>
    {
        public int EnumerationCount { get; private set; }

        public IEnumerator<Conversation> GetEnumerator()
        {
            EnumerationCount++;
            if (EnumerationCount > 1)
            {
                throw new InvalidOperationException("Sequence was enumerated more than once.");
            }

            return items.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task ExportAllAsync_IncludesConversations()
    {
        var conversations = new[] { _testConversation };
        var outputPath = Path.Combine(_testDir, "export-conversations.zip");

        var result = await SessionExporter.ExportAllAsync(conversations, outputPath);

        result.IsSuccess.Should().BeTrue();

        using var archive = System.IO.Compression.ZipFile.OpenRead(outputPath);
        archive.Entries.Should().Contain(e => e.FullName.StartsWith("conversations/"));
    }
}

public class SessionImporterTests : IDisposable
{
    private readonly string _testDir;

    public SessionImporterTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"import-tests-{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
        {
            Directory.Delete(_testDir, recursive: true);
        }
    }

    [Fact]
    public async Task ImportFromJsonAsync_ReturnsError_WhenFileNotFound()
    {
        var nonExistentPath = Path.Combine(_testDir, "nonexistent.json");

        var result = await SessionImporter.ImportFromJsonAsync(nonExistentPath);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(InControl.Core.Errors.ErrorCode.FileNotFound);
    }

    [Fact]
    public async Task ImportFromJsonAsync_ImportsExportedConversation()
    {
        var original = new Conversation
        {
            Id = Guid.NewGuid(),
            Title = "Original Conversation",
            CreatedAt = DateTimeOffset.UtcNow,
            ModifiedAt = DateTimeOffset.UtcNow,
            Messages = [Message.User("Test message")]
        };

        var exportPath = Path.Combine(_testDir, "exported.json");
        await SessionExporter.ExportToFileAsync(original, ExportFormat.Json, exportPath);

        var result = await SessionImporter.ImportFromJsonAsync(exportPath);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBeNull();
        result.Value!.Title.Should().Contain("Original Conversation");
        result.Value.Title.Should().Contain("(Imported)");
        result.Value.Id.Should().NotBe(original.Id); // New ID assigned
    }

    [Fact]
    public async Task ImportFromJsonAsync_PreservesMessages()
    {
        var original = new Conversation
        {
            Id = Guid.NewGuid(),
            Title = "Conversation with Messages",
            CreatedAt = DateTimeOffset.UtcNow,
            ModifiedAt = DateTimeOffset.UtcNow,
            Messages =
            [
                Message.User("First message"),
                Message.Assistant("Response")
            ]
        };

        var exportPath = Path.Combine(_testDir, "with-messages.json");
        await SessionExporter.ExportToFileAsync(original, ExportFormat.Json, exportPath);

        var result = await SessionImporter.ImportFromJsonAsync(exportPath);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBeNull();
        result.Value!.Messages.Should().HaveCount(2);
        result.Value.Messages[0].Content.Should().Be("First message");
        result.Value.Messages[1].Content.Should().Be("Response");
    }

    [Fact]
    public async Task ImportFromArchiveAsync_ReturnsError_WhenFileNotFound()
    {
        var nonExistentPath = Path.Combine(_testDir, "nonexistent.zip");

        var result = await SessionImporter.ImportFromArchiveAsync(nonExistentPath);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be(InControl.Core.Errors.ErrorCode.FileNotFound);
    }

    [Fact]
    public async Task ImportFromArchiveAsync_ImportsMultipleConversations()
    {
        var conversations = new[]
        {
            new Conversation
            {
                Id = Guid.NewGuid(),
                Title = "Conversation 1",
                CreatedAt = DateTimeOffset.UtcNow,
                ModifiedAt = DateTimeOffset.UtcNow,
                Messages = []
            },
            new Conversation
            {
                Id = Guid.NewGuid(),
                Title = "Conversation 2",
                CreatedAt = DateTimeOffset.UtcNow,
                ModifiedAt = DateTimeOffset.UtcNow,
                Messages = []
            }
        };

        var archivePath = Path.Combine(_testDir, "multi-export.zip");
        await SessionExporter.ExportAllAsync(conversations, archivePath);

        var result = await SessionImporter.ImportFromArchiveAsync(archivePath);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().HaveCount(2);
        result.Value.Should().Contain(c => c.Title.Contains("Conversation 1"));
        result.Value.Should().Contain(c => c.Title.Contains("Conversation 2"));
    }

    [Fact]
    public async Task ImportFromArchiveAsync_RejectsOversizedEntryOrCumulativeBytesOrEntryCount()
    {
        // Oversized single entry
        var largeArchive = Path.Combine(_testDir, "oversized-entry.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(largeArchive, System.IO.Compression.ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("conversations/big.json");
            using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync(new string(' ', 4096));
        }

        var singleCap = new InControl.Core.Storage.SafeZipOptions
        {
            MaxEntryBytes = 512,
            MaxTotalBytes = 10240,
            MaxEntryCount = 10
        };
        var singleResult = await SessionImporter.ImportFromArchiveAsync(largeArchive, singleCap);
        singleResult.IsFailure.Should().BeTrue();

        // Cumulative total cap across multiple entries
        var cumulativeArchive = Path.Combine(_testDir, "cumulative.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(cumulativeArchive, System.IO.Compression.ZipArchiveMode.Create))
        {
            for (var i = 0; i < 4; i++)
            {
                var entry = archive.CreateEntry($"conversations/c{i}.json");
                using var writer = new StreamWriter(entry.Open());
                await writer.WriteAsync(new string('a', 400));
            }
        }

        var totalCap = new InControl.Core.Storage.SafeZipOptions
        {
            MaxEntryBytes = 1024,
            MaxTotalBytes = 1000,
            MaxEntryCount = 10
        };
        var totalResult = await SessionImporter.ImportFromArchiveAsync(cumulativeArchive, totalCap);
        totalResult.IsFailure.Should().BeTrue();

        // Entry count cap
        var countCap = new InControl.Core.Storage.SafeZipOptions
        {
            MaxEntryBytes = 10240,
            MaxTotalBytes = 102400,
            MaxEntryCount = 2
        };
        var countResult = await SessionImporter.ImportFromArchiveAsync(cumulativeArchive, countCap);
        countResult.IsFailure.Should().BeTrue();

        // Exact cumulative budget exhaustion before reading the next entry
        var exactCap = new InControl.Core.Storage.SafeZipOptions
        {
            MaxEntryBytes = 400,
            MaxTotalBytes = 400,
            MaxEntryCount = 10
        };
        var exactResult = await SessionImporter.ImportFromArchiveAsync(cumulativeArchive, exactCap);
        exactResult.IsFailure.Should().BeTrue();
        exactResult.Error!.Message.Should().Contain("total uncompressed size");
    }
}

public class ExportFormatTests
{
    [Theory]
    [InlineData(ExportFormat.Markdown)]
    [InlineData(ExportFormat.Json)]
    public void ExportFormat_AllValuesAreDefined(ExportFormat format)
    {
        Enum.IsDefined(format).Should().BeTrue();
    }
}
