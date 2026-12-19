using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline;

// The process lifecycle follows Nuplane Image Builder's MIT-licensed Command helper.
internal static partial class Command
{
    private const int OutputLimit = 1024 * 1024;

    internal static async Task<string> RunAsync(string file, IReadOnlyList<string> arguments, string directory,
        CancellationToken cancellationToken, bool captureOutput = false,
        IReadOnlyDictionary<string, string?>? environment = null, bool trimOutput = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(file)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        if (environment is not null)
            foreach (var (key, value) in environment)
                if (value is null) startInfo.Environment.Remove(key);
                else startInfo.Environment[key] = value;

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The external tool could not start.");
        var stdout = DrainAsync(process.StandardOutput, OutputLimit);
        var stderr = DrainAsync(process.StandardError, OutputLimit);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
            throw;
        }

        await Task.WhenAll(stdout, stderr);
        var output = await stdout;
        var errors = await stderr;
        if (process.ExitCode != 0)
        {
            var codes = SafeCode().Matches(errors.Text + "\n" + output.Text)
                .Select(match => match.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(12);
            throw new CommandFailure(process.ExitCode, string.Join(", ", codes));
        }
        if (captureOutput && output.Truncated)
            throw new InvalidDataException("External tool metadata exceeded the supported size.");
        return !captureOutput ? "" : trimOutput ? output.Text.Trim() : output.Text;
    }

    private static async Task<(string Text, bool Truncated)> DrainAsync(StreamReader stream, int limit)
    {
        var retained = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            var count = Math.Min(read, limit - retained.Length);
            retained.Append(buffer, 0, count);
            truncated |= count < read;
        }
        return (retained.ToString(), truncated);
    }

    [GeneratedRegex(@"\b(?:NU[0-9]{4}|exit code: [0-9]{1,3})\b", RegexOptions.CultureInvariant)]
    private static partial Regex SafeCode();
}

internal sealed class CommandFailure(int exitCode, string diagnostic) : Exception
{
    internal int ExitCode { get; } = exitCode;
    internal string Diagnostic { get; } = diagnostic;
}
