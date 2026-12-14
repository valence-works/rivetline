using ValenceWorks.Rivetline;

if (args is ["--help"] or ["build", "--help"])
{
    Console.WriteLine("Usage: rivetline build --recipe FILE --lock FILE --output DIRECTORY [--locked]");
    return 0;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, cancel) =>
{
    cancel.Cancel = true;
    cancellation.Cancel();
};

try
{
    var request = ReadRequest(args);
    IDistributionBuilder builder = new DistributionBuilder();
    var result = await builder.BuildAsync(request, cancellation.Token);
    Console.WriteLine(result.ReceiptPath);
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Rivetline build cancelled.");
    return 130;
}
catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or
    System.Text.Json.JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine($"Rivetline build failed. {error.Message}");
    return 1;
}

static DistributionBuildRequest ReadRequest(string[] arguments)
{
    if (arguments.FirstOrDefault() != "build")
        throw new ArgumentException("Use rivetline build --help.");

    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    var locked = false;
    for (var index = 1; index < arguments.Length; index++)
    {
        var option = arguments[index];
        if (option == "--locked" && !locked)
        {
            locked = true;
            continue;
        }

        if (option is not ("--recipe" or "--lock" or "--output") ||
            index + 1 == arguments.Length ||
            arguments[index + 1].StartsWith("--", StringComparison.Ordinal) ||
            !values.TryAdd(option, arguments[++index]))
            throw new ArgumentException("Specify --recipe, --lock and --output once, optionally followed by --locked.");
    }

    if (values.Count != 3)
        throw new ArgumentException("The build requires --recipe, --lock and --output.");
    return new DistributionBuildRequest(values["--recipe"], values["--lock"], values["--output"], locked);
}
