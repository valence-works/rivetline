using System.IO.Compression;
using System.Net.Http.Headers;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal static class CloudBuildTask
{
    // One distribution per hosted job. Send phase markers only, never paths, arguments or package data.
    private sealed class PhaseReporter : IProgress<DistributionBuildProgress>
    {
        public void Report(DistributionBuildProgress value)
        {
            if (BuildLine.StepFor(value.Phase) is not null)
                Console.WriteLine($"RIVETLINE_PHASE {DateTimeOffset.UtcNow:O} {value.Phase}");
        }
    }

    internal static async Task<int> RunAsync(string[] arguments, CancellationToken token)
    {
        if (arguments is not [var inputLocation, var outputLocation] ||
            !Uri.TryCreate(inputLocation, UriKind.Absolute, out var input) || input.Scheme != "https" ||
            !Uri.TryCreate(outputLocation, UriKind.Absolute, out var output) || output.Scheme != "https")
        {
            Console.Error.WriteLine("The build task needs HTTPS input and output locations.");
            return 2;
        }

        // Credentials provided to this process authorize only this job's input and output blobs.
        var root = Directory.CreateTempSubdirectory("rivetline-task-").FullName;
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
            http.Timeout = Timeout.InfiniteTimeSpan;
            var inputArchive = Path.Combine(root, "input.zip");
            await using (var stream = await http.GetStreamAsync(input, token))
            await using (var file = File.Create(inputArchive))
                await stream.CopyToAsync(file, token);
            var archive = await BuildArchiveAsync(inputArchive, root, token);
            await using var completed = File.OpenRead(archive);
            using var request = new HttpRequestMessage(HttpMethod.Put, output)
            {
                Content = new StreamContent(completed)
            };
            request.Headers.Add("x-ms-blob-type", "BlockBlob");
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            return 0;
        }
        catch (DistributionBuildException error)
        {
            Console.Error.WriteLine($"Build failed during {error.Failure.Phase} ({error.Failure.Category}).");
            return 1;
        }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Could not retrieve the build inputs or save the finished artifacts.");
            return 1;
        }
        finally
        {
            DistributionFiles.TryCleanup(() => Directory.Delete(root, recursive: true));
        }
    }

    internal static async Task<string> BuildArchiveAsync(string inputArchive, string root, CancellationToken token)
    {
        var inputDirectory = Path.Combine(root, "input");
        ZipFile.ExtractToDirectory(inputArchive, inputDirectory);

        var outputDirectory = Path.Combine(root, "output");
        var result = await new DistributionBuilder().BuildAsync(new DistributionBuildRequest(
            Path.Combine(inputDirectory, "recipe.json"), outputDirectory, Progress: new PhaseReporter()), token);
        var bundle = Path.Combine(outputDirectory, "replay.zip");
        using (var zip = ZipFile.Open(bundle, ZipArchiveMode.Create))
        {
            foreach (var file in Directory.EnumerateFiles(inputDirectory, "*", SearchOption.AllDirectories))
                zip.CreateEntryFromFile(file, Path.GetRelativePath(inputDirectory, file).Replace(Path.DirectorySeparatorChar, '/'),
                    CompressionLevel.NoCompression);
            zip.CreateEntryFromFile(result.LockPath, "distribution.lock.json");
        }

        var archive = Path.Combine(root, "output.zip");
        ZipFile.CreateFromDirectory(outputDirectory, archive, CompressionLevel.NoCompression, includeBaseDirectory: false);
        return archive;
    }
}
