using Fdc3.Core.Connection;

namespace Fdc3.Core.Tests;

/// <summary>
/// Name assignment is the spec's anti-impersonation rule, so these tests are really about one
/// claim: nothing a client sends can decide what it will be called.
/// </summary>
public class AgentNamesTests
{
    [Theory]
    [InlineData("acme", "acme")]
    [InlineData("  acme  ", "acme")]
    [InlineData("ACME-Desk_1.0", "ACME-Desk_1.0")]
    // The characters that would let a name forge structure in a qualified identity
    // (ext:<agent>/<appId>) are the ones that must not survive.
    [InlineData("ext:evil/fx-trader", "ext-evil-fx-trader")]
    [InlineData("a/b", "a-b")]
    [InlineData("", "agent")]
    [InlineData("   ", "agent")]
    [InlineData("!!!", "agent")]
    public void Sanitizes_a_requested_name(string requested, string expected) =>
        Assert.Equal(expected, AgentNames.Sanitize(requested));

    [Fact]
    public void Bounds_the_name_length()
    {
        var assigned = AgentNames.Sanitize(new string('a', 500));

        Assert.Equal(AgentNames.MaxNameLength, assigned.Length);
    }

    [Fact]
    public void Grants_a_free_name_as_requested()
    {
        Assert.Equal("acme", AgentNames.Assign("acme", _ => false, deriveOnCollision: true));
    }

    [Fact]
    public void Derives_a_new_name_when_the_requested_one_is_taken()
    {
        // "unless another agent is already connected with that name in which case it should
        //  generate a new name which MAY be derived from the requested name" — the derived
        //  name stays recognisably related so an operator can follow it in a log.
        var taken = new HashSet<string> { "acme", "acme-2" };

        Assert.Equal("acme-3", AgentNames.Assign("acme", taken.Contains, deriveOnCollision: true));
    }

    [Fact]
    public void Refuses_a_taken_name_under_the_strict_policy()
    {
        Assert.Null(AgentNames.Assign("acme", n => n == "acme", deriveOnCollision: false));
    }

    [Fact]
    public void Derived_names_stay_within_the_length_bound()
    {
        var requested = new string('a', AgentNames.MaxNameLength);

        var assigned = AgentNames.Assign(requested, n => n == requested, deriveOnCollision: true);

        Assert.NotNull(assigned);
        Assert.True(assigned.Length <= AgentNames.MaxNameLength);
        Assert.EndsWith("-2", assigned);
    }

    [Fact]
    public void Qualified_remote_identities_cannot_collide_with_a_container_app()
    {
        var qualified = AgentNames.QualifyRemoteAppId("acme", "fx-trader");

        Assert.Equal("ext:acme/fx-trader", qualified);
        Assert.True(AgentNames.IsRemote(qualified));
        // The container's own appId is plain, and no sanitized agent name can reintroduce the
        // prefix, so the two namespaces cannot meet.
        Assert.False(AgentNames.IsRemote("fx-trader"));
        Assert.False(AgentNames.Sanitize("ext:acme").StartsWith(AgentNames.RemotePrefix));
    }
}
