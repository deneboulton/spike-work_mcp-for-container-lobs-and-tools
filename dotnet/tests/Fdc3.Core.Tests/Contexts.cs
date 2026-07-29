using Fdc3.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// One <see cref="ContextSchemaCatalog"/> for the whole suite. It reads ~30 embedded schema
/// documents and builds a <c>$ref</c> registry over them, which is startup work in production
/// and would otherwise be per-test-class work here; the catalog is immutable once built, so
/// sharing it is safe as well as cheap.
/// </summary>
internal static class Contexts
{
    internal static readonly ContextSchemaCatalog Standard = new();
}
