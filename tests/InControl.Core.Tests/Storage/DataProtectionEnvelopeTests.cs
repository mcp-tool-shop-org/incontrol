using System.Text;
using FluentAssertions;
using InControl.Core.Storage;
using Xunit;

namespace InControl.Core.Tests.Storage;

public class DataProtectionEnvelopeTests
{
    [Fact]
    public void NoOpDataProtector_PassesBytesThroughAndReportsInactive()
    {
        var protector = NoOpDataProtector.Instance;
        var payload = Encoding.UTF8.GetBytes("{\"hello\":\"world\"}");

        protector.IsEncryptionActive.Should().BeFalse();
        protector.Protect(payload).Should().Equal(payload);
        protector.Unprotect(payload).Should().Equal(payload);
    }

    [Fact]
    public void IsProtectedEnvelope_DetectsMagicHeaderAndRejectsPlaintextOrShortData()
    {
        var protectedBytes = new byte[DataProtectionEnvelope.HeaderSizeBytes + 4];
        DataProtectionEnvelope.MagicV1.CopyTo(protectedBytes);

        DataProtectionEnvelope.IsProtectedEnvelope(protectedBytes).Should().BeTrue();
        DataProtectionEnvelope.IsProtectedEnvelope(DataProtectionEnvelope.MagicV1).Should().BeTrue();

        DataProtectionEnvelope.IsProtectedEnvelope(ReadOnlySpan<byte>.Empty).Should().BeFalse();
        DataProtectionEnvelope.IsProtectedEnvelope([0x49, 0x43, 0x45]).Should().BeFalse();
        DataProtectionEnvelope.IsProtectedEnvelope(Encoding.UTF8.GetBytes("{\"plain\":true}")).Should().BeFalse();
    }
}
