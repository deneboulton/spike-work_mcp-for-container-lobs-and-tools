using System.Text.Json;
using Fdc3.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// The standard-context gate, tested against the real vendored schemas — there is no fixture
/// schema anywhere in here, because a fixture would prove the evaluator works and not that the
/// spec's own files were loaded, cross-linked and applied.
///
/// Every case is written to go RED if the feature is removed: the two acceptance cases would
/// pass trivially without validation, so each is paired with the near-miss that must fail.
/// </summary>
public sealed class ContextSchemaCatalogTests
{
    private static readonly ContextSchemaCatalog Catalog = Contexts.Standard;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    // --- the schemas are actually there ---------------------------------------

    /// <summary>
    /// The embedded set is exactly the vendored directory. A build glob that silently matched
    /// nothing, or a schema file added to the spec tree by a version bump and never picked up,
    /// both look like "validation is a bit lenient" at runtime and like a red test here.
    /// </summary>
    [Fact]
    public void Every_vendored_context_schema_is_embedded_and_indexed_by_its_own_type()
    {
        var dir = Path.Combine(RepoRoot(), "spec", "fdc3", "v2.2.3", "packages", "fdc3-context", "schemas", "context");
        var files = Directory.GetFiles(dir, "*.schema.json");

        // Every file except the base one pins a `type` const, so the indexed count is the file
        // count minus context.schema.json itself.
        Assert.Equal(files.Length - 1, Catalog.StandardTypes.Count);
        Assert.Contains("fdc3.instrument", Catalog.StandardTypes);
        // Indexed from the schema's `const`, not its file name — transactionresult.schema.json
        // declares `fdc3.transactionResult`, and a file-name rule would index a type no app sends.
        Assert.Contains("fdc3.transactionResult", Catalog.StandardTypes);
        Assert.True(Catalog.IsStandardType("fdc3.contact"));
        Assert.False(Catalog.IsStandardType("demo.fx.order"));
    }

    // --- a standard type is held to its standard schema ------------------------

    [Fact]
    public void A_valid_standard_context_passes()
    {
        // The `examples` block of instrument.schema.json, verbatim.
        Assert.Null(Catalog.Validate(Json("""
            {"type":"fdc3.instrument","name":"Microsoft","id":{"ticker":"MSFT","RIC":"MSFT.OQ","ISIN":"US5949181045"},"market":{"MIC":"XNAS"}}
            """)));
    }

    [Fact]
    public void A_standard_context_missing_a_required_member_is_refused()
    {
        // instrument.schema.json: "required": ["type","id"]. Dropping `id` is the difference
        // between this feature existing and not.
        var detail = Catalog.Validate(Json("""{"type":"fdc3.instrument","name":"Microsoft"}"""));

        Assert.NotNull(detail);
        // The detail names the standard schema, which is how a log tells this refusal apart from
        // the target app's own inputSchema refusing the same context.
        Assert.Contains("fdc3.instrument", detail);
    }

    [Fact]
    public void A_standard_member_of_the_wrong_type_is_refused()
    {
        // `name` is typed `string` by instrument.schema.json — a required-members-only check
        // would let this through.
        Assert.NotNull(Catalog.Validate(Json("""{"type":"fdc3.instrument","name":42,"id":{"ticker":"MSFT"}}""")));
    }

    /// <summary>
    /// THE CASE THAT MUST NOT REGRESS. FDC3's base context is explicitly
    /// <c>"additionalProperties": true</c>, and the standard says the types "define the minimum
    /// set of fields a context data object of a particular type can be expected to have, but this
    /// can always be extended with custom fields as appropriate" (website/docs/context/spec.md).
    /// A validator that rejected a desk's own annotations would break legitimate traffic — which
    /// is the failure mode this whole feature has to avoid earning.
    /// </summary>
    [Fact]
    public void A_standard_context_carrying_extra_fields_is_accepted()
    {
        Assert.Null(Catalog.Validate(Json("""
            {"type":"fdc3.instrument","id":{"ticker":"MSFT"},"desk":"DEMO-DESK-7","riskWeight":0.4,"tags":["watchlist"]}
            """)));
    }

    // --- $ref resolution across the file set -----------------------------------

    /// <summary>
    /// chart.schema.json holds no instrument rules of its own: its <c>instruments</c> array is
    /// <c>{"$ref": "instrument.schema.json#"}</c>, a RELATIVE reference resolved against the
    /// referring document's <c>$id</c>. So an invalid member instrument can only be caught if the
    /// sibling document was registered and the reference followed — a catalog that failed to
    /// resolve it would either throw or wave the second case through.
    /// </summary>
    [Fact]
    public void A_type_whose_schema_refs_another_is_validated_through_the_reference()
    {
        Assert.Null(Catalog.Validate(Json("""
            {"type":"fdc3.chart","instruments":[{"type":"fdc3.instrument","id":{"ticker":"AAPL"}}],"style":"line"}
            """)));

        var detail = Catalog.Validate(Json("""
            {"type":"fdc3.chart","instruments":[{"type":"fdc3.instrument"}],"style":"line"}
            """));
        Assert.NotNull(detail);
        Assert.Contains("fdc3.chart", detail);
    }

    [Fact]
    public void A_ref_to_a_named_definition_in_another_document_is_resolved()
    {
        // Every derived schema's second allOf branch is
        // `context.schema.json#/definitions/BaseContext`, and for fdc3.nothing that branch is the
        // ONLY source of rules: its own branch declares nothing but the `type` const. So a
        // string-typed `name` is a constraint that can only have come through the reference.
        Assert.Null(Catalog.Validate(Json("""{"type":"fdc3.nothing","name":"blank"}""")));
        Assert.NotNull(Catalog.Validate(Json("""{"type":"fdc3.nothing","name":42}""")));
    }

    // --- the open vocabulary ---------------------------------------------------

    /// <summary>
    /// "For non-standard types… the convention is to prefix them with an organization-specific
    /// namespace, e.g. `blackrock.fund`" (website/docs/context/spec.md). This container's own
    /// desks trade in `demo.fx.order` and `gallery.banner`, so an unknown type degrading to the
    /// base schema is not a concession — it is the vocabulary working as specified.
    /// </summary>
    [Theory]
    [InlineData("""{"type":"demo.fx.order","pair":"EURUSD","side":"BUY","notional":1000000}""")]
    [InlineData("""{"type":"gallery.banner","text":"hello","tone":"ok"}""")]
    [InlineData("""{"type":"blackrock.fund","anything":{"at":"all"}}""")]
    public void An_unknown_type_degrades_to_the_base_schema_and_passes(string json) =>
        Assert.Null(Catalog.Validate(Json(json)));

    [Fact]
    public void An_unknown_type_still_answers_to_the_base_schema()
    {
        // The degrade is to the base schema, not to nothing: `name` is a string there too.
        var detail = Catalog.Validate(Json("""{"type":"demo.fx.order","name":{"not":"a string"}}"""));
        Assert.NotNull(detail);
        Assert.Contains("demo.fx.order", detail);
        Assert.Contains("base FDC3 context schema", detail);
    }

    // --- the structural floor --------------------------------------------------

    [Theory]
    [InlineData("[]")]
    [InlineData("\"fdc3.instrument\"")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"type":42}""")]
    [InlineData("""{"type":""}""")]
    public void A_non_object_or_typeless_context_is_refused(string json) =>
        Assert.Equal("context must be an object with a non-empty string `type`", Catalog.Validate(Json(json)));

    /// <summary>
    /// The schema-valued <c>unevaluatedProperties</c> is a TYPE rule, and it must survive the
    /// dialect rewrite: <c>context.schema.json</c> types every member of <c>id</c> as a string
    /// (<c>"unevaluatedProperties": { "type": "string" }</c>), so a numeric ticker is not an
    /// instrument. <see cref="Fdc3SchemaDialect"/> drops only the boolean <c>false</c> form; this
    /// is the mutation that proves it did not drop this one.
    /// </summary>
    [Fact]
    public void An_identifier_map_member_that_is_not_a_string_is_refused()
    {
        var detail = Catalog.Validate(Json("""{"type":"fdc3.instrument","id":{"ticker":42}}"""));
        Assert.NotNull(detail);
        Assert.Contains("/id/ticker", detail);
    }

    private static string RepoRoot() => Spec.RepoRoot();
}
