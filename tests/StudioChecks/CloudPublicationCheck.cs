using System.Security.Cryptography;
using System.Text;
using ValenceWorks.Rivetline;
using ValenceWorks.Rivetline.Studio;
using ValenceWorks.Rivetline.Studio.Cloud;

internal static class CloudPublicationCheck
{
    internal static async Task RunAsync()
    {
        static TargetBuildReceipt Target(string name) => new(name, "linux/amd64", "base", "digest", "manifest-" + name,
            "config", name + ".oci.tar", "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name))), []);
        var registry = new RegistryEntry(Guid.NewGuid(), "Demo", "docker.io", "team", true);
        var targets = new[] { Target("server"), Target("studio") };
        ImagePush Pair(string tag = "v1") => Workspace.ValidatePush(registry,
            new(registry.Id, tag, [new("studio", "ui"), new("server", "api")]), ["server", "studio"], PushStatus.Running);
        var uploaded = new List<string>();
        var paths = new List<string>();
        var checkpoints = new List<int>();
        var remote = new Dictionary<string, string>();
        var damaged = false;
        var mismatch = false;
        async Task Download(string key, string path)
        {
            paths.Add(path);
            var contents = key switch
            {
                "oci" or "oci-server" => "server",
                "oci-studio" => damaged ? "corrupted" : "studio",
                _ => throw new InvalidOperationException(key)
            };
            await File.WriteAllTextAsync(path, contents);
        }
        async Task Upload(string reference, string path)
        {
            var name = await File.ReadAllTextAsync(path);
            Check(reference == $"docker.io/team/{(name == "studio" ? "ui" : "api")}:v1");
            uploaded.Add(name);
            remote[reference] = mismatch && name == "server" ? "other" : "manifest-" + name;
        }
        Task Checkpoint(ImagePush current)
        {
            Check(current.Status == PushStatus.Running);
            checkpoints.Add(current.Images.Count(i => i.Digest != null));
            return Task.CompletedTask;
        }
        async Task Publish(ImagePush push, bool fail = false, bool single = false)
        {
            try
            {
                await new CloudPublication(push).PublishAsync(single ? [targets[0]] : targets,
                    Download, Upload, reference => Task.FromResult(remote[reference]), Checkpoint, default);
                Check(!fail);
            }
            catch (InvalidDataException) when (fail) { }
            Check(!paths.Any(File.Exists));
        }

        damaged = true;
        await Publish(Pair(), fail: true);
        Check(uploaded.Count == 0 && paths.Count == 2);
        damaged = false;
        mismatch = true;
        var first = Pair();
        await Publish(first, fail: true);
        Check(uploaded.SequenceEqual(["studio", "server"]) && checkpoints.SequenceEqual([1]));
        Check(first.Images[0].Digest == "manifest-studio" && first.Images[1].Digest is null);

        mismatch = false;
        uploaded.Clear();
        checkpoints.Clear();
        var retry = Pair();
        Array.Reverse(retry.Images);
        CloudPublication.ProtectConfirmedImages(retry, first);
        var ui = first.Images[0].Reference;
        damaged = true;
        await Publish(retry, fail: true);
        Check(retry.Images[1] is { PreviousDigest: "manifest-studio", Digest: null } && uploaded.Count == 0);
        damaged = false;
        remote[ui] = "changed";
        await Publish(retry, fail: true);
        Check(uploaded.Count == 0 && remote[ui] == "changed");
        var again = Pair();
        CloudPublication.ProtectConfirmedImages(again, retry);
        remote[ui] = "manifest-studio";
        await Publish(again);
        Check(uploaded.SequenceEqual(["server"]) && checkpoints.SequenceEqual([1, 2]));
        Check(again.Images.All(i => i.Digest == "manifest-" + i.Target));
        var newTag = Pair("v2");
        CloudPublication.ProtectConfirmedImages(newTag, first);
        Check(newTag.Images.All(i => i.PreviousDigest is null));

        var one = Workspace.ValidatePush(registry, new(registry.Id, "v1", [new("server", "api")]),
            ["server"], PushStatus.Running);
        checkpoints.Clear();
        await Publish(one, single: true);
        Check(one.Images.Single().Digest == "manifest-server" && checkpoints.SequenceEqual([1]));
        Console.WriteLine("Passed hosted archive preflight, reversed destinations, digest checks and partial retry.");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new InvalidOperationException($"Publication check failed on line {line}");
    }
}
