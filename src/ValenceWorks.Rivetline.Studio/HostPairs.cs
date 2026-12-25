using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record RegisterHostPair(string Id, string Fingerprint);
internal sealed record HostPair(string Id, string Name, string Fingerprint, string? Revision, string Platform,
    Dictionary<string, string> Targets, bool Registered);

internal sealed partial class Workspace
{
    private string[] CompositionDeclarations() => ["catalog", "mappings", "inventory", "preset", App.Baseline, App.Reference];
    private string HostPairMount => active.PairRoot;
    private string RegisteredPairs => Path.Combine(active.Bundle is null ? root : ApplicationDirectory, "host-pairs");

    private static void CheckPairId(string? id)
    {
        if (id is not { Length: > 0 and <= 64 } || !Regex.IsMatch(id, @"\A[a-z0-9]+(-[a-z0-9]+)*\z"))
            throw new ArgumentException("Choose a host pair from the worker catalog.");
    }

    private string PairRegistration(string id) => Path.Combine(RegisteredPairs, id + ".json");

    private HostPair ReadHostPair(string id)
    {
        CheckPairId(id);
        var folder = Path.Combine(HostPairMount, id);
        try
        {
            var recipe = DistributionFiles.ReadSnapshot<DistributionRecipe>(File.ReadAllBytes(Path.Combine(folder, "recipe.json"))).Model;
            if (recipe.Targets is not [var first, var second] || first.Name == second.Name ||
                !App.Targets.Keys.ToHashSet().SetEquals([first.Name, second.Name]) ||
                first.Platform != second.Platform || !Platforms.Contains(first.Platform))
                throw new ArgumentException("Both hosts must match the installed application targets and share a supported platform.");
            var name = Label(File.ReadAllText(Path.Combine(folder, "name")), "host pair");
            var digest = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(
                CompositionDeclarations().Append("recipe").Select(file => Fingerprint(File.ReadAllBytes(Path.Combine(folder, file + ".json"))))));
            if (App.Integration is not null)
                digest = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(new { digest, App.Integration }, Json));
            return new(id, name, digest, recipe.Source?.Revision, first.Platform, recipe.Targets.ToDictionary(t => t.Name, t => t.BaseImage),
                File.Exists(PairRegistration(id)) && Read<RegisterHostPair>(PairRegistration(id)).Fingerprint == digest);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new ArgumentException("This host pair is unavailable or its mounted declarations are invalid.", e);
        }
    }

    internal HostPair[] HostPairs() => hostedWorkspace || !PilotReady || !Directory.Exists(HostPairMount) ? [] :
        Directory.EnumerateDirectories(HostPairMount).Select(Path.GetFileName)
            .Where(id => id is { Length: > 0 and <= 64 } && Regex.IsMatch(id, @"\A[a-z0-9]+(-[a-z0-9]+)*\z"))
            .Select(id => ReadHostPair(id!)).OrderBy(pair => pair.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    internal async Task<HostPair> RegisterPairAsync(RegisterHostPair request, CancellationToken token)
    {
        var pair = ReadHostPair(request.Id);
        if (request.Fingerprint != pair.Fingerprint)
            throw new ArgumentException("The mounted host pair has changed. Reopen it before registering.");
        var folder = Path.Combine(HostPairMount, pair.Id);
        await ReviewCompositionAsync(new(App.Preset, true), token, candidate: folder);
        lock (edits)
        {
            token.ThrowIfCancellationRequested();
            pair = ReadHostPair(pair.Id);
            if (request.Fingerprint != pair.Fingerprint)
                throw new ArgumentException("The mounted host pair has changed. Reopen it before registering.");
            var path = PairRegistration(pair.Id);
            if (File.Exists(path) && !pair.Registered)
                throw new ArgumentException("This host pair ID is already registered. Mount the new inputs under a new ID.");
            Write(path, request);
            return pair with { Registered = true };
        }
    }

    private string CompositionPlatform(string? pair) => pair is null ? PrimaryRecipe.Platform : ReadHostPair(pair).Platform;

    private string CompositionDirectory(string? pair)
    {
        if (pair is null) return pilot;
        var registered = ReadHostPair(pair);
        if (!registered.Registered)
            throw new ArgumentException("Register the pinned host pair before using it.");
        return Path.Combine(HostPairMount, pair);
    }
}
