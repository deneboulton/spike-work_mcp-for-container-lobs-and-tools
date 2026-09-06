namespace Fdc3.Core.Protocol;

/// <summary>
/// The one embedded FDC3 schema set, shared by every catalog in the process. Built once and
/// lazily — the two catalogs are constructed eagerly at surface registration, so "lazily" means
/// "at startup, the first time either asks", and a set that fails to build fails the process
/// there rather than on a frame.
///
/// <para>Names are <c>directory/file</c>: <c>context/instrument.schema.json</c>,
/// <c>api/common.schema.json</c>, <c>bridging/common.schema.json</c>. See
/// <c>Fdc3.Core.csproj</c> for why the directory is kept.</para>
/// </summary>
public static class Fdc3SpecSchemas
{
    /// <summary>The manifest-resource prefix set by <c>Fdc3.Core.csproj</c>'s <c>LogicalName</c>.</summary>
    public const string ResourcePrefix = "Fdc3.Core.SpecSchemas.";

    private static readonly Lazy<SpecSchemaSet> Set = new(
        () => SpecSchemaSet.FromEmbedded(typeof(Fdc3SpecSchemas).Assembly, ResourcePrefix),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static SpecSchemaSet Embedded => Set.Value;
}
