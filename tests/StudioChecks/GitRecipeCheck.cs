using System.Security.Cryptography;
using System.Text;
using ValenceWorks.Rivetline;
using ValenceWorks.Rivetline.Studio;

internal static class GitRecipeCheck
{
    internal static void Run(Workspace workspace, string root)
    {
        if (!GitRecipes.IsRecipe("recipes/distribution/recipe.json") || !GitRecipes.IsRecipe("hello.recipe.json") ||
            GitRecipes.IsRecipe("recipes/otherrecipe.json") || GitRecipes.IsRecipe("distribution.lock.json"))
            throw new InvalidOperationException("The Git picker must recognize both supported recipe filenames.");

        const string input = "{\r\n  \"schemaVersion\": 1\r\n}\r\n";
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        var receipt = new DistributionBuildReceipt(1, "1.0.0", hash, "lock", new("example", "revision"),
            [], new("sdk", "buildx", "builder", []));
        var build = new StudioBuild(Guid.NewGuid(), new(Guid.NewGuid(), "Example", "linux/amd64", true),
            DateTimeOffset.UtcNow, BuildStatus.Verified, Receipt: receipt);
        var folder = Path.Combine(root, "builds", build.Id.ToString("N"), "input");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "recipe.json");
        File.WriteAllText(file, input);
        workspace.Save(build);
        if (workspace.ReadGitBuildRecipe(build.Id) != new GitBuildRecipe("Example", input, hash))
            throw new InvalidOperationException("Git export changed the locked recipe bytes.");
        workspace.ArchiveBuild(build.Id, true);
        Reject();
        workspace.ArchiveBuild(build.Id, false);
        workspace.Save(build with { Status = BuildStatus.Failed });
        Reject();
        workspace.Save(build);
        File.WriteAllText(file, input.Trim());
        Reject();
        File.Delete(file);
        Reject();
        Console.WriteLine("Passed Git recipe export integrity, status, archive and missing input checks.");

        void Reject()
        {
            try { workspace.ReadGitBuildRecipe(build.Id); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException("Git export accepted an unavailable or altered recipe.");
        }
    }
}
