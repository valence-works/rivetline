using System.Diagnostics;
using System.Text.Json;

namespace ValenceWorks.Rivetline.Studio;

internal static class RegistryClient
{
    internal static string Config(RegistryEntry registry, RegistrySecrets secrets)
    {
        return Config(registry, secrets.Read(registry));
    }

    internal static string Config(RegistryEntry registry, FeedCredentials? credentials)
    {
        return JsonSerializer.Serialize(new
        {
            incDockerCred = false, incDockerCert = false,
            hosts = new Dictionary<string, object> { [registry.Host] = new
                { user = credentials?.Username ?? "", pass = credentials?.Secret ?? "" } }
        });
    }

    private static async Task<string> ReadBoundedAsync(StreamReader stream, CancellationToken token)
    {
        var buffer = new char[8192];
        var output = new System.Text.StringBuilder();
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
        {
            if (output.Length + count > 2 * 1024 * 1024) throw new InvalidDataException();
            output.Append(buffer, 0, count);
        }
        return output.ToString().Trim();
    }

    internal static Task<string> Run(string config, CancellationToken token, params string[] args) =>
        RunAsync(config, token, process => ReadBoundedAsync(process.StandardOutput, token), args);

    internal static Task<long> DownloadAsync(string config, Stream destination, long limit, CancellationToken token, params string[] args) =>
        RunAsync(config, token, async process =>
        {
            var buffer = new byte[81920];
            long total = 0;
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer, token)) != 0)
            {
                total += count;
                if (total > limit) throw new InvalidDataException();
                await destination.WriteAsync(buffer.AsMemory(0, count), token);
            }
            return total;
        }, args);

    // Feed regctl a per-process configuration over a pipe. Never put secrets in arguments or log tool output.
    private static async Task<T> RunAsync<T>(string config, CancellationToken token, Func<Process, Task<T>> read, string[] args)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo("regctl")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var key in info.Environment.Keys.ToArray())
            if (key is not ("PATH" or "SSL_CERT_FILE" or "SSL_CERT_DIR")) info.Environment.Remove(key);
        info.Environment["REGCTL_CONFIG"] = "/dev/stdin";
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException();
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            await process.StandardInput.WriteAsync(config.AsMemory(), token);
            process.StandardInput.Close();
            var result = await read(process);
            await process.WaitForExitAsync(token);
            await errors;
            if (process.ExitCode != 0) throw new InvalidOperationException();
            return result;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
