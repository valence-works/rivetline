using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

// The mounted profile fixes one provider and category. Recipes contain only names and slot assignments.
internal sealed record IntegrationProfile(string Application, string Category, string Type, string Provider,
    string[] Roles, string Default, string? ProviderName = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SlotAssignment(string Target, string Consumer, string Slot, string Connection);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Integrations(string[] Connections, string Default, SlotAssignment[] Overrides)
{
    internal void Validate()
    {
        static bool Name(string? value) => value is { Length: <= 64 } && Regex.IsMatch(value, @"\A[a-z][a-z0-9_-]*\z");
        static bool Id(string? value) => value is { Length: <= 160 } && Regex.IsMatch(value, @"\A[a-zA-Z0-9._/-]+\z");
        if (Connections is not { Length: > 0 and <= 32 } || Connections.Any(c => !Name(c)) ||
            Connections.Distinct().Count() != Connections.Length || !Connections.Contains(Default) ||
            Overrides is not { Length: <= 128 } || Overrides.Any(o => o is null || !Id(o.Target) ||
                !Id(o.Consumer) || !Id(o.Slot) || !Connections.Contains(o.Connection)))
            throw new ArgumentException("Choose a valid default and existing logical connections. Use lowercase names without connection values.");
    }
}

internal sealed partial class Workspace
{
    private const string ManifestFile = "application-requirements.json";

    private async Task<JsonNode> InvokePlannerAsync(string folder, string intent, CancellationToken token,
        Integrations? selections = null)
    {
        if (App.Integration is not { } profile)
            return await RunPlannerAsync(folder, token, "plan", intent);

        var choices = selections ?? new Integrations([profile.Default], profile.Default, []);
        choices.Validate();
        var final = intent == "intent.json";
        var file = final ? "application.json" : "inspection.json";
        Write(Path.Combine(folder, file), new
        {
            profile.Application,
            intent = Read<JsonNode>(Path.Combine(folder, intent)),
            connections = choices.Connections.Select(id => new { id, profile.Type, profile.Provider, profile.Roles }),
            defaults = new[] { new { profile.Category, connection = choices.Default } },
            choices.Overrides
        });
        var review = await RunPlannerAsync(folder, token, "requirements", file);
        if (!final) File.Delete(Path.Combine(folder, file));
        var plan = review["plan"]!.AsObject();
        var composition = plan["composition"]!;
        // Raw feature choices can activate a mapped store without selecting the owning contribution.
        // Never return a ready plan that omits an active binding.
        var rules = Read<JsonNode>(Path.Combine(folder, "mappings.json"))["rules"]!.AsArray();
        foreach (var target in composition["targets"]!.AsArray())
        {
            var id = (string)target!["id"]!;
            var activeFeatures = target["closure"]!.AsArray().Select(f => (string)f!["id"]!).ToHashSet();
            foreach (var rule in rules.Where(r => (string?)r!["target"] == id))
            {
                if (rule!["slots"] is not JsonArray slots) continue;
                var consumer = (string)rule["contribution"]!;
                foreach (var slot in slots)
                {
                    var feature = (string)slot!["feature"]!;
                    if (activeFeatures.Contains(feature) && !plan["requirements"]!.AsArray().Any(r =>
                            (string?)r!["target"] == id && (string?)r["consumer"] == consumer &&
                            (string?)r["slot"] == (string?)slot["slot"]))
                        throw new ArgumentException($"Select a capability that includes {consumer} to configure {feature} on {id}, or remove the feature that requires it.");
                }
            }
        }
        plan.Remove("composition");
        if (final) Write(Path.Combine(folder, "requirements-review.json"), review);
        return composition;
    }

    internal async Task ExportRequirementsAsync(StudioBuild build, DistributionBuildReceipt receipt, CancellationToken token)
    {
        if (build.RequirementsDigest is null) return;
        var docs = Path.Combine(Input(build.Id), "composition");

        var targets = RequirementTargets(receipt);
        Write(Path.Combine(docs, "evidence.json"), new { planDigest = build.RequirementsDigest, targets });
        var manifest = await RunPlannerAsync(docs, token, "manifest", "application.json", "evidence.json");
        ValidateRequirements(build, receipt, manifest);
        Write(Path.Combine(Output(build.Id), ManifestFile), manifest);
    }

    private static Array RequirementTargets(DistributionBuildReceipt receipt)
    {
        if (receipt.Targets is not { Count: > 0 } || receipt.Targets.Any(t => t is null))
            throw new InvalidDataException("Missing receipt targets.");
        return receipt.Targets.OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new { id = t.Name, t.Platform, imageDigest = t.ImageManifestDigest }).ToArray();
    }

    private void ValidateRequirements(StudioBuild build, DistributionBuildReceipt receipt, JsonNode manifest)
    {
        var docs = Path.Combine(Input(build.Id), "composition");
        var review = Read<JsonNode>(Path.Combine(docs, "requirements-review.json"));
        var targets = RequirementTargets(receipt);
        var plan = Read<JsonNode>(Path.Combine(docs, "plan.json"));
        if (review["plan"] is not JsonObject reviewed || reviewed["application"] is null ||
            reviewed["connections"] is not JsonArray || reviewed["requirements"] is not JsonArray ||
            plan["intent"]?["mappings"] is null || (string?)manifest["schema"] != "acs/application-requirements/pilot-1" ||
            (string?)manifest["planDigest"] != build.RequirementsDigest ||
            (string?)review["planDigest"] != build.RequirementsDigest ||
            !JsonNode.DeepEquals(manifest["application"], reviewed["application"]) ||
            !JsonNode.DeepEquals(manifest["mapping"], plan["intent"]!["mappings"]) ||
            !JsonNode.DeepEquals(manifest["targets"], JsonSerializer.SerializeToNode(targets, Json)) ||
            !JsonNode.DeepEquals(manifest["requirements"], reviewed["requirements"]) ||
            !JsonNode.DeepEquals(manifest["connections"], reviewed["connections"]))
            throw new InvalidDataException("Application requirements differ from the approved build.");
    }

    private DistributionBuildReceipt? RecoverReceipt(StudioBuild build)
    {
        try
        {
            var receipt = Read<DistributionBuildReceipt>(Path.Combine(Output(build.Id), "build-receipt.json"));
            if (build.RequirementsDigest is not null)
                ValidateRequirements(build, receipt, Read<JsonNode>(Path.Combine(Output(build.Id), ManifestFile)));
            return receipt;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or
            InvalidOperationException or FormatException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
