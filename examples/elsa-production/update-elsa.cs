// Points recipe.json at an Elsa version: dotnet run update-elsa.cs -- 4.0.0-preview.N
// Elsa's packages have their own numbers, so the base image names the version of each package that belongs to it.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length != 1)
    return Fail("Name the Elsa version, for example 4.0.0-preview.N");
const string recipePath = "recipe.json";
var recipe = JsonNode.Parse(File.ReadAllText(recipePath))!;
var target = recipe["targets"]![0]!;
var repository = target["baseImage"]!.GetValue<string>().Split('@')[0];
var digest = Docker("buildx", "imagetools", "inspect", $"{repository}:{args[0]}", "--format", "{{.Manifest.Digest}}").Trim();
var image = $"{repository}@{digest}";

var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
foreach (var library in ReadJson("/app/Elsa.Foundation.Host.deps.json")["libraries"]!.AsObject())
    versions[library.Key.Split('/')[0]] = library.Key.Split('/')[1];
foreach (var (id, version) in ReadJson("/app/package-versions.json").AsObject())
    versions[id] = version!.GetValue<string>();

var packages = target["packages"]!.AsObject();
var unknown = packages.Select(package => package.Key).Where(id => id.StartsWith("Elsa.") && !versions.ContainsKey(id)).ToArray();
if (unknown.Length > 0)
    return Fail($"Elsa {args[0]} has no package {string.Join(", ", unknown)}. Remove or rename it in recipe.json and in context/shells.json.");
foreach (var id in packages.Select(package => package.Key).Where(versions.ContainsKey).ToArray())
    packages[id] = versions[id];
target["baseImage"] = image;
File.WriteAllText(recipePath, recipe.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n");
Console.WriteLine($"recipe.json now uses {image}");
return 0;

JsonNode ReadJson(string path) => JsonNode.Parse(Docker("run", "--rm", "--entrypoint", "cat", image, path))!;

static string Docker(params string[] arguments)
{
    using var process = Process.Start(new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true })!;
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return process.ExitCode == 0 ? output : throw new InvalidOperationException($"docker {arguments[0]} failed");
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}
