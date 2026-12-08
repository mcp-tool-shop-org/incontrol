using FsCheck;
using FsCheck.Xunit;
using InControl.Core.Compute;
using InControl.Core.Configuration;
using InControl.Core.Models;
using InControl.Core.Policy;
using InControl.Core.Security;
using InControl.Core.State;

namespace InControl.Core.Tests.Fuzz;

/// <summary>
/// Property-based fuzz tests exercising InControl.Core parsers, serializers,
/// configuration normalizers, policy validators, and URI/path security boundaries.
/// </summary>
public sealed class CorePropertyFuzzTests
{
    [Property(MaxTest = 250)]
    public bool SshConnectString_TryParse_NeverThrows_AndMaintainsOutputContract(string? rawInput)
    {
        var ok = SshConnectString.TryParse(rawInput, out var fields, out var error);
        if (ok)
        {
            return fields is not null
                && error is null
                && !string.IsNullOrEmpty(fields.User)
                && !string.IsNullOrEmpty(fields.Host)
                && fields.SshPort is >= 1 and <= 65535;
        }

        return fields is null && !string.IsNullOrWhiteSpace(error);
    }

    [Property(MaxTest = 200)]
    public bool SshConnectString_ValidCommand_RoundTripsFields(
        NonEmptyString rawUser,
        NonEmptyString rawHost,
        ushort rawPort,
        bool includeKey)
    {
        var user = SanitizeToken(rawUser.Get, "root");
        var host = SanitizeHost(rawHost.Get, "198.51.100.42");
        var port = rawPort == 0 ? 22 : rawPort;
        var keyPath = includeKey ? "/keys/id_ed25519" : null;

        var cmd = includeKey
            ? $"ssh -p {port} {user}@{host} -i \"{keyPath}\""
            : $"ssh -p {port} {user}@{host}";

        var ok = SshConnectString.TryParse(cmd, out var fields, out var error);
        return ok
            && error is null
            && fields is not null
            && fields.User == user
            && fields.Host == host
            && fields.SshPort == port
            && fields.IdentityFile == keyPath;
    }

    [Property(MaxTest = 250)]
    public bool StateSerializer_DeserializeArbitraryStrings_NeverThrows(NonNull<string> rawJson)
    {
        var result = StateSerializer.Deserialize<Conversation>(rawJson.Get);
        return result.IsSuccess ? result.Value is not null : result.Error is not null;
    }

    [Property(MaxTest = 200)]
    public bool StateSerializer_Conversation_RoundTripsAcrossStringAndUtf8Bytes(
        NonNull<string> title,
        NonNull<string> userPrompt,
        NonNull<string> assistantReply,
        NonEmptyString rawModel,
        bool compact)
    {
        var model = SanitizeToken(rawModel.Get, "llama3.2");
        var convo = Conversation.Create(title: title.Get, model: model, systemPrompt: "sys")
            .WithMessage(Message.User(userPrompt.Get))
            .WithMessage(Message.Assistant(assistantReply.Get, model));

        var json = StateSerializer.Serialize(convo, compact);
        var fromString = StateSerializer.Deserialize<Conversation>(json);

        var utf8 = StateSerializer.SerializeToBytes(convo, compact);
        var fromBytes = StateSerializer.Deserialize<Conversation>(utf8);

        return fromString.IsSuccess
            && fromBytes.IsSuccess
            && fromString.Value.Id == convo.Id
            && fromString.Value.Title == title.Get
            && fromString.Value.Model == model
            && fromString.Value.Messages.Count == 2
            && fromString.Value.Messages[0].Role == MessageRole.User
            && fromString.Value.Messages[0].Content == userPrompt.Get
            && fromString.Value.Messages[1].Role == MessageRole.Assistant
            && fromString.Value.Messages[1].Content == assistantReply.Get
            && fromBytes.Value.Id == convo.Id
            && fromBytes.Value.Messages.Count == 2;
    }

    [Property(MaxTest = 200)]
    public bool OllamaOptions_ResolveBaseUrl_NeverThrows_AndRewritesLocalhostToIPv4Loopback(
        string? arbitraryUrl,
        ushort rawPort,
        bool trailingSlash)
    {
        var arbitraryResolved = new OllamaOptions { BaseUrl = arbitraryUrl! }.ResolveBaseUrl();
        if (string.IsNullOrWhiteSpace(arbitraryResolved))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(arbitraryUrl) && arbitraryResolved != "http://127.0.0.1:11434")
        {
            return false;
        }

        var port = rawPort == 0 ? 11434 : rawPort;
        var suffix = trailingSlash ? "/" : string.Empty;
        var localhostOptions = new OllamaOptions { BaseUrl = $"http://LOCALHOST:{port}{suffix}" };
        var expected = $"http://127.0.0.1:{port}{suffix}";
        return localhostOptions.ResolveBaseUrl() == expected;
    }

    [Property(MaxTest = 250)]
    public bool EndpointPattern_ArbitraryInputs_NeverThrow_AndEnforceOriginAndSegmentBoundaries(
        string? rawPattern,
        string? rawEndpoint,
        NonEmptyString rawSegment)
    {
        _ = EndpointPattern.Covers(rawPattern, rawEndpoint);
        _ = EndpointPattern.Specificity(rawPattern);

        var seg = SanitizeToken(rawSegment.Get, "v1");
        var basePattern = $"http://127.0.0.1:11434/{seg}";
        var childEndpoint = $"http://127.0.0.1:11434/{seg}/chat";
        var siblingEndpoint = $"http://127.0.0.1:11434/{seg}extra/chat";
        var userInfoPattern = $"http://user:secret@127.0.0.1:11434/{seg}";

        return EndpointPattern.Covers(basePattern, basePattern)
            && EndpointPattern.Covers(basePattern, childEndpoint)
            && !EndpointPattern.Covers(basePattern, siblingEndpoint)
            && !EndpointPattern.Covers(userInfoPattern, childEndpoint)
            && EndpointPattern.Specificity(userInfoPattern) == -1;
    }

    [Property(MaxTest = 250)]
    public bool PathBoundary_ArbitraryInputs_NeverThrow_AndRejectSiblingAndParentTraversal(
        string? rawCandidate,
        string? rawRoot,
        NonEmptyString rawSegment)
    {
        _ = PathBoundary.IsInside(rawCandidate, rawRoot);

        var seg = SanitizePathSegment(rawSegment.Get, "child");
        var root = Path.Combine(Path.GetTempPath(), "incontrol-fuzz-root");
        var insideFile = Path.Combine(root, seg, "session.json");
        var siblingFile = Path.Combine(Path.GetTempPath(), $"incontrol-fuzz-root-{seg}", "session.json");
        var escapedFile = Path.Combine(root, "..", "outside.json");

        return PathBoundary.IsInside(root, root)
            && PathBoundary.IsInside(insideFile, root)
            && !PathBoundary.IsInside(siblingFile, root)
            && !PathBoundary.IsInside(escapedFile, root);
    }

    [Property(MaxTest = 250)]
    public bool PolicySerializer_ArbitraryJson_NeverThrows_AndValidDocumentsRoundTrip(
        NonNull<string> arbitraryJson,
        int maxRetentionDays,
        int maxMemories,
        int deferDays,
        bool locked)
    {
        var fuzzLoad = PolicySerializer.LoadFromJson(arbitraryJson.Get);
        if (fuzzLoad.IsSuccess && fuzzLoad.Document is null)
        {
            return false;
        }

        var doc = new PolicyDocument
        {
            Version = "1.0",
            Locked = locked,
            Memory = new MemoryPolicyRules
            {
                MaxRetentionDays = maxRetentionDays,
                MaxMemories = maxMemories
            },
            Updates = new UpdatePolicyRules
            {
                DeferDays = deferDays
            }
        };

        var validation = PolicyValidator.Validate(doc);
        var expectedValid = maxRetentionDays >= 0
            && maxMemories >= 0
            && deferDays is >= 0 and <= 365;

        if (validation.IsValid != expectedValid)
        {
            return false;
        }

        if (!expectedValid)
        {
            return validation.Errors.Count > 0;
        }

        var serialized = PolicySerializer.ToJson(doc);
        var reloaded = PolicySerializer.LoadFromJson(serialized);
        return reloaded.IsSuccess
            && reloaded.Document is not null
            && reloaded.Document.Locked == locked
            && reloaded.Document.Memory?.MaxRetentionDays == maxRetentionDays
            && reloaded.Document.Memory?.MaxMemories == maxMemories
            && reloaded.Document.Updates?.DeferDays == deferDays;
    }

    private static string SanitizeToken(string input, string fallback)
    {
        var chars = input.Where(char.IsLetterOrDigit).Take(24).ToArray();
        return chars.Length > 0 ? new string(chars) : fallback;
    }

    private static string SanitizeHost(string input, string fallback)
    {
        var chars = input
            .Where(c => char.IsLetterOrDigit(c) || c == '-')
            .Take(24)
            .ToArray();
        var trimmed = new string(chars).Trim('-');
        return trimmed.Length > 0 ? $"{trimmed}.example.test" : fallback;
    }

    private static string SanitizePathSegment(string input, string fallback)
    {
        var chars = input.Where(char.IsLetterOrDigit).Take(16).ToArray();
        var candidate = chars.Length > 0 ? new string(chars) : fallback;

        // Avoid Windows reserved DOS device names (CON, PRN, AUX, NUL, COM1-9, LPT1-9).
        return candidate.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
            || (candidate.Length == 4
                && (candidate.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                    || candidate.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                && char.IsDigit(candidate[3]))
            ? $"{candidate}_dir"
            : candidate;
    }
}
