using System.Text.Json;

namespace ValenceWorks.Rivetline.Studio;

// These names are part of existing v1 files, approval hashes and immutable catalog digests.
// The HTTP editor and planner use neutral names. Keep this compatibility boundary out of planning.
internal sealed class V1Names : JsonNamingPolicy
{
    internal static readonly V1Names Instance = new();
    public override string ConvertName(string name) => name switch
    {
        nameof(Composition.IncludeReference) => "scheduling",
        nameof(Composition.SettingOverride) or nameof(HostRule.IncludeSettings) => "preparedStarts",
        nameof(HostRule.IncludeAssets) => "includeActivity",
        nameof(HostBinding.AssemblyPackages) => "activities",
        _ => CamelCase.ConvertName(name)
    };
}
