using Platform.Core.Admission;

namespace Platform.Core.Tests;

/// <summary>
/// The <c>Origin</c> admission rule. Two of these cases are the whole point of the feature and
/// the rest are the ways a hand-rolled version of it goes wrong: a native agent must never be
/// affected by a browser policy, and a suffix must never pass for a match.
/// </summary>
public class OriginPolicyTests
{
    private static readonly string[] Portal = ["https://portal.example.com"];

    // --- the default, and the native-client guarantee --------------------------

    [Fact]
    public void No_list_configured_refuses_every_browser_origin()
    {
        // The safe default: a browser origin is the case this rule exists for, so an empty list
        // admits none rather than all.
        Assert.False(OriginPolicy.IsAllowed("https://anything.test", []));
    }

    [Fact]
    public void No_list_configured_still_admits_a_client_that_sends_no_origin()
    {
        Assert.True(OriginPolicy.IsAllowed(null, []));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_client_that_sends_no_origin_is_admitted_even_under_a_policy(string? origin)
    {
        // THE NATIVE-AGENT GUARANTEE. Browsers always send Origin; a native Desktop Agent opening
        // a raw socket does not. Turning the allowlist on must therefore never cost a local desk
        // its connection — if this test fails, every native agent on the desktop just lost the
        // bridge, which is the one regression this feature must not cause.
        Assert.True(OriginPolicy.IsAllowed(origin, Portal));
    }

    // --- matching -------------------------------------------------------------

    [Fact]
    public void An_exact_origin_is_admitted()
    {
        Assert.True(OriginPolicy.IsAllowed("https://portal.example.com", Portal));
    }

    [Theory]
    [InlineData("HTTPS://PORTAL.EXAMPLE.COM")]
    [InlineData("https://portal.example.com/")]
    [InlineData("  https://portal.example.com  ")]
    public void Case_trailing_slash_and_surrounding_space_do_not_change_the_verdict(string origin)
    {
        Assert.True(OriginPolicy.IsAllowed(origin, Portal));
    }

    [Fact]
    public void An_origin_outside_the_list_is_refused()
    {
        Assert.False(OriginPolicy.IsAllowed("https://example.com", Portal));
    }

    // --- the near-misses that a substring check would wave through -------------

    [Theory]
    // The classic: an attacker registers the allowed host as their own subdomain prefix.
    [InlineData("https://portal.example.com.attacker.test")]
    // ...and the same trick from the other end.
    [InlineData("https://evil-portal.example.com")]
    // Scheme is part of an origin: a downgrade is a different origin, not the same one.
    [InlineData("http://portal.example.com")]
    // So is the port. Same host, different origin, per the URL standard.
    [InlineData("https://portal.example.com:8443")]
    public void A_near_miss_is_refused(string origin)
    {
        Assert.False(OriginPolicy.IsAllowed(origin, Portal));
    }

    [Fact]
    public void Any_entry_in_the_list_may_match()
    {
        string[] allowed = ["https://a.example.com", "https://b.example.com"];
        Assert.True(OriginPolicy.IsAllowed("https://b.example.com", allowed));
        Assert.False(OriginPolicy.IsAllowed("https://c.example.com", allowed));
    }
}
