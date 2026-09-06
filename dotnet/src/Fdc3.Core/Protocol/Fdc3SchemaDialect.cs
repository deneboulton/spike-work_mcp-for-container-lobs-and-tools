using System.Text.Json.Nodes;

namespace Fdc3.Core.Protocol;

// ============================================================================
// Fdc3SchemaDialect — what a draft-07 validator would have done with three constructs in the
// vendored v2.2.3 schemas that a 2020-12 evaluator cannot honour as written.
//
// The documents declare `$schema: draft-07`; JsonSchema.Net 9 evaluates every document under
// 2020-12 rules and has no draft-07 mode. Three places where the two disagree make a
// CONFORMANT frame unvalidatable, so each is rewritten once at load, here — never in the
// vendored files, which stay verbatim. A test pins that every construct is still present in
// the raw text, so a spec bump that fixes one fails a test and its rewrite is deleted rather
// than silently outliving its reason.
//
//   1. `unevaluatedProperties: false` is DROPPED — the boolean form only. It is a 2019-09
//      keyword; a draft-07 validator does not know it and ignores it. Evaluated, it closes
//      `DesktopAgentIdentifier` to its one member — and the schema's own
//      `allOf [DesktopAgentIdentifier, AppIdentifier]` merges (`AppDestination`,
//      `BridgeParticipantIdentifier`) can then never be satisfied, because `appId` is
//      unevaluated from inside the first branch. The authors plainly meant the merge to work;
//      the draft-07 reading is the one under which it does. The cost is that `AppIdentifier` and
//      `DesktopAgentIdentifier` stop being closed wherever they appear; BridgingSchemaCatalog
//      restores that closedness by hand on the three nodes this bridge routes on
//      (`meta.source`, `meta.destination`, `payload.app`), which are the ones an integrator's
//      frame is most likely to get wrong. Other occurrences (`payload.appIdentifiers[]`, the
//      `apps` of an AppIntent) stay open — a known, narrow loss.
//      The SCHEMA-valued form is kept: `context.schema.json` uses
//      `"unevaluatedProperties": { "type": "string" }` on `id` to type every member of an
//      identifier map, and `instrument.schema.json` on `market`. That is a type rule, not a
//      closedness rule, and dropping it would let `{ "id": { "ticker": 42 } }` through the
//      context gate a raise is held to.
//
//   2. `oneOf` becomes `anyOf`. Two unions have overlapping branches: `ErrorMessages` lists
//      five error enums that share literals (`ResolverUnavailable` is in both OpenError and
//      ResolveError — the very fact UnsupportedExchanges relies on; `MalformedContext` is in
//      three), and `BridgeParticipantIdentifier`'s second branch is a superset of its first
//      once (1) applies. `oneOf` rejects a value that matches twice, so a literal the spec's
//      prose permits fails the spec's schema. Nothing on this wire relies on exclusivity: a
//      frame is either a member of the union or not.
//
//   3. A single-element tuple `items: [S]` becomes `items: S`. Draft-07's array form is tuple
//      validation — only element 0 is checked — which JsonSchema.Net 9 refuses to build at all.
//      `BridgeResponseSources` and `BridgeResponseErrorSources` are described as "Array of
//      DesktopAgentIdentifiers", so every element is held to it. Stricter than the letter of
//      the tuple form, and the only reading under which the description is true.
//
// Applied to the CONTEXT schemas as well, because they ride in the same set and the bridging
// schemas `$ref` into them. There (2) only ever loosens — a context `oneOf` with overlapping
// branches would otherwise refuse a legal value — and (1) does not fire, because no context
// schema uses the boolean form; the base context is `additionalProperties: true` by the
// standard's own design.
// ============================================================================

/// <summary>Rewrites one vendored FDC3 schema document into a form a 2020-12 evaluator honours as draft-07 would.</summary>
public static class Fdc3SchemaDialect
{
    public static string Normalise(string schemaText)
    {
        var node = JsonNode.Parse(schemaText)!;
        Normalise(node);
        return node.ToJsonString();
    }

    private static void Normalise(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["unevaluatedProperties"] is JsonValue flag && flag.TryGetValue<bool>(out var closed) && !closed)
                {
                    obj.Remove("unevaluatedProperties");
                }
                if (obj.Remove("oneOf", out var union)) obj["anyOf"] = union;
                if (obj["items"] is JsonArray { Count: 1 } tuple)
                {
                    var only = tuple[0]!;
                    tuple.RemoveAt(0);
                    obj["items"] = only;
                }
                foreach (var child in obj.Select(p => p.Value).ToList())
                {
                    if (child is not null) Normalise(child);
                }
                break;
            case JsonArray arr:
                foreach (var child in arr)
                {
                    if (child is not null) Normalise(child);
                }
                break;
        }
    }
}
