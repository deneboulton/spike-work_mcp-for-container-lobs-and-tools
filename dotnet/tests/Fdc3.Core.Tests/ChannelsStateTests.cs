using System.Text.Json;
using Fdc3.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// Step 5 of the connection protocol. The merge rule has one asymmetry worth pinning down:
/// existing state always wins, and a joining agent may only *add* types nobody had.
/// </summary>
public class ChannelsStateTests
{
    private static IReadOnlyDictionary<string, IReadOnlyList<JsonElement>> State(string json) =>
        JsonDocument.Parse(json).RootElement
            .EnumerateObject()
            .ToDictionary(p => p.Name, p => (IReadOnlyList<JsonElement>)[.. p.Value.EnumerateArray()]);

    [Fact]
    public void Adopts_an_unknown_channel_wholesale()
    {
        var snapshot = new ChannelsState.Snapshot();

        snapshot.Merge(State("""{"fdc3.channel.1":[{"type":"fdc3.instrument"}]}"""));

        var payload = snapshot.ToPayload();
        Assert.Equal("fdc3.instrument", payload["fdc3.channel.1"][0].GetProperty("type").GetString());
    }

    [Fact]
    public void Existing_state_takes_precedence_and_new_types_are_appended()
    {
        var snapshot = new ChannelsState.Snapshot();
        snapshot.Merge(State("""{"red":[{"type":"fdc3.instrument","id":"first"}]}"""));

        snapshot.Merge(State("""{"red":[{"type":"fdc3.instrument","id":"second"},{"type":"fdc3.contact"}]}"""));

        var red = snapshot.ToPayload()["red"];
        // The known type keeps the value the desktop already considered current...
        Assert.Equal("first", red[0].GetProperty("id").GetString());
        // ...and the previously unseen type is appended, never prepended: "add to end of array
        // to avoid setting most recent context type at the beginning".
        Assert.Equal(2, red.Count);
        Assert.Equal("fdc3.contact", red[1].GetProperty("type").GetString());
    }

    [Fact]
    public void Ignores_entries_that_are_not_context_shaped()
    {
        var snapshot = new ChannelsState.Snapshot();

        snapshot.Merge(State("""{"red":[{"type":"fdc3.instrument"},{"notAContext":true},"nonsense"]}"""));
        snapshot.Merge(State("""{"red":[{"alsoNotAContext":true}]}"""));

        // The first merge adopts the channel verbatim (unknown channel), but the second must
        // not adopt a typeless object — with no `type` there is nothing to deduplicate on, so
        // accepting it would let a peer grow the snapshot without bound.
        Assert.Equal(3, snapshot.ToPayload()["red"].Count);
    }

    [Fact]
    public void Discard_clears_everything()
    {
        var snapshot = new ChannelsState.Snapshot();
        snapshot.Merge(State("""{"red":[{"type":"fdc3.instrument"}]}"""));

        snapshot.Discard();

        Assert.True(snapshot.IsEmpty);
    }

    [Fact]
    public void Merged_contexts_outlive_the_document_that_carried_them()
    {
        var snapshot = new ChannelsState.Snapshot();
        var document = JsonDocument.Parse("""{"red":[{"type":"fdc3.instrument"}]}""");
        snapshot.Merge(document.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => (IReadOnlyList<JsonElement>)[.. p.Value.EnumerateArray()]));

        // The frame's document dies as soon as the receive loop moves on; the snapshot must
        // have cloned, or every later broadcast reads freed memory.
        document.Dispose();

        Assert.Equal("fdc3.instrument", snapshot.ToPayload()["red"][0].GetProperty("type").GetString());
    }
}
