using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline;

// The process lifecycle follows Nuplane Image Builder's MIT-licensed Command helper.
internal static partial class Command
{
    internal static async Task<string> RunAsync(string file, IReadOnlyList<string> arguments, string directory,
        string operation, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(file)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {file}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
            throw;
        }

        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0)
        {
            // Provider diagnostics can contain authenticated source URLs or secret values supplied by the caller.
            var diagnostics = NuGetCode().Matches((await stdout) + "\n" + (await stderr))
                .Select(match => match.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            var codes = string.Join(", ", diagnostics);
            throw new InvalidOperationException($"{operation} failed with exit code {process.ExitCode}" +
                (codes.Length == 0 ? "." : $" ({codes})."));
        }

        return (await stdout).Trim();
    }

    [GeneratedRegex(@"\bNU[0-9]{4}\b", RegexOptions.CultureInvariant)]
    private static partial Regex NuGetCode();
}
