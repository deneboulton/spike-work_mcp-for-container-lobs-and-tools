using System.Text.Json;
using Fdc3.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// The one test in this suite that reads the vendored spec at RUN time.
///
/// <see cref="ResponseErrorDetail.Members"/> is a hand-written closed union, and every other
/// conformance claim in the repo now rests on it: it decides what may appear in
/// <c>payload.error</c> and in each item of <c>meta.errorDetails</c>. A transcription that
/// silently lost a member would not fail any golden test — it would just make the bridge reject
/// a legitimate peer literal — so the transcription itself is checked against the machine-readable
/// source rather than trusted, which is what the house rule means by preferring generation or
/// validation from the vendored schemas over hand-transcription.
///
/// The source of truth is <c>api/common.schema.json#/$defs/ErrorMessages</c>, a <c>oneOf</c> over
/// five <c>api.schema.json</c> enums; the union of those five enums' members is exactly the set
/// the spec's own generator flattens into <c>bridging/BridgingTypes.ts#ResponseErrorDetail</c>.
/// </summary>
public sealed class Fdc3ErrorLiteralParityTests
{
    /// <summary>
    /// Walk up from the test binary to the repo root — the directory that owns <c>spec/</c>. Not a
    /// relative literal from the bin directory: that breaks the moment the TFM or configuration
    /// changes, and the failure would look like a spec drift rather than a path bug.
    /// </summary>
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "spec", "fdc3", "v2.2.3")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static JsonDocument ApiSchema() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(
            RepoRoot(), "spec", "fdc3", "v2.2.3", "packages", "fdc3-schema", "schemas", "api", "api.schema.json")));

    [Fact]
    public void The_closed_union_is_exactly_the_five_ErrorMessages_enums()
    {
        using var schema = ApiSchema();
        var definitions = schema.RootElement.GetProperty("definitions");

        // The five arms of `common.schema.json#/$defs/ErrorMessages`, in the order the oneOf
        // lists them.
        string[] arms = ["ChannelError", "OpenError", "ResolveError", "ResultError", "BridgingError"];
        var fromSchema = arms
            .SelectMany(arm => definitions.GetProperty(arm).GetProperty("enum").EnumerateArray())
            .Select(m => m.GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(fromSchema.OrderBy(m => m, StringComparer.Ordinal),
                     ResponseErrorDetail.Members.OrderBy(m => m, StringComparer.Ordinal));
    }

    [Fact]
    public void Every_named_literal_this_bridge_uses_is_a_member()
    {
        // The named groupings must not drift from the enums they quote either — a member added to
        // ResolveError here but not present in api.schema.json would sail past the set test above.
        using var schema = ApiSchema();
        var definitions = schema.RootElement.GetProperty("definitions");

        void AssertGrouping(string definition, params ResponseErrorDetail[] named)
        {
            var fromSchema = definitions.GetProperty(definition).GetProperty("enum")
                .EnumerateArray().Select(m => m.GetString()!).OrderBy(m => m, StringComparer.Ordinal);
            Assert.Equal(fromSchema, named.Select(n => n.Value).OrderBy(v => v, StringComparer.Ordinal));
        }

        AssertGrouping("ResolveError",
            ResolveError.DesktopAgentNotFound, ResolveError.IntentDeliveryFailed, ResolveError.MalformedContext,
            ResolveError.NoAppsFound, ResolveError.ResolverTimeout, ResolveError.ResolverUnavailable,
            ResolveError.TargetAppUnavailable, ResolveError.TargetInstanceUnavailable,
            ResolveError.UserCancelledResolution, ResolveError.ApiTimeout, ResolveError.InvalidArguments,
            ResolveError.IntentListenerConflict);

        AssertGrouping("ResultError",
            ResultError.IntentHandlerRejected, ResultError.NoResultReturned, ResultError.ApiTimeout);

        AssertGrouping("BridgingError",
            BridgingError.AgentDisconnected, BridgingError.NotConnectedToBridge,
            BridgingError.ResponseToBridgeTimedOut, BridgingError.MalformedMessage);
    }

    /// <summary>
    /// The key-versus-value trap, pinned. <c>agent-bridging/spec.md</c> declares
    /// <c>ResponseTimedOut = 'ResponseToBridgeTimedOut',</c> and every piece of bridging PROSE
    /// (<c>ref/findIntent.md</c>, <c>ref/raiseIntent.md</c>) refers to the member by its key. A
    /// reader who transcribes from the prose writes the wrong string onto the wire, and nothing
    /// else in the repo would catch it.
    /// </summary>
    [Fact]
    public void The_timeout_members_wire_value_is_not_its_enum_key()
    {
        Assert.Equal("ResponseToBridgeTimedOut", BridgingError.ResponseToBridgeTimedOut.Value);
        Assert.DoesNotContain("ResponseTimedOut", (IReadOnlySet<string>)ResponseErrorDetail.Members);
    }

    [Fact]
    public void Prose_cannot_become_an_error_detail()
    {
        Assert.False(ResponseErrorDetail.TryFrom("no response before the peer deadline", out _));
        Assert.Throws<ArgumentException>(() => ResponseErrorDetail.From("no response before the peer deadline"));

        // A peer's non-member is contained rather than relayed — the bridge's own output stays
        // conformant even when the agent it is quoting is not.
        Assert.Equal(ResolveError.IntentDeliveryFailed,
            ResponseErrorDetail.FromPeer("something went wrong", ResolveError.IntentDeliveryFailed));
        Assert.Equal(ResultError.IntentHandlerRejected,
            ResponseErrorDetail.FromPeer("IntentHandlerRejected", ResolveError.IntentDeliveryFailed));
    }
}
