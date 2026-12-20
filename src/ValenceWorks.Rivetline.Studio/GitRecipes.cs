using ValenceWorks.Rivetline.Studio.Cloud;
using System.Text;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record GitLinkInput(string Remote, string Branch, string Folder, string? Username, string? Token);
internal sealed record GitLink(Guid Id, string Remote, string Branch, string Folder, bool Authenticated);
internal sealed record GitFolder(string Revision, string[] Recipes);
internal sealed record GitRecipe(string Revision, string Path, string Content);
internal sealed record GitRecipeChange(string Revision, string Path, string Content, string Message, bool Create = false, Guid? SourceBuildId = null);
internal sealed class GitBranchChangedException() : ArgumentException("The branch changed. Review the latest revision before committing your draft.");

internal sealed record GitBuildRecipe(string Name, string Content, string RecipeSha256);

internal sealed partial class Workspace
{
    internal GitBuildRecipe ReadGitBuildRecipe(Guid id)
    {
        lock (edits)
        {
            var build = Build(id);
            if (build.Archived || build.Status != BuildStatus.Verified || build.Receipt is null)
                throw new ArgumentException("Choose a verified build outside Trash.");
            // Preserve the actual UTF-8 bytes that the lock binds, including whitespace and line endings.
            var path = Path.Combine(Input(id), "recipe.json");
            if (!File.Exists(path)) throw new ArgumentException("The saved recipe is no longer available.");
            using var stream = File.OpenRead(path);
            return VerifyGitRecipe(build, stream, stream.Length);
        }
    }

    internal static GitBuildRecipe VerifyGitRecipe(StudioBuild build, Stream stream, long length)
    {
        if (length is < 0 or > GitRecipes.GitRecipeLimit)
            throw new ArgumentException("Choose a build with a recipe up to 256 KiB.");
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        var hash = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        if (stream.ReadByte() != -1 || hash != build.Receipt?.RecipeSha256)
            throw new ArgumentException("The saved recipe no longer matches the build receipt.");
        return new GitBuildRecipe(build.Edition.Name, new UTF8Encoding(false, true).GetString(bytes), hash);
    }
}

internal sealed class GitRecipes(IConfiguration config, IFeedSecrets secrets, Workspace? workspace, CloudConnections? cloud = null)
{
    private readonly object edits = new();
    private readonly string root = Path.GetFullPath(config["RIVETLINE_WORKSPACE"] ?? "/workspace");
    private readonly IFeedSecrets gitSecrets = cloud is not null ? secrets :
        secrets is FeedSecrets local ? local.ForGit() : throw new InvalidOperationException("Git credentials unavailable.");
    internal const int GitRecipeLimit = 256 * 1024;
    private static readonly Regex GitName = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant);
    private string GitLinksDirectory => Path.Combine(root, "git-links");
    private string GitLinkPath(Guid id) => Path.Combine(GitLinksDirectory, id.ToString("N") + ".json");

    internal GitLink[] GitLinks()
    {
        lock (edits)
            return (cloud?.List<GitLink>() ?? Workspace.ReadDirectory<GitLink>(GitLinksDirectory)).OrderBy(link => link.Remote, StringComparer.OrdinalIgnoreCase)
                .ThenBy(link => link.Branch, StringComparer.Ordinal).ToArray();
    }

    private string GitRemote(string remote)
    {
        var configured = cloud is not null ? "github.com,dev.azure.com" :
            config["RIVETLINE_GIT_HOSTS"] ?? "github.com,gitlab.com,bitbucket.org,dev.azure.com";
        var hosts = configured.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (remote is not { Length: > 0 and <= 512 } ||
            !Uri.TryCreate(remote, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 ||
            !Regex.IsMatch(url.AbsolutePath, @"\A/(?:[A-Za-z0-9_./~-]|%20)+\z") ||
            !hosts.Contains(url.Authority, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Enter an HTTPS clone URL on an enabled Git host, with credentials in the separate fields.");
        if (cloud is not null)
        {
            var pattern = url.Host == "github.com" ? @"\A/[^/]+/[^/]+/?\z" : @"\A/[^/]+/(?:[^/]+/)?_git/[^/]+/?\z";
            if (!Regex.IsMatch(url.AbsolutePath, pattern))
                throw new ArgumentException("Enter a GitHub or Azure Repos HTTPS clone URL.");
        }
        return url.AbsoluteUri.TrimEnd('/');
    }

    private static string GitPath(string value, bool allowEmpty = false)
    {
        if (value is null || value.Length > 240 || (value.Length != 0
            ? value.Split('/').Any(part => !GitName.IsMatch(part)) : !allowEmpty))
            throw new ArgumentException("Use a repository-relative path with letters, numbers, underscores, dots or hyphens.");
        return value;
    }

    private static string GitBranch(string branch)
    {
        if (branch is null || branch.Contains("..") || branch.EndsWith('.') ||
            branch.Split('/').Any(part => part.EndsWith(".lock", StringComparison.Ordinal)))
            throw new ArgumentException("Choose an existing branch by name.");
        return GitPath(branch);
    }

    internal static bool IsRecipe(string path) =>
        Path.GetFileName(path).Equals("recipe.json", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".recipe.json", StringComparison.OrdinalIgnoreCase);

    private static string RecipePath(GitLink link, string path)
    {
        GitPath(path);
        if (!IsRecipe(path) ||
            (link.Folder.Length != 0 && !path.StartsWith(link.Folder + "/", StringComparison.Ordinal)))
            throw new ArgumentException("Choose recipe.json or a .recipe.json file in the linked folder.");
        return path;
    }

    internal async Task<GitLink> LinkGitAsync(GitLinkInput input, CancellationToken token)
    {
        var credentials = input.Token is { Length: > 0 } secret
            ? new FeedCredentials(input.Username?.Trim() ?? "", secret) : null;
        if (credentials is not null && (credentials.Username.Length is 0 or > 200 ||
            credentials.Username.Contains(':') || credentials.Username.Any(char.IsControl) ||
            credentials.Secret.Length > 2048 || credentials.Secret.Any(char.IsControl)))
            throw new ArgumentException("Enter a Git username and a valid access token.");
        var link = new GitLink(Guid.NewGuid(), GitRemote(input.Remote), GitBranch(input.Branch),
            GitPath(input.Folder ?? "", allowEmpty: true), credentials is not null);
        await WithGitAsync(link, credentials, (_, _) => Task.FromResult(true), token);
        lock (edits)
        {
            token.ThrowIfCancellationRequested();
            if (GitLinks().Any(item => item.Remote == link.Remote && item.Branch == link.Branch && item.Folder == link.Folder))
                throw new ArgumentException("This branch and folder are already linked.");
            if (credentials is not null) gitSecrets.Save(link.Id, credentials);
            try
            {
                if (cloud is null) Workspace.Write(GitLinkPath(link.Id), link);
                else cloud.Insert(link.Id, link);
            }
            catch
            {
                if (credentials is not null) gitSecrets.Remove(link.Id);
                throw;
            }
        }
        return link;
    }

    internal void UnlinkGit(Guid id)
    {
        lock (edits)
        {
            var link = GetGitLink(id);
            if (link.Authenticated) gitSecrets.Remove(id);
            if (cloud is null) File.Delete(GitLinkPath(id));
            else cloud.Remove<GitLink>(id);
        }
    }

    private GitLink GetGitLink(Guid id)
    {
        lock (edits) return cloud?.Git(id) ?? Workspace.Read<GitLink>(GitLinkPath(id));
    }

    internal Task<SourceProvenance> ResolveSourceAsync(Guid id, CancellationToken token)
    {
        var link = GitLinks().SingleOrDefault(item => item.Id == id)
            ?? throw new ArgumentException("The selected repository was disconnected. Select another repository or continue without Git.");
        return WithGitAsync(link, (_, head, current) => Task.FromResult(new SourceProvenance(current.Remote, head)), token);
    }

    internal Task<GitFolder> ReadGitFolderAsync(Guid id, CancellationToken token) =>
        WithGitAsync(GetGitLink(id), async (git, head, link) =>
        {
            string[] filter = link.Folder.Length == 0 ? [] : ["--", link.Folder + "/"];
            var entries = await git.RunAsync(["ls-tree", "-r", "-z", "--full-tree", head, .. filter], exact: true);
            var recipes = entries.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(ParseGitEntry).Where(entry => entry is not null && IsRecipe(entry.Path))
                .Select(entry => entry!.Path).Order(StringComparer.Ordinal).Take(251).ToArray();
            if (recipes.Length > 250) throw new ArgumentException("Link a more specific folder to browse up to 250 recipe files.");
            return new GitFolder(head, recipes);
        }, token);

    internal Task<GitRecipe> ReadGitRecipeAsync(Guid id, string path, CancellationToken token) =>
        WithGitAsync(GetGitLink(id), async (git, head, link) =>
        {
            var entry = await ReadGitEntryAsync(git, head, RecipePath(link, path));
            if (entry is null) throw new FileNotFoundException();
            return new GitRecipe(head, path, await ReadGitBlobAsync(git, entry));
        }, token);

    internal async Task<GitRecipe> PushGitRecipeAsync(Guid id, GitRecipeChange change, CancellationToken token)
    {
        var link = GetGitLink(id);
        var path = RecipePath(link, change.Path);
        if (change.SourceBuildId is { } buildId && (!change.Create ||
            (cloud is null ? workspace!.ReadGitBuildRecipe(buildId) : await cloud.RecipeAsync(buildId, token)).Content != change.Content))
            throw new ArgumentException("A verified build can only create a new file with the exact recipe you reviewed.");
        if (change.Content is null || Encoding.UTF8.GetByteCount(change.Content) > GitRecipeLimit ||
            change.Message is not { Length: > 0 and <= 200 } || string.IsNullOrWhiteSpace(change.Message) ||
            change.Message.Any(char.IsControl))
            throw new ArgumentException("Enter a recipe up to 256 KiB and a one-line commit message.");
        try
        {
            DistributionBuilder.ValidateRecipe(DistributionFiles.ReadSnapshot<DistributionRecipe>(Encoding.UTF8.GetBytes(change.Content)).Model);
        }
        catch (InvalidOperationException e)
        {
            throw new ArgumentException(e.Message);
        }
        return await WithGitAsync(link, async (git, head, _) =>
        {
            if (head != change.Revision) throw new GitBranchChangedException();
            var existing = await ReadGitEntryAsync(git, head, path);
            if (change.Create != (existing is null))
                throw new ArgumentException(change.Create ? "A recipe already exists at that path. Open it to edit it." :
                    "This recipe is missing from the branch. Refresh before editing.");
            if (existing is not null && await ReadGitBlobAsync(git, existing) == change.Content)
                return new GitRecipe(head, path, change.Content);
            await File.WriteAllTextAsync(Path.Combine(git.Folder, "rivetline-recipe"), change.Content, token);
            var blob = await git.RunAsync(["hash-object", "-w", "--no-filters", "--", "rivetline-recipe"]);
            await git.RunAsync(["read-tree", head]);
            await git.RunAsync(["update-index", "--add", "--cacheinfo", (existing?.Mode ?? "100644") + "," + blob + "," + path]);
            var tree = await git.RunAsync(["write-tree"]);
            var commit = await git.RunAsync(["commit-tree", tree, "-p", head, "-m", change.Message]);
            await git.PushAsync(commit, head, link);
            return new GitRecipe(commit, path, change.Content);
        }, token);
    }

    private sealed record GitEntry(string Mode, string Object, string Path);

    private static GitEntry? ParseGitEntry(string line)
    {
        var tab = line.IndexOf('\t');
        if (tab < 0) return null;
        var metadata = line[..tab].Split(' ');
        var path = line[(tab + 1)..];
        if (metadata is not [("100644" or "100755"), "blob", _] || path.Length > 240 ||
            path.Split('/').Any(part => !GitName.IsMatch(part)))
            return null;
        return new(metadata[0], metadata[2], path);
    }

    private static async Task<GitEntry?> ReadGitEntryAsync(GitSession git, string head, string path)
    {
        var records = await git.RunAsync(["ls-tree", "-z", "--full-tree", head, "--", path], exact: true);
        if (records.Length == 0) return null;
        return ParseGitEntry(records.TrimEnd('\0')) ??
            throw new ArgumentException("This path is not a regular Git recipe file.");
    }

    private static async Task<string> ReadGitBlobAsync(GitSession git, GitEntry entry)
    {
        var size = await git.RunAsync(["cat-file", "-s", entry.Object]);
        if (!int.TryParse(size, out var bytes) || bytes > GitRecipeLimit)
            throw new ArgumentException("Open a recipe up to 256 KiB.");
        return await git.RunAsync(["cat-file", "blob", entry.Object], exact: true);
    }

    private Task<T> WithGitAsync<T>(GitLink link, Func<GitSession, string, GitLink, Task<T>> action, CancellationToken token)
    {
        FeedCredentials? credentials;
        try { credentials = link.Authenticated ? gitSecrets.Read(link.Id) : null; }
        catch (FeedConnectionException)
        {
            throw new ArgumentException("Saved Git credentials are unavailable. Reconnect this repository.");
        }
        return WithGitAsync(link, credentials, (git, head) => action(git, head, link), token);
    }

    private async Task<T> WithGitAsync<T>(GitLink link, FeedCredentials? credentials,
        Func<GitSession, string, Task<T>> action, CancellationToken token)
    {
        var remote = GitRemote(link.Remote);
        var folder = Directory.CreateTempSubdirectory("rivetline-git-");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var git = new GitSession(folder.FullName, remote, credentials, deadline.Token, cloud is not null);
            var head = await git.FetchAsync(link);
            return await action(git, head);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ArgumentException("The Git operation timed out. Check the branch's latest revision before retrying.");
        }
        catch (InvalidDataException)
        {
            throw new ArgumentException("The Git response exceeded Studio's limits. Try a smaller recipe folder.");
        }
        catch (CommandFailure)
        {
            throw new ArgumentException("Git could not read or update this recipe. Check the path and branch.");
        }
        finally { DistributionFiles.TryCleanup(() => folder.Delete(true)); }
    }

    private sealed class GitSession
    {
        private readonly CancellationToken token;
        private readonly Dictionary<string, string?> environment;
        internal string Folder { get; }

        internal GitSession(string folder, string remote, FeedCredentials? credentials, CancellationToken token, bool hosted)
        {
            Folder = folder;
            this.token = token;
            environment = Environment.GetEnvironmentVariables().Keys.OfType<string>()
                .Where(key => hosted ? key != "PATH" : key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) && key != "GIT_SSL_CAINFO")
                .ToDictionary(key => key, _ => (string?)null);
            if (hosted) environment["HOME"] = folder;
            environment["GIT_CONFIG_NOSYSTEM"] = "1";
            environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
            environment["GIT_TERMINAL_PROMPT"] = "0";
            environment["GIT_ALLOW_PROTOCOL"] = "https";
            environment["GIT_AUTHOR_NAME"] = environment["GIT_COMMITTER_NAME"] = "Rivetline Studio";
            environment["GIT_AUTHOR_EMAIL"] = environment["GIT_COMMITTER_EMAIL"] = "rivetline@localhost";
            if (credentials is not null)
            {
                environment["GIT_CONFIG_COUNT"] = "1";
                environment["GIT_CONFIG_KEY_0"] = "http." + remote + ".extraHeader";
                environment["GIT_CONFIG_VALUE_0"] = "Authorization: Basic " +
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.Username + ":" + credentials.Secret));
            }
        }

        internal Task<string> RunAsync(string[] args, bool exact = false) =>
            Command.RunAsync("git", ["-c", "core.hooksPath=/dev/null", "-c", "http.followRedirects=false",
                .. args],
                Folder, token, captureOutput: true, environment: environment, trimOutput: !exact);

        internal async Task<string> FetchAsync(GitLink link)
        {
            try
            {
                await RunAsync(["init", "--bare", "--template="]);
                await RunAsync(["fetch", "--depth=1", "--no-tags", "--no-recurse-submodules", "--",
                    link.Remote, "refs/heads/" + link.Branch + ":refs/rivetline/review"]);
                return await RunAsync(["rev-parse", "refs/rivetline/review"]);
            }
            catch (CommandFailure)
            {
                throw new ArgumentException("Could not read the Git branch. Check the HTTPS URL, branch name and repository access.");
            }
        }

        internal async Task PushAsync(string commit, string parent, GitLink link)
        {
            try
            {
                // commit is a direct child of parent. The exact lease also rejects a ref deletion or rewind.
                var destination = "refs/heads/" + link.Branch;
                await RunAsync(["push", "--porcelain", "--no-verify", "--force-with-lease=" + destination + ":" + parent,
                    "--", link.Remote, commit + ":" + destination]);
            }
            catch (CommandFailure)
            {
                var current = await RunAsync(["ls-remote", "--refs", "--", link.Remote, "refs/heads/" + link.Branch]);
                if (current.StartsWith(commit + "\t", StringComparison.Ordinal)) return;
                if (!current.StartsWith(parent + "\t", StringComparison.Ordinal)) throw new GitBranchChangedException();
                throw new ArgumentException("Git rejected the push. Check token access and branch rules.");
            }
        }
    }
}
