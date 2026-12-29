using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using InControl.Core.Assistant;
using InControl.Core.Models;
using InControl.Services.Storage;
using Xunit;

namespace InControl.Services.Tests.Storage;

public class ProjectMemoryStoreTests : IDisposable
{
    private readonly string _root;
    private readonly FileStore _files;

    public ProjectMemoryStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"InControlTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _files = new FileStore(new Mock<ILogger<FileStore>>().Object, _root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Projects_RoundTrip_AndAlwaysIncludeGeneral()
    {
        var first = new JsonProjectLibrary(_files, new Mock<ILogger<JsonProjectLibrary>>().Object);
        var created = await first.CreateAsync("Harbour");
        await first.UpdateInstructionsAsync(created.Id, "Speak plainly.");
        await first.RenameAsync(created.Id, "Harbour Gate");

        var second = new JsonProjectLibrary(_files, new Mock<ILogger<JsonProjectLibrary>>().Object);
        var all = await second.AllAsync();

        all.Should().Contain(project => project.Id == ChatProject.GeneralId);
        var harbour = all.Should().ContainSingle(project => project.Id == created.Id).Subject;
        harbour.Name.Should().Be("Harbour Gate");
        harbour.Instructions.Should().Be("Speak plainly.");
    }

    [Fact]
    public async Task CorruptProjectsFile_IsNotReplacedWithGeneral()
    {
        var path = Path.Combine(_root, "projects.json");
        await File.WriteAllTextAsync(path, "{");
        var library = new JsonProjectLibrary(_files, new Mock<ILogger<JsonProjectLibrary>>().Object);

        var act = async () => await library.AllAsync();

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await File.ReadAllTextAsync(path)).Should().Be("{");
    }

    [Fact]
    public async Task CorruptNotesFile_IsNotReplaced()
    {
        var path = Path.Combine(_root, "memories.json");
        await File.WriteAllTextAsync(path, "{");
        var memory = new JsonSessionMemory(_files, new Mock<ILogger<JsonSessionMemory>>().Object);
        var act = async () => await memory.RememberAsync(
            Note("kept", "Still on disk", ChatProject.GeneralId, sessionId: null));

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await File.ReadAllTextAsync(path)).Should().Be("{");
    }

    [Fact]
    public async Task Notes_RoundTrip_ForgetSessionLeavesProjectNotes()
    {
        var projectId = ChatProject.GeneralId;
        var sessionId = Guid.NewGuid();
        var otherSession = Guid.NewGuid();
        var memory = new JsonSessionMemory(_files, new Mock<ILogger<JsonSessionMemory>>().Object);

        await memory.RememberAsync(Note("shared", "Project wide", projectId, sessionId: null));
        var secret = await memory.RememberAsync(Note("secret", "Sibling secret", projectId, otherSession));
        await memory.RememberAsync(Note("local", "This session only", projectId, sessionId));

        var reloaded = new JsonSessionMemory(_files, new Mock<ILogger<JsonSessionMemory>>().Object);
        var visible = await reloaded.ListAsync(projectId, sessionId);
        visible.Select(note => note.Key).Should().BeEquivalentTo("shared", "local");

        await reloaded.ForgetSessionAsync(otherSession);
        var after = await reloaded.ListAsync(projectId, sessionId);
        after.Select(note => note.Key).Should().BeEquivalentTo("shared", "local");
        (await reloaded.ListAsync(projectId, otherSession)).Select(note => note.Key).Should().NotContain(secret.Key);

        var block = await reloaded.BuildRecallAsync(projectId, sessionId, "Be brief.", "session");
        block.Should().Contain("Be brief.");
        block.Should().Contain("This session only");
        block.Should().NotContain("Sibling secret");
    }

    private static AssistantMemoryItem Note(string key, string value, Guid projectId, Guid? sessionId)
    {
        return AssistantMemoryItem.Create(
            MemoryType.Fact,
            sessionId is null ? MemoryScope.User : MemoryScope.Session,
            MemorySource.ExplicitUser,
            key,
            value,
            projectId: projectId,
            sessionId: sessionId);
    }

    [Fact]
    public async Task BuildRecallAsync_UpdatesLastAccessedInMemory_CoalescesDebouncedWrites_AndFlushesOnDispose()
    {
        var projectId = ChatProject.GeneralId;
        var countingStore = new CountingFileStore(_files);

        // 1. Seed one note with an old LastAccessedAt timestamp.
        var seeded = Note("dock", "The dock closes at dusk", projectId, sessionId: null) with
        {
            LastAccessedAt = DateTimeOffset.UtcNow.AddDays(-5)
        };

        using (var memory = new JsonSessionMemory(
            countingStore,
            new Mock<ILogger<JsonSessionMemory>>().Object,
            protector: null,
            encryptAtRest: true,
            recallFlushDelay: TimeSpan.FromMilliseconds(120)))
        {
            await memory.RememberAsync(seeded);
            var writesAfterSeed = countingStore.WriteCount;

            // Rapidly call BuildRecallAsync 3 times — must NOT write synchronously on the recall critical path.
            var r1 = await memory.BuildRecallAsync(projectId, null, null, "dock");
            var r2 = await memory.BuildRecallAsync(projectId, null, null, "dock");
            var r3 = await memory.BuildRecallAsync(projectId, null, null, "dock");

            r1.Should().Contain("The dock closes at dusk");
            r2.Should().Contain("The dock closes at dusk");
            r3.Should().Contain("The dock closes at dusk");
            countingStore.WriteCount.Should().Be(writesAfterSeed, "recall must not await disk flush on the critical path");

            // In-memory LastAccessedAt is already updated immediately.
            var listed = await memory.ListAsync(projectId, null);
            listed.Single().LastAccessedAt.Should().BeAfter(seeded.LastAccessedAt);

            // Wait for the coalesced debounced flush to run once.
            await Task.Delay(300);
            countingStore.WriteCount.Should().Be(writesAfterSeed + 1, "rapid recalls must coalesce into a single debounced write");
        }

        // 2. Verify Dispose flushes pending dirty LastAccessedAt even before the debounce timer fires.
        var secondWritesBefore = countingStore.WriteCount;
        using (var second = new JsonSessionMemory(
            countingStore,
            new Mock<ILogger<JsonSessionMemory>>().Object,
            protector: null,
            encryptAtRest: true,
            recallFlushDelay: TimeSpan.FromSeconds(30)))
        {
            await second.BuildRecallAsync(projectId, null, null, "dock");
            countingStore.WriteCount.Should().Be(secondWritesBefore);
        }

        countingStore.WriteCount.Should().Be(secondWritesBefore + 1, "Dispose must flush pending dirty LastAccessedAt updates");
    }

    [Fact]
    public async Task CorruptNotesFile_IsNotOverwrittenOnDispose()
    {
        var path = Path.Combine(_root, "memories.json");
        await File.WriteAllTextAsync(path, "{corrupt");

        using (var memory = new JsonSessionMemory(_files, new Mock<ILogger<JsonSessionMemory>>().Object))
        {
            var recalled = await memory.BuildRecallAsync(ChatProject.GeneralId, null, null, "anything");
            recalled.Should().BeEmpty();
        }

        (await File.ReadAllTextAsync(path)).Should().Be("{corrupt");
    }

    private sealed class CountingFileStore(IFileStore inner) : IFileStore
    {
        private int _writeCount;
        public int WriteCount => Volatile.Read(ref _writeCount);

        public string AppDataPath => inner.AppDataPath;
        public bool IsPathAllowed(string path) => inner.IsPathAllowed(path);
        public Task<InControl.Core.Errors.Result<string>> ReadTextAsync(string relativePath, CancellationToken ct = default) => inner.ReadTextAsync(relativePath, ct);
        public Task<InControl.Core.Errors.Result<byte[]>> ReadBytesAsync(string relativePath, CancellationToken ct = default) => inner.ReadBytesAsync(relativePath, ct);
        public Task<InControl.Core.Errors.Result> WriteTextAsync(string relativePath, string content, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _writeCount);
            return inner.WriteTextAsync(relativePath, content, ct);
        }
        public Task<InControl.Core.Errors.Result> WriteBytesAsync(string relativePath, byte[] content, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _writeCount);
            return inner.WriteBytesAsync(relativePath, content, ct);
        }
        public Task<InControl.Core.Errors.Result> DeleteAsync(string relativePath, CancellationToken ct = default) => inner.DeleteAsync(relativePath, ct);
        public Task<bool> ExistsAsync(string relativePath, CancellationToken ct = default) => inner.ExistsAsync(relativePath, ct);
        public Task<InControl.Core.Errors.Result<IReadOnlyList<string>>> ListFilesAsync(string relativeDirectory, string pattern = "*", CancellationToken ct = default) => inner.ListFilesAsync(relativeDirectory, pattern, ct);
        public string GetFullPath(string relativePath) => inner.GetFullPath(relativePath);
    }
}
