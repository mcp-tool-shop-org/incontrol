using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using InControl.Core.Configuration;
using InControl.Services.Voice;
using Xunit;

namespace InControl.Services.Tests.Voice;

public class KokoroVoiceServiceTests : IDisposable
{
    private readonly string _testDir;

    public KokoroVoiceServiceTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"KokoroVoiceTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, recursive: true);
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            CallCount++;
            return respond(request, ct);
        }
    }

    private sealed class ChunkedNoLengthContent(byte[] data, int chunkSize = 1024) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (var offset = 0; offset < data.Length; offset += chunkSize)
            {
                var count = Math.Min(chunkSize, data.Length - offset);
                await stream.WriteAsync(data.AsMemory(offset, count));
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    [Fact]
    public async Task EnsureModelFileAsync_ValidDownload_VerifiesDigestAndMovesToCache()
    {
        var payload = Encoding.UTF8.GetBytes("fake-onnx-model-bytes-for-unit-test");
        var digest = Sha256Hex(payload);
        var cachePath = Path.Combine(_testDir, "cache", "kokoro.onnx");
        var handler = new ScriptedHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        }));

        var options = new VoiceOptions
        {
            ExpectedSha256 = digest,
            MaxModelBytes = 1024 * 1024,
            DownloadTimeoutSeconds = 30
        };

        using var service = new KokoroVoiceService(
            Options.Create(options),
            new Mock<IAudioPlayer>().Object,
            NullLogger<KokoroVoiceService>.Instance,
            handler,
            cachePath);

        var resolved = await service.EnsureModelFileAsync(options, CancellationToken.None);

        resolved.Should().Be(Path.GetFullPath(cachePath));
        File.Exists(cachePath).Should().BeTrue();
        File.Exists(cachePath + ".part").Should().BeFalse();
        (await File.ReadAllBytesAsync(cachePath)).Should().Equal(payload);
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task EnsureModelFileAsync_DownloadDigestMismatch_DeletesPartialAndThrows()
    {
        var payload = Encoding.UTF8.GetBytes("tampered-model-bytes");
        var wrongDigest = Sha256Hex(Encoding.UTF8.GetBytes("expected-different-model"));
        var cachePath = Path.Combine(_testDir, "cache", "kokoro.onnx");
        var handler = new ScriptedHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        }));

        var options = new VoiceOptions
        {
            ExpectedSha256 = wrongDigest,
            MaxModelBytes = 1024 * 1024,
            DownloadTimeoutSeconds = 30
        };

        using var service = new KokoroVoiceService(
            Options.Create(options),
            new Mock<IAudioPlayer>().Object,
            NullLogger<KokoroVoiceService>.Instance,
            handler,
            cachePath);

        var act = () => service.EnsureModelFileAsync(options, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*SHA-256 mismatch*");
        File.Exists(cachePath).Should().BeFalse();
        File.Exists(cachePath + ".part").Should().BeFalse();
    }

    [Fact]
    public async Task EnsureModelFileAsync_DownloadExceedsSizeCapWithoutContentLength_DeletesPartialAndThrows()
    {
        var oversized = new byte[16 * 1024];
        RandomNumberGenerator.Fill(oversized);
        var cachePath = Path.Combine(_testDir, "cache", "kokoro.onnx");
        var handler = new ScriptedHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ChunkedNoLengthContent(oversized, chunkSize: 1024)
        }));

        var options = new VoiceOptions
        {
            ExpectedSha256 = Sha256Hex(oversized),
            MaxModelBytes = 4096,
            DownloadTimeoutSeconds = 30
        };

        using var service = new KokoroVoiceService(
            Options.Create(options),
            new Mock<IAudioPlayer>().Object,
            NullLogger<KokoroVoiceService>.Instance,
            handler,
            cachePath);

        var act = () => service.EnsureModelFileAsync(options, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*maximum allowed size*");
        File.Exists(cachePath).Should().BeFalse();
        File.Exists(cachePath + ".part").Should().BeFalse();
    }

    [Fact]
    public async Task EnsureModelFileAsync_DownloadTimeout_DeletesPartialAndThrows()
    {
        var cachePath = Path.Combine(_testDir, "cache", "kokoro.onnx");
        var handler = new ScriptedHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var options = new VoiceOptions
        {
            ExpectedSha256 = KokoroVoiceService.DefaultModelSha256,
            MaxModelBytes = 1024 * 1024,
            DownloadTimeoutSeconds = 1
        };

        using var service = new KokoroVoiceService(
            Options.Create(options),
            new Mock<IAudioPlayer>().Object,
            NullLogger<KokoroVoiceService>.Instance,
            handler,
            cachePath);

        var act = () => service.EnsureModelFileAsync(options, CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(cachePath).Should().BeFalse();
        File.Exists(cachePath + ".part").Should().BeFalse();
    }

    [Fact]
    public async Task EnsureModelFileAsync_CachedFileValid_SkipsDownload()
    {
        var payload = Encoding.UTF8.GetBytes("cached-valid-model");
        var digest = Sha256Hex(payload);
        var cachePath = Path.Combine(_testDir, "cache", "kokoro.onnx");
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        await File.WriteAllBytesAsync(cachePath, payload);

        var handler = new ScriptedHandler((_, _) => throw new InvalidOperationException("Should not download when cache is valid"));
        var options = new VoiceOptions { ExpectedSha256 = digest, MaxModelBytes = 1024 * 1024 };

        using var service = new KokoroVoiceService(
            Options.Create(options),
            new Mock<IAudioPlayer>().Object,
            NullLogger<KokoroVoiceService>.Instance,
            handler,
            cachePath);

        var resolved = await service.EnsureModelFileAsync(options, CancellationToken.None);

        resolved.Should().Be(Path.GetFullPath(cachePath));
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task EnsureModelFileAsync_CachedFileCorrupted_DeletesCacheAndThrows()
    {
        var expected = Encoding.UTF8.GetBytes("valid-model");
        var corrupted = Encoding.UTF8.GetBytes("corrupted-model");
        var cachePath = Path.Combine(_testDir, "cache", "kokoro.onnx");
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        await File.WriteAllBytesAsync(cachePath, corrupted);

        var handler = new ScriptedHandler((_, _) => throw new InvalidOperationException("Should not download before failing verification"));
        var options = new VoiceOptions { ExpectedSha256 = Sha256Hex(expected), MaxModelBytes = 1024 * 1024 };

        using var service = new KokoroVoiceService(
            Options.Create(options),
            new Mock<IAudioPlayer>().Object,
            NullLogger<KokoroVoiceService>.Instance,
            handler,
            cachePath);

        var act = () => service.EnsureModelFileAsync(options, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*SHA-256 mismatch*");
        File.Exists(cachePath).Should().BeFalse("corrupted cached model must be deleted");
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task EnsureModelFileAsync_CustomModelPath_SupportsUnpinnedAndPinnedVerificationWithoutDeleting()
    {
        var customPath = Path.Combine(_testDir, "custom.onnx");
        var bytes = Encoding.UTF8.GetBytes("custom-local-model");
        await File.WriteAllBytesAsync(customPath, bytes);

        using var service = new KokoroVoiceService(
            Options.Create(new VoiceOptions { ModelPath = customPath }),
            new Mock<IAudioPlayer>().Object,
            NullLogger<KokoroVoiceService>.Instance,
            httpHandler: new ScriptedHandler((_, _) => throw new InvalidOperationException("No HTTP expected")));

        // Without ExpectedSha256, custom local model is accepted.
        var unpinned = await service.EnsureModelFileAsync(new VoiceOptions { ModelPath = customPath }, CancellationToken.None);
        unpinned.Should().Be(Path.GetFullPath(customPath));

        // With matching ExpectedSha256, accepted.
        var pinned = await service.EnsureModelFileAsync(
            new VoiceOptions { ModelPath = customPath, ExpectedSha256 = Sha256Hex(bytes) },
            CancellationToken.None);
        pinned.Should().Be(Path.GetFullPath(customPath));

        // With mismatched ExpectedSha256, throws without deleting the user's custom file.
        var mismatch = () => service.EnsureModelFileAsync(
            new VoiceOptions { ModelPath = customPath, ExpectedSha256 = Sha256Hex("other"u8.ToArray()) },
            CancellationToken.None);
        await mismatch.Should().ThrowAsync<InvalidDataException>();
        File.Exists(customPath).Should().BeTrue();
    }
}
