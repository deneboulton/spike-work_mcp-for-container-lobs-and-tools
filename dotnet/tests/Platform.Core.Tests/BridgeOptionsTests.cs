using System.ComponentModel.DataAnnotations;
using Platform.Core.Bridge;

namespace Platform.Core.Tests;

/// <summary>
/// <c>Bridge:BusKey</c>: required on the container's bus, irrelevant on the dev hub, never printed.
/// Validated the way <c>ValidateDataAnnotations</c> validates (all properties, then
/// <see cref="IValidatableObject"/>), so a pass here is a pass at <c>ValidateOnStart</c>.
/// </summary>
public class BridgeOptionsTests
{
    private static List<ValidationResult> Validate(BridgeOptions options)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);
        return results;
    }

    [Fact]
    public void The_container_transport_requires_a_bus_key()
    {
        var results = Validate(new BridgeOptions { Transport = "openfin", Topology = "kernel" });
        var error = Assert.Single(results);
        Assert.Contains(nameof(BridgeOptions.BusKey), error.MemberNames);
        Assert.Contains("Bridge:BusKey", error.ErrorMessage, StringComparison.Ordinal);

        Assert.NotEmpty(Validate(new BridgeOptions { Transport = "openfin", Topology = "kernel", BusKey = "   " }));
    }

    [Fact]
    public void The_container_transport_with_a_bus_key_in_the_kernel_topology_is_valid()
    {
        Assert.Empty(Validate(new BridgeOptions { Transport = "openfin", Topology = "kernel", BusKey = "issued-key" }));
    }

    [Fact]
    public void The_container_transport_refuses_the_app_direct_topology_and_says_why()
    {
        var error = Assert.Single(Validate(new BridgeOptions { Transport = "openfin", Topology = "app-direct", BusKey = "issued-key" }));
        Assert.Contains(nameof(BridgeOptions.Topology), error.MemberNames);
        Assert.Contains("Bridge:Topology=kernel", error.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("bus hub", error.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("app-direct")]
    [InlineData("kernel")]
    public void The_dev_hub_needs_no_bus_key_and_takes_either_topology(string topology)
    {
        Assert.Empty(Validate(new BridgeOptions { Transport = "wshub", Topology = topology }));
    }

    [Fact]
    public void The_key_never_appears_in_the_printed_options()
    {
        var printed = new BridgeOptions { Transport = "openfin", BusKey = "s3cret-key" }.ToString();
        Assert.DoesNotContain("s3cret-key", printed, StringComparison.Ordinal);
        Assert.Contains("BusKeyConfigured = True", printed, StringComparison.Ordinal);
    }
}
