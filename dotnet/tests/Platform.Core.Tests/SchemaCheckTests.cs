using System.Text.Json;
using Platform.Core.Bridge;

namespace Platform.Core.Tests;

/// <summary>
/// The schema gate on its own. Its contract is narrower than "does this validate": both
/// callers splice the returned string straight into an error a model has to act on, so the
/// tests below pin the two halves of that — null means <em>accepted</em>, and anything else
/// has to be a usable sentence, however little the evaluator chose to explain.
/// </summary>
public class SchemaCheckTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static string? Validate(string schema, string instance) =>
        SchemaCheck.Validate(Json(schema), Json(instance));

    [Fact]
    public void An_instance_that_satisfies_the_schema_is_accepted_silently()
    {
        Assert.Null(Validate("""{"type":"object","required":["pair"]}""", """{"pair":"EURUSD"}"""));
    }

    [Fact]
    public void A_violation_is_reported_against_the_location_that_broke_it()
    {
        var detail = Validate(
            """{"type":"object","properties":{"notional":{"type":"number"}}}""",
            """{"notional":"big"}""");

        Assert.Contains("/notional", detail);
        Assert.Contains("number", detail);
    }

    [Fact]
    public void Only_the_first_five_violations_are_reported()
    {
        var schema = """
            {"type":"object","properties":{
              "a":{"type":"number"},"b":{"type":"number"},"c":{"type":"number"},
              "d":{"type":"number"},"e":{"type":"number"},"f":{"type":"number"}}}
            """;

        var detail = Validate(schema, """{"a":"x","b":"x","c":"x","d":"x","e":"x","f":"x"}""");

        Assert.Equal(5, detail!.Split("; ").Length);
    }

    [Fact]
    public void A_failure_the_evaluator_cannot_itemise_still_reads_as_a_failure()
    {
        // `not` fails by having its subschema succeed, so the evaluation tree is a set of
        // nodes carrying no errors at all — the one shape where a rejection has nothing to
        // quote. The verdict must survive the missing breakdown, because the alternative
        // reaches the model as "…violates the tool's registered outputSchema: ".
        var detail = Validate("""{"not":{"type":"object"}}""", """{"pair":"EURUSD"}""");

        Assert.False(string.IsNullOrWhiteSpace(detail));
    }

    [Fact]
    public void A_schema_that_cannot_be_read_is_a_failure_of_the_schema_not_the_instance()
    {
        var detail = Validate("""{"type":"not-a-json-type"}""", "{}");

        Assert.Contains("registered schema is unusable", detail);
    }
}
