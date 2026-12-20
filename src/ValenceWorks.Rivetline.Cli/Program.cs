using ValenceWorks.Rivetline;

if (args is ["--help"] or ["build" or "prepare", "--help"])
{
    Console.WriteLine("Usage: rivetline build --recipe FILE --output DIRECTORY [--lock FILE] [--locked] [--revision SHA] [--load [--tag TARGET=IMAGE:TAG]...]");
    Console.WriteLine("       rivetline prepare --recipe FILE --output DIRECTORY [--lock FILE] [--locked] [--revision SHA]");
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
    var builder = new DistributionBuilder();
    var receipt = args[0] == "prepare"
        ? (await builder.PrepareAsync(request, cancellation.Token)).ReceiptPath
        : (await builder.BuildAsync(request, cancellation.Token)).ReceiptPath;
    Console.WriteLine(receipt);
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
    Console.Error.WriteLine($"Rivetline command failed. {error.Message}");
    return 1;
}

static void PrintFailure(DistributionBuildFailure failure)
{
    var target = failure.Target is null ? "" : $" ({failure.Target})";
    Console.Error.WriteLine($"Rivetline {failure.Category} during {failure.Phase}{target}. {failure.Diagnostic}");
}

static DistributionBuildRequest ReadRequest(string[] arguments)
{
    if (arguments.FirstOrDefault() is not ("build" or "prepare"))
        throw new ArgumentException("Use rivetline --help.");

    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    var locked = false;
    var load = false;
    var tags = new Dictionary<string, string>();
    for (var index = 1; index < arguments.Length; index++)
    {
        var option = arguments[index];
        if (option == "--locked" && !locked)
        {
            locked = true;
            continue;
        }

        if (option == "--load" && !load)
        {
            load = true;
            continue;
        }
        if (option == "--tag" && index + 1 < arguments.Length)
        {
            var parts = arguments[++index].Split('=', 2);
            if (parts.Length != 2 || !tags.TryAdd(parts[0], parts[1]))
                throw new ArgumentException("Use --tag TARGET=IMAGE:TAG once per target.");
            continue;
        }
        if (option is not ("--recipe" or "--lock" or "--output" or "--revision") ||
            index + 1 == arguments.Length ||
            arguments[index + 1].StartsWith("--", StringComparison.Ordinal) ||
            !values.TryAdd(option, arguments[++index]))
            throw new ArgumentException("Specify --recipe and --output once. Use --lock and --locked for a pinned replay.");
    }

    if (!values.ContainsKey("--recipe") || !values.ContainsKey("--output"))
        throw new ArgumentException("Specify --recipe and --output.");
    return new DistributionBuildRequest(values["--recipe"], values["--output"], values.GetValueOrDefault("--lock"), locked)
    {
        Revision = values.GetValueOrDefault("--revision"), Load = load, Tags = tags
    };
}
