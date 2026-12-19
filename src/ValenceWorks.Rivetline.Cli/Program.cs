using ValenceWorks.Rivetline;

if (args is ["--help"] or ["build", "--help"])
{
    Console.WriteLine("Usage: rivetline build --recipe FILE --output DIRECTORY [--lock FILE] [--locked]");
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
catch (DistributionBuildCancelledException error)
{
    PrintFailure(error.Failure);
    return 130;
}
catch (DistributionBuildException error)
{
    PrintFailure(error.Failure);
    return 1;
}
catch (ArgumentException error)
{
    Console.Error.WriteLine($"Rivetline build failed. {error.Message}");
    return 1;
}

static void PrintFailure(DistributionBuildFailure failure)
{
    var target = failure.Target is null ? "" : $" ({failure.Target})";
    Console.Error.WriteLine($"Rivetline {failure.Category} during {failure.Phase}{target}. {failure.Diagnostic}");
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
            throw new ArgumentException("Specify --recipe and --output once. Use --lock and --locked for a pinned replay.");
    }

    if (!values.ContainsKey("--recipe") || !values.ContainsKey("--output"))
        throw new ArgumentException("The build requires --recipe and --output.");
    return new DistributionBuildRequest(values["--recipe"], values["--output"], values.GetValueOrDefault("--lock"), locked);
}
