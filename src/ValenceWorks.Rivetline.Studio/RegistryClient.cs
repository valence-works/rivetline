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
        return output.ToString();
    }

    // Feed regctl a per-process configuration over a pipe. Never put secrets in arguments or log tool output.
    internal static async Task<string> Run(string config, CancellationToken token, params string[] args)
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
        var output = ReadBoundedAsync(process.StandardOutput, token);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            await process.StandardInput.WriteAsync(config.AsMemory(), token);
            process.StandardInput.Close();
            var result = await output;
            await process.WaitForExitAsync(token);
            await errors;
            if (process.ExitCode != 0) throw new InvalidOperationException();
            return result.Trim();
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
