using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record RegisterRegistry(string Name, string Host, string? Namespace, FeedCredentials? Credentials);
internal sealed record RegistryEntry(Guid Id, string Name, string Host, string Namespace, bool Authenticated);
internal sealed record ImageDestination(string Target, string Repository);
internal sealed record PushRequest(Guid RegistryId, string Tag, ImageDestination[] Images);
internal sealed record PushedImage(string Target, string Repository, string Reference, string? Digest = null, string? PreviousDigest = null);
internal enum PushStatus { Waiting, Queued, Running, Pushed, Failed, Skipped, Interrupted }
internal sealed record ImagePush(RegistryEntry Registry, string Tag, PushedImage[] Images, PushStatus Status, string? Message = null)
{
    internal bool Active => Status is PushStatus.Waiting or PushStatus.Queued or PushStatus.Running;
}

internal sealed partial class Workspace
{
    private RegistrySecrets RegistryCredentials => registrySecrets ?? throw new ArgumentException("Registry publishing requires a local worker.");
    private string RegistryPath(Guid id) => Path.Combine(root, "container-registries", $"{id:N}.json");

    internal RegistryEntry[] Registries()
    {
        lock (edits) return ReadDirectory<RegistryEntry>(Path.Combine(root, "container-registries"))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool Repository(string? path) => path is { Length: > 0 and <= 240 } &&
        Regex.IsMatch(path, @"\A[a-z0-9]+(?:(?:[._/]|__|-+)[a-z0-9]+)*\z", RegexOptions.NonBacktracking);

    internal static RegistryEntry ValidateRegistry(RegisterRegistry input)
    {
        var host = input.Host?.Trim().ToLowerInvariant();
        if (host is not { Length: > 0 and <= 253 } ||
            !Regex.IsMatch(host, @"\A[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?(?::[0-9]{1,5})?\z") ||
            !(host.Contains('.') || host.Contains(':') || host == "localhost") ||
            !Uri.TryCreate("https://" + host, UriKind.Absolute, out var address) || address.Port == 0 ||
            address.Host != host.Split(':')[0])
            throw new ArgumentException("Enter a registry host such as docker.io or myteam.azurecr.io without a scheme or path.");
        var prefix = input.Namespace?.Trim() ?? "";
        if (prefix.Length > 0 && !Repository(prefix))
            throw new ArgumentException("Enter a lowercase namespace such as team or team/apps.");
        return new RegistryEntry(Guid.NewGuid(), Label(input.Name, "registry"), host, prefix, input.Credentials is not null);
    }

    internal RegistryEntry Register(RegisterRegistry input)
    {
        var entry = ValidateRegistry(input);
        lock (edits)
        {
            if (Registries().Any(r => r.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Choose a unique registry name.");
            if (input.Credentials is { } credentials) RegistryCredentials.Save(entry, credentials);
            try { Write(RegistryPath(entry.Id), entry); }
            catch { RegistryCredentials.Remove(entry.Id); throw; }
        }
        return entry;
    }

    internal RegistryEntry ChangeRegistry(Guid id, FeedCredentials? credentials)
    {
        lock (edits)
        {
            var entry = Read<RegistryEntry>(RegistryPath(id));
            if (AllBuilds().Any(b => b.Push is { Active: true } push && push.Registry.Id == id))
                throw new ArgumentException("Wait for pending pushes to finish before changing this registry.");
            if (credentials is null)
            {
                File.Delete(RegistryPath(id));
                RegistryCredentials.Remove(id);
                return entry;
            }
            RegistryCredentials.Save(entry, credentials);
            entry = entry with { Authenticated = true };
            Write(RegistryPath(id), entry);
            return entry;
        }
    }

    private ImagePush PreparePush(PushRequest input, IEnumerable<string> targets, PushStatus status)
    {
        return ValidatePush(Read<RegistryEntry>(RegistryPath(input.RegistryId)), input, targets, status);
    }

    internal static ImagePush ValidatePush(RegistryEntry registry, PushRequest input, IEnumerable<string> targets, PushStatus status)
    {
        if (input.Tag is null || !Regex.IsMatch(input.Tag, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z"))
            throw new ArgumentException("Enter a valid image tag of up to 128 characters.");
        if (input.Images is not { Length: > 0 } || input.Images.Any(i => i is null || !Repository(i.Repository)) ||
            input.Images.Select(i => i.Repository).Distinct().Count() != input.Images.Length ||
            !targets.Order(StringComparer.Ordinal).SequenceEqual(input.Images.Select(i => i.Target).Order(StringComparer.Ordinal)))
            throw new ArgumentException("Choose a different lowercase repository for every build target.");
        var images = input.Images.Select(i =>
        {
            var path = registry.Namespace.Length == 0 ? i.Repository : registry.Namespace + "/" + i.Repository;
            if (registry.Host.Length + path.Length + 1 > 255 || registry.Host == "docker.io" && path.Count(c => c == '/') != 1)
                throw new ArgumentException("Check the repository length and namespace. Docker Hub expects namespace/repository.");
            return new PushedImage(i.Target, i.Repository, $"{registry.Host}/{path}:{input.Tag}");
        }).ToArray();
        return new(registry, input.Tag, images, status);
    }

    internal StudioBuild QueuePush(Guid id, PushRequest input)
    {
        lock (edits)
        {
            var build = Build(id);
            if (build.Archived || build.Status != BuildStatus.Verified || build.Receipt is null)
                throw new ArgumentException("Select a verified build outside Trash.");
            if (build.Push?.Active == true || build.RuntimeValidation?.Active == true)
                throw new ArgumentException("Wait for the current push or runtime check to finish.");
            var job = build with { Push = PreparePush(input, build.Receipt.Targets.Select(t => t.Name), PushStatus.Queued) };
            Save(job);
            return job;
        }
    }
}

// Bind each protected credential to its destination. Changing a host requires a new registration.
internal sealed class RegistrySecrets(string directory, IDataProtectionProvider protection)
{
    private string FilePath(Guid id) => Path.Combine(directory, $"{id:N}.registry");
    private IDataProtector Protector(RegistryEntry entry) =>
        protection.CreateProtector("Rivetline registry v1", entry.Id.ToString("N"), entry.Host);

    internal static FeedCredentials Validate(FeedCredentials? credentials)
    {
        if (credentials is null || string.IsNullOrWhiteSpace(credentials.Username) || credentials.Username.Length > 256 ||
            string.IsNullOrWhiteSpace(credentials.Secret) || credentials.Secret.Length > 16384)
            throw new ArgumentException("Provide both a username and an access token.");
        return credentials;
    }

    internal void Save(RegistryEntry entry, FeedCredentials credentials)
    {
        Validate(credentials);
        Directory.CreateDirectory(directory);
        var path = FilePath(entry.Id);
        var temp = path + ".tmp";
        try
        {
            File.WriteAllText(temp, Protector(entry).Protect(JsonSerializer.Serialize(credentials)));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal void Remove(Guid id) => File.Delete(FilePath(id));
    internal FeedCredentials? Read(RegistryEntry entry) => entry.Authenticated
        ? JsonSerializer.Deserialize<FeedCredentials>(Protector(entry).Unprotect(File.ReadAllText(FilePath(entry.Id)))) : null;
}
